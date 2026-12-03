using MySqlCdc;
using MySqlCdc.Events;
using System.Runtime.CompilerServices;

namespace Database.Writeback;

/// <summary>
/// Reads the binary log a transaction at a time. Only Two-way tables' row changes are kept; transactions this
/// application tagged, and a table's changes from before it became Two-way, are left out.
/// </summary>
internal sealed class MySqlWritebackStream : IWritebackChangeStream {
    /// <summary>A Rotate event the server made up to say where reading starts, rather than one ending a file.</summary>
    private const int ArtificialEventFlag = 0x20;

    private readonly MySqlWriteback _owner;
    private readonly string _replicationConnectionString;
    private readonly IReadOnlyDictionary<string, BinlogPosition> _starts;
    private BinlogPosition _from;
    private string _file;

    /// <summary>The position last stored, by a confirm or by moving past what was skipped.</summary>
    private BinlogPosition _saved;

    /// <summary>A position past skipped transactions not yet stored, so it is written at most every few seconds.</summary>
    private BinlogPosition? _skipped;
    private DateTimeOffset _lastSkippedSave = DateTimeOffset.MinValue;

    public MySqlWritebackStream(MySqlWriteback owner, string replicationConnectionString, BinlogPosition from,
        IReadOnlyDictionary<string, BinlogPosition> starts) {
        _owner = owner;
        _replicationConnectionString = replicationConnectionString;
        _starts = starts;
        _from = from;
        _file = from.File;
        _saved = from;
    }

