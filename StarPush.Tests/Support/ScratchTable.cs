using Dapper;
using Database.Models;
using Database.Repositories;
using Database.Repositories.Interfaces;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;
using Npgsql;
using System.Data.Common;

namespace StarPush.Tests.Support;

/// <summary>A throwaway table with a unique Key Mapping column, dropped afterwards.</summary>
internal sealed class ScratchTable : IAsyncDisposable {
    private readonly Func<DbConnection> _connect;
    private readonly string? _sqliteFile;

    public IRepository Repository { get; }
    public string Table { get; }

    private ScratchTable(IRepository repository, string table, Func<DbConnection> connect, string? sqliteFile) {
        Repository = repository;
        Table = table;
        _connect = connect;
        _sqliteFile = sqliteFile;
    }

    public static async Task<ScratchTable> CreateAsync(TargetDatabaseEngine engine) {
        var name = $"upsert_test_{Guid.NewGuid():N}"[..28];
        var target = engine switch {
            TargetDatabaseEngine.Postgres => Server("STARPUSH_TEST_TARGET_DATABASE", engine, name,
                cs => new PostgresRepository(NullLogger<RepositoryBase>.Instance, cs, false), cs => new NpgsqlConnection(cs)),
            TargetDatabaseEngine.SqlServer => Server("STARPUSH_TEST_SQLSERVER_TARGET_DATABASE", engine, name,
                cs => new SqlServerRepository(NullLogger<SqlServerRepository>.Instance, cs, false), cs => new SqlConnection(cs)),
            TargetDatabaseEngine.MySql => Server("STARPUSH_TEST_MYSQL_TARGET_DATABASE", engine, name,
                cs => new MySqlRepository(NullLogger<MySqlRepository>.Instance, cs, false), cs => new MySqlConnection(cs)),
            _ => Sqlite(name)
        };

        await using var connection = target._connect();
        await connection.ExecuteAsync(
            $"CREATE TABLE {target.Table} (sf_id varchar(18) NOT NULL UNIQUE, phone varchar(40) NULL, name varchar(80) NULL)");
        return target;
    }

    private static ScratchTable Server(string variable, TargetDatabaseEngine engine, string table,
        Func<string, IRepository> repository, Func<string, DbConnection> connect) {
        var connectionString = Environment.GetEnvironmentVariable(variable);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(connectionString),
            $"Set {variable} to a {engine} connection string to run this test.");
        return new ScratchTable(repository(connectionString!), table, () => connect(connectionString!), null);
    }

    private static ScratchTable Sqlite(string table) {
        var file = Path.Combine(Path.GetTempPath(), $"{table}.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString();
        return new ScratchTable(new SqliteRepository(NullLogger<RepositoryBase>.Instance, connectionString, false),
            table, () => new SqliteConnection(connectionString), file);
    }

    public async Task<List<(string SfId, string? Phone, string? Name)>> RowsAsync() {
        await using var connection = _connect();
        var rows = await connection.QueryAsync<(string, string?, string?)>(
            $"SELECT sf_id, phone, name FROM {Table} ORDER BY sf_id");
        return rows.ToList();
    }

    public async ValueTask DisposeAsync() {
        if (_sqliteFile is not null) {
            File.Delete(_sqliteFile);
            return;
        }

        await using var connection = _connect();
        await connection.ExecuteAsync($"DROP TABLE {Table}");
    }
}
