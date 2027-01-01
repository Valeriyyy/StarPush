using Dapper;
using Database.Repositories.Interfaces;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using System.Text;

namespace Database.Writeback;

/// <summary>
/// Writeback for SQL Server 2019 or later: the server's own Change Data Capture, read with the Replication Credential
/// (ADR 0009). "SQL Server CDC" here, since plain CDC in this project means Salesforce's.
/// </summary>
/// <remarks>
/// <para>
/// This application's own writes each add and remove a row in <see cref="TagTable"/> in the same transaction. That
/// table is captured too, so a commit holding a marker is one of ours and the reader skips it. SQL Server keeps no
/// position for a reader, so the Writeback Position, a commit LSN, is kept in the App Database
/// (<see cref="IWritebackPositionStore"/>), and so is where each Two-way Target Table started.
/// </para>
/// <para>
/// A login in <c>db_owner</c> sets everything up itself; turning SQL Server CDC on for the database takes more. What
/// the login may not do is shown as SQL for a DBA to run.
/// </para>
/// </remarks>
public sealed class SqlServerWriteback : IWritebackCapability {
    public const string TagTable = "[starpush].[writeback_tag]";
    internal const string TagInstance = "starpush_tag";

    /// <summary>Starts the name of every Capture this application makes, which is how it knows its own.</summary>
    internal const string InstancePrefix = "starpush_";

    /// <summary>How many Captures SQL Server allows on one table.</summary>
    private const int MaxCapturesPerTable = 2;

    /// <summary>How often a run of skipped commits moves the stored position on, so it is not written for each.</summary>
    internal static readonly TimeSpan SkippedSaveInterval = TimeSpan.FromSeconds(10);

    /// <summary>How long the reader waits before looking again when it has read everything captured.</summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    /// <summary>How long capturing may be silent before it is reported. The job normally looks every 5 seconds.</summary>
    private static readonly TimeSpan StalledAfter = TimeSpan.FromMinutes(10);

    /// <summary>The same, when saving Two-way: the user is there to fix it, so there is no reason to wait.</summary>
    private static readonly TimeSpan StalledWhenSaving = TimeSpan.FromMinutes(1);

    /// <summary>How long SQL Server keeps captured changes unless told otherwise.</summary>
    private static readonly TimeSpan DefaultRetention = TimeSpan.FromDays(3);

    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<SqlServerWriteback> _logger;
    private readonly IWritebackPositionStore _positions;
    private readonly TimeProvider _time;
    private readonly bool _debugQuery;

    internal IWritebackPositionStore Positions => _positions;
    internal TimeProvider Time => _time;

    public SqlServerWriteback(ILoggerFactory loggerFactory, IWritebackPositionStore positions, TimeProvider? time = null,
        bool debugQuery = false) {
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<SqlServerWriteback>();
        _positions = positions;
        _time = time ?? TimeProvider.System;
        _debugQuery = debugQuery;
    }

    #region Availability and prerequisites

