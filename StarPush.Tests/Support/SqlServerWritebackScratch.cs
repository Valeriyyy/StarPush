using Dapper;
using Database.Writeback;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

namespace StarPush.Tests.Support;

/// <summary>A database of its own for each test, since SQL Server CDC is turned on and off for a whole database.</summary>
internal sealed class SqlServerWritebackScratch : IAsyncDisposable {
    private readonly string _adminConnectionString;
    private readonly List<string> _logins = [];

    /// <summary>The login that writes rows and sets the database up; sa unless a test asks for a lesser one.</summary>
    public string ConnectionString { get; private set; }
    public string ReplicationConnectionString { get; }
    public InMemoryWritebackPositions Positions { get; } = new();
    public SqlServerWriteback Writeback { get; }
    public WritebackEndpoints Endpoints => new(ConnectionString, ReplicationConnectionString);
    public string Database { get; }

    private SqlServerWritebackScratch(string admin, string replication, string database) {
        _adminConnectionString = admin;
        ConnectionString = admin;
        ReplicationConnectionString = replication;
        Database = database;
        Writeback = new SqlServerWriteback(NullLoggerFactory.Instance, Positions);
    }

    public static async Task<SqlServerWritebackScratch> CreateAsync() {
        var server = Environment.GetEnvironmentVariable(SqlServerWritebackTests.Variable);
        var reader = Environment.GetEnvironmentVariable(SqlServerWritebackTests.ReplicationVariable);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(reader),
            $"Set {SqlServerWritebackTests.Variable} (a sysadmin) and {SqlServerWritebackTests.ReplicationVariable} to run this test.");

        await using (var connection = new SqlConnection(server)) {
            Assert.SkipWhen(await connection.ExecuteScalarAsync<int>("SELECT IS_SRVROLEMEMBER('sysadmin')") != 1,
                $"{SqlServerWritebackTests.Variable} has to be a sysadmin: each test makes a database.");
            Assert.SkipWhen(await new SqlServerWriteback(NullLoggerFactory.Instance, new InMemoryWritebackPositions())
                    .GetUnavailableReasonAsync(server!) is not null, "This SQL Server cannot do Two-way.");
        }

        var database = $"wb_test_{Guid.NewGuid():N}"[..24];
        var login = new SqlConnectionStringBuilder(reader);
        var admin = new SqlConnectionStringBuilder(server) { InitialCatalog = database, Pooling = false };
        var replication = new SqlConnectionStringBuilder(admin.ConnectionString) { UserID = login.UserID, Password = login.Password };
        await using (var connection = new SqlConnection(server)) {
            await connection.ExecuteAsync($"CREATE DATABASE [{database}]");
        }
        var scratch = new SqlServerWritebackScratch(admin.ConnectionString, replication.ConnectionString, database);
        await scratch.ExecuteAsync($"CREATE USER [{login.UserID}] FOR LOGIN [{login.UserID}]");
        return scratch;
    }

    /// <summary>From here on, writes with a new login that is no sysadmin.</summary>
    public async Task UseLoginAsync(bool owner) {
        const string password = "Scratch!Passw0rd";
        var login = $"wb_login_{Guid.NewGuid():N}"[..24];
        _logins.Add(login);
        await AdminAsync($"CREATE LOGIN [{login}] WITH PASSWORD = '{password}'; CREATE USER [{login}] FOR LOGIN [{login}];");
        await AdminAsync(owner
            ? $"ALTER ROLE db_owner ADD MEMBER [{login}]"
            : $"GRANT SELECT, INSERT, UPDATE, DELETE ON SCHEMA::dbo TO [{login}]");
        ConnectionString = new SqlConnectionStringBuilder(_adminConnectionString) { UserID = login, Password = password }.ConnectionString;
    }

    public async Task<WritebackTable> TableAsync(
        string columns = "id int NOT NULL PRIMARY KEY, sf_id varchar(18) NULL, phone nvarchar(40) NULL, notes nvarchar(max) NULL") {
        var name = $"t_{Guid.NewGuid():N}"[..20];
        await AdminAsync($"CREATE TABLE dbo.{name} ({columns})");
        return new WritebackTable("dbo", name);
    }

    public Task ExecuteAsync(string sql) => RunAsync(ConnectionString, sql);

    public Task AdminAsync(string sql) => RunAsync(_adminConnectionString, sql);

    private static async Task RunAsync(string connectionString, string sql) {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        // A script for a DBA is split into batches as their tools would.
        foreach (var batch in System.Text.RegularExpressions.Regex.Split(sql, @"^GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline)) {
            if (!string.IsNullOrWhiteSpace(batch)) {
                await connection.ExecuteAsync(batch, commandTimeout: 120);
            }
        }
    }

    public async Task<T?> ScalarAsync<T>(string sql) {
        await using var connection = new SqlConnection(_adminConnectionString);
        return await connection.ExecuteScalarAsync<T>(sql);
    }

    public Task<IReadOnlyList<string>> CapturesAsync() => ListAsync("SELECT capture_instance FROM cdc.change_tables ORDER BY create_date");

    private async Task<IReadOnlyList<string>> ListAsync(string sql) {
        await using var connection = new SqlConnection(_adminConnectionString);
        return (await connection.QueryAsync<string>(sql)).ToList();
    }

    /// <summary>For the whole database, whoever turned it on.</summary>
    public async Task TurnCaptureOffAsync() {
        await using var connection = new SqlConnection(new SqlConnectionStringBuilder(_adminConnectionString) { InitialCatalog = "master" }.ConnectionString);
        // Turning SQL Server CDC off first removes its Agent jobs, which dropping the database would leave behind.
        for (var attempt = 1; await connection.ExecuteScalarAsync<bool>($"SELECT is_cdc_enabled FROM sys.databases WHERE name = '{Database}'"); attempt++) {
            try {
                await connection.ExecuteAsync($"EXEC [{Database}].sys.sp_cdc_stop_job N'capture'");
            } catch (SqlException) {
                // Not running, or not made yet.
            }
            try {
                await connection.ExecuteAsync($"EXEC [{Database}].sys.sp_cdc_disable_db", commandTimeout: 120);
            } catch (SqlException) when (attempt < 10) {
                await Task.Delay(1000);
            }
        }
    }

    public async ValueTask DisposeAsync() {
        await TurnCaptureOffAsync();
        await using var connection = new SqlConnection(new SqlConnectionStringBuilder(_adminConnectionString) { InitialCatalog = "master" }.ConnectionString);
        await connection.ExecuteAsync($"""
            ALTER DATABASE [{Database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
            DROP DATABASE [{Database}];
            """, commandTimeout: 120);
        foreach (var login in _logins) {
            await connection.ExecuteAsync($"DROP LOGIN [{login}]");
        }
    }
}
