using Dapper;
using Database.Repositories.Interfaces;
using Microsoft.Extensions.Logging;
using MySqlCdc;
using MySqlCdc.Constants;
using MySqlCdc.Events;
using MySqlConnector;
using System.Globalization;
using System.Runtime.CompilerServices;
using CdcSslMode = MySqlCdc.Constants.SslMode;

namespace Database.Writeback;

/// <summary>
/// Writeback for MySQL 8.4 or later: the binary log, read with the Replication Credential (ADR 0008).
/// </summary>
/// <remarks>
/// <para>
/// This application's own writes run in sessions set to <c>gtid_next = 'AUTOMATIC:starpush'</c>, so each of its
/// transactions opens with a tagged GTID event, and the reader skips every transaction that does. MySQL keeps no
/// position for a reader, so the Writeback Position is kept in the App Database (<see cref="IWritebackPositionStore"/>)
/// as a binary log file and offset, and so is the place each Two-way Target Table started from.
/// </para>
/// <para>
/// Nothing is created or changed in the Target Database. The server settings and privileges Writeback needs are
/// checked, and each unmet one is shown with its SQL for a DBA to run.
/// </para>
/// </remarks>
public sealed class MySqlWriteback : IWritebackCapability {
    /// <summary>Tags this application's writes. Stored transactions carry it, so it must not change.</summary>
    public const string TagName = "starpush";

    /// <summary>Run on every session of the tagged repository.</summary>
    public const string SetTagSql = $"SET SESSION gtid_next = 'AUTOMATIC:{TagName}'";

    /// <summary>The server id the reader registers as. A replica's id must be unique on the server.</summary>
    public const long ReplicaServerId = 1_397_772_104;

    /// <summary>The binlog event that opens a transaction with a tagged GTID (MySQL 8.3+). MySqlCdc does not name it.</summary>
    private const int TaggedGtidEventType = 42;

    /// <summary>How often a run of skipped transactions moves the stored position on, so it is not written for each.</summary>
    private static readonly TimeSpan SkippedSaveInterval = TimeSpan.FromSeconds(10);

    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<MySqlWriteback> _logger;
    private readonly IWritebackPositionStore _positions;
    private readonly TimeProvider _time;
    private readonly bool _debugQuery;

    public MySqlWriteback(ILoggerFactory loggerFactory, IWritebackPositionStore positions, TimeProvider? time = null,
        bool debugQuery = false) {
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<MySqlWriteback>();
        _positions = positions;
        _time = time ?? TimeProvider.System;
        _debugQuery = debugQuery;
    }

    #region Availability and prerequisites

