using Dapper;
using Microsoft.Data.SqlClient;
using System.Runtime.CompilerServices;

namespace Database.Writeback;

/// <summary>
/// Reads what SQL Server captured, a commit at a time. Commits holding this application's marker are left out, and so
/// are a table's changes from before it became Two-way.
/// </summary>
/// <remarks>
/// While a table's Capture is being replaced it has two, and a commit is read from the newest one that was there for
/// it: a Capture holds every commit from its start on, so nothing is missed or read twice.
/// </remarks>
internal sealed class SqlServerWritebackStream : IWritebackChangeStream {
    /// <summary>How many commits are read at once, so a long backlog is not held in memory whole.</summary>
    private const int CommitsPerRead = 500;

    private const int Delete = 1, Insert = 2, UpdateBefore = 3, UpdateAfter = 4;

    private readonly SqlServerWriteback _owner;
    private readonly WritebackEndpoints _endpoints;
    private readonly IReadOnlyDictionary<int, WritebackSource> _tables;
    private readonly IReadOnlyDictionary<int, CommitLsn> _starts;

    /// <summary>Every commit up to here has been read.</summary>
    private CommitLsn _read;

    /// <summary>The position last stored, by a confirm or by moving past what was skipped.</summary>
    private CommitLsn _saved;

    /// <summary>A commit past skipped ones not yet stored, and when it was made.</summary>
    private (CommitLsn Lsn, DateTime At)? _skipped;
    private DateTimeOffset _lastSkippedSave = DateTimeOffset.MinValue;

    private readonly Dictionary<WritebackPosition, DateTime> _pendingAt = new();

    /// <summary>A marker committed before a Capture is replaced without an overlap, and whether it has been read.</summary>
    private Guid? _fence;
    private bool _fenced;

    public SqlServerWritebackStream(SqlServerWriteback owner, WritebackEndpoints endpoints, CommitLsn from,
        IReadOnlyDictionary<int, WritebackSource> tables, IReadOnlyDictionary<int, CommitLsn> starts) {
        _owner = owner;
        _endpoints = endpoints;
        _tables = tables;
        _starts = starts;
        _read = from;
        _saved = from;
    }

