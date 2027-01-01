using Dapper;
using Database.Models;
using Database.Repositories.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Database.Repositories;

/// <summary>
/// Dapper-backed store for the single Target Connection. Always talks to the App Database
/// (ConnectionStrings:appDatabase), like the other metadata repositories — this row describes the target
/// database; it does not live in it.
/// </summary>
public class TargetConnectionRepository : ITargetConnectionRepository {
    private readonly ILogger<TargetConnectionRepository> _logger;
    private readonly string _connectionString;
    private readonly bool _debugQuery;

    /// <summary>
    /// The columns of a Target Connection, aliased to the row type. Kept in one place because an alias that
    /// does not match a property leaves it silently null, which for a credential means an opaque connection
    /// failure rather than a visible mistake.
    /// </summary>
    private const string ConnectionColumns = @"
                id AS Id,
                engine AS Engine,
                host AS Host,
                port AS Port,
                database_name AS DatabaseName,
                username AS Username,
                password_encrypted AS PasswordEncrypted,
                file_path AS FilePath,
                options::text AS Options,
                connection_state AS ConnectionState,
                last_connected_at AS LastConnectedAt,
                last_error AS LastError,
                last_error_raw AS LastErrorRaw,
                last_error_at AS LastErrorAt,
                replication_username AS ReplicationUsername,
                replication_password_encrypted AS ReplicationPasswordEncrypted,
                replication_state AS ReplicationState,
                replication_last_proved_at AS ReplicationLastProvedAt,
                replication_last_error AS ReplicationLastError,
                replication_last_error_at AS ReplicationLastErrorAt,
                writeback_armed_at AS WritebackArmedAt,
                date_created AS DateCreated,
                date_updated AS DateUpdated";

    public TargetConnectionRepository(ILogger<TargetConnectionRepository> logger, IConfiguration configuration) {
        _logger = logger;
        _debugQuery = configuration.GetValue<bool>("DebugQuery");
        _connectionString = configuration.GetConnectionString("appDatabase")
            ?? throw new InvalidOperationException("Db connection string is not configured.");
    }