    public async Task<string?> GetUnavailableReasonAsync(string connectionString, CancellationToken cancellationToken = default) {
        await using var connection = await OpenAsync(connectionString, cancellationToken).ConfigureAwait(false);
        return Unavailable(await Version(connection, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Why a server with this version string cannot do Two-way, or null when it can.</summary>
    public static string? Unavailable(string version) {
        if (version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase)) {
            return $"MariaDB {version.Split('-')[0]} cannot do Two-way: Writeback on MySQL relies on tagged GTIDs, which MariaDB does not have. Inbound still works.";
        }
        var parts = version.Split('-')[0].Split('.');
        var major = parts.Length > 0 && int.TryParse(parts[0], out var m) ? m : 0;
        var minor = parts.Length > 1 && int.TryParse(parts[1], out var n) ? n : 0;
        return (major, minor) is (> 8, _) or (8, >= 4)
            ? null
            : $"MySQL {major}.{minor} is too old for Two-way; it needs MySQL 8.4 or later. Inbound still works.";
    }

    public async Task<IReadOnlyList<WritebackPrerequisite>> CheckPrerequisitesAsync(WritebackEndpoints endpoints,
        IReadOnlyList<WritebackTable> tables, CancellationToken cancellationToken = default) {
        var unmet = new List<WritebackPrerequisite>();

        await using (var connection = await OpenAsync(endpoints.ConnectionString, cancellationToken).ConfigureAwait(false)) {
            var server = await connection.QuerySingleAsync<MySqlServerSettings>(new CommandDefinition(@"
                SELECT @@GLOBAL.log_bin AS LogBin,
                       @@GLOBAL.gtid_mode AS GtidMode,
                       @@GLOBAL.enforce_gtid_consistency AS EnforceGtidConsistency,
                       @@GLOBAL.binlog_format AS BinlogFormat,
                       @@GLOBAL.binlog_row_image AS BinlogRowImage,
                       @@GLOBAL.binlog_row_metadata AS BinlogRowMetadata,
                       CURRENT_USER() AS UserName",
                cancellationToken: cancellationToken)).ConfigureAwait(false);

            unmet.AddRange(UnmetSettings(server));

            if (string.Equals(server.GtidMode, "ON", StringComparison.OrdinalIgnoreCase)
                && await TagRefusal(connection, cancellationToken).ConfigureAwait(false) is { } refused) {
                unmet.Add(new WritebackPrerequisite(
                    $"The Target Connection's login {server.UserName} cannot tag its own writes ({refused}), so Writeback could not tell them apart from everyone else's and would send them back to Salesforce.",
                    $"GRANT TRANSACTION_GTID_TAG, SESSION_VARIABLES_ADMIN ON *.* TO {Account(server.UserName)};"));
            }

            foreach (var table in tables) {
                var name = Resolve(table, connection.Database);
                var exists = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                    "SELECT COUNT(*) > 0 FROM information_schema.TABLES WHERE TABLE_SCHEMA = @Schema AND TABLE_NAME = @Table",
                    new { name.Schema, name.Table }, cancellationToken: cancellationToken)).ConfigureAwait(false);
                if (!exists) {
                    unmet.Add(new WritebackPrerequisite($"Target Table {name} does not exist."));
                    continue;
                }

                // The binlog reader decodes text as UTF-8, so a column in another character set would reach
                // Salesforce garbled. Converting a table is the user's decision; this only says how.
                var foreign = (await connection.QueryAsync<(string Column, string Charset)>(new CommandDefinition(@"
                        SELECT COLUMN_NAME, CHARACTER_SET_NAME FROM information_schema.COLUMNS
                        WHERE TABLE_SCHEMA = @Schema AND TABLE_NAME = @Table AND CHARACTER_SET_NAME IS NOT NULL
                          AND CHARACTER_SET_NAME NOT IN ('utf8mb4', 'utf8mb3', 'utf8', 'ascii', 'binary')",
                        new { name.Schema, name.Table }, cancellationToken: cancellationToken)).ConfigureAwait(false))
                    .ToList();
                if (foreign.Count > 0) {
                    unmet.Add(new WritebackPrerequisite(
                        $"{name} has text columns in a character set Writeback cannot read reliably ({string.Join(", ", foreign.Select(f => $"{f.Column}: {f.Charset}"))}). Writeback reads text as UTF-8.",
                        $"ALTER TABLE {Qualified(name)} CONVERT TO CHARACTER SET utf8mb4;"));
                }
            }
        }

        await using (var replication = await OpenAsync(endpoints.ReplicationConnectionString, cancellationToken).ConfigureAwait(false)) {
            var (user, missing) = await MissingReplicationPrivileges(replication, cancellationToken).ConfigureAwait(false);
            if (missing.Count > 0) {
                unmet.Add(new WritebackPrerequisite(
                    $"The Replication Credential's login {user} may not read the binary log (it lacks {string.Join(" and ", missing)}).",
                    $"GRANT REPLICATION SLAVE, REPLICATION CLIENT ON *.* TO {Account(user)};"));
            }
        }

        return unmet;
    }