    /// <summary>
    /// Ends only when a table needs a new Capture that arming has to make; reading then carries on from the stored
    /// position.
    /// </summary>
    public async IAsyncEnumerable<ChangeTransaction> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default) {
        while (true) {
            cancellationToken.ThrowIfCancellationRequested();
            var (commits, captures) = await ReadNextAsync(cancellationToken).ConfigureAwait(false);

            foreach (var commit in commits) {
                if (commit.Changes.Count == 0) {
                    _skipped = (commit.Lsn, commit.At);
                    continue;
                }
                _skipped = null;
                var transaction = new ChangeTransaction { Changes = commit.Changes, Position = commit.Lsn.ToWritebackPosition() };
                _pendingAt[transaction.Position] = commit.At;
                yield return transaction;
            }

            var caughtUp = commits.Count < CommitsPerRead;
            await SaveSkipped(force: caughtUp, cancellationToken).ConfigureAwait(false);
            var next = await _owner.HandOverAsync(_endpoints.ConnectionString, _tables, _saved, _fenced, captures, cancellationToken)
                .ConfigureAwait(false);
            if (next is SqlServerHandOver.ArmAgain) {
                yield break;
            }
            if (next is SqlServerHandOver.NeedsFence) {
                _fence ??= await SqlServerWriteback.WriteFenceAsync(_endpoints.ConnectionString, cancellationToken).ConfigureAwait(false);
            }
            if (caughtUp) {
                await Task.Delay(SqlServerWriteback.PollInterval, _owner.Time, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<(IReadOnlyList<SqlServerCommit> Commits, IReadOnlyList<SqlServerCapture> Captures)> ReadNextAsync(
        CancellationToken cancellationToken) {
        await using var connection = await SqlServerWriteback.OpenAsync(_endpoints.ReplicationConnectionString, cancellationToken)
            .ConfigureAwait(false);
        // The server's time zone is its own business: a commit's age is worked out there.
        var commits = (await connection.QueryAsync<(byte[] Lsn, long Age)>(new CommandDefinition(@"
                SELECT TOP (@Count) start_lsn, DATEDIFF_BIG(SECOND, tran_end_time, GETDATE())
                FROM cdc.lsn_time_mapping WHERE start_lsn > @After ORDER BY start_lsn",
                new { Count = CommitsPerRead, After = _read.ToBytes() }, cancellationToken: cancellationToken)).ConfigureAwait(false))
            .Select(c => new SqlServerCommit(CommitLsn.From(c.Lsn), _owner.Time.GetUtcNow().UtcDateTime.AddSeconds(-Math.Max(0, c.Age))))
            .ToList();

        var captures = await SqlServerWriteback.ReadCaptures(connection, cancellationToken).ConfigureAwait(false);
        await ThrowIfLost(captures, cancellationToken).ConfigureAwait(false);
        if (commits.Count == 0) {
            return (commits, captures);
        }

        var last = commits[^1].Lsn;
        var ours = (await connection.QueryAsync<byte[]>(new CommandDefinition(
                $"SELECT DISTINCT __$start_lsn FROM [cdc].[{SqlServerWriteback.TagInstance}_CT] WHERE __$start_lsn > @After AND __$start_lsn <= @Last",
                new { After = _read.ToBytes(), Last = last.ToBytes() }, cancellationToken: cancellationToken)).ConfigureAwait(false))
            .Select(CommitLsn.From)
            .ToHashSet();

        if (_fence is { } fence && !_fenced) {
            _fenced = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                $"SELECT COUNT(*) FROM [cdc].[{SqlServerWriteback.TagInstance}_CT] WHERE id = @Fence AND __$start_lsn <= @Last",
                new { Fence = fence, Last = last.ToBytes() }, cancellationToken: cancellationToken)).ConfigureAwait(false) > 0;
        }

        var byLsn = commits.ToDictionary(c => c.Lsn);
        foreach (var (id, source) in _tables) {
            var held = captures.Where(c => c.IsOurs && c.SourceId == id).ToList();
            for (var i = 0; i < held.Count; i++) {
                // From where this Capture (or the table's being Two-way) starts, up to where the next one takes over.
                var from = i == 0 ? _starts[id] : held[i].Start;
                CommitLsn? before = i + 1 < held.Count ? held[i + 1].Start : null;
                await foreach (var (lsn, change) in ReadCapture(connection, held[i], source, last, cancellationToken).ConfigureAwait(false)) {
                    if (lsn >= from && (before is null || lsn < before) && !ours.Contains(lsn)) {
                        byLsn[lsn].Add(change);
                    }
                }
            }
        }

        // The server's cleanup may have deleted some of it while it was being read.
        captures = await SqlServerWriteback.ReadCaptures(connection, cancellationToken).ConfigureAwait(false);
        await ThrowIfLost(captures, cancellationToken).ConfigureAwait(false);
        _read = last;
        return (commits, captures);
    }

    private async IAsyncEnumerable<(CommitLsn Lsn, SqlServerChange Change)> ReadCapture(SqlConnection connection, SqlServerCapture capture,
        WritebackSource source, CommitLsn last, [EnumeratorCancellation] CancellationToken cancellationToken) {
        await using var command = new SqlCommand($"""
            SELECT __$start_lsn, __$seqval, __$operation, __$update_mask, __$command_id, {string.Join(", ", capture.Columns.Select(SqlServerWriteback.Quote))}
            FROM [cdc].{SqlServerWriteback.Quote($"{capture.Instance}_CT")}
            WHERE __$start_lsn > @After AND __$start_lsn <= @Last
            ORDER BY __$start_lsn, __$seqval, __$operation
            """, connection);
        command.Parameters.AddWithValue("After", _read.ToBytes());
        command.Parameters.AddWithValue("Last", last.ToBytes());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        // An update is two rows sharing a sequence value: before and after. So is one that changes a unique column,
        // which SQL Server may log as deletes and then inserts; joined here, only what changed is sent. Ordering by it
        // puts the two together; the order the changes were made in is restored per commit (SqlServerChange).
        (CommitLsn Lsn, byte[] Sequence, int Command, int Operation, IReadOnlyDictionary<string, object?> Values)? first = null;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
            var lsn = CommitLsn.From((byte[])reader.GetValue(0));
            var sequence = (byte[])reader.GetValue(1);
            var operation = reader.GetInt32(2);
            var order = reader.IsDBNull(4) ? 0 : reader.GetInt32(4);
            var values = Row(reader, capture.Columns);
            var pair = first is { } earlier && earlier.Lsn == lsn && earlier.Sequence.AsSpan().SequenceEqual(sequence)
                       && (earlier.Operation, operation) is (UpdateBefore, UpdateAfter) or (Delete, Insert)
                ? first
                : null;

            if (pair is null && first is { Operation: Delete } deleted) {
                yield return (deleted.Lsn, Deleted(source.Table, deleted.Command, deleted.Sequence, deleted.Values));
            }
            first = null;

            if (operation is Delete or UpdateBefore) {
                first = (lsn, sequence, order, operation, values);
            } else {
                yield return (lsn, new SqlServerChange(order, sequence, new RowChange {
                    Table = source.Table,
                    Kind = pair is null && operation is Insert ? RowChangeKind.Insert : RowChangeKind.Update,
                    OldValues = pair?.Values,
                    NewValues = values,
                    // The before-image leaves an unchanged large value out, so the mask says what really changed.
                    UnchangedColumns = operation is UpdateAfter ? Unchanged((byte[])reader.GetValue(3), capture.Columns) : new HashSet<string>()
                }));
            }
        }
        if (first is { Operation: Delete } trailing) {
            yield return (trailing.Lsn, Deleted(source.Table, trailing.Command, trailing.Sequence, trailing.Values));
        }
    }

    private static SqlServerChange Deleted(WritebackTable table, int order, byte[] sequence, IReadOnlyDictionary<string, object?> values) =>
        new(order, sequence, new RowChange {
            Table = table, Kind = RowChangeKind.Delete, OldValues = values, NewValues = new Dictionary<string, object?>()
        });

    private static Dictionary<string, object?> Row(SqlDataReader reader, IReadOnlyList<string> columns) {
        const int bookkeeping = 5;
        var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < columns.Count; i++) {
            row[columns[i]] = reader.IsDBNull(bookkeeping + i) ? null : reader.GetValue(bookkeeping + i);
        }
        return row;
    }

    /// <summary>
    /// The columns an update did not touch. The mask has a bit per captured column in order, the first being the lowest
    /// bit of its last byte.
    /// </summary>
    internal static HashSet<string> Unchanged(byte[] mask, IReadOnlyList<string> columns) =>
        columns.Where((_, i) => {
            var at = mask.Length - 1 - i / 8;
            return at < 0 || (mask[at] & (1 << (i % 8))) == 0;
        }).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private async Task ThrowIfLost(IReadOnlyList<SqlServerCapture> captures, CancellationToken cancellationToken) {
        var lost = Lost(captures);
        if (lost is null) {
            return;
        }
        if (await _owner.Positions.GetAsync(cancellationToken).ConfigureAwait(false) is null) {
            // Not lost: a Repoint or Disconnect took Writeback down while this was reading.
            throw new InvalidOperationException("Writeback was taken down in the Target Database.");
        }
        throw new WritebackPositionLostException(lost);
    }

    /// <summary>Why the changes after what was read are no longer all there, or null when they are.</summary>
    private string? Lost(IReadOnlyList<SqlServerCapture> captures) {
        var needed = _tables.Keys.ToDictionary(id => id, id => CommitLsn.Later(_read, _starts[id]));
        foreach (var (id, source) in _tables) {
            var oldest = captures.FirstOrDefault(c => c.IsOurs && c.SourceId == id);
            if (oldest is null) {
                return SqlServerWriteback.CaptureGone(source.Table);
            }
            if (oldest.Start > needed[id]) {
                return $"SQL Server deleted captured changes of {source.Table} that Writeback had not read yet (its Change Data Capture retention passed), so they were never written back to Salesforce.";
            }
        }

        // Without the marker's own Capture from there on, our writes would look like someone else's.
        var tag = captures.FirstOrDefault(c => c.IsTag);
        return tag is null || needed.Values.Any(from => tag.Start > from)
            ? $"SQL Server stopped capturing the marker table {SqlServerWriteback.TagTable} for a while, so StarPush's own writes cannot be told apart from everyone else's. Changes made since then were not written back to Salesforce."
            : null;
    }

    public async Task ConfirmAsync(WritebackPosition position, CancellationToken cancellationToken = default) {
        var at = _pendingAt.Remove(position, out var when) ? when : _owner.Time.GetUtcNow().UtcDateTime;
        await _owner.Positions.SaveAsync(position, at, cancellationToken).ConfigureAwait(false);
        _saved = CommitLsn.From(position);
    }

    private async Task SaveSkipped(bool force, CancellationToken cancellationToken) {
        if (_skipped is not { } skipped || skipped.Lsn <= _saved) {
            _skipped = null;
            return;
        }
        var now = _owner.Time.GetUtcNow();
        if (!force && now - _lastSkippedSave < SqlServerWriteback.SkippedSaveInterval) {
            return;
        }
        await _owner.Positions.SaveAsync(skipped.Lsn.ToWritebackPosition(), skipped.At, cancellationToken).ConfigureAwait(false);
        _saved = skipped.Lsn;
        _skipped = null;
        _lastSkippedSave = now;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