    public async Task<string?> GetUnavailableReasonAsync(string connectionString, CancellationToken cancellationToken = default) {
        await using var connection = await OpenAsync(connectionString, cancellationToken).ConfigureAwait(false);
        return Unavailable(await Facts(connection, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Why this server cannot do Two-way, or null when it can.</summary>
    public static string? Unavailable(SqlServerFacts server) {
        if (server.IsAzureDatabase) {
            return server.ServiceObjective is "Basic" or "S0" or "S1" or "S2"
                ? $"Azure SQL Database's {server.ServiceObjective} tier cannot do Two-way: SQL Server's Change Data Capture needs S3 or higher, or the vCore model. Inbound still works."
                : null;
        }
        if (server.IsManagedInstance) {
            return null;
        }
        if (server.MajorVersion < 15) {
            return $"SQL Server version {server.MajorVersion} is too old for Two-way; it needs SQL Server 2019 (version 15) or later. Inbound still works.";
        }
        return server.EngineEdition == 4 || server.Edition.StartsWith("Web", StringComparison.OrdinalIgnoreCase)
            ? $"SQL Server {server.Edition} cannot do Two-way: it has no Change Data Capture, which Standard, Enterprise and Developer have. Inbound still works."
            : null;
    }

    public async Task<IReadOnlyList<WritebackPrerequisite>> CheckPrerequisitesAsync(WritebackEndpoints endpoints,
        IReadOnlyList<WritebackSource> sources, CancellationToken cancellationToken = default) {
        var unmet = new List<WritebackPrerequisite>();
        await using var connection = await OpenAsync(endpoints.ConnectionString, cancellationToken).ConfigureAwait(false);
        await using var replication = await OpenAsync(endpoints.ReplicationConnectionString, cancellationToken).ConfigureAwait(false);
        var server = await Facts(connection, cancellationToken).ConfigureAwait(false);
        var reader = await Facts(replication, cancellationToken).ConfigureAwait(false);
        var captures = await Captures(connection, server, cancellationToken).ConfigureAwait(false);

        // What was set up and is gone took unread changes with it. That is for arming to report as a lost position; a
        // Binding demoted here first would lose them without a word. Afterwards this refuses it as usual.
        var setup = await SetupGoneAsync(connection, server, captures, sources, cancellationToken).ConfigureAwait(false) is null
            ? WritebackPrerequisiteKind.Required
            : WritebackPrerequisiteKind.RequiredToSave;

        var usable = new List<(WritebackSource Source, int Id)>();
        foreach (var source in sources) {
            if (await TableId(connection, source.Table, cancellationToken).ConfigureAwait(false) is not { } id) {
                unmet.Add(new WritebackPrerequisite($"Target Table {source.Table} does not exist."));
                continue;
            }
            usable.Add((source, id));
            unmet.AddRange(await UncapturableAsync(connection, source, id, cancellationToken).ConfigureAwait(false));
            unmet.AddRange(OfTable(source, [.. captures.Where(c => c.SourceId == id)]));
        }

        if (server.IsOwner) {
            if (!server.CaptureEnabled && !server.CanEnableCapture) {
                unmet.Add(new WritebackPrerequisite(
                    $"SQL Server's Change Data Capture is off for the database, and '{server.UserName}' may not turn it on. Writeback reads changes from it. StarPush does the rest itself.",
                    InDatabase(server) + server.EnableCaptureSql, setup));
            }
        } else if (await IsSetUp(connection, replication, server, reader, captures, usable, cancellationToken).ConfigureAwait(false) is false) {
            unmet.Add(new WritebackPrerequisite(
                $"'{server.UserName}' is not in the database's db_owner role, so StarPush cannot set up what Writeback reads. Someone who may can run this, or add the login to db_owner and StarPush does it itself.",
                SetupScript(server, reader, captures, usable), setup));
        }

        if (await StoppedJobAsync(connection, replication, server, captures.Count > 0, cancellationToken).ConfigureAwait(false) is { } stopped) {
            unmet.Add(stopped);
        }
        return unmet;
    }

    /// <summary>
    /// Why the place Writeback had read up to no longer means anything, or null when it does or there is none: what an
    /// earlier arming set up is gone, as after a restore without KEEP_CDC.
    /// </summary>
    private async Task<string?> SetupGoneAsync(SqlConnection connection, SqlServerFacts server, IReadOnlyList<SqlServerCapture> captures,
        IReadOnlyList<WritebackSource> sources, CancellationToken cancellationToken) {
        if (await _positions.GetAsync(cancellationToken).ConfigureAwait(false) is null) {
            return null;
        }
        if (!server.CaptureEnabled) {
            return "SQL Server's Change Data Capture was turned off for the database (or the database was restored without it), so changes made since were never written back to Salesforce.";
        }
        if (!await CanReadCaptures(connection, cancellationToken).ConfigureAwait(false)) {
            // Not seeing them is no proof they are gone.
            return null;
        }
        if (!captures.Any(c => c.IsTag)) {
            return TagGone;
        }

        var starts = await _positions.GetTableStartsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var source in sources.Where(s => starts.ContainsKey(s.Table.ToString()))) {
            var id = await TableId(connection, source.Table, cancellationToken).ConfigureAwait(false);
            if (id is not null && !captures.Any(c => c.IsOurs && c.SourceId == id)) {
                return CaptureGone(source.Table);
            }
        }
        return null;
    }

    /// <summary>What another tool's Captures on the table mean, and what being captured does to it.</summary>
    internal static IEnumerable<WritebackPrerequisite> OfTable(WritebackSource source, IReadOnlyList<SqlServerCapture> captures) {
        var others = captures.Where(c => !c.IsOurs).ToList();
        if (others.Count >= MaxCapturesPerTable) {
            yield return new WritebackPrerequisite(
                $"{source.Table} already has {others.Count} captures from other tools ({string.Join(", ", others.Select(o => o.Instance))}), and SQL Server allows no more. Writeback needs one of its own.",
                $"-- Only if nothing reads it any more:\nEXEC sys.sp_cdc_disable_table @source_schema = {Literal(source.Table.Schema!)}, @source_name = {Literal(source.Table.Table)}, @capture_instance = {Literal(others[0].Instance)};");
            yield break;
        }

        yield return new WritebackPrerequisite(
            $"While {source.Table} is Two-way, SQL Server refuses TRUNCATE TABLE on it, and refuses to rename the columns written back.",
            Kind: WritebackPrerequisiteKind.Notice);
        if (others.Count > 0) {
            yield return new WritebackPrerequisite(
                $"Another tool also captures {source.Table} ({others[0].Instance}), which leaves room for one more. Changing which fields are written back later replaces StarPush's capture without an overlap, so edits made in those few seconds may not be written back. An Incident records it when it happens.",
                Kind: WritebackPrerequisiteKind.MappingNotice);
        }
    }

    /// <summary>What about the table itself SQL Server CDC cannot capture.</summary>
    private static async Task<IReadOnlyList<WritebackPrerequisite>> UncapturableAsync(SqlConnection connection, WritebackSource source,
        int id, CancellationToken cancellationToken) {
        var unmet = new List<WritebackPrerequisite>();
        var table = await connection.QuerySingleAsync<(bool Columnstore, bool InMemory)>(new CommandDefinition(@"
            SELECT CAST(CASE WHEN EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = t.object_id AND i.type = 5) THEN 1 ELSE 0 END AS bit),
                   t.is_memory_optimized
            FROM sys.tables t WHERE t.object_id = @Id",
            new { Id = id }, cancellationToken: cancellationToken)).ConfigureAwait(false);
        if (table.Columnstore) {
            unmet.Add(new WritebackPrerequisite($"{source.Table} is stored as a clustered columnstore index, which SQL Server's Change Data Capture cannot capture."));
        }
        if (table.InMemory) {
            unmet.Add(new WritebackPrerequisite($"{source.Table} is a memory-optimized table, which SQL Server's Change Data Capture cannot capture."));
        }

        var computed = (await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT name FROM sys.columns WHERE object_id = @Id AND is_computed = 1", new { Id = id },
                cancellationToken: cancellationToken)).ConfigureAwait(false))
            .Where(c => source.Columns.Contains(c, StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (computed.Count > 0) {
            unmet.Add(new WritebackPrerequisite(
                $"{string.Join(", ", computed)} on {source.Table} {(computed.Count == 1 ? "is a computed column" : "are computed columns")}. SQL Server captures those as empty, so writing them back would blank the Salesforce field. Remove the Field Mapping, or map an ordinary column."));
        }
        return unmet;
    }

    /// <summary>
    /// Whether SQL Server's capturing has stopped, which only refuses a save: it comes and goes, and health reports it
    /// while Writeback runs.
    /// </summary>
    private static async Task<WritebackPrerequisite?> StoppedJobAsync(SqlConnection connection, SqlConnection replication,
        SqlServerFacts server, bool capturing, CancellationToken cancellationToken) {
        const string start = "-- SQL Server Agent has to be running. Then, in this database:\nEXEC sys.sp_cdc_start_job;";
        if (!capturing) {
            // Nothing is captured yet, so there is no job to judge, only the Agent that will run it.
            return await AgentStopped(connection, server, cancellationToken).ConfigureAwait(false)
                ? new WritebackPrerequisite(
                    "SQL Server Agent is not running. SQL Server's Change Data Capture runs as one of its jobs, so no change would reach Writeback.",
                    "-- On the server, start the SQL Server Agent service, and set it to start automatically.",
                    WritebackPrerequisiteKind.RequiredToSave)
                : null;
        }

        var health = await HealthAsync(replication, cancellationToken).ConfigureAwait(false)
                     ?? await HealthAsync(connection, cancellationToken).ConfigureAwait(false);
        if (health is null) {
            return null;
        }
        return health.Error is not null || health.Quiet > StalledWhenSaving
            ? new WritebackPrerequisite(
                health.Error is { } error
                    ? $"SQL Server is failing to capture changes: {error}"
                    : $"SQL Server has not looked for changes to capture for {Words(health.Quiet!.Value)}, so none would reach Writeback. Its capture job has probably stopped.",
                server.IsAzureDatabase ? null : start, WritebackPrerequisiteKind.RequiredToSave)
            : null;
    }

    private static async Task<bool> AgentStopped(SqlConnection connection, SqlServerFacts server, CancellationToken cancellationToken) {
        if (server.IsAzureDatabase || !server.IsSysadmin) {
            return false;
        }
        try {
            return await connection.ExecuteScalarAsync<int>(new CommandDefinition(@"
                SELECT COUNT(*) FROM sys.dm_server_services WHERE servicename LIKE 'SQL Server Agent%' AND status <> 4",
                cancellationToken: cancellationToken)).ConfigureAwait(false) > 0;
        } catch (SqlException) {
            // Not every host shows its services. Health reports a stopped job once there is one.
            return false;
        }
    }

    /// <summary>
    /// For a login that cannot set anything up: whether someone else already has, down to the last grant.
    /// </summary>
    private static async Task<bool> IsSetUp(SqlConnection connection, SqlConnection replication, SqlServerFacts server,
        SqlServerFacts reader, IReadOnlyList<SqlServerCapture> captures, IReadOnlyList<(WritebackSource Source, int Id)> sources,
        CancellationToken cancellationToken) {
        if (!server.CaptureEnabled || !captures.Any(c => c.IsTag)) {
            return false;
        }
        var ours = sources.Select(s => captures.LastOrDefault(c => c.IsOurs && c.SourceId == s.Id)).ToList();
        // The newest only: that is the one read from here on.
        if (ours.Zip(sources).Any(p => p.First?.Holds(p.Second.Source.Columns) is not true)) {
            return false;
        }

        var canTag = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(@"
            SELECT CAST(CASE WHEN HAS_PERMS_BY_NAME(@Tag, 'OBJECT', 'INSERT') = 1 AND HAS_PERMS_BY_NAME(@Tag, 'OBJECT', 'DELETE') = 1
                              AND HAS_PERMS_BY_NAME(@Tag, 'OBJECT', 'SELECT') = 1 THEN 1 ELSE 0 END AS bit)",
            new { Tag = TagTable }, cancellationToken: cancellationToken)).ConfigureAwait(false);
        if (!canTag) {
            return false;
        }

        foreach (var name in ReaderTables([TagInstance, .. ours.Select(c => c!.Instance)])) {
            if (await replication.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT HAS_PERMS_BY_NAME(@Name, 'OBJECT', 'SELECT')",
                    new { Name = name }, cancellationToken: cancellationToken)).ConfigureAwait(false) != 1) {
                return false;
            }
        }
        return await replication.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', @Permission)",
            new { Permission = reader.MonitorPermission }, cancellationToken: cancellationToken)).ConfigureAwait(false) == 1;
    }

    /// <summary>Azure SQL Database refuses USE, so there the script only says where to run it.</summary>
    private static string InDatabase(SqlServerFacts server) => server.IsAzureDatabase
        ? $"-- Connected to the database {server.DatabaseName}:\n"
        : $"USE {Quote(server.DatabaseName)};\n";

    /// <summary>
    /// Everything Writeback needs, for someone in db_owner to run. One script, because the grants name objects that
    /// only exist once SQL Server CDC is on.
    /// </summary>
    private static string SetupScript(SqlServerFacts server, SqlServerFacts reader, IReadOnlyList<SqlServerCapture> captures,
        IReadOnlyList<(WritebackSource Source, int Id)> sources) {
        var script = new StringBuilder(InDatabase(server)).Append("GO\n");
        if (!server.CaptureEnabled) {
            script.Append(server.EnableCaptureSql).Append("\nGO\n");
        }
        if (!captures.Any(c => c.IsTag)) {
            script.Append(string.Join("\nGO\n", TagSetupSql)).Append("\nGO\n");
        }
        script.Append($"GRANT SELECT, INSERT, DELETE ON {TagTable} TO {Quote(server.UserName)};\n");
        foreach (var table in CaptureTables) {
            script.Append($"GRANT SELECT ON {table} TO {Quote(server.UserName)};\n");
        }

        var instances = new List<string> { TagInstance };
        foreach (var (source, id) in sources) {
            var onTable = captures.Where(c => c.SourceId == id).ToList();
            if (onTable.LastOrDefault(c => c.IsOurs) is { } ready && ready.Holds(source.Columns)) {
                instances.Add(ready.Instance);
                continue;
            }
            if (onTable.Count >= MaxCapturesPerTable && onTable.FirstOrDefault(c => c.IsOurs) is { } oldest) {
                script.Append($"-- Makes room: SQL Server allows two per table.\n{DisableTableSql(source.Table, oldest.Instance)}\n");
            }
            var instance = InstanceName(id, onTable);
            script.Append(EnableTableSql(source, instance)).Append('\n');
            instances.Add(instance);
        }
        script.Append("GO\n").Append(GrantSql(reader, instances));
        return script.ToString();
    }

    public async Task<string?> ProveReplicationCredentialAsync(string replicationConnectionString,
        CancellationToken cancellationToken = default) {
        // What it may read can only be granted once SQL Server CDC is on and the Captures exist, so that is a
        // prerequisite of the Binding rather than part of the proof.
        try {
            await using var connection = await OpenAsync(replicationConnectionString, cancellationToken).ConfigureAwait(false);
            return Unavailable(await Facts(connection, cancellationToken).ConfigureAwait(false));
        } catch (SqlException ex) {
            return $"The Replication Credential could not log in: {ex.Message}";
        }
    }

    #endregion

    #region Setting up and taking down

    /// <summary>Turns SQL Server CDC on if this login may, and makes the captured marker table.</summary>
    public async Task PrepareTagAsync(WritebackEndpoints endpoints, CancellationToken cancellationToken = default) {
        await using var connection = await OpenAsync(endpoints.ConnectionString, cancellationToken).ConfigureAwait(false);
        var server = await Facts(connection, cancellationToken).ConfigureAwait(false);
        var before = await Captures(connection, server, cancellationToken).ConfigureAwait(false);
        if (await SetupGoneAsync(connection, server, before, [], cancellationToken).ConfigureAwait(false) is { } gone) {
            throw new WritebackPositionLostException(gone);
        }
        if (!server.CaptureEnabled) {
            if (!server.CanEnableCapture) {
                throw new InvalidOperationException(
                    $"SQL Server's Change Data Capture is off for the database, and '{server.UserName}' may not turn it on.");
            }
            // Remembered first: turned on and then forgotten, it would never be turned off again.
            await _positions.SetEnabledCaptureAsync(true, cancellationToken).ConfigureAwait(false);
            try {
                await Execute(connection, server.EnableCaptureSql, null, cancellationToken).ConfigureAwait(false);
            } catch (SqlException) {
                await _positions.SetEnabledCaptureAsync(false, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
            _logger.LogInformation("Turned SQL Server's Change Data Capture on for the database {Database}", server.DatabaseName);
            server = server with { CaptureEnabled = true };
        }

        if (before.Any(c => c.IsTag)) {
            return;
        }
        if (!server.IsOwner) {
            throw new InvalidOperationException($"The marker table {TagTable} is not captured, and '{server.UserName}' may not set that up.");
        }
        foreach (var sql in TagSetupSql) {
            await Execute(connection, sql, null, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task ArmAsync(WritebackEndpoints endpoints, IReadOnlyList<WritebackSource> sources,
        CancellationToken cancellationToken = default) {
        // The marker table's Capture first: from the first change captured, ours can be told apart.
        await PrepareTagAsync(endpoints, cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(endpoints.ConnectionString, cancellationToken).ConfigureAwait(false);
        var server = await Facts(connection, cancellationToken).ConfigureAwait(false);
        var stored = await _positions.GetAsync(cancellationToken).ConfigureAwait(false);
        var existing = await _positions.GetTableStartsAsync(cancellationToken).ConfigureAwait(false);
        // Read before any Capture is made, so nothing captured by a new one is behind it.
        var now = await MaxLsn(connection, cancellationToken).ConfigureAwait(false);

        var ids = new Dictionary<int, WritebackSource>();
        foreach (var source in sources) {
            var id = await TableId(connection, source.Table, cancellationToken).ConfigureAwait(false)
                     ?? throw new InvalidOperationException($"Target Table {source.Table} does not exist.");
            ids[id] = source;
        }

        if (!await CanReadCaptures(connection, cancellationToken).ConfigureAwait(false)) {
            // Seen as none, they would look dropped, and the position lost.
            throw new InvalidOperationException($"'{server.UserName}' may not read which tables SQL Server captures (SELECT on {string.Join(", ", CaptureTables)}).");
        }
        var captures = await Captures(connection, server, cancellationToken).ConfigureAwait(false);
        if (server.IsOwner) {
            // One left by a table no longer Two-way, or by an earlier arming, holds changes that must never be sent.
            foreach (var stale in captures.Where(c => c.IsOurs && (stored is null || !ids.ContainsKey(c.SourceId)))) {
                await DropAsync(connection, stale, cancellationToken).ConfigureAwait(false);
            }
            captures = await Captures(connection, server, cancellationToken).ConfigureAwait(false);
        }

        var starts = new Dictionary<string, WritebackPosition>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, source) in ids) {
            var name = source.Table.ToString();
            var onTable = captures.Where(c => c.SourceId == id).ToList();
            var ours = onTable.Where(c => c.IsOurs).ToList();
            var known = stored is not null && existing.ContainsKey(name);
            if (known && ours.Count == 0) {
                throw new WritebackPositionLostException(CaptureGone(source.Table));
            }

            if (ours.Count == 0 || !Suits(server, ours[^1], source)) {
                if (onTable.Count < MaxCapturesPerTable) {
                    if (!server.IsOwner) {
                        throw new InvalidOperationException($"{source.Table} has no capture of the columns Writeback needs, and '{server.UserName}' may not make one.");
                    }
                    ours.Add(await CaptureAsync(connection, server, source, id, onTable, cancellationToken).ConfigureAwait(false));
                } else if (ours.Count == 0) {
                    throw new InvalidOperationException($"{source.Table} already has two captures from other tools, and SQL Server allows no more.");
                }
                // Otherwise there is no room until the change stream has read the old one: it replaces it then.
            }

            // An owner dropped every Capture that was not wanted, so one still here is from this table's own setup, cut
            // short before its start was stored (here, or while a Capture was swapped). Someone else's may be older.
            starts[name] = known
                ? existing[name]
                : (server.IsOwner ? ours[0].Start : CommitLsn.Later(ours[0].Start, now)).ToWritebackPosition();
        }

        if (server.IsOwner) {
            await using var replication = await OpenAsync(endpoints.ReplicationConnectionString, cancellationToken).ConfigureAwait(false);
            var reader = await Facts(replication, cancellationToken).ConfigureAwait(false);
            // An owner can read it all already, and SQL Server refuses a grant to oneself.
            if (!reader.IsOwner) {
                var ours = (await Captures(connection, server, cancellationToken).ConfigureAwait(false)).Where(c => c.IsOurs);
                await Execute(connection, GrantSql(reader, [TagInstance, .. ours.Select(c => c.Instance)]), null, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        await _positions.SetTableStartsAsync(starts, cancellationToken).ConfigureAwait(false);
        if (stored is null) {
            await _positions.SaveAsync(now.ToWritebackPosition(), _time.GetUtcNow().UtcDateTime, cancellationToken).ConfigureAwait(false);
        }
        _logger.LogInformation("Armed Writeback for {Tables}", string.Join(", ", starts.Keys));
    }

    public async Task DisarmAsync(WritebackEndpoints endpoints, CancellationToken cancellationToken = default) {
        // The position first: a change stream still reading sees it gone and knows its Captures were taken away.
        await _positions.ClearAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenAsync(endpoints.ConnectionString, cancellationToken).ConfigureAwait(false);
        var server = await Facts(connection, cancellationToken).ConfigureAwait(false);
        var ours = (await Captures(connection, server, cancellationToken).ConfigureAwait(false)).Where(c => c.IsOurs).ToList();
        if (ours.Count > 0 && !server.IsOwner) {
            _logger.LogWarning("'{User}' may not drop StarPush's captures ({Captures}) in {Database}, so SQL Server keeps capturing for them until someone does",
                server.UserName, string.Join(", ", ours.Select(c => c.Instance)), server.DatabaseName);
            return;
        }
        foreach (var capture in ours) {
            await DropAsync(connection, capture, cancellationToken).ConfigureAwait(false);
        }
        _logger.LogInformation("Disarmed Writeback: dropped {Count} capture(s)", ours.Count);
    }

    /// <summary>
    /// Removes the marker table, and turns SQL Server CDC off again when this application turned it on and no Capture
    /// is left. Turning it off deletes every Capture in the database, so another tool's keeps it on.
    /// </summary>
    public async Task RemoveTagAsync(WritebackEndpoints endpoints, CancellationToken cancellationToken = default) {
        await using var connection = await OpenAsync(endpoints.ConnectionString, cancellationToken).ConfigureAwait(false);
        var server = await Facts(connection, cancellationToken).ConfigureAwait(false);
        if (server.IsOwner) {
            var tag = (await Captures(connection, server, cancellationToken).ConfigureAwait(false)).FirstOrDefault(c => c.IsTag);
            if (tag is not null) {
                await DropAsync(connection, tag, cancellationToken).ConfigureAwait(false);
            }
            await Execute(connection, $"DROP TABLE IF EXISTS {TagTable}; DROP SCHEMA IF EXISTS [starpush];", null, cancellationToken)
                .ConfigureAwait(false);
        } else {
            _logger.LogWarning("'{User}' may not remove the marker table {Table} in {Database}; it holds no rows", server.UserName,
                TagTable, server.DatabaseName);
        }

        if (!await _positions.GetEnabledCaptureAsync(cancellationToken).ConfigureAwait(false)) {
            return;
        }
        if (!server.CaptureEnabled) {
            // Someone else turned it off. If they turn it on again, it is theirs.
            await _positions.SetEnabledCaptureAsync(false, cancellationToken).ConfigureAwait(false);
            return;
        }
        var left = await Captures(connection, server, cancellationToken).ConfigureAwait(false);
        if (left.Count > 0) {
            // Another tool relies on it now, so it is no longer StarPush's to turn off, even once that tool is done.
            await _positions.SetEnabledCaptureAsync(false, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Left SQL Server's Change Data Capture on in {Database}: {Captures} still use it", server.DatabaseName,
                string.Join(", ", left.Select(c => c.Instance)));
            return;
        }
        if (!server.CanEnableCapture) {
            _logger.LogWarning("StarPush turned SQL Server's Change Data Capture on in {Database}, but '{User}' may no longer turn it off. Run: {Sql}",
                server.DatabaseName, server.UserName, server.DisableCaptureSql);
            return;
        }
        await TurnCaptureOffAsync(connection, server, cancellationToken).ConfigureAwait(false);
        await _positions.SetEnabledCaptureAsync(false, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Turned SQL Server's Change Data Capture off again for {Database}", server.DatabaseName);
    }

    /// <summary>
    /// SQL Server refuses to turn it off while its capture job is reading the log, so the job is stopped first, and the
    /// rest retried while the job lets go.
    /// </summary>
    private async Task TurnCaptureOffAsync(SqlConnection connection, SqlServerFacts server, CancellationToken cancellationToken) {
        const int attempts = 10;
        for (var attempt = 1; ; attempt++) {
            try {
                await Execute(connection, "EXEC sys.sp_cdc_stop_job N'capture';", null, cancellationToken).ConfigureAwait(false);
            } catch (SqlException ex) {
                // Already stopped, or a host with no such job.
                _logger.LogDebug(ex, "Could not stop SQL Server's capture job before turning Change Data Capture off");
            }
            try {
                await Execute(connection, server.DisableCaptureSql, null, cancellationToken).ConfigureAwait(false);
                return;
            } catch (SqlException) when (attempt < attempts) {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            } catch (SqlException ex) {
                throw new InvalidOperationException(
                    $"SQL Server's Change Data Capture could not be turned off in {server.DatabaseName}. Run: {server.DisableCaptureSql}", ex);
            }
        }
    }

    private async Task<SqlServerCapture> CaptureAsync(SqlConnection connection, SqlServerFacts server, WritebackSource source, int id,
        IReadOnlyList<SqlServerCapture> onTable, CancellationToken cancellationToken) {
        var instance = InstanceName(id, onTable);
        await Execute(connection, EnableTableSql(source, instance), null, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Capturing {Columns} of {Table} as {Instance}", string.Join(", ", source.Columns), source.Table, instance);
        return (await Captures(connection, server, cancellationToken).ConfigureAwait(false)).Single(c => c.Instance == instance);
    }

    private async Task DropAsync(SqlConnection connection, SqlServerCapture capture, CancellationToken cancellationToken) {
        var table = await connection.QuerySingleAsync<(string? Schema, string? Name)>(new CommandDefinition(
            "SELECT OBJECT_SCHEMA_NAME(@Id), OBJECT_NAME(@Id)", new { Id = capture.SourceId },
            cancellationToken: cancellationToken)).ConfigureAwait(false);
        if (table.Schema is null || table.Name is null) {
            // The table went, and its Captures with it.
            return;
        }
        await Execute(connection, DisableTableSql(new WritebackTable(table.Schema, table.Name), capture.Instance), null, cancellationToken)
            .ConfigureAwait(false);
        _logger.LogInformation("Dropped the capture {Instance} of {Schema}.{Table}", capture.Instance, table.Schema, table.Name);
    }

    /// <summary>
    /// Once everything the older of two Captures alone holds has been dealt with, drops it; and once there is room,
    /// says whether a table still needs a Capture of different columns, which arming makes.
    /// </summary>
    /// <param name="confirmed">Every change up to here has been dealt with.</param>
    /// <param name="fenced">
    /// Whether a fence (<see cref="WriteFenceAsync"/>) has been read, so every edit committed before it was too.
    /// </param>
    /// <exception cref="WritebackChangesMissedException">
    /// Another tool holds the table's other Capture, so ours was replaced without an overlap.
    /// </exception>
    internal async Task<SqlServerHandOver> HandOverAsync(string connectionString, IReadOnlyDictionary<int, WritebackSource> sources, CommitLsn confirmed,
        bool fenced, IReadOnlyList<SqlServerCapture> captures, CancellationToken cancellationToken) {
        // Judged from what the reader already has, so a settled database costs nothing.
        var pending = sources.Where(s => {
            var ours = captures.Where(c => c.IsOurs && c.SourceId == s.Key).ToList();
            return ours.Count > 1 ? confirmed >= ours[1].Start : !ours[0].HoldsExactly(s.Value.Columns);
        }).ToList();
        if (pending.Count == 0) {
            return SqlServerHandOver.None;
        }

        await using var connection = await OpenAsync(connectionString, cancellationToken).ConfigureAwait(false);
        var server = await Facts(connection, cancellationToken).ConfigureAwait(false);
        if (!server.IsOwner) {
            // Someone else makes and drops them; a Capture of more columns than needed is as good.
            return SqlServerHandOver.None;
        }

        var next = SqlServerHandOver.None;
        foreach (var (id, source) in pending) {
            var onTable = captures.Where(c => c.SourceId == id).ToList();
            var ours = onTable.Where(c => c.IsOurs).ToList();
            if (ours.Count > 1) {
                await DropAsync(connection, ours[0], cancellationToken).ConfigureAwait(false);
                if (!ours[^1].HoldsExactly(source.Columns)) {
                    next = SqlServerHandOver.ArmAgain;
                }
            } else if (onTable.Count < MaxCapturesPerTable) {
                next = SqlServerHandOver.ArmAgain;
            } else if (fenced) {
                await SwapAsync(connection, server, source, id, onTable, ours[0], cancellationToken).ConfigureAwait(false);
            } else if (next is SqlServerHandOver.None) {
                next = SqlServerHandOver.NeedsFence;
            }
        }
        return next;
    }

    /// <summary>
    /// Commits a marker row of its own. SQL Server captures commits in order, a few seconds late, so once a reader
    /// sees this one it has seen everything committed before it.
    /// </summary>
    internal static async Task<Guid> WriteFenceAsync(string connectionString, CancellationToken cancellationToken) {
        var fence = Guid.NewGuid();
        await using var connection = await OpenAsync(connectionString, cancellationToken).ConfigureAwait(false);
        await Execute(connection, $"INSERT INTO {TagTable} (id) VALUES (@Fence); DELETE FROM {TagTable} WHERE id = @Fence;",
            new { Fence = fence }, cancellationToken).ConfigureAwait(false);
        return fence;
    }

    private async Task SwapAsync(SqlConnection connection, SqlServerFacts server, WritebackSource source, int id,
        IReadOnlyList<SqlServerCapture> onTable, SqlServerCapture old, CancellationToken cancellationToken) {
        // Not cancellable from here: a mapping saved again half-way would leave the Incident unrecorded. The start is
        // forgotten first and stored last, so a crash in between makes the next arming take the new Capture's own start
        // instead of finding the old start missing from it and calling the position lost.
        cancellationToken.ThrowIfCancellationRequested();
        cancellationToken = CancellationToken.None;
        var name = source.Table.ToString();
        var starts = new Dictionary<string, WritebackPosition>(
            await _positions.GetTableStartsAsync(cancellationToken).ConfigureAwait(false), StringComparer.OrdinalIgnoreCase);
        starts.Remove(name);
        await _positions.SetTableStartsAsync(starts, cancellationToken).ConfigureAwait(false);

        var instance = InstanceName(id, onTable);
        await Execute(connection, $"""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            {DisableTableSql(source.Table, old.Instance)}
            {EnableTableSql(source, instance)}
            COMMIT TRANSACTION;
            """, null, cancellationToken).ConfigureAwait(false);

        var made = (await Captures(connection, server, cancellationToken).ConfigureAwait(false)).Single(c => c.Instance == instance);
        starts[name] = made.Start.ToWritebackPosition();
        await _positions.SetTableStartsAsync(starts, cancellationToken).ConfigureAwait(false);
        throw new WritebackChangesMissedException(
            $"The fields written back from {source.Table} changed, and another tool holds the table's second capture, so StarPush replaced its own without an overlap. Edits made to the table in the few seconds before may not have been written back.");
    }

    #endregion

    #region Health

    public async Task<WritebackLag?> GetLagAsync(WritebackEndpoints endpoints, CancellationToken cancellationToken = default) {
        if (await _positions.GetAsync(cancellationToken).ConfigureAwait(false) is not { } stored) {
            return null;
        }

        await using var replication = await OpenAsync(endpoints.ReplicationConnectionString, cancellationToken).ConfigureAwait(false);
        var max = await MaxLsn(replication, cancellationToken).ConfigureAwait(false);
        var age = CommitLsn.From(stored.Position) >= max ? TimeSpan.Zero : _time.GetUtcNow().UtcDateTime - stored.At;
        return LagOf(age < TimeSpan.Zero ? TimeSpan.Zero : age,
            await Retention(endpoints, cancellationToken).ConfigureAwait(false),
            await HealthAsync(replication, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// The lag of the oldest unconfirmed change, <paramref name="age"/> old. Warns first when SQL Server itself has
    /// stopped capturing, since then nothing arrives and nothing looks behind; and otherwise once the lag is past half
    /// of how long the server keeps captured changes, because past all of it they are deleted unread.
    /// </summary>
    public static WritebackLag LagOf(TimeSpan age, TimeSpan retention, SqlServerCaptureHealth? health) => new() {
        Age = age,
        Warning = health?.Error is { } error
            ? new WritebackLagWarning(
                "SQL Server is failing to capture changes",
                $"SQL Server's Change Data Capture reports an error, so changes may not be reaching Writeback: {error}",
                "Fix what the error names in the Target Database. Writeback carries on by itself once SQL Server captures changes again; none are lost while the transaction log keeps them.")
            : health?.Quiet > StalledAfter
                ? new WritebackLagWarning(
                    "SQL Server stopped capturing changes",
                    $"SQL Server has not looked for changes to capture for {Words(health.Quiet.Value)}, so nothing changed in the Target Database since is being written back. Its transaction log cannot be shortened meanwhile either.",
                    "Check that SQL Server Agent is running, then run EXEC sys.sp_cdc_start_job; in the Target Database. Writeback carries on by itself.")
                : age > retention / 2
                    ? new WritebackLagWarning(
                        $"{Words(age)} behind the Target Database",
                        $"Writeback has not confirmed changes made {Words(age)} ago, and SQL Server deletes captured changes after {Words(retention)}. Past that, those changes are never written back.",
                        "Check that Writeback is running and Salesforce is reachable. A longer retention (sys.sp_cdc_change_job) gives it more time.")
                    : null
    };

    /// <summary>
    /// How capturing is going, or null when this login may not see it. Judged by the database's own clock.
    /// </summary>
    private static async Task<SqlServerCaptureHealth?> HealthAsync(SqlConnection connection, CancellationToken cancellationToken) {
        try {
            // Every scan updates its session, an empty one included. The views are emptied when the server restarts, so
            // the last commit captured (SQL Server adds an empty one now and then on a quiet database) stands in.
            var row = await connection.QuerySingleAsync<(int? Scan, int? Commit, int? Number, string? Message)>(new CommandDefinition(@"
                SELECT DATEDIFF(SECOND, (SELECT MAX(end_time) FROM sys.dm_cdc_log_scan_sessions), GETDATE()),
                       DATEDIFF(SECOND, (SELECT MAX(tran_end_time) FROM cdc.lsn_time_mapping), GETDATE()),
                       e.error_number, e.error_message
                FROM (SELECT 1 AS one) AS o
                LEFT JOIN (
                    SELECT TOP (1) 1 AS one, error_number, error_message FROM sys.dm_cdc_errors
                    WHERE entry_time > ISNULL((SELECT MAX(end_time) FROM sys.dm_cdc_log_scan_sessions
                                               WHERE scan_phase = 'Done' AND error_count = 0), '19000101')
                    ORDER BY entry_time DESC) AS e ON e.one = o.one",
                cancellationToken: cancellationToken)).ConfigureAwait(false);
            var quiet = row is { Scan: { } scan, Commit: { } commit } ? Math.Min(scan, commit) : row.Scan ?? row.Commit;
            return new SqlServerCaptureHealth {
                Quiet = quiet is { } seconds ? TimeSpan.FromSeconds(Math.Max(0, seconds)) : null,
                Error = row.Message is null ? null : $"{row.Message.Trim()} (error {row.Number})"
            };
        } catch (SqlException) {
            return null;
        }
    }

    /// <summary>How long captured changes are kept. Only db_owner may ask, so otherwise SQL Server's default is assumed.</summary>
    private static async Task<TimeSpan> Retention(WritebackEndpoints endpoints, CancellationToken cancellationToken) {
        try {
            await using var connection = await OpenAsync(endpoints.ConnectionString, cancellationToken).ConfigureAwait(false);
            var jobs = await connection.QueryAsync(new CommandDefinition("EXEC sys.sp_cdc_help_jobs", cancellationToken: cancellationToken))
                .ConfigureAwait(false);
            return jobs.Select(j => (IDictionary<string, object?>)j)
                .Where(j => j["job_type"] as string == "cleanup")
                .Select(j => TimeSpan.FromMinutes(Convert.ToInt64(j["retention"], System.Globalization.CultureInfo.InvariantCulture)))
                .FirstOrDefault(DefaultRetention);
        } catch (SqlException) {
            return DefaultRetention;
        }
    }

    private static string Words(TimeSpan span) => span.TotalDays >= 1
        ? $"{(int)span.TotalDays} day{((int)span.TotalDays == 1 ? "" : "s")}"
        : span.TotalHours >= 1
            ? $"{(int)span.TotalHours} hour{((int)span.TotalHours == 1 ? "" : "s")}"
            : $"{(int)span.TotalMinutes} minute{((int)span.TotalMinutes == 1 ? "" : "s")}";

    #endregion

    #region Reading changes

    public async Task<IWritebackChangeStream> OpenStreamAsync(WritebackEndpoints endpoints,
        IReadOnlyList<WritebackSource> sources, CancellationToken cancellationToken = default) {
        var stored = await _positions.GetAsync(cancellationToken).ConfigureAwait(false)
                     ?? throw new InvalidOperationException("Writeback is not armed: there is no Writeback Position to read from.");
        var from = CommitLsn.From(stored.Position);
        var starts = await _positions.GetTableStartsAsync(cancellationToken).ConfigureAwait(false);

        // Resolved with the login that writes: the reader may not see the tables themselves.
        await using var connection = await OpenAsync(endpoints.ConnectionString, cancellationToken).ConfigureAwait(false);
        var tables = new Dictionary<int, WritebackSource>();
        var tableStarts = new Dictionary<int, CommitLsn>();
        foreach (var source in sources) {
            var id = await TableId(connection, source.Table, cancellationToken).ConfigureAwait(false)
                     ?? throw new InvalidOperationException($"Target Table {source.Table} does not exist.");
            tables[id] = source;
            tableStarts[id] = starts.TryGetValue(source.Table.ToString(), out var start) ? CommitLsn.From(start) : from;
        }

        var server = await Facts(connection, cancellationToken).ConfigureAwait(false);
        var newest = (await Captures(connection, server, cancellationToken).ConfigureAwait(false))
            .Select(c => c.Start)
            .Append(await MaxLsn(connection, cancellationToken).ConfigureAwait(false))
            .Max();
        if (from > newest) {
            throw new WritebackPositionLostException(
                "The Target Database's log is behind the place Writeback had read up to, so the database was restored from a backup or replaced. What changed around then was not written back to Salesforce.");
        }
        return new SqlServerWritebackStream(this, endpoints, from, tables, tableStarts);
    }

    internal const string TagGone =
        $"SQL Server stopped capturing the marker table {TagTable} for a while, so StarPush's own writes cannot be told apart from everyone else's. Changes made since then were not written back to Salesforce.";

    internal static string CaptureGone(WritebackTable table) =>
        $"SQL Server no longer captures the changes of {table} for Writeback (its capture was dropped, or the table or database was replaced), so changes made since it stopped were never written back to Salesforce.";

    #endregion

    public IRepository CreateTaggedRepository(string connectionString) =>
        new TaggedSqlServerRepository(_loggerFactory.CreateLogger<TaggedSqlServerRepository>(), connectionString, _debugQuery);

    #region Helpers

    /// <summary>
    /// Whether the newest Capture will do. An owner replaces one holding more than is needed, so columns no longer
    /// written back stop being copied and can be renamed.
    /// </summary>
    private static bool Suits(SqlServerFacts server, SqlServerCapture capture, WritebackSource source) =>
        server.IsOwner ? capture.HoldsExactly(source.Columns) : capture.Holds(source.Columns);

    private static async Task<SqlServerFacts> Facts(SqlConnection connection, CancellationToken cancellationToken) =>
        await connection.QuerySingleAsync<SqlServerFacts>(new CommandDefinition(@"
            SELECT CAST(SERVERPROPERTY('EngineEdition') AS int) AS EngineEdition,
                   CAST(SERVERPROPERTY('Edition') AS nvarchar(128)) AS Edition,
                   CAST(SERVERPROPERTY('ProductMajorVersion') AS int) AS MajorVersion,
                   CAST(DATABASEPROPERTYEX(DB_NAME(), 'ServiceObjective') AS nvarchar(128)) AS ServiceObjective,
                   DB_NAME() AS DatabaseName,
                   USER_NAME() AS UserName,
                   CAST(ISNULL(IS_ROLEMEMBER('db_owner'), 0) AS bit) AS IsOwner,
                   CAST(ISNULL(IS_SRVROLEMEMBER('sysadmin'), 0) AS bit) AS IsSysadmin,
                   (SELECT is_cdc_enabled FROM sys.databases WHERE database_id = DB_ID()) AS CaptureEnabled,
                   CAST(CASE WHEN OBJECT_ID('msdb.dbo.rds_cdc_enable_db') IS NULL THEN 0 ELSE 1 END AS bit) AS HasRdsProcedure,
                   CAST(CASE WHEN OBJECT_ID('msdb.dbo.gcloudsql_cdc_enable_db') IS NULL THEN 0 ELSE 1 END AS bit) AS HasCloudSqlProcedure",
            cancellationToken: cancellationToken)).ConfigureAwait(false);

    /// <summary>
    /// Every Capture in the database, oldest first. Empty when SQL Server CDC is off, or when this login may not see
    /// them.
    /// </summary>
    internal static async Task<IReadOnlyList<SqlServerCapture>> Captures(SqlConnection connection, SqlServerFacts server,
        CancellationToken cancellationToken) {
        if (!server.CaptureEnabled || !await CanReadCaptures(connection, cancellationToken).ConfigureAwait(false)) {
            return [];
        }
        return await ReadCaptures(connection, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> CanReadCaptures(SqlConnection connection, CancellationToken cancellationToken) =>
        await connection.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT HAS_PERMS_BY_NAME('cdc.change_tables', 'OBJECT', 'SELECT') & HAS_PERMS_BY_NAME('cdc.captured_columns', 'OBJECT', 'SELECT')",
            cancellationToken: cancellationToken)).ConfigureAwait(false) == 1;

    internal static async Task<IReadOnlyList<SqlServerCapture>> ReadCaptures(SqlConnection connection, CancellationToken cancellationToken) {
        var rows = await connection.QueryAsync<(string Instance, int SourceId, byte[] Start, DateTime CreatedAt, string Column)>(new CommandDefinition(@"
            SELECT t.capture_instance, t.source_object_id, t.start_lsn, t.create_date, c.column_name
            FROM cdc.change_tables t
            JOIN cdc.captured_columns c ON c.object_id = t.object_id
            WHERE t.start_lsn IS NOT NULL
            ORDER BY t.create_date, t.object_id, c.column_ordinal",
            cancellationToken: cancellationToken)).ConfigureAwait(false);
        return rows.GroupBy(r => r.Instance)
            .Select(g => new SqlServerCapture {
                Instance = g.Key, SourceId = g.First().SourceId, Start = CommitLsn.From(g.First().Start), CreatedAt = g.First().CreatedAt,
                Columns = g.Select(r => r.Column).ToList()
            })
            .OrderBy(c => c.CreatedAt)
            .ToList();
    }

    /// <summary>The newest commit whose changes are all captured; zero when there is none yet.</summary>
    private static async Task<CommitLsn> MaxLsn(SqlConnection connection, CancellationToken cancellationToken) =>
        await connection.ExecuteScalarAsync<byte[]?>(new CommandDefinition("SELECT sys.fn_cdc_get_max_lsn()",
            cancellationToken: cancellationToken)).ConfigureAwait(false) is { } lsn
            ? CommitLsn.From(lsn)
            : CommitLsn.Zero;

    private static async Task<int?> TableId(SqlConnection connection, WritebackTable table, CancellationToken cancellationToken) =>
        await connection.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT OBJECT_ID(@Name, 'U')", new { Name = Qualified(table) },
            cancellationToken: cancellationToken)).ConfigureAwait(false);

    /// <summary>Batches that make the marker table and its Capture, each safe to repeat.</summary>
    private static IReadOnlyList<string> TagSetupSql { get; } = [
        "IF SCHEMA_ID('starpush') IS NULL EXEC('CREATE SCHEMA [starpush]');",
        $"IF OBJECT_ID('{TagTable}', 'U') IS NULL CREATE TABLE {TagTable} (id uniqueidentifier NOT NULL PRIMARY KEY);",
        $"""
         IF NOT EXISTS (SELECT 1 FROM cdc.change_tables WHERE capture_instance = '{TagInstance}')
             EXEC sys.sp_cdc_enable_table @source_schema = N'starpush', @source_name = N'writeback_tag',
                 @role_name = NULL, @capture_instance = N'{TagInstance}', @supports_net_changes = 0;
         """
    ];

    private static string EnableTableSql(WritebackSource source, string instance) => $"""
        EXEC sys.sp_cdc_enable_table @source_schema = {Literal(source.Table.Schema!)}, @source_name = {Literal(source.Table.Table)},
            @role_name = NULL, @capture_instance = {Literal(instance)}, @supports_net_changes = 0,
            @captured_column_list = {Literal(string.Join(", ", source.Columns.Select(Quote)))};
        """;

    private static string DisableTableSql(WritebackTable table, string instance) =>
        $"EXEC sys.sp_cdc_disable_table @source_schema = {Literal(table.Schema!)}, @source_name = {Literal(table.Table)}, @capture_instance = {Literal(instance)};";

    /// <summary>What the Replication Credential reads: our own Captures, and what says when and how they are filled.</summary>
    private static IEnumerable<string> ReaderTables(IEnumerable<string> instances) =>
        instances.Select(i => $"[cdc].{Quote($"{i}_CT")}")
            .Concat(CaptureTables);

    /// <summary>What says which Captures there are, and which commits they hold.</summary>
    private static IReadOnlyList<string> CaptureTables { get; } = ["[cdc].[change_tables]", "[cdc].[captured_columns]", "[cdc].[lsn_time_mapping]"];

    private static string GrantSql(SqlServerFacts reader, IEnumerable<string> instances) =>
        string.Join("\n", ReaderTables(instances).Select(t => $"GRANT SELECT ON {t} TO {Quote(reader.UserName)};")
            .Append($"GRANT {reader.MonitorPermission} TO {Quote(reader.UserName)};"));

    /// <summary>A name no Capture on the table has: numbered upwards, since the one being replaced still exists.</summary>
    private static string InstanceName(int tableId, IReadOnlyList<SqlServerCapture> onTable) {
        for (var n = 1; ; n++) {
            var name = $"{InstancePrefix}{tableId}_{n}";
            if (onTable.All(c => c.Instance != name)) {
                return name;
            }
        }
    }

    private static Task Execute(SqlConnection connection, string sql, object? parameters, CancellationToken cancellationToken) =>
        connection.ExecuteAsync(new CommandDefinition(sql, parameters, commandTimeout: 120, cancellationToken: cancellationToken));

    internal static async Task<SqlConnection> OpenAsync(string connectionString, CancellationToken cancellationToken) {
        var connection = new SqlConnection(connectionString);
        try {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        } catch {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static string Quote(string identifier) => $"[{identifier.Replace("]", "]]")}]";

    private static string Qualified(WritebackTable table) => $"{Quote(table.Schema ?? "dbo")}.{Quote(table.Table)}";

    internal static string Literal(string text) => $"N'{text.Replace("'", "''")}'";

    #endregion
}