    /// <summary>Every server setting Writeback needs that this server lacks, each with the SQL that sets it.</summary>
    public static IReadOnlyList<WritebackPrerequisite> UnmetSettings(MySqlServerSettings server) {
        var unmet = new List<WritebackPrerequisite>();
        if (server.LogBin != "1") {
            unmet.Add(new WritebackPrerequisite(
                "The server's binary log is off. Writeback reads changes from it; turning it on takes a server restart.",
                "-- In the server's configuration (my.cnf), then restart MySQL:\nlog_bin = binlog"));
        }
        if (!string.Equals(server.GtidMode, "ON", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(server.EnforceGtidConsistency, "ON", StringComparison.OrdinalIgnoreCase)) {
            unmet.Add(new WritebackPrerequisite(
                $"GTID mode is '{server.GtidMode}' (enforce_gtid_consistency '{server.EnforceGtidConsistency}'). Writeback tells this application's own writes apart by tagging their GTIDs, which needs GTID mode ON. It has to be raised one step at a time, waiting for transactions in flight between steps.",
                """
                SET PERSIST enforce_gtid_consistency = WARN;   -- watch the error log for violations, then:
                SET PERSIST enforce_gtid_consistency = ON;
                SET PERSIST gtid_mode = OFF_PERMISSIVE;
                SET PERSIST gtid_mode = ON_PERMISSIVE;
                -- wait until SHOW STATUS LIKE 'Ongoing_anonymous_transaction_count' is 0, then:
                SET PERSIST gtid_mode = ON;
                """));
        }
        if (!string.Equals(server.BinlogFormat, "ROW", StringComparison.OrdinalIgnoreCase)) {
            unmet.Add(new WritebackPrerequisite(
                $"The binary log format is '{server.BinlogFormat}'. Writeback needs each changed row, which only ROW logs.",
                "SET PERSIST binlog_format = 'ROW';"));
        }
        if (!string.Equals(server.BinlogRowImage, "FULL", StringComparison.OrdinalIgnoreCase)) {
            unmet.Add(new WritebackPrerequisite(
                $"binlog_row_image is '{server.BinlogRowImage}'. Writeback needs the whole row before and after each change, so it can send only the fields that changed.",
                "SET PERSIST binlog_row_image = 'FULL';"));
        }
        if (!string.Equals(server.BinlogRowMetadata, "FULL", StringComparison.OrdinalIgnoreCase)) {
            unmet.Add(new WritebackPrerequisite(
                $"binlog_row_metadata is '{server.BinlogRowMetadata}'. Writeback needs the binary log to name each row's columns.",
                "SET PERSIST binlog_row_metadata = 'FULL';"));
        }
        return unmet;
    }

    /// <summary>Tries the tag and takes it off again; returns why it was refused, or null.</summary>
    private static async Task<string?> TagRefusal(MySqlConnection connection, CancellationToken cancellationToken) {
        try {
            await connection.ExecuteAsync(new CommandDefinition(SetTagSql, cancellationToken: cancellationToken)).ConfigureAwait(false);
            await connection.ExecuteAsync(new CommandDefinition("SET SESSION gtid_next = 'AUTOMATIC'", cancellationToken: cancellationToken))
                .ConfigureAwait(false);
            return null;
        } catch (MySqlException ex) {
            return ex.Message;
        }
    }

    private static async Task<(string User, List<string> Missing)> MissingReplicationPrivileges(MySqlConnection connection,
        CancellationToken cancellationToken) {
        var user = await connection.ExecuteScalarAsync<string>(new CommandDefinition("SELECT CURRENT_USER()",
            cancellationToken: cancellationToken)).ConfigureAwait(false) ?? "";
        var grants = string.Join("\n", await connection.QueryAsync<string>(new CommandDefinition("SHOW GRANTS",
            cancellationToken: cancellationToken)).ConfigureAwait(false));
        var all = grants.Contains("GRANT ALL PRIVILEGES ON *.*", StringComparison.OrdinalIgnoreCase);

        var missing = new List<string>();
        if (!all && !HasGlobal(grants, "REPLICATION SLAVE") && !HasGlobal(grants, "REPLICATION REPLICA")) {
            missing.Add("REPLICATION SLAVE");
        }
        if (!all && !HasGlobal(grants, "REPLICATION CLIENT") && !HasGlobal(grants, "SUPER")) {
            missing.Add("REPLICATION CLIENT");
        }
        return (user, missing);
    }

    /// <summary>Whether a privilege is granted on *.* (replication privileges exist only globally).</summary>
    private static bool HasGlobal(string grants, string privilege) =>
        grants.Split('\n').Any(line => line.Contains(" ON *.* ", StringComparison.OrdinalIgnoreCase)
                                       && line.Contains(privilege, StringComparison.OrdinalIgnoreCase));

    public async Task<string?> ProveReplicationCredentialAsync(string replicationConnectionString,
        CancellationToken cancellationToken = default) {
        try {
            await using var connection = await OpenAsync(replicationConnectionString, cancellationToken).ConfigureAwait(false);
            if (Unavailable(await Version(connection, cancellationToken).ConfigureAwait(false)) is { } unavailable) {
                return unavailable;
            }
            var (user, missing) = await MissingReplicationPrivileges(connection, cancellationToken).ConfigureAwait(false);
            return missing.Count == 0
                ? null
                : $"The login {user} may not read the binary log. Run: GRANT REPLICATION SLAVE, REPLICATION CLIENT ON *.* TO {Account(user)};";
        } catch (MySqlException ex) {
            return $"The Replication Credential could not log in: {ex.Message}";
        }
    }

    #endregion

    #region Arming

    /// <summary>Nothing to create: a GTID tag needs no object. This only proves the tag can be set.</summary>
    public async Task PrepareTagAsync(WritebackEndpoints endpoints, CancellationToken cancellationToken = default) {
        await using var connection = await OpenAsync(endpoints.ConnectionString, cancellationToken).ConfigureAwait(false);
        if (await TagRefusal(connection, cancellationToken).ConfigureAwait(false) is { } refused) {
            throw new InvalidOperationException($"The Target Connection's login cannot tag its own writes, so Writeback cannot run: {refused}");
        }
    }

    public async Task ArmAsync(WritebackEndpoints endpoints, IReadOnlyList<WritebackTable> tables,
        CancellationToken cancellationToken = default) {
        var database = new MySqlConnectionStringBuilder(endpoints.ConnectionString).Database;
        var now = await CurrentPosition(endpoints, cancellationToken).ConfigureAwait(false);

        if (await _positions.GetAsync(cancellationToken).ConfigureAwait(false) is null) {
            await _positions.SaveAsync(now.ToWritebackPosition(), _time.GetUtcNow().UtcDateTime, cancellationToken).ConfigureAwait(false);
        }

        // A table already Two-way keeps where it started; a table new to the list starts now, so its changes
        // from before it became Two-way are never sent even while Writeback is catching up; a table no longer
        // listed is forgotten, so making it Two-way again starts it afresh.
        var existing = await _positions.GetTableStartsAsync(cancellationToken).ConfigureAwait(false);
        var starts = tables
            .Select(t => Resolve(t, database).ToString())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(name => name, name => existing.TryGetValue(name, out var start) ? start : now.ToWritebackPosition(),
                StringComparer.OrdinalIgnoreCase);
        if (starts.Count != existing.Count || starts.Any(s => !existing.TryGetValue(s.Key, out var e) || e != s.Value)) {
            await _positions.SetTableStartsAsync(starts, cancellationToken).ConfigureAwait(false);
        }

        _logger.LogInformation("Armed Writeback for {Tables}", string.Join(", ", starts.Keys));
    }

    /// <summary>Nothing to drop on the server: only the position and table starts this application kept.</summary>
    public async Task DisarmAsync(WritebackEndpoints endpoints, CancellationToken cancellationToken = default) {
        await _positions.ClearAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Disarmed Writeback: forgot the Writeback Position");
    }

    #endregion

    #region Health

    public async Task<WritebackLag?> GetLagAsync(WritebackEndpoints endpoints, CancellationToken cancellationToken = default) {
        if (await _positions.GetAsync(cancellationToken).ConfigureAwait(false) is not { } stored) {
            return null;
        }

        await using var connection = await OpenAsync(endpoints.ReplicationConnectionString, cancellationToken).ConfigureAwait(false);
        var now = await CurrentPosition(connection, cancellationToken).ConfigureAwait(false);
        var retention = await connection.QuerySingleAsync<(long Seconds, long AutoPurge)>(new CommandDefinition(
            "SELECT @@GLOBAL.binlog_expire_logs_seconds, @@GLOBAL.binlog_expire_logs_auto_purge",
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        var age = BinlogPosition.From(stored.Position) >= now ? TimeSpan.Zero : _time.GetUtcNow().UtcDateTime - stored.At;
        return LagOf(age < TimeSpan.Zero ? TimeSpan.Zero : age,
            retention.AutoPurge == 0 || retention.Seconds <= 0 ? null : TimeSpan.FromSeconds(retention.Seconds));
    }

    /// <summary>
    /// The lag of the oldest unconfirmed change, <paramref name="age"/> old, warning once it is past half of how long
    /// the server keeps binary logs: past all of it, the position is purged and the changes in between are lost.
    /// </summary>
    public static WritebackLag LagOf(TimeSpan age, TimeSpan? retention) => new() {
        Age = age,
        Warning = retention is { } kept && age > kept / 2
            ? new WritebackLagWarning(
                $"{Words(age)} behind the Target Database",
                $"Writeback has not confirmed changes made {Words(age)} ago, and the server deletes its binary log after {Words(kept)}. Past that, those changes are never written back.",
                "Check that Writeback is running and Salesforce is reachable. Raising binlog_expire_logs_seconds on the server gives it longer.")
            : null
    };

    private static string Words(TimeSpan span) => span.TotalDays >= 1
        ? $"{(int)span.TotalDays} day{((int)span.TotalDays == 1 ? "" : "s")}"
        : span.TotalHours >= 1
            ? $"{(int)span.TotalHours} hour{((int)span.TotalHours == 1 ? "" : "s")}"
            : $"{(int)span.TotalMinutes} minute{((int)span.TotalMinutes == 1 ? "" : "s")}";

    #endregion

    #region Reading changes

    public async Task<IWritebackChangeStream> OpenStreamAsync(WritebackEndpoints endpoints,
        CancellationToken cancellationToken = default) {
        var stored = await _positions.GetAsync(cancellationToken).ConfigureAwait(false)
                     ?? throw new InvalidOperationException("Writeback is not armed: there is no Writeback Position to read from.");
        var from = BinlogPosition.From(stored.Position);

        await using (var connection = await OpenAsync(endpoints.ReplicationConnectionString, cancellationToken).ConfigureAwait(false)) {
            var files = (await connection.QueryAsync(new CommandDefinition("SHOW BINARY LOGS", cancellationToken: cancellationToken))
                    .ConfigureAwait(false))
                .Select(row => (string)((IDictionary<string, object>)row)["Log_name"])
                .ToHashSet(StringComparer.Ordinal);
            if (!files.Contains(from.File)) {
                throw new WritebackPositionLostException(
                    $"MySQL purged the binary log {from.File} that Writeback had read up to (binlog_expire_logs_seconds, or PURGE BINARY LOGS), " +
                    "so the changes made since it were never written back to Salesforce.");
            }
        }

        var starts = await _positions.GetTableStartsAsync(cancellationToken).ConfigureAwait(false);
        return new Stream(this, endpoints.ReplicationConnectionString, from,
            starts.ToDictionary(s => s.Key, s => BinlogPosition.From(s.Value), StringComparer.OrdinalIgnoreCase));
    }

    private static BinlogClient Client(string replicationConnectionString, BinlogPosition from) {
        var builder = new MySqlConnectionStringBuilder(replicationConnectionString);
        return new BinlogClient(options => {
            options.Hostname = builder.Server;
            options.Port = (int)builder.Port;
            options.Username = builder.UserID;
            options.Password = builder.Password;
            options.SslMode = builder.SslMode switch {
                MySqlSslMode.None => CdcSslMode.Disabled,
                MySqlSslMode.Preferred => CdcSslMode.IfAvailable,
                MySqlSslMode.Required => CdcSslMode.Require,
                MySqlSslMode.VerifyCA => CdcSslMode.RequireVerifyCa,
                MySqlSslMode.VerifyFull => CdcSslMode.RequireVerifyFull,
                _ => CdcSslMode.IfAvailable
            };
            options.ServerId = ReplicaServerId;
            options.Blocking = true;
            options.HeartbeatInterval = TimeSpan.FromSeconds(5);
            options.Binlog = BinlogOptions.FromPosition(from.File, from.Offset);
        });
    }

    /// <summary>
    /// Where the first transaction of a binary log file can be read from: just past its header events. MySqlCdc
    /// cannot parse the header's Previous_gtids event once it lists a tagged GTID (MySQL 8.3 changed its format), so
    /// the reader never starts at a file's beginning.
    /// </summary>
    private static async Task<BinlogPosition> PastHeader(string replicationConnectionString, string file,
        CancellationToken cancellationToken) {
        await using var connection = await OpenAsync(replicationConnectionString, cancellationToken).ConfigureAwait(false);
        var events = (await connection.QueryAsync(new CommandDefinition($"SHOW BINLOG EVENTS IN '{file.Replace("'", "''")}' LIMIT 3",
                cancellationToken: cancellationToken)).ConfigureAwait(false))
            .Select(row => (IDictionary<string, object>)row)
            .Select(row => (Type: (string)row["Event_type"], End: Convert.ToInt64(row["End_log_pos"], CultureInfo.InvariantCulture)))
            .ToList();
        var header = events.LastOrDefault(e => e.Type is "Format_desc" or "Previous_gtids");
        return header.Type is null
            ? throw new InvalidOperationException($"The binary log {file} has no header to read past.")
            : new BinlogPosition(file, header.End);
    }

    /// <summary>
    /// Reads the binary log a transaction at a time. Only Two-way tables' row changes are kept; transactions this
    /// application tagged, and a table's changes from before it became Two-way, are left out.
    /// </summary>
    private sealed class Stream : IWritebackChangeStream {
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

        public Stream(MySqlWriteback owner, string replicationConnectionString, BinlogPosition from,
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
                await foreach (var transaction in ReadFileAsync(Client(_replicationConnectionString, _from), file => next = file,
                                   cancellationToken).ConfigureAwait(false)) {
                    yield return transaction;
                }
                if (next is null) {
                    yield break;
                }
                _from = await PastHeader(_replicationConnectionString, next, cancellationToken).ConfigureAwait(false);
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

                    case UnknownEvent when (int)header.EventType == TaggedGtidEventType:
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
            var at = _pendingAt.Remove(position, out var when) ? when : _owner._time.GetUtcNow().UtcDateTime;
            await _owner._positions.SaveAsync(position, at, cancellationToken).ConfigureAwait(false);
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
            var now = _owner._time.GetUtcNow();
            if (!force && now - _lastSkippedSave < SkippedSaveInterval) {
                return;
            }
            // Skipped transactions hold nothing back, so the change at the position is as old as now.
            await _owner._positions.SaveAsync(skipped.ToWritebackPosition(), now.UtcDateTime, cancellationToken).ConfigureAwait(false);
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

    #endregion

    public IRepository CreateTaggedRepository(string connectionString) =>
        new TaggedMySqlRepository(_loggerFactory.CreateLogger<TaggedMySqlRepository>(), connectionString, _debugQuery);

    #region Helpers

    /// <summary>The server settings Writeback depends on, as the server reports them.</summary>
    public sealed record MySqlServerSettings {
        public string LogBin { get; init; } = "";
        public string GtidMode { get; init; } = "";
        public string EnforceGtidConsistency { get; init; } = "";
        public string BinlogFormat { get; init; } = "";
        public string BinlogRowImage { get; init; } = "";
        public string BinlogRowMetadata { get; init; } = "";
        public string UserName { get; init; } = "";
    }

    /// <summary>A table named the way the binary log names it: MySQL's schema is its database.</summary>
    private static WritebackTable Resolve(WritebackTable table, string database) => new(table.Schema ?? database, table.Table);

    private static async Task<BinlogPosition> CurrentPosition(WritebackEndpoints endpoints, CancellationToken cancellationToken) {
        await using var connection = await OpenAsync(endpoints.ReplicationConnectionString, cancellationToken).ConfigureAwait(false);
        return await CurrentPosition(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Where the server will write its next transaction. Needs REPLICATION CLIENT.</summary>
    private static async Task<BinlogPosition> CurrentPosition(MySqlConnection connection, CancellationToken cancellationToken) {
        var status = await connection.QuerySingleAsync(new CommandDefinition("SHOW BINARY LOG STATUS",
            cancellationToken: cancellationToken)).ConfigureAwait(false);
        var row = (IDictionary<string, object>)status;
        return new BinlogPosition((string)row["File"], Convert.ToInt64(row["Position"], CultureInfo.InvariantCulture));
    }

    private static async Task<string> Version(MySqlConnection connection, CancellationToken cancellationToken) =>
        await connection.ExecuteScalarAsync<string>(new CommandDefinition("SELECT VERSION()", cancellationToken: cancellationToken))
            .ConfigureAwait(false) ?? "";

    private static async Task<MySqlConnection> OpenAsync(string connectionString, CancellationToken cancellationToken) {
        var connection = new MySqlConnection(connectionString);
        try {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        } catch {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static string Quote(string identifier) => $"`{identifier.Replace("`", "``")}`";

    private static string Qualified(WritebackTable table) => $"{Quote(table.Schema!)}.{Quote(table.Table)}";

    /// <summary>'user'@'host' from CURRENT_USER()'s user@host.</summary>
    private static string Account(string currentUser) {
        var at = currentUser.LastIndexOf('@');
        return at < 0 ? $"'{currentUser}'" : $"'{currentUser[..at]}'@'{currentUser[(at + 1)..]}'";
    }

    #endregion
}
