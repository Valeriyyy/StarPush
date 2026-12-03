using Dapper;
using Database.Writeback;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace StarPush.Tests.Support;

internal sealed class PostgresWritebackScratch : IAsyncDisposable {
    public required string ConnectionString { get; init; }
    public required WritebackTable Table { get; init; }
    public required PostgresWriteback Writeback { get; init; }
    public WritebackEndpoints Endpoints => new(ConnectionString, ConnectionString);
    public string QualifiedName => $"{Schema}.{Table.Table}";

    /// <summary>
    /// A schema of their own, so the tables these tests create and drop never race other tests that list
    /// <c>public</c> against the same database.
    /// </summary>
    public const string Schema = "writeback_test";

    public static async Task<PostgresWritebackScratch> CreateAsync() {
        var connectionString = Environment.GetEnvironmentVariable(PostgresWritebackTests.Variable);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(connectionString), $"Set {PostgresWritebackTests.Variable} to a Postgres connection string to run this test.");

        await using var connection = new NpgsqlConnection(connectionString);
        var (version, walLevel) = await connection.QuerySingleAsync<(int, string)>(
            "SELECT current_setting('server_version_num')::int, current_setting('wal_level')");
        Assert.SkipWhen(version < 160000 || walLevel != "logical",
            $"Writeback needs Postgres 16+ with wal_level = logical; {PostgresWritebackTests.Variable} has version {version} and wal_level '{walLevel}'.");

        var table = new WritebackTable(Schema, $"writeback_test_{Guid.NewGuid():N}"[..30]);
        await connection.ExecuteAsync($"CREATE SCHEMA IF NOT EXISTS {Schema}");
        await connection.ExecuteAsync(
            $"CREATE TABLE {Schema}.{table.Table} (id int PRIMARY KEY, sf_id varchar(18) UNIQUE, phone varchar(40))");

        return new PostgresWritebackScratch {
            ConnectionString = connectionString!,
            Table = table,
            Writeback = new PostgresWriteback(NullLoggerFactory.Instance)
        };
    }

    public async Task ExecuteAsync(string sql) {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.ExecuteAsync(sql);
    }

    public async ValueTask DisposeAsync() {
        await Writeback.DisarmAsync(Endpoints);
        await ExecuteAsync($"DROP TABLE IF EXISTS {QualifiedName}");
    }
}
