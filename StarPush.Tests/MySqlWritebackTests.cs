using Dapper;
using Database.Writeback;
using MySqlConnector;
using StarPush.Tests.Support;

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
    internal const string Variable = "STARPUSH_TEST_MYSQL_TARGET_DATABASE";
    internal const string ReplicationVariable = "STARPUSH_TEST_MYSQL_REPLICATION";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
        await using var scratch = await MySqlWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();

        Assert.Empty(await scratch.Writeback.CheckPrerequisitesAsync(scratch.Endpoints, [new(table, [])], Ct));
        Assert.Null(await scratch.Writeback.ProveReplicationCredentialAsync(scratch.ReplicationConnectionString, Ct));
    }

    [Fact]
    public async Task OtherSessionsChangesArrive_WithTheOldRow_ButThisApplicationsTaggedWritesDoNot() {
        await using var scratch = await MySqlWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [new(table, [])], Ct);
        var tagged = scratch.Writeback.CreateTaggedRepository(scratch.ConnectionString);

        await scratch.ExecuteAsync($"INSERT INTO {table.Table} (id, phone) VALUES (7, '111')");
        await tagged.UpdateByKey(table.Table, "id", 7, new Dictionary<string, object?> { ["sf_id"] = "001000000000000AAA" }, Ct);
        // A second write reuses the pooled connection, which is reset when returned and must be tagged again.
        await tagged.UpdateByKey(table.Table, "id", 7, new Dictionary<string, object?> { ["sf_id"] = "001000000000001AAA" }, Ct);
        await scratch.ExecuteAsync($"UPDATE {table.Table} SET phone = '222' WHERE id = 7");

        await using var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, [], Ct);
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
        await using var scratch = await MySqlWritebackScratch.CreateAsync();
        var first = await scratch.TableAsync();
        var later = await scratch.TableAsync();
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [new(first, [])], Ct);

        await scratch.ExecuteAsync($"INSERT INTO {later.Table} (id, phone) VALUES (1, 'before it was Two-way')");
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [new(first, []), new(later, [])], Ct);
        await scratch.ExecuteAsync($"INSERT INTO {later.Table} (id, phone) VALUES (2, 'after')");
        await scratch.ExecuteAsync($"INSERT INTO {first.Table} (id, phone) VALUES (3, 'first table')");

        await using var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, [], Ct);
        await using var changes = stream.ReadAsync(Ct).GetAsyncEnumerator(Ct);

        Assert.Equal("after", Assert.Single((await NextAsync(changes)).Changes).NewValues["phone"]);
        Assert.Equal("first table", Assert.Single((await NextAsync(changes)).Changes).NewValues["phone"]);
    }

    [Fact]
    public async Task ReopeningTheStream_ResumesAfterTheLastConfirmedTransaction() {
        await using var scratch = await MySqlWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [new(table, [])], Ct);

        await scratch.ExecuteAsync($"INSERT INTO {table.Table} (id, phone) VALUES (1, 'first')");
        await scratch.ExecuteAsync($"INSERT INTO {table.Table} (id, phone) VALUES (2, 'second')");

        await using (var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, [], Ct)) {
            await using var changes = stream.ReadAsync(Ct).GetAsyncEnumerator(Ct);
            var first = await NextAsync(changes);
            await stream.ConfirmAsync(first.Position, Ct);
        }

        await using var reopened = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, [], Ct);
        await using var resumed = reopened.ReadAsync(Ct).GetAsyncEnumerator(Ct);
        var next = Assert.Single((await NextAsync(resumed)).Changes);
        Assert.Equal("second", next.NewValues["phone"]);
    }

    [Fact]
    public async Task ASavepoint_DoesNotSplitTheTransaction() {
        await using var scratch = await MySqlWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [new(table, [])], Ct);

        await using (var connection = new MySqlConnection(scratch.ConnectionString)) {
            await connection.OpenAsync(Ct);
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            await connection.ExecuteAsync($"INSERT INTO {table.Table} (id, phone) VALUES (1, 'before')", transaction: transaction);
            await connection.ExecuteAsync("SAVEPOINT nested", transaction: transaction);
            await connection.ExecuteAsync($"INSERT INTO {table.Table} (id, phone) VALUES (2, 'rolled back')", transaction: transaction);
            await connection.ExecuteAsync("ROLLBACK TO SAVEPOINT nested", transaction: transaction);
            await connection.ExecuteAsync($"INSERT INTO {table.Table} (id, phone) VALUES (3, 'after')", transaction: transaction);
            await transaction.CommitAsync(Ct);
        }

        await using var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, [], Ct);
        await using var changes = stream.ReadAsync(Ct).GetAsyncEnumerator(Ct);

        var phones = (await NextAsync(changes)).Changes.Select(c => c.NewValues["phone"]).ToList();
        Assert.Equal(["before", "after"], phones);
    }

    [Fact]
    public async Task WhileNothingIsWrittenBack_ThePositionKeepsUpWithTheServer_SoItNeitherAgesNorIsPurged() {
        await using var scratch = await MySqlWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();
        var other = await scratch.TableAsync();
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [new(table, [])], Ct);
        var armedAt = (await scratch.Positions.GetAsync(Ct))!.Position;

        // Changes Writeback has no reason to send: another table's, then a tagged write to its own table.
        await scratch.ExecuteAsync($"INSERT INTO {other.Table} (id, phone) VALUES (1, 'x')");
        await scratch.Writeback.CreateTaggedRepository(scratch.ConnectionString)
            .Upsert(table.Table, "id", new Dictionary<string, object> { ["id"] = 1, ["phone"] = "tagged" }, Ct);

        await using var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, [], Ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var reading = Task.Run(async () => {
            await foreach (var _ in stream.ReadAsync(stop.Token)) {
                return true;
            }
            return false;
        }, Ct);

        // Skipped transactions move the position at most every 10 s; the server's heartbeat, every 5 s while it is
        // quiet, takes it to the end of the log.
        WritebackLag? lag = null;
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && !reading.IsCompleted) {
            lag = await scratch.Writeback.GetLagAsync(scratch.Endpoints, Ct);
            if (lag?.Age == TimeSpan.Zero && (await scratch.Positions.GetAsync(Ct))!.Position != armedAt) {
                break;
            }
            await Task.Delay(250, Ct);
        }
        await stop.CancelAsync();
        var readSomething = await reading.ContinueWith(t => t.IsCompletedSuccessfully && t.Result, CancellationToken.None);

        Assert.False(readSomething, "Nothing should have been read to send.");
        Assert.NotEqual(armedAt, (await scratch.Positions.GetAsync(Ct))!.Position);
        Assert.Equal(TimeSpan.Zero, lag!.Age);
    }

    [Fact]
    public async Task ChangesOnBothSidesOfABinaryLogRotation_AllArrive() {
        await using var scratch = await MySqlWritebackScratch.CreateAsync();
        var admin = Environment.GetEnvironmentVariable("STARPUSH_TEST_MYSQL_ADMIN");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(admin),
            "Set STARPUSH_TEST_MYSQL_ADMIN (User ID=…;Password=…, a login with RELOAD) to rotate the binary log.");
        var adminConnection = new MySqlConnectionStringBuilder(scratch.ConnectionString);
        var login = new MySqlConnectionStringBuilder(admin);
        (adminConnection.UserID, adminConnection.Password) = (login.UserID, login.Password);

        var table = await scratch.TableAsync();
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [new(table, [])], Ct);
        // A tagged write first: the next file's header then lists a tagged GTID, which the binlog reader cannot parse.
        await scratch.Writeback.CreateTaggedRepository(scratch.ConnectionString)
            .Upsert(table.Table, "id", new Dictionary<string, object> { ["id"] = 9, ["phone"] = "tagged" }, Ct);
        await scratch.ExecuteAsync($"INSERT INTO {table.Table} (id, phone) VALUES (1, 'before')");
        await scratch.ExecuteAsync("FLUSH BINARY LOGS", adminConnection.ConnectionString);
        await scratch.ExecuteAsync($"INSERT INTO {table.Table} (id, phone) VALUES (2, 'after')");

        await using var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, [], Ct);
        await using var changes = stream.ReadAsync(Ct).GetAsyncEnumerator(Ct);

        var first = await NextAsync(changes);
        await stream.ConfirmAsync(first.Position, Ct);
        Assert.Equal("before", Assert.Single(first.Changes).NewValues["phone"]);
        var second = await NextAsync(changes);
        Assert.Equal("after", Assert.Single(second.Changes).NewValues["phone"]);
        Assert.NotEqual(BinlogPosition.From(first.Position).File, BinlogPosition.From(second.Position).File);
    }

    [Fact]
    public async Task APositionInABinaryLogTheServerHasPurged_IsLost() {
        await using var scratch = await MySqlWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [new(table, [])], Ct);
        await scratch.Positions.SaveAsync(new WritebackPosition("binlog.000000:4"), DateTime.UtcNow, Ct);

        var lost = await Assert.ThrowsAsync<WritebackPositionLostException>(() =>
            scratch.Writeback.OpenStreamAsync(scratch.Endpoints, [], Ct));
        Assert.Contains("binlog.000000", lost.Message);
    }

    [Fact]
    public async Task Disarming_ForgetsThePosition_AndChangesNothingOnTheServer() {
        await using var scratch = await MySqlWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [new(table, [])], Ct);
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
        await using var scratch = await MySqlWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync(
            "id int PRIMARY KEY, big bigint unsigned, small tinyint, amount decimal(12,2), notes text, data json, " +
            "size enum('S','M','L'), tags set('a','b','c'), active bit(1), at datetime(3), name varchar(20)");
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [new(table, [])], Ct);

        await scratch.ExecuteAsync($"""
            INSERT INTO {table.Table} VALUES (1, 18446744073709551615, -5, 1234.56, 'café notes', '{"{"}"a": 1{"}"}',
                'M', 'a,c', b'1', '2026-12-03 10:11:12.345', 'héllo')
            """);

        await using var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, [], Ct);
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

    private static string Untagged(MySqlWritebackScratch scratch) =>
        new MySqlConnectionStringBuilder(scratch.ConnectionString) { UserID = "starpush_untagged", Password = "untagged" }.ConnectionString;

    private static async Task SkipUnlessUntaggedLoginExists(MySqlWritebackScratch scratch) {
        try {
            await using var connection = new MySqlConnection(Untagged(scratch));
            await connection.OpenAsync(Ct);
        } catch (MySqlException) {
            Assert.Skip("Needs the starpush_untagged login that compose.mysql.yaml creates.");
        }
    }

    [Fact]
    public async Task ALoginThatCannotTag_NeverWrites_BecauseAnUntaggedWriteWouldBeEchoedBack() {
        await using var scratch = await MySqlWritebackScratch.CreateAsync();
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
        await using var scratch = await MySqlWritebackScratch.CreateAsync();
        await SkipUnlessUntaggedLoginExists(scratch);
        var table = await scratch.TableAsync();

        var unmet = await scratch.Writeback.CheckPrerequisitesAsync(
            new WritebackEndpoints(Untagged(scratch), scratch.ReplicationConnectionString), [new(table, [])], Ct);

        var prerequisite = Assert.Single(unmet);
        Assert.Contains("GRANT TRANSACTION_GTID_TAG, SESSION_VARIABLES_ADMIN ON *.* TO 'starpush_untagged'@'%'", prerequisite.FixSql);
    }

    #endregion

    [Fact]
    public async Task ATableWithTextInAnotherCharacterSet_IsAnUnmetPrerequisite() {
        await using var scratch = await MySqlWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync("id int PRIMARY KEY, name varchar(20) CHARACTER SET latin1");

        var prerequisite = Assert.Single(await scratch.Writeback.CheckPrerequisitesAsync(scratch.Endpoints, [new(table, [])], Ct));
        Assert.Contains("name: latin1", prerequisite.Message);
        Assert.Contains("CONVERT TO CHARACTER SET utf8mb4", prerequisite.FixSql);
    }
}
