using Dapper;
using Database.Writeback;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;

namespace StarPush.Tests;

/// <summary>
/// MySQL Writeback against a real server: arming, reading other sessions' changes from the binary log, skipping
/// this application's own tagged writes, a table's start, resuming, a purged position, and refusing to write
/// untagged.
/// </summary>
/// <remarks>
/// Runs only when <c>STARPUSH_TEST_MYSQL_TARGET_DATABASE</c> points at MySQL 8.4 or later with GTID mode on and
/// <c>binlog_row_metadata = FULL</c>, and skips otherwise. <c>compose.mysql.yaml</c> runs such a server. The
/// Replication Credential is read from <c>STARPUSH_TEST_MYSQL_REPLICATION</c> (<c>User ID=…;Password=…</c>), or
/// is the same login when unset. The tests run one after another: a binlog reader's server id must be unique.
/// </remarks>
[Collection(MySqlTargetDatabase.Name)]
public class MySqlWritebackTests {
    private const string Variable = "STARPUSH_TEST_MYSQL_TARGET_DATABASE";
    private const string ReplicationVariable = "STARPUSH_TEST_MYSQL_REPLICATION";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Scratch : IAsyncDisposable {
        public required string ConnectionString { get; init; }
        public required string ReplicationConnectionString { get; init; }
        public required InMemoryPositions Positions { get; init; }
        public required MySqlWriteback Writeback { get; init; }
        public required string Database { get; init; }
        public List<string> Tables { get; } = [];
        public WritebackEndpoints Endpoints => new(ConnectionString, ReplicationConnectionString);

        public static async Task<Scratch> CreateAsync() {
            var connectionString = Environment.GetEnvironmentVariable(Variable);
            Assert.SkipWhen(string.IsNullOrWhiteSpace(connectionString), $"Set {Variable} to a MySQL connection string to run this test.");

            await using var connection = new MySqlConnection(connectionString);
            var server = await connection.QuerySingleAsync<(string Version, string GtidMode, string RowMetadata)>(
                "SELECT VERSION(), @@GLOBAL.gtid_mode, @@GLOBAL.binlog_row_metadata");
            Assert.SkipWhen(MySqlWriteback.Unavailable(server.Version) is not null || server.GtidMode != "ON" || server.RowMetadata != "FULL",
                $"Writeback needs MySQL 8.4+ with gtid_mode = ON and binlog_row_metadata = FULL; {Variable} has {server.Version}, gtid_mode {server.GtidMode}, binlog_row_metadata {server.RowMetadata}.");

            var replication = new MySqlConnectionStringBuilder(connectionString);
            if (Environment.GetEnvironmentVariable(ReplicationVariable) is { Length: > 0 } credential) {
                var login = new MySqlConnectionStringBuilder(credential);
                replication.UserID = login.UserID;
                replication.Password = login.Password;
            }

            var positions = new InMemoryPositions();
            return new Scratch {
                ConnectionString = connectionString!,
                ReplicationConnectionString = replication.ConnectionString,
                Positions = positions,
                Writeback = new MySqlWriteback(NullLoggerFactory.Instance, positions),
                Database = connection.Database
            };
        }

        public async Task<WritebackTable> TableAsync(string columns = "id int PRIMARY KEY, sf_id varchar(18) UNIQUE, phone varchar(40)") {
            var name = $"wb_test_{Guid.NewGuid():N}"[..30];
            Tables.Add(name);
            await ExecuteAsync($"CREATE TABLE {name} ({columns})");
            return new WritebackTable(null, name);
        }

        public WritebackTable Named(WritebackTable table) => new(Database, table.Table);

        public async Task ExecuteAsync(string sql, string? connectionString = null) {
            await using var connection = new MySqlConnection(connectionString ?? ConnectionString);
            await connection.ExecuteAsync(sql);
        }

        public async ValueTask DisposeAsync() {
            foreach (var table in Tables) {
                await ExecuteAsync($"DROP TABLE IF EXISTS {table}");
            }
        }
    }

