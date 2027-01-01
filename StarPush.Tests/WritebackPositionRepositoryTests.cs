using Dapper;
using Database.Repositories;
using Database.Writeback;
using Npgsql;

namespace StarPush.Tests;

/// <summary>
/// The App Database store MySQL Writeback keeps its Writeback Position in (migration 010).
/// </summary>
/// <remarks>
/// Runs only when <c>STARPUSH_TEST_APP_DATABASE</c> holds a connection string, and overwrites the Writeback Position
/// and table starts there: point it at a throwaway App Database.
/// </remarks>
[Collection(AppDatabaseCollection.Name)]
public class WritebackPositionRepositoryTests {
    private const string Variable = "STARPUSH_TEST_APP_DATABASE";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<WritebackPositionRepository> Repository() {
        var connectionString = Environment.GetEnvironmentVariable(Variable);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(connectionString),
            $"Set {Variable} to a throwaway App Database to run this test. It overwrites the Writeback Position there.");

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.ExecuteAsync(
            "INSERT INTO salesforce.target_connection (engine) SELECT 'MySql' WHERE NOT EXISTS (SELECT 1 FROM salesforce.target_connection)");
        var repository = new WritebackPositionRepository(connectionString!);
        await repository.ClearAsync(Ct);
        return repository;
    }

    [Fact]
    public async Task APosition_IsKeptWithWhenItsChangeWasMade() {
        var repository = await Repository();
        Assert.Null(await repository.GetAsync(Ct));

        var at = new DateTime(2026, 12, 3, 10, 11, 12, DateTimeKind.Utc);
        await repository.SaveAsync(new WritebackPosition("binlog.000002:2104"), at, Ct);

        var stored = await repository.GetAsync(Ct);
        Assert.Equal(new StoredWritebackPosition(new WritebackPosition("binlog.000002:2104"), at), stored);
    }

    [Fact]
    public async Task TableStarts_AreReplacedAsAWhole_AndClearingForgetsEverything() {
        var repository = await Repository();
        await repository.SaveAsync(new WritebackPosition("binlog.000002:4"), DateTime.UtcNow, Ct);

        await repository.SetTableStartsAsync(new Dictionary<string, WritebackPosition> {
            ["db.account"] = new("binlog.000002:4"),
            ["db.contact"] = new("binlog.000002:900")
        }, Ct);
        await repository.SetTableStartsAsync(new Dictionary<string, WritebackPosition> {
            ["db.contact"] = new("binlog.000002:900")
        }, Ct);

        var starts = await repository.GetTableStartsAsync(Ct);
        Assert.Equal(new WritebackPosition("binlog.000002:900"), Assert.Single(starts).Value);
        Assert.True(starts.ContainsKey("DB.Contact"), "Table names compare as MySQL's do on most servers: without case.");

        await repository.ClearAsync(Ct);
        Assert.Null(await repository.GetAsync(Ct));
        Assert.Empty(await repository.GetTableStartsAsync(Ct));
    }

    [Fact]
    public async Task HavingTurnedCaptureOn_OutlivesThePosition_SinceItIsTurnedOffAfterwards() {
        var repository = await Repository();
        await repository.SetEnabledCaptureAsync(true, Ct);

        await repository.ClearAsync(Ct);

        Assert.True(await repository.GetEnabledCaptureAsync(Ct));
        await repository.SetEnabledCaptureAsync(false, Ct);
        Assert.False(await repository.GetEnabledCaptureAsync(Ct));
    }
}