    public async Task<TargetConnection?> GetAsync(CancellationToken cancellationToken = default) {
        var sql = $"SELECT {ConnectionColumns} FROM salesforce.target_connection LIMIT 1";
        LogQuery("SELECT", sql);

        await using var connection = new NpgsqlConnection(_connectionString);
        return await connection.QuerySingleOrDefaultAsync<TargetConnection>(
            new CommandDefinition(sql, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    // ON CONFLICT on is_singleton rather than on id: the caller creating a connection has no id to supply,
    // and the unique constraint is what makes "the one row" a fact rather than an assumption.
    private const string UpsertSql = $@"
            INSERT INTO salesforce.target_connection (
                is_singleton, engine, host, port, database_name, username, password_encrypted, file_path,
                options, connection_state)
            VALUES (
                true, @Engine, @Host, @Port, @DatabaseName, @Username, @PasswordEncrypted, @FilePath,
                @Options::jsonb, 'Incomplete')
            ON CONFLICT (is_singleton) DO UPDATE SET
                engine = EXCLUDED.engine,
                host = EXCLUDED.host,
                port = EXCLUDED.port,
                database_name = EXCLUDED.database_name,
                username = EXCLUDED.username,
                password_encrypted = EXCLUDED.password_encrypted,
                file_path = EXCLUDED.file_path,
                options = EXCLUDED.options,
                -- Changed details say nothing about whether they work, so the connection goes back to
                -- Incomplete and the previous outcome is cleared rather than left to look current.
                connection_state = 'Incomplete',
                last_connected_at = NULL,
                last_error = NULL,
                last_error_raw = NULL,
                last_error_at = NULL,
                date_updated = now()
            RETURNING {ConnectionColumns}";

    private static object UpsertParameters(TargetConnection targetConnection) => new {
        Engine = targetConnection.Engine.ToString(),
        targetConnection.Host,
        targetConnection.Port,
        targetConnection.DatabaseName,
        targetConnection.Username,
        targetConnection.PasswordEncrypted,
        targetConnection.FilePath,
        targetConnection.Options
    };

    /// <inheritdoc />
    public async Task<TargetConnection> UpsertAsync(TargetConnection targetConnection, CancellationToken cancellationToken = default) {
        LogQuery("UPSERT", UpsertSql);

        await using var connection = new NpgsqlConnection(_connectionString);
        return await connection.QuerySingleAsync<TargetConnection>(new CommandDefinition(UpsertSql,
            UpsertParameters(targetConnection), cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<TargetConnection?> UpsertUnlessBoundAsync(TargetConnection targetConnection,
        CancellationToken cancellationToken = default) {
        // SHARE mode blocks inserts into cdc_schemas until this commits, so the count cannot go stale between
        // reading it and writing the new identity.
        const string lockBindings = "LOCK TABLE salesforce.cdc_schemas IN SHARE MODE";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await connection.ExecuteAsync(new CommandDefinition(lockBindings, transaction: transaction,
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        var counts = await connection.QuerySingleAsync<BindingCounts>(new CommandDefinition(CountBindingsSql,
            transaction: transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
        if (counts.Bindings > 0) {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        LogQuery("UPSERT", UpsertSql);
        var saved = await connection.QuerySingleAsync<TargetConnection>(new CommandDefinition(UpsertSql,
            UpsertParameters(targetConnection), transaction: transaction, cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return saved;
    }

    private const string RecordSuccessSql = @"
            UPDATE salesforce.target_connection SET
                connection_state = 'Connected',
                last_connected_at = @At,
                last_error = NULL,
                last_error_raw = NULL,
                last_error_at = NULL,
                date_updated = now()";

    public async Task RecordSuccessAsync(DateTime at, CancellationToken cancellationToken = default) {
        LogQuery("UPDATE", RecordSuccessSql);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.ExecuteAsync(new CommandDefinition(RecordSuccessSql, new { At = at }, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    public Task RecordFailureAsync(string error, string? rawResponse, DateTime at, CancellationToken cancellationToken = default) =>
        // last_connected_at survives a failure on purpose: "worked until 04:12, then this" is the useful
        // report, and clearing it would erase the only evidence the connection ever worked.
        RecordOutcomeAsync(nameof(ConnectionState.Failed), error, rawResponse, at, cancellationToken);

    public Task RecordIncompleteAsync(string error, string? rawResponse, DateTime at, CancellationToken cancellationToken = default) =>
        RecordOutcomeAsync(nameof(ConnectionState.Incomplete), error, rawResponse, at, cancellationToken);

    private async Task RecordOutcomeAsync(string state, string error, string? rawResponse, DateTime at,
        CancellationToken cancellationToken) {
        const string sql = @"
            UPDATE salesforce.target_connection SET
                connection_state = @State,
                last_error = @Error,
                last_error_raw = @RawResponse,
                last_error_at = @At,
                date_updated = now()";

        LogQuery("UPDATE", sql);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.ExecuteAsync(new CommandDefinition(sql,
            new { State = state, Error = error, RawResponse = rawResponse, At = at },
            cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    private const string CountBindingsSql = @"
            SELECT
                (SELECT count(*) FROM salesforce.cdc_schemas) AS Bindings,
                (SELECT count(*) FROM salesforce.mapped_fields) AS FieldMappings";

    public async Task<BindingCounts> CountBindingsAsync(CancellationToken cancellationToken = default) {
        LogQuery("SELECT", CountBindingsSql);

        await using var connection = new NpgsqlConnection(_connectionString);
        return await connection.QuerySingleAsync<BindingCounts>(
            new CommandDefinition(CountBindingsSql, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task<(TargetConnection Connection, BindingCounts Destroyed)> RepointAsync(
        TargetConnection targetConnection, DateTime provedAt, CancellationToken cancellationToken = default) {
        // Deleted in dependency order rather than leaning on ON DELETE CASCADE, so the statements read as the
        // list of what a repoint destroys. Channel Members are not touched: their cdc_schema_id is
        // ON DELETE SET NULL, which is exactly the outcome wanted.
        // The Replication Credential, the armed flag and the stored Writeback Position belong to the old database too: Writeback was taken
        // down there before this was called, and a credential for it proves nothing about the new one.
        const string destroy = @"
            DELETE FROM salesforce.inbound_failures;
            DELETE FROM salesforce.mapped_fields;
            DELETE FROM salesforce.cdc_schemas;
            UPDATE salesforce.target_connection SET
                replication_username = NULL,
                replication_password_encrypted = NULL,
                replication_state = 'Incomplete',
                replication_last_proved_at = NULL,
                replication_last_error = NULL,
                replication_last_error_at = NULL,
                writeback_armed_at = NULL,
                writeback_position = NULL,
                writeback_position_at = NULL,
                writeback_enabled_capture = false;
            DELETE FROM salesforce.writeback_table_starts;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var counts = await connection.QuerySingleAsync<BindingCounts>(new CommandDefinition(CountBindingsSql,
            transaction: transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);

        LogQuery("DELETE", destroy);
        await connection.ExecuteAsync(new CommandDefinition(destroy, transaction: transaction,
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        LogQuery("UPSERT", UpsertSql);
        var saved = await connection.QuerySingleAsync<TargetConnection>(new CommandDefinition(UpsertSql,
            UpsertParameters(targetConnection), transaction: transaction, cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        // Proved before this was called, so it is Connected from the moment it exists.
        await connection.ExecuteAsync(new CommandDefinition(RecordSuccessSql, new { At = provedAt },
            transaction: transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
        saved.ConnectionState = ConnectionState.Connected;
        saved.LastConnectedAt = provedAt;

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogWarning(
            "Repointed the Target Connection to {Engine} {Address}. Destroyed {Bindings} Binding(s) and {Mappings} Field Mapping(s).",
            saved.Engine, saved.Host ?? saved.FilePath, counts.Bindings, counts.FieldMappings);

        return (saved, counts);
    }

    public async Task SetReplicationCredentialAsync(string username, string passwordEncrypted,
        CancellationToken cancellationToken = default) {
        const string sql = @"
            UPDATE salesforce.target_connection SET
                replication_username = @Username,
                replication_password_encrypted = @PasswordEncrypted,
                replication_state = 'Incomplete',
                replication_last_proved_at = NULL,
                replication_last_error = NULL,
                replication_last_error_at = NULL,
                date_updated = now()";
        LogQuery("UPDATE", sql);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.ExecuteAsync(new CommandDefinition(sql,
            new { Username = username, PasswordEncrypted = passwordEncrypted }, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    public async Task ClearReplicationCredentialAsync(CancellationToken cancellationToken = default) {
        const string sql = @"
            UPDATE salesforce.target_connection SET
                replication_username = NULL,
                replication_password_encrypted = NULL,
                replication_state = 'Incomplete',
                replication_last_proved_at = NULL,
                replication_last_error = NULL,
                replication_last_error_at = NULL,
                date_updated = now()";
        LogQuery("UPDATE", sql);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.ExecuteAsync(new CommandDefinition(sql, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task RecordReplicationOutcomeAsync(ConnectionState state, string? error, DateTime at,
        CancellationToken cancellationToken = default) {
        // As with the connection itself, the last time it was proved survives a failure.
        const string sql = @"
            UPDATE salesforce.target_connection SET
                replication_state = @State,
                replication_last_proved_at = CASE WHEN @State = 'Connected' THEN @At ELSE replication_last_proved_at END,
                replication_last_error = @Error,
                replication_last_error_at = CASE WHEN @Error IS NULL THEN NULL ELSE @At END,
                date_updated = now()";
        LogQuery("UPDATE", sql);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.ExecuteAsync(new CommandDefinition(sql,
            new { State = state.ToString(), Error = error, At = at }, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    public async Task SetWritebackArmedAsync(DateTime? at, CancellationToken cancellationToken = default) {
        const string sql = "UPDATE salesforce.target_connection SET writeback_armed_at = @At";
        LogQuery("UPDATE", sql);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.ExecuteAsync(new CommandDefinition(sql, new { At = at }, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    private void LogQuery(string operation, string sql) {
        if (_debugQuery) {
            _logger.LogDebug("TargetConnection {Operation}: {Sql}", operation, sql);
        }
    }
}
