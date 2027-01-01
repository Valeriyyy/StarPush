using Dapper;
using Database.Writeback;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Database.Repositories;

/// <summary>
/// Keeps the Writeback Position in the App Database, on the Target Connection row, and each Two-way Target
/// Table's start in <c>salesforce.writeback_table_starts</c> (migration 010), with whether this
/// application turned the database's change capture on (migration 011).
/// </summary>
public sealed class WritebackPositionRepository : IWritebackPositionStore {
    private readonly string _connectionString;

    public WritebackPositionRepository(IConfiguration configuration)
        : this(configuration.GetConnectionString("appDatabase")
               ?? throw new InvalidOperationException("Db connection string is not configured.")) { }

    public WritebackPositionRepository(string connectionString) => _connectionString = connectionString;

    public async Task<StoredWritebackPosition?> GetAsync(CancellationToken cancellationToken = default) {
        await using var connection = new NpgsqlConnection(_connectionString);
        var row = await connection.QuerySingleOrDefaultAsync<(string? Position, DateTime? At)>(new CommandDefinition(
            "SELECT writeback_position, writeback_position_at FROM salesforce.target_connection LIMIT 1",
            cancellationToken: cancellationToken)).ConfigureAwait(false);
        return row.Position is null
            ? null
            : new StoredWritebackPosition(new WritebackPosition(row.Position), DateTime.SpecifyKind(row.At ?? DateTime.UnixEpoch, DateTimeKind.Utc));
    }

    public async Task SaveAsync(WritebackPosition position, DateTime at, CancellationToken cancellationToken = default) {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE salesforce.target_connection SET writeback_position = @Position, writeback_position_at = @At",
            new { Position = position.Value, At = DateTime.SpecifyKind(at, DateTimeKind.Utc) },
            cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, WritebackPosition>> GetTableStartsAsync(CancellationToken cancellationToken = default) {
        await using var connection = new NpgsqlConnection(_connectionString);
        var rows = await connection.QueryAsync<(string Table, string Start)>(new CommandDefinition(
            "SELECT table_name, start_position FROM salesforce.writeback_table_starts",
            cancellationToken: cancellationToken)).ConfigureAwait(false);
        return rows.ToDictionary(r => r.Table, r => new WritebackPosition(r.Start), StringComparer.OrdinalIgnoreCase);
    }

    public async Task SetTableStartsAsync(IReadOnlyDictionary<string, WritebackPosition> starts,
        CancellationToken cancellationToken = default) {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(new CommandDefinition("DELETE FROM salesforce.writeback_table_starts",
            transaction: transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
        foreach (var (table, start) in starts) {
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO salesforce.writeback_table_starts (table_name, start_position) VALUES (@Table, @Start)",
                new { Table = table, Start = start.Value }, transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default) {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.ExecuteAsync(new CommandDefinition(@"
            UPDATE salesforce.target_connection SET writeback_position = NULL, writeback_position_at = NULL;
            DELETE FROM salesforce.writeback_table_starts;", cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task<bool> GetEnabledCaptureAsync(CancellationToken cancellationToken = default) {
        await using var connection = new NpgsqlConnection(_connectionString);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT writeback_enabled_capture FROM salesforce.target_connection LIMIT 1",
            cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task SetEnabledCaptureAsync(bool enabled, CancellationToken cancellationToken = default) {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE salesforce.target_connection SET writeback_enabled_capture = @Enabled",
            new { Enabled = enabled }, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }
}
