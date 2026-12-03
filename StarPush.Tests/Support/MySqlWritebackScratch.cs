using Dapper;
using Database.Writeback;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;

namespace StarPush.Tests.Support;

internal sealed class MySqlWritebackScratch : IAsyncDisposable {
    public required string ConnectionString { get; init; }
    public required string ReplicationConnectionString { get; init; }
    public required InMemoryWritebackPositions Positions { get; init; }
    public required MySqlWriteback Writeback { get; init; }
    public required string Database { get; init; }
    public List<string> Tables { get; } = [];
    public WritebackEndpoints Endpoints => new(ConnectionString, ReplicationConnectionString);

    public static async Task<MySqlWritebackScratch> CreateAsync() {
        var connectionString = Environment.GetEnvironmentVariable(MySqlWritebackTests.Variable);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(connectionString), $"Set {MySqlWritebackTests.Variable} to a MySQL connection string to run this test.");

        await using var connection = new MySqlConnection(connectionString);
        var server = await connection.QuerySingleAsync<(string Version, string GtidMode, string RowMetadata)>(
            "SELECT VERSION(), @@GLOBAL.gtid_mode, @@GLOBAL.binlog_row_metadata");
        Assert.SkipWhen(MySqlWriteback.Unavailable(server.Version) is not null || server.GtidMode != "ON" || server.RowMetadata != "FULL",
            $"Writeback needs MySQL 8.4+ with gtid_mode = ON and binlog_row_metadata = FULL; {MySqlWritebackTests.Variable} has {server.Version}, gtid_mode {server.GtidMode}, binlog_row_metadata {server.RowMetadata}.");

        var replication = new MySqlConnectionStringBuilder(connectionString);
        if (Environment.GetEnvironmentVariable(MySqlWritebackTests.ReplicationVariable) is { Length: > 0 } credential) {
            var login = new MySqlConnectionStringBuilder(credential);
            replication.UserID = login.UserID;
            replication.Password = login.Password;
        }

        var positions = new InMemoryWritebackPositions();
        return new MySqlWritebackScratch {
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