    public async IAsyncEnumerable<ChangeTransaction> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default) {
        // One connection per binary log file: at the end of each, it is dropped and the next file is read
        // from just past its header (see PastHeader).
        while (!cancellationToken.IsCancellationRequested) {
            string? next = null;
            await foreach (var transaction in ReadFileAsync(MySqlWriteback.Client(_replicationConnectionString, _from), file => next = file,
                               cancellationToken).ConfigureAwait(false)) {
                yield return transaction;
            }
            if (next is null) {
                yield break;
            }
            _from = await MySqlWriteback.PastHeader(_replicationConnectionString, next, cancellationToken).ConfigureAwait(false);
            _file = next;
        }
    }

    /// <summary>Reads until the server rotates to another file, which it reports through <paramref name="rotated"/>.</summary>
    private async IAsyncEnumerable<ChangeTransaction> ReadFileAsync(BinlogClient client, Action<string> rotated,
        [EnumeratorCancellation] CancellationToken cancellationToken) {
        var maps = new Dictionary<long, (TableMapEvent Map, MySqlRowReader? Reader)>();
        List<RowChange>? changes = null;
        var tagged = false;
        var explicitTransaction = false;
        var begin = default(BinlogPosition);

        await foreach (var (header, binlogEvent) in client.Replicate(cancellationToken).ConfigureAwait(false)) {
            switch (binlogEvent) {
                case RotateEvent rotate when (header.EventFlags & ArtificialEventFlag) != 0:
                    _file = rotate.BinlogFilename;
                    continue;

                case RotateEvent rotate:
                    // The file ended, between transactions. Everything in it has been dealt with.
                    rotated(rotate.BinlogFilename);
                    yield break;

                case HeartbeatEvent heartbeat:
                    // The server is quiet and says where its log ends. Between transactions everything up to
                    // there has been dealt with, so the position moves on to it: otherwise, after a rotation
                    // with nothing written since, it would sit in a file the server may purge, and the lag
                    // would look like a backlog that is not there.
                    if (changes is null && header.NextEventPosition > 0) {
                        _skipped = Later(_skipped, new BinlogPosition(heartbeat.BinlogFilename, header.NextEventPosition));
                    }
                    await SaveSkipped(force: true, cancellationToken).ConfigureAwait(false);
                    continue;

                case GtidEvent:
                    (changes, tagged, explicitTransaction, begin) = ([], false, false, Start(header));
                    continue;

                case UnknownEvent when (int)header.EventType == MySqlWriteback.TaggedGtidEventType:
                    // Every tag counts: the reader cannot see which one, and this application is the only
                    // writer expected to tag (ADR 0008).
                    (changes, tagged, explicitTransaction, begin) = ([], true, false, Start(header));
                    continue;

                case TableMapEvent map:
                    // The reader is built when a kept row first needs it: most tables are not Two-way.
                    if (!maps.TryGetValue(map.TableId, out var known) || known.Map != map) {
                        maps[map.TableId] = (map, null);
                    }
                    continue;

                case WriteRowsEvent write when changes is not null && Kept(maps, write.TableId, begin, tagged) is { } table:
                    changes.AddRange(write.Rows.Select(row => new RowChange {
                        Table = table.Name, Kind = RowChangeKind.Insert, NewValues = table.Reader.Read(row)
                    }));
                    continue;

                case UpdateRowsEvent update when changes is not null && Kept(maps, update.TableId, begin, tagged) is { } table:
                    changes.AddRange(update.Rows.Select(row => new RowChange {
                        Table = table.Name, Kind = RowChangeKind.Update,
                        OldValues = table.Reader.Read(row.BeforeUpdate), NewValues = table.Reader.Read(row.AfterUpdate)
                    }));
                    continue;

                case DeleteRowsEvent delete when changes is not null && Kept(maps, delete.TableId, begin, tagged) is { } table:
                    changes.AddRange(delete.Rows.Select(row => new RowChange {
                        Table = table.Name, Kind = RowChangeKind.Delete,
                        OldValues = table.Reader.Read(row), NewValues = new Dictionary<string, object?>()
                    }));
                    continue;

                case QueryEvent { SqlStatement: "BEGIN" }:
                    explicitTransaction = true;
                    continue;

                case QueryEvent query when explicitTransaction && !EndsTransaction(query.SqlStatement):
                    // SAVEPOINT, ROLLBACK TO SAVEPOINT, RELEASE SAVEPOINT: inside the transaction, not its end.
                    continue;

                case XidEvent:
                case QueryEvent when changes is not null:
                    // A commit, or a statement that is a transaction of its own (DDL, TRUNCATE): ignored either
                    // way, but it ends the transaction.
                    var end = new BinlogPosition(_file, header.NextEventPosition);
                    var at = DateTimeOffset.FromUnixTimeSeconds(header.Timestamp).UtcDateTime;
                    if (tagged || changes is not { Count: > 0 }) {
                        _skipped = Later(_skipped, end);
                        await SaveSkipped(force: false, cancellationToken).ConfigureAwait(false);
                    } else {
                        _skipped = null;
                        var transaction = new ChangeTransaction { Changes = changes, Position = end.ToWritebackPosition() };
                        _pendingAt[transaction.Position] = at;
                        yield return transaction;
                    }
                    changes = null;
                    explicitTransaction = false;
                    continue;
            }
        }
    }

    private readonly Dictionary<WritebackPosition, DateTime> _pendingAt = new();

    public async Task ConfirmAsync(WritebackPosition position, CancellationToken cancellationToken = default) {
        var at = _pendingAt.Remove(position, out var when) ? when : _owner.Time.GetUtcNow().UtcDateTime;
        await _owner.Positions.SaveAsync(position, at, cancellationToken).ConfigureAwait(false);
        _saved = BinlogPosition.From(position);
    }

    /// <summary>A COMMIT or ROLLBACK ends an explicit transaction (for tables that log one); savepoints do not.</summary>
    private static bool EndsTransaction(string statement) =>
        statement.Equals("COMMIT", StringComparison.OrdinalIgnoreCase)
        || (statement.StartsWith("ROLLBACK", StringComparison.OrdinalIgnoreCase)
            && !statement.StartsWith("ROLLBACK TO", StringComparison.OrdinalIgnoreCase));

    private static BinlogPosition Later(BinlogPosition? current, BinlogPosition candidate) =>
        current is { } known && known > candidate ? known : candidate;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private BinlogPosition Start(EventHeader header) => new(_file, header.NextEventPosition - header.EventLength);

    private async Task SaveSkipped(bool force, CancellationToken cancellationToken) {
        if (_skipped is not { } skipped || skipped <= _saved) {
            _skipped = null;
            return;
        }
        var now = _owner.Time.GetUtcNow();
        if (!force && now - _lastSkippedSave < MySqlWriteback.SkippedSaveInterval) {
            return;
        }
        // Skipped transactions hold nothing back, so the change at the position is as old as now.
        await _owner.Positions.SaveAsync(skipped.ToWritebackPosition(), now.UtcDateTime, cancellationToken).ConfigureAwait(false);
        _saved = skipped;
        _skipped = null;
        _lastSkippedSave = now;
    }

    private WritebackTable TableOf(TableMapEvent map) => new(map.DatabaseName, map.TableName);

    /// <summary>Whether a table's rows in this transaction are written back.</summary>
    private bool Wanted(TableMapEvent map, BinlogPosition begin, bool tagged) =>
        !tagged && _starts.TryGetValue(TableOf(map).ToString(), out var start) && begin >= start;

    private (WritebackTable Name, MySqlRowReader Reader)? Kept(
        Dictionary<long, (TableMapEvent Map, MySqlRowReader? Reader)> maps, long tableId, BinlogPosition begin, bool tagged) {
        if (!maps.TryGetValue(tableId, out var entry) || !Wanted(entry.Map, begin, tagged)) {
            return null;
        }
        var reader = entry.Reader ?? new MySqlRowReader(entry.Map);
        maps[tableId] = (entry.Map, reader);
        return (TableOf(entry.Map), reader);
    }
}
