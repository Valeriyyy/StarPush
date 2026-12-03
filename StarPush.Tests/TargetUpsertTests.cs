using Database.Models;
using StarPush.Tests.Support;

namespace StarPush.Tests;

/// <summary>
/// The upsert every CREATE is written with, against each engine's real database.
/// </summary>
/// <remarks>
/// Delivery is at-least-once (ADR 0005), so a CREATE can arrive twice and must leave one row. SQLite runs
/// unconditionally against a temporary file. The other engines read the same environment variables as the
/// <c>*MetadataRepositoryTests</c> classes and skip when theirs is unset.
/// </remarks>
[Collection(PostgresTargetDatabase.Name)]
public class TargetUpsertTests {
    public static TheoryData<TargetDatabaseEngine> Engines => [
        TargetDatabaseEngine.Postgres, TargetDatabaseEngine.SqlServer, TargetDatabaseEngine.MySql, TargetDatabaseEngine.Sqlite
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task UpsertingTheSameRecordTwice_LeavesOneRowHoldingTheSecondValues(TargetDatabaseEngine engine) {
        await using var target = await ScratchTable.CreateAsync(engine);

        await target.Repository.Upsert(target.Table, "sf_id",
            new Dictionary<string, object> { ["sf_id"] = "001A", ["phone"] = "555-0100", ["name"] = "First" }, Ct);
        await target.Repository.Upsert(target.Table, "sf_id",
            new Dictionary<string, object> { ["sf_id"] = "001A", ["phone"] = "555-0199", ["name"] = "Second" }, Ct);

        var rows = await target.RowsAsync();
        var row = Assert.Single(rows);
        Assert.Equal(("001A", "555-0199", "Second"), row);
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task UpsertingARecordWithNothingButItsKey_Twice_LeavesOneRow(TargetDatabaseEngine engine) {
        await using var target = await ScratchTable.CreateAsync(engine);

        await target.Repository.Upsert(target.Table, "sf_id", new Dictionary<string, object> { ["sf_id"] = "001A" }, Ct);
        await target.Repository.Upsert(target.Table, "sf_id", new Dictionary<string, object> { ["sf_id"] = "001A" }, Ct);

        Assert.Single(await target.RowsAsync());
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task UpsertingDifferentRecords_AddsARowForEach(TargetDatabaseEngine engine) {
        await using var target = await ScratchTable.CreateAsync(engine);

        await target.Repository.Upsert(target.Table, "sf_id",
            new Dictionary<string, object> { ["sf_id"] = "001A", ["phone"] = "555-0100", ["name"] = "A" }, Ct);
        await target.Repository.Upsert(target.Table, "sf_id",
            new Dictionary<string, object> { ["sf_id"] = "001B", ["phone"] = "555-0200", ["name"] = "B" }, Ct);

        Assert.Equal(["001A", "001B"], (await target.RowsAsync()).Select(r => r.SfId));
    }
}