    private static async Task<ChangeTransaction> NextAsync(IAsyncEnumerator<ChangeTransaction> changes) {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var next = changes.MoveNextAsync().AsTask();
        await next.WaitAsync(timeout.Token);
        Assert.True(next.Result, "The change stream ended.");
        return changes.Current;
    }

    [Fact]
    public async Task OnAReadyServer_EveryPrerequisiteIsMet() {
        await using var scratch = await Scratch.CreateAsync();
        var table = await scratch.TableAsync();

        Assert.Empty(await scratch.Writeback.CheckPrerequisitesAsync(scratch.Endpoints, [table], Ct));
        Assert.Null(await scratch.Writeback.ProveReplicationCredentialAsync(scratch.ReplicationConnectionString, Ct));
    }

    [Fact]
    public async Task OtherSessionsChangesArrive_WithTheOldRow_ButThisApplicationsTaggedWritesDoNot() {
        await using var scratch = await Scratch.CreateAsync();
        var table = await scratch.TableAsync();
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [table], Ct);
        var tagged = scratch.Writeback.CreateTaggedRepository(scratch.ConnectionString);

        await scratch.ExecuteAsync($"INSERT INTO {table.Table} (id, phone) VALUES (7, '111')");
        await tagged.UpdateByKey(table.Table, "id", 7, new Dictionary<string, object?> { ["sf_id"] = "001000000000000AAA" }, Ct);
        // A second write reuses the pooled connection, which is reset when returned and must be tagged again.
        await tagged.UpdateByKey(table.Table, "id", 7, new Dictionary<string, object?> { ["sf_id"] = "001000000000001AAA" }, Ct);
        await scratch.ExecuteAsync($"UPDATE {table.Table} SET phone = '222' WHERE id = 7");

