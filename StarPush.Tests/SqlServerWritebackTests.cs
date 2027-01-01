using Dapper;
using Database.Writeback;
using Microsoft.Data.SqlClient;
using StarPush.Tests.Support;

namespace StarPush.Tests;

/// <summary>
/// SQL Server Writeback against a real server: setting up, reading captured changes, skipping this application's own
/// marked writes, replacing a Capture when the mapped columns change, losing the position, and taking it all down.
/// </summary>
/// <remarks>
/// Runs only when <c>STARPUSH_TEST_SQLSERVER_TARGET_DATABASE</c> is a sysadmin on SQL Server 2019 or later and
/// <c>STARPUSH_TEST_SQLSERVER_REPLICATION</c> (<c>User ID=…;Password=…</c>) is another login, and skips otherwise.
/// <c>compose.sqlserver.yaml</c> runs such a server. SQL Server looks for changes every 5 seconds, so each takes a while.
/// </remarks>
public class SqlServerWritebackTests {
    internal const string Variable = "STARPUSH_TEST_SQLSERVER_TARGET_DATABASE";
    internal const string ReplicationVariable = "STARPUSH_TEST_SQLSERVER_REPLICATION";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static WritebackSource Source(WritebackTable table, params string[] columns) =>
        new(table, columns.Length == 0 ? ["id", "sf_id", "phone"] : columns);

    private static async Task<ChangeTransaction> NextAsync(IAsyncEnumerator<ChangeTransaction> changes) {
        var next = changes.MoveNextAsync().AsTask();
        await next.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        Assert.True(next.Result, "The change stream ended.");
        return changes.Current;
    }

    /// <summary>Reads until the stream ends or throws, confirming everything.</summary>
    private static async Task<List<RowChange>> DrainAsync(IWritebackChangeStream stream) {
        var seen = new List<RowChange>();
        await foreach (var transaction in stream.ReadAsync(Ct).WithCancellation(Ct)) {
            seen.AddRange(transaction.Changes);
            await stream.ConfirmAsync(transaction.Position, Ct);
        }
        return seen;
    }

    #region Reading and tagging

    [Fact]
    public async Task OtherSessionsChangesArrive_WithTheOldRow_ButThisApplicationsMarkedWritesDoNot() {
        await using var scratch = await SqlServerWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();
        var sources = new[] { Source(table) };
        await scratch.Writeback.ArmAsync(scratch.Endpoints, sources, Ct);
        var tagged = scratch.Writeback.CreateTaggedRepository(scratch.ConnectionString);

        await scratch.ExecuteAsync($"INSERT INTO {table} (id, phone) VALUES (7, '111')");
        Assert.Equal(1, await tagged.UpdateByKey(table.ToString(), "id", 7, new Dictionary<string, object?> { ["sf_id"] = "001000000000001AAA" }, Ct));
        await scratch.ExecuteAsync($"UPDATE {table} SET phone = '222' WHERE id = 7");

        await using var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, sources, Ct);
        await using var changes = stream.ReadAsync(Ct).GetAsyncEnumerator(Ct);

        var insert = Assert.Single((await NextAsync(changes)).Changes);
        Assert.Equal(RowChangeKind.Insert, insert.Kind);
        Assert.Equal(table, insert.Table);
        Assert.Equal(7, insert.NewValues["id"]);
        Assert.Equal("111", insert.NewValues["phone"]);

        var update = Assert.Single((await NextAsync(changes)).Changes);
        Assert.Equal(RowChangeKind.Update, update.Kind);
        Assert.Equal("111", update.OldValues!["phone"]);
        Assert.Equal("222", update.NewValues["phone"]);
        Assert.Equal("001000000000001AAA", update.NewValues["sf_id"]);
        Assert.Contains("sf_id", update.UnchangedColumns);
        Assert.DoesNotContain("phone", update.UnchangedColumns);
    }

    /// <summary>What Change Tracking gets wrong, and why SQL Server CDC is read instead (ADR 0009).</summary>
    [Fact]
    public async Task AnEditFollowedByOurOwnWriteToTheSameRow_IsStillWrittenBack_EvenWithManyOfOursAtOnce() {
        await using var scratch = await SqlServerWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();
        await scratch.ExecuteAsync($"INSERT INTO {table} (id, phone) SELECT value, 'old' FROM (VALUES (1),(2),(3),(4),(5),(6),(7),(8)) AS v(value)");
        var sources = new[] { Source(table) };
        await scratch.Writeback.ArmAsync(scratch.Endpoints, sources, Ct);
        var tagged = scratch.Writeback.CreateTaggedRepository(scratch.ConnectionString);

        await scratch.ExecuteAsync($"UPDATE {table} SET phone = 'edited' WHERE id = 1");
        var counts = await Task.WhenAll(Enumerable.Range(1, 8).Select(id => tagged.Update(table.ToString(), "id", [id.ToString()],
            new Dictionary<string, object> { ["sf_id"] = $"00100000000000{id}AAA" })));
        await scratch.ExecuteAsync($"UPDATE {table} SET phone = 'last' WHERE id = 8");

        await using var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, sources, Ct);
        await using var changes = stream.ReadAsync(Ct).GetAsyncEnumerator(Ct);

        Assert.All(counts, count => Assert.Equal(1, count));
        Assert.Equal("edited", Assert.Single((await NextAsync(changes)).Changes).NewValues["phone"]);
        Assert.Equal("last", Assert.Single((await NextAsync(changes)).Changes).NewValues["phone"]);
        Assert.Equal(0, await scratch.ScalarAsync<int>($"SELECT COUNT(*) FROM {SqlServerWriteback.TagTable}"));
    }

    [Fact]
    public async Task ChangingAUniqueColumn_ArrivesAsAnUpdate_AndADeleteAsADelete() {
        await using var scratch = await SqlServerWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync("id int NOT NULL PRIMARY KEY, sf_id varchar(18) NULL, phone nvarchar(40) NULL UNIQUE");
        await scratch.ExecuteAsync($"INSERT INTO {table} (id, phone) VALUES (1, '10'), (2, '11'), (3, 'gone')");
        var sources = new[] { Source(table) };
        await scratch.Writeback.ArmAsync(scratch.Endpoints, sources, Ct);

        await scratch.ExecuteAsync($"UPDATE {table} SET phone = CAST(phone AS int) + 1 WHERE id < 3");
        await scratch.ExecuteAsync($"DELETE FROM {table} WHERE id = 3");

        await using var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, sources, Ct);
        await using var changes = stream.ReadAsync(Ct).GetAsyncEnumerator(Ct);

        var updates = (await NextAsync(changes)).Changes;
        Assert.Equal(2, updates.Count);
        Assert.All(updates, u => Assert.Equal(RowChangeKind.Update, u.Kind));
        Assert.Equal([("10", "11"), ("11", "12")], updates.Select(u => ((string)u.OldValues!["phone"]!, (string)u.NewValues["phone"]!)).Order());
        Assert.Equal(RowChangeKind.Delete, Assert.Single((await NextAsync(changes)).Changes).Kind);
    }

    [Fact]
    public async Task AnUnchangedLargeValue_IsSaidToBeUnchanged_ThoughTheOldRowLeavesItOut() {
        await using var scratch = await SqlServerWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();
        await scratch.ExecuteAsync($"INSERT INTO {table} (id, phone, notes) VALUES (1, '1', REPLICATE(CAST('x' AS nvarchar(max)), 9000))");
        var sources = new[] { Source(table, "id", "sf_id", "phone", "notes") };
        await scratch.Writeback.ArmAsync(scratch.Endpoints, sources, Ct);

        await scratch.ExecuteAsync($"UPDATE {table} SET phone = '2' WHERE id = 1");
        await scratch.ExecuteAsync($"UPDATE {table} SET notes = 'short' WHERE id = 1");

        await using var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, sources, Ct);
        await using var changes = stream.ReadAsync(Ct).GetAsyncEnumerator(Ct);

        Assert.Contains("notes", Assert.Single((await NextAsync(changes)).Changes).UnchangedColumns);
        var second = Assert.Single((await NextAsync(changes)).Changes);
        Assert.DoesNotContain("notes", second.UnchangedColumns);
        Assert.Equal("short", second.NewValues["notes"]);
    }

    [Fact]
    public async Task AWriteThatCannotBeMarked_Fails_AndChangesNothing() {
        await using var scratch = await SqlServerWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();
        await scratch.ExecuteAsync($"INSERT INTO {table} (id, phone) VALUES (1, 'kept')");
        var tagged = scratch.Writeback.CreateTaggedRepository(scratch.ConnectionString);

        // Not prepared, so there is no marker table.
        await Assert.ThrowsAsync<SqlException>(() =>
            tagged.UpdateByKey(table.ToString(), "id", 1, new Dictionary<string, object?> { ["phone"] = "changed" }, Ct));

        Assert.Equal("kept", await scratch.ScalarAsync<string>($"SELECT phone FROM {table} WHERE id = 1"));
    }

    [Fact]
    public async Task ReopeningTheStream_ResumesAfterTheLastConfirmedTransaction_AndATableAddedLaterStartsThen() {
        await using var scratch = await SqlServerWritebackScratch.CreateAsync();
        var first = await scratch.TableAsync();
        var later = await scratch.TableAsync();
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [Source(first)], Ct);
        await scratch.ExecuteAsync($"INSERT INTO {first} (id, phone) VALUES (1, 'first')");
        await scratch.ExecuteAsync($"INSERT INTO {later} (id, phone) VALUES (1, 'before it was Two-way')");

        await using (var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, [Source(first)], Ct)) {
            await using var changes = stream.ReadAsync(Ct).GetAsyncEnumerator(Ct);
            await stream.ConfirmAsync((await NextAsync(changes)).Position, Ct);
        }

        var both = new[] { Source(first), Source(later) };
        await scratch.Writeback.ArmAsync(scratch.Endpoints, both, Ct);
        await scratch.ExecuteAsync($"INSERT INTO {later} (id, phone) VALUES (2, 'after')");
        await scratch.ExecuteAsync($"INSERT INTO {first} (id, phone) VALUES (2, 'second')");

        await using var reopened = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, both, Ct);
        await using var resumed = reopened.ReadAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.Equal("after", Assert.Single((await NextAsync(resumed)).Changes).NewValues["phone"]);
        Assert.Equal("second", Assert.Single((await NextAsync(resumed)).Changes).NewValues["phone"]);
    }

    #endregion

    #region Replacing a Capture

    [Fact]
    public async Task ChangingTheMappedColumns_LosesNothing_AndLeavesOneCapture() {
        await using var scratch = await SqlServerWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [Source(table)], Ct);
        await scratch.ExecuteAsync($"INSERT INTO {table} (id, phone, notes) VALUES (1, 'old capture', 'n1')");

        var wider = new[] { Source(table, "id", "sf_id", "phone", "notes") };
        await scratch.Writeback.ArmAsync(scratch.Endpoints, wider, Ct);
        Assert.Equal(3, (await scratch.CapturesAsync()).Count);
        await scratch.ExecuteAsync($"INSERT INTO {table} (id, phone, notes) VALUES (2, 'new capture', 'n2')");

        await using var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, wider, Ct);
        await using var changes = stream.ReadAsync(Ct).GetAsyncEnumerator(Ct);
        var before = await NextAsync(changes);
        Assert.Equal("old capture", Assert.Single(before.Changes).NewValues["phone"]);
        await stream.ConfirmAsync(before.Position, Ct);
        var after = await NextAsync(changes);
        Assert.Equal("n2", Assert.Single(after.Changes).NewValues["notes"]);
        await stream.ConfirmAsync(after.Position, Ct);

        // Everything only the old one holds is confirmed, so the next look drops it; and reading goes on.
        await scratch.ExecuteAsync($"INSERT INTO {table} (id, phone) VALUES (3, 'later')");
        Assert.Equal("later", Assert.Single((await NextAsync(changes)).Changes).NewValues["phone"]);
        Assert.Equal(2, (await scratch.CapturesAsync()).Count);
    }

    [Fact]
    public async Task ChangingThemAgainBeforeTheFirstChangeIsRead_EndsTheStreamOnceThereIsRoom_SoItIsArmedAgain() {
        await using var scratch = await SqlServerWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [Source(table)], Ct);
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [Source(table, "id", "sf_id", "phone", "notes")], Ct);
        var last = new[] { Source(table, "id", "sf_id", "notes") };
        await scratch.Writeback.ArmAsync(scratch.Endpoints, last, Ct);
        await scratch.ExecuteAsync($"INSERT INTO {table} (id, notes) VALUES (1, 'kept')");

        // The stream ends, is armed again and reads on, as the worker does it, however far the first one got.
        var seen = new List<RowChange>();
        await using (var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, last, Ct)) {
            seen.AddRange(await DrainAsync(stream).WaitAsync(TimeSpan.FromSeconds(60), Ct));
        }
        await scratch.Writeback.ArmAsync(scratch.Endpoints, last, Ct);
        await scratch.ExecuteAsync($"INSERT INTO {table} (id, notes) VALUES (2, 'end')");
        await using (var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, last, Ct)) {
            await using var changes = stream.ReadAsync(Ct).GetAsyncEnumerator(Ct);
            while (seen.LastOrDefault()?.NewValues["notes"] as string != "end") {
                var transaction = await NextAsync(changes);
                seen.AddRange(transaction.Changes);
                await stream.ConfirmAsync(transaction.Position, Ct);
            }
        }
        Assert.Equal(["kept", "end"], seen.Select(c => c.NewValues["notes"]));

        Assert.Equal(3, await scratch.ScalarAsync<int>($"""
            SELECT TOP (1) (SELECT COUNT(*) FROM cdc.captured_columns c WHERE c.object_id = t.object_id)
            FROM cdc.change_tables t WHERE capture_instance <> 'starpush_tag' ORDER BY create_date DESC
            """));
    }

    [Fact]
    public async Task WithAnotherToolsCaptureOnTheTable_OursIsReplacedInPlace_AndTheGapIsReported() {
        await using var scratch = await SqlServerWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();
        await scratch.Writeback.PrepareTagAsync(scratch.Endpoints, Ct);
        await scratch.AdminAsync($"EXEC sys.sp_cdc_enable_table 'dbo', '{table.Table}', @role_name = NULL, @capture_instance = 'warehouse'");
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [Source(table)], Ct);
        await scratch.ExecuteAsync($"INSERT INTO {table} (id, phone) VALUES (1, 'read before the swap')");

        var wider = new[] { Source(table, "id", "sf_id", "phone", "notes") };
        await scratch.Writeback.ArmAsync(scratch.Endpoints, wider, Ct);
        await using (var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, wider, Ct)) {
            await using var changes = stream.ReadAsync(Ct).GetAsyncEnumerator(Ct);
            var before = await NextAsync(changes);
            Assert.Equal("read before the swap", Assert.Single(before.Changes).NewValues["phone"]);
            await stream.ConfirmAsync(before.Position, Ct);
            await Assert.ThrowsAsync<WritebackChangesMissedException>(() => changes.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60), Ct));
        }

        await scratch.Writeback.ArmAsync(scratch.Endpoints, wider, Ct);
        await scratch.ExecuteAsync($"INSERT INTO {table} (id, notes) VALUES (2, 'after')");
        await using var reopened = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, wider, Ct);
        await using var resumed = reopened.ReadAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.Equal("after", Assert.Single((await NextAsync(resumed)).Changes).NewValues["notes"]);
        Assert.Contains("warehouse", await scratch.CapturesAsync());
    }

    [Fact]
    public async Task ASwapCutShortBeforeItsStartWasStored_CarriesOnFromTheNewCapture() {
        await using var scratch = await SqlServerWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();
        var sources = new[] { Source(table) };
        await scratch.Writeback.ArmAsync(scratch.Endpoints, sources, Ct);
        // What a crash leaves: the Capture replaced, its start forgotten, and an edit since.
        await scratch.Positions.SetTableStartsAsync(new Dictionary<string, WritebackPosition>(), Ct);
        var old = (await scratch.CapturesAsync()).Last();
        await scratch.AdminAsync($"""
            EXEC sys.sp_cdc_disable_table 'dbo', '{table.Table}', '{old}';
            EXEC sys.sp_cdc_enable_table 'dbo', '{table.Table}', @role_name = NULL, @capture_instance = '{old}2', @captured_column_list = '[id], [sf_id], [phone]';
            """);
        await scratch.ExecuteAsync($"INSERT INTO {table} (id, phone) VALUES (1, 'since the swap')");
        await WaitUntilCapturedAsync(scratch, 1);

        await scratch.Writeback.ArmAsync(scratch.Endpoints, sources, Ct);
        await using var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, sources, Ct);
        await using var changes = stream.ReadAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.Equal("since the swap", Assert.Single((await NextAsync(changes)).Changes).NewValues["phone"]);
    }

    #endregion

    #region Losing the position

    [Fact]
    public async Task ChangesDeletedBeforeTheyWereRead_AreReportedAsALostPosition() {
        await using var scratch = await SqlServerWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();
        var sources = new[] { Source(table) };
        await scratch.Writeback.ArmAsync(scratch.Endpoints, sources, Ct);
        await scratch.ExecuteAsync($"INSERT INTO {table} (id, phone) VALUES (1, 'deleted unread')");
        await WaitUntilCapturedAsync(scratch, 1);

        // What the server's cleanup job does once the retention has passed.
        await scratch.AdminAsync("""
            DECLARE @now binary(10) = sys.fn_cdc_get_max_lsn(), @instance sysname;
            DECLARE instances CURSOR LOCAL FOR SELECT capture_instance FROM cdc.change_tables;
            OPEN instances; FETCH instances INTO @instance;
            WHILE @@FETCH_STATUS = 0 BEGIN
                EXEC sys.sp_cdc_cleanup_change_table @instance, @now;
                FETCH instances INTO @instance;
            END
            """);

        await using var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, sources, Ct);
        await using var changes = stream.ReadAsync(Ct).GetAsyncEnumerator(Ct);
        var lost = await Assert.ThrowsAsync<WritebackPositionLostException>(() => changes.MoveNextAsync().AsTask());
        Assert.Contains("retention", lost.Message);
    }

    [Fact]
    public async Task ADroppedCapture_IsALostPosition_UnlessWritebackWasTakenDown() {
        await using var scratch = await SqlServerWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();
        var sources = new[] { Source(table) };
        await scratch.Writeback.ArmAsync(scratch.Endpoints, sources, Ct);
        await scratch.ExecuteAsync($"DROP TABLE {table}");
        await scratch.ExecuteAsync($"CREATE TABLE {table} (id int NOT NULL PRIMARY KEY, sf_id varchar(18), phone nvarchar(40))");
        await Assert.ThrowsAsync<WritebackPositionLostException>(() => scratch.Writeback.ArmAsync(scratch.Endpoints, sources, Ct));

        await scratch.Writeback.DisarmAsync(scratch.Endpoints, Ct);
        await scratch.Writeback.ArmAsync(scratch.Endpoints, sources, Ct);
        await using var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, sources, Ct);
        await scratch.Writeback.DisarmAsync(scratch.Endpoints, Ct);
        await using var changes = stream.ReadAsync(Ct).GetAsyncEnumerator(Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => changes.MoveNextAsync().AsTask());
    }

    /// <summary>As after a restore without KEEP_CDC, for a login that cannot simply turn it on again.</summary>
    [Fact]
    public async Task CaptureTurnedOffBehindOurBack_IsALostPositionFirst_AndOnlyThenAnUnmetPrerequisite() {
        await using var scratch = await SqlServerWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();
        await scratch.UseLoginAsync(owner: true);
        await scratch.AdminAsync("EXEC sys.sp_cdc_enable_db");
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [Source(table)], Ct);
        await scratch.TurnCaptureOffAsync();

        // Demoting the Binding here would drop the position without an Incident.
        Assert.Empty(await Required(scratch, Source(table)));
        await Assert.ThrowsAsync<WritebackPositionLostException>(() => scratch.Writeback.PrepareTagAsync(scratch.Endpoints, Ct));

        await scratch.Writeback.DisarmAsync(scratch.Endpoints, Ct);
        Assert.Single(await Required(scratch, Source(table)));
    }

    private static async Task WaitUntilCapturedAsync(SqlServerWritebackScratch scratch, int rows) {
        var instance = (await scratch.CapturesAsync()).Last();
        for (var i = 0; i < 60; i++) {
            if (await scratch.ScalarAsync<int>($"SELECT COUNT(*) FROM cdc.[{instance}_CT]") >= rows) {
                return;
            }
            await Task.Delay(500, Ct);
        }
        Assert.Fail("SQL Server did not capture the change.");
    }

    #endregion

    #region Setting up and taking down

    [Fact]
    public async Task ASysadmin_NeedsNothingFirst_AndTakingItDownTurnsCaptureOffAgain() {
        await using var scratch = await SqlServerWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();

        Assert.Null(await scratch.Writeback.ProveReplicationCredentialAsync(scratch.ReplicationConnectionString, Ct));
        Assert.All(await scratch.Writeback.CheckPrerequisitesAsync(scratch.Endpoints, [Source(table)], Ct),
            p => Assert.Equal(WritebackPrerequisiteKind.Notice, p.Kind));

        await scratch.Writeback.ArmAsync(scratch.Endpoints, [Source(table)], Ct);
        Assert.True(scratch.Positions.EnabledCapture);
        await scratch.Writeback.DisarmAsync(scratch.Endpoints, Ct);
        // Between the two, writes are still marked, and must still work.
        await scratch.Writeback.CreateTaggedRepository(scratch.ConnectionString)
            .Upsert(table.ToString(), "id", new Dictionary<string, object> { ["id"] = 1, ["phone"] = "x" }, Ct);
        await scratch.Writeback.RemoveTagAsync(scratch.Endpoints, Ct);

        Assert.False(await scratch.ScalarAsync<bool>("SELECT is_cdc_enabled FROM sys.databases WHERE database_id = DB_ID()"));
        Assert.Null(await scratch.ScalarAsync<int?>("SELECT SCHEMA_ID('starpush')"));
        Assert.False(scratch.Positions.EnabledCapture);
        Assert.Null(await scratch.Writeback.GetLagAsync(scratch.Endpoints, Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TakingItDown_LeavesCaptureOn_WhenSomeoneElseUsesItOrTurnedItOn(bool anotherToolCaptures) {
        await using var scratch = await SqlServerWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();
        if (!anotherToolCaptures) {
            await scratch.AdminAsync("EXEC sys.sp_cdc_enable_db");
        }
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [Source(table)], Ct);
        if (anotherToolCaptures) {
            await scratch.AdminAsync($"EXEC sys.sp_cdc_enable_table 'dbo', '{table.Table}', @role_name = NULL, @capture_instance = 'warehouse'");
        }

        await scratch.Writeback.DisarmAsync(scratch.Endpoints, Ct);
        await scratch.Writeback.RemoveTagAsync(scratch.Endpoints, Ct);

        Assert.Equal(anotherToolCaptures ? ["warehouse"] : [], await scratch.CapturesAsync());
    }

    [Fact]
    public async Task AnOwnerWhoMayNotTurnCaptureOn_IsToldOnlyThat_AndDoesTheRestItself() {
        await using var scratch = await SqlServerWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();
        await scratch.UseLoginAsync(owner: true);

        var needed = Assert.Single(await Required(scratch, Source(table)));
        await scratch.AdminAsync(needed.FixSql!);

        Assert.Empty(await Required(scratch, Source(table)));
        await AssertChangesFlow(scratch, table);
    }

    [Fact]
    public async Task ALoginThatMaySetNothingUp_IsGivenOneScript_ThatMakesEverythingWork() {
        await using var scratch = await SqlServerWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();
        await scratch.UseLoginAsync(owner: false);

        var needed = Assert.Single(await Required(scratch, Source(table)));
        await scratch.AdminAsync(needed.FixSql!);

        Assert.Empty(await Required(scratch, Source(table)));
        await AssertChangesFlow(scratch, table);
        // Other columns than captured are refused again, with a script that captures them.
        var notes = Assert.Single(await Required(scratch, Source(table, "id", "sf_id", "notes")));
        await scratch.AdminAsync(notes.FixSql!);
        Assert.Empty(await Required(scratch, Source(table, "id", "sf_id", "notes")));
        // Back again: the older capture still has phone, but the newest is the one read from here on.
        Assert.Single(await Required(scratch, Source(table)));
    }

    [Fact]
    public async Task ATableThatCannotBeCapturedWell_IsRefused_WithTheReason() {
        await using var scratch = await SqlServerWritebackScratch.CreateAsync();
        var full = await scratch.TableAsync();
        var computed = await scratch.TableAsync("id int NOT NULL PRIMARY KEY, sf_id varchar(18), phone AS CAST(id AS varchar(10))");
        var columnstore = await scratch.TableAsync("id int NOT NULL, sf_id varchar(18), phone nvarchar(40), INDEX cci CLUSTERED COLUMNSTORE");
        await scratch.AdminAsync("EXEC sys.sp_cdc_enable_db");
        await scratch.AdminAsync($"EXEC sys.sp_cdc_enable_table 'dbo', '{full.Table}', @role_name = NULL, @capture_instance = 'one'");
        await scratch.AdminAsync($"EXEC sys.sp_cdc_enable_table 'dbo', '{full.Table}', @role_name = NULL, @capture_instance = 'two'");

        Assert.Contains("one, two", Assert.Single(await Required(scratch, Source(full))).Message);
        Assert.Contains("computed", Assert.Single(await Required(scratch, Source(computed))).Message);
        Assert.Contains("columnstore", Assert.Single(await Required(scratch, Source(columnstore))).Message);
    }

    private static async Task<IReadOnlyList<WritebackPrerequisite>> Required(SqlServerWritebackScratch scratch, WritebackSource source) =>
        (await scratch.Writeback.CheckPrerequisitesAsync(scratch.Endpoints, [source], Ct))
        .Where(p => p.Kind is WritebackPrerequisiteKind.Required).ToList();

    private static async Task AssertChangesFlow(SqlServerWritebackScratch scratch, WritebackTable table) {
        var sources = new[] { Source(table) };
        await scratch.Writeback.ArmAsync(scratch.Endpoints, sources, Ct);
        await scratch.Writeback.CreateTaggedRepository(scratch.ConnectionString)
            .Upsert(table.ToString(), "id", new Dictionary<string, object> { ["id"] = 1, ["phone"] = "ours" }, Ct);
        await scratch.ExecuteAsync($"UPDATE {table} SET phone = 'theirs' WHERE id = 1");

        await using var stream = await scratch.Writeback.OpenStreamAsync(scratch.Endpoints, sources, Ct);
        await using var changes = stream.ReadAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.Equal("theirs", Assert.Single((await NextAsync(changes)).Changes).NewValues["phone"]);
    }

    #endregion

    #region Health

    [Fact]
    public async Task WhileCapturing_ThereIsNoWarning_AndAStoppedJobRefusesASaveOnceItIsNoticed() {
        await using var scratch = await SqlServerWritebackScratch.CreateAsync();
        var table = await scratch.TableAsync();
        await scratch.Writeback.ArmAsync(scratch.Endpoints, [Source(table)], Ct);
        Assert.Null((await scratch.Writeback.GetLagAsync(scratch.Endpoints, Ct))!.Warning);

        // The job refuses to stop while it is still starting.
        await scratch.ExecuteAsync($"INSERT INTO {table} (id) VALUES (1)");
        await WaitUntilCapturedAsync(scratch, 1);
        await scratch.AdminAsync("EXEC sys.sp_cdc_stop_job N'capture'");
        await Task.Delay(TimeSpan.FromSeconds(75), Ct);

        var stopped = Assert.Single(await scratch.Writeback.CheckPrerequisitesAsync(scratch.Endpoints, [Source(table)], Ct),
            p => p.Kind is not WritebackPrerequisiteKind.Notice);
        Assert.Equal(WritebackPrerequisiteKind.RequiredToSave, stopped.Kind);
        Assert.Contains("sp_cdc_start_job", stopped.FixSql);
    }

    #endregion
}