        await using var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, Ct);
        await using var changes = stream.ReadAsync(Ct).GetAsyncEnumerator(Ct);

        var insert = Assert.Single((await NextAsync(changes)).Changes);
        Assert.Equal(RowChangeKind.Insert, insert.Kind);
        Assert.Equal(scratch.Named(table), insert.Table);
        Assert.Equal(7, insert.NewValues["id"]);
        Assert.Equal("111", insert.NewValues["phone"]);

        // Both tagged writes of the Salesforce ID are skipped; the next transaction is the other session's update.
        var update = Assert.Single((await NextAsync(changes)).Changes);
        Assert.Equal(RowChangeKind.Update, update.Kind);
        Assert.Equal("111", update.OldValues!["phone"]);
        Assert.Equal("222", update.NewValues["phone"]);
        Assert.Equal("001000000000001AAA", update.NewValues["sf_id"]);
    }

    [Fact]
    public async Task ATableMadeTwoWayLater_SendsNothingFromBeforeThen_EvenWhileWritebackIsBehind() {
        await using var scratch = await Scratch.CreateAsync();
        var first = await scratch.TableAsync();
        var later = await scratch.TableAsync();
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [first], Ct);

        await scratch.ExecuteAsync($"INSERT INTO {later.Table} (id, phone) VALUES (1, 'before it was Two-way')");
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [first, later], Ct);
        await scratch.ExecuteAsync($"INSERT INTO {later.Table} (id, phone) VALUES (2, 'after')");
        await scratch.ExecuteAsync($"INSERT INTO {first.Table} (id, phone) VALUES (3, 'first table')");

        await using var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, Ct);
        await using var changes = stream.ReadAsync(Ct).GetAsyncEnumerator(Ct);

        Assert.Equal("after", Assert.Single((await NextAsync(changes)).Changes).NewValues["phone"]);
        Assert.Equal("first table", Assert.Single((await NextAsync(changes)).Changes).NewValues["phone"]);
    }

    [Fact]
    public async Task ReopeningTheStream_ResumesAfterTheLastConfirmedTransaction() {
        await using var scratch = await Scratch.CreateAsync();
        var table = await scratch.TableAsync();
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [table], Ct);

        await scratch.ExecuteAsync($"INSERT INTO {table.Table} (id, phone) VALUES (1, 'first')");
        await scratch.ExecuteAsync($"INSERT INTO {table.Table} (id, phone) VALUES (2, 'second')");

        await using (var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, Ct)) {
            await using var changes = stream.ReadAsync(Ct).GetAsyncEnumerator(Ct);
            var first = await NextAsync(changes);
            await stream.ConfirmAsync(first.Position, Ct);
        }

        await using var reopened = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, Ct);
        await using var resumed = reopened.ReadAsync(Ct).GetAsyncEnumerator(Ct);
        var next = Assert.Single((await NextAsync(resumed)).Changes);
        Assert.Equal("second", next.NewValues["phone"]);
    }

    [Fact]
    public async Task APositionInABinaryLogTheServerHasPurged_IsLost() {
        await using var scratch = await Scratch.CreateAsync();
        var table = await scratch.TableAsync();
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [table], Ct);
        await scratch.Positions.SaveAsync(new WritebackPosition("binlog.000000:4"), DateTime.UtcNow, Ct);

        var lost = await Assert.ThrowsAsync<WritebackPositionLostException>(() =>
            scratch.Writeback.OpenStreamAsync(scratch.Endpoints, Ct));
        Assert.Contains("binlog.000000", lost.Message);
    }

    [Fact]
    public async Task Disarming_ForgetsThePosition_AndChangesNothingOnTheServer() {
        await using var scratch = await Scratch.CreateAsync();
        var table = await scratch.TableAsync();
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [table], Ct);
        Assert.NotNull(await scratch.Positions.GetAsync(Ct));

        var lag = await scratch.Writeback.GetLagAsync(scratch.Endpoints, Ct);
        Assert.NotNull(lag);
        Assert.Null(lag.Warning);

        await scratch.Writeback.DisarmAsync(scratch.Endpoints, Ct);

        Assert.Null(await scratch.Positions.GetAsync(Ct));
        Assert.Empty(await scratch.Positions.GetTableStartsAsync(Ct));
        Assert.Null(await scratch.Writeback.GetLagAsync(scratch.Endpoints, Ct));
    }

    [Fact]
    public async Task ValuesArrive_AsMySqlConnectorWouldReadThemFromTheTable() {
        await using var scratch = await Scratch.CreateAsync();
        var table = await scratch.TableAsync(
            "id int PRIMARY KEY, big bigint unsigned, small tinyint, amount decimal(12,2), notes text, data json, " +
            "size enum('S','M','L'), tags set('a','b','c'), active bit(1), at datetime(3), name varchar(20)");
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [table], Ct);

        await scratch.ExecuteAsync($"""
            INSERT INTO {table.Table} VALUES (1, 18446744073709551615, -5, 1234.56, 'café notes', '{"{"}"a": 1{"}"}',
                'M', 'a,c', b'1', '2026-12-03 10:11:12.345', 'héllo')
            """);

        await using var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, Ct);
        await using var changes = stream.ReadAsync(Ct).GetAsyncEnumerator(Ct);
        var row = Assert.Single((await NextAsync(changes)).Changes).NewValues;

        Assert.Equal(18446744073709551615UL, row["big"]);
        Assert.Equal((sbyte)-5, row["small"]);
        Assert.Equal(1234.56m, row["amount"]);
        Assert.Equal("café notes", row["notes"]);
        Assert.Equal("{\"a\":1}", row["data"]);
        Assert.Equal("M", row["size"]);
        Assert.Equal("a,c", row["tags"]);
        Assert.Equal(true, row["active"]);
        Assert.Equal(new DateTime(2026, 12, 3, 10, 11, 12, 345), row["at"]);
        Assert.Equal("héllo", row["name"]);
    }

    #region A login that may not tag

    private static string Untagged(Scratch scratch) =>
        new MySqlConnectionStringBuilder(scratch.ConnectionString) { UserID = "starpush_untagged", Password = "untagged" }.ConnectionString;

    private static async Task SkipUnlessUntaggedLoginExists(Scratch scratch) {
        try {
            await using var connection = new MySqlConnection(Untagged(scratch));
            await connection.OpenAsync(Ct);
        } catch (MySqlException) {
            Assert.Skip("Needs the starpush_untagged login that compose.mysql.yaml creates.");
        }
    }

    [Fact]
    public async Task ALoginThatCannotTag_NeverWrites_BecauseAnUntaggedWriteWouldBeEchoedBack() {
        await using var scratch = await Scratch.CreateAsync();
        await SkipUnlessUntaggedLoginExists(scratch);
        var table = await scratch.TableAsync();
        await scratch.ExecuteAsync($"INSERT INTO {table.Table} (id, phone) VALUES (1, 'unchanged')");

        var tagged = scratch.Writeback.CreateTaggedRepository(Untagged(scratch));

        await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() =>
            tagged.UpdateByKey(table.Table, "id", 1, new Dictionary<string, object?> { ["phone"] = "changed" }, Ct));
        await using var connection = new MySqlConnection(scratch.ConnectionString);
        Assert.Equal("unchanged", await connection.ExecuteScalarAsync<string>($"SELECT phone FROM {table.Table} WHERE id = 1"));
    }

    [Fact]
    public async Task ALoginThatCannotTag_IsAnUnmetPrerequisite_WithTheGrantThatFixesIt() {
        await using var scratch = await Scratch.CreateAsync();
        await SkipUnlessUntaggedLoginExists(scratch);
        var table = await scratch.TableAsync();

        var unmet = await scratch.Writeback.CheckPrerequisitesAsync(
            new WritebackEndpoints(Untagged(scratch), scratch.ReplicationConnectionString), [table], Ct);

        var prerequisite = Assert.Single(unmet);
        Assert.Contains("GRANT TRANSACTION_GTID_TAG, SESSION_VARIABLES_ADMIN ON *.* TO 'starpush_untagged'@'%'", prerequisite.FixSql);
    }

    #endregion

    [Fact]
    public async Task ATableWithTextInAnotherCharacterSet_IsAnUnmetPrerequisite() {
        await using var scratch = await Scratch.CreateAsync();
        var table = await scratch.TableAsync("id int PRIMARY KEY, name varchar(20) CHARACTER SET latin1");

        var prerequisite = Assert.Single(await scratch.Writeback.CheckPrerequisitesAsync(scratch.Endpoints, [table], Ct));
        Assert.Contains("name: latin1", prerequisite.Message);
        Assert.Contains("CONVERT TO CHARACTER SET utf8mb4", prerequisite.FixSql);
    }

    /// <summary>The App Database's position store, in memory.</summary>
    private sealed class InMemoryPositions : IWritebackPositionStore {
        private StoredWritebackPosition? _position;
        private Dictionary<string, WritebackPosition> _starts = new(StringComparer.OrdinalIgnoreCase);

        public Task<StoredWritebackPosition?> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(_position);

        public Task SaveAsync(WritebackPosition position, DateTime at, CancellationToken cancellationToken = default) {
            _position = new StoredWritebackPosition(position, at);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyDictionary<string, WritebackPosition>> GetTableStartsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, WritebackPosition>>(new Dictionary<string, WritebackPosition>(_starts, StringComparer.OrdinalIgnoreCase));

        public Task SetTableStartsAsync(IReadOnlyDictionary<string, WritebackPosition> starts, CancellationToken cancellationToken = default) {
            _starts = new Dictionary<string, WritebackPosition>(starts, StringComparer.OrdinalIgnoreCase);
            return Task.CompletedTask;
        }

        public Task ClearAsync(CancellationToken cancellationToken = default) {
            _position = null;
            _starts.Clear();
            return Task.CompletedTask;
        }
    }
}

/// <summary>Tests that read the MySQL test server's binary log run one class at a time: a reader's server id is unique.</summary>
[CollectionDefinition(Name)]
public sealed class MySqlTargetDatabase {
    public const string Name = "MySQL target database";
}
