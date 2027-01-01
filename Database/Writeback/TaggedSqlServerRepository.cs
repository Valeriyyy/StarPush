using Dapper;
using Database.Repositories;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Database.Writeback;

/// <summary>
/// A SQL Server repository whose every write also adds and removes a marker row in the same transaction, so Writeback
/// skips it (ADR 0009).
/// </summary>
/// <remarks>
/// The marker is captured under the same commit as the write, which is how the change stream knows it. With
/// <c>XACT_ABORT</c> on, a marker that cannot be written (the table is gone, a permission was revoked) rolls the whole
/// batch back before the write runs: an untagged write would be echoed back to Salesforce. Only the write itself is
/// counted in the rows affected.
/// </remarks>
public sealed class TaggedSqlServerRepository : SqlServerRepository {
    public TaggedSqlServerRepository(ILogger<RepositoryBase> logger, string connectionString, bool debugQuery)
        : base(logger, connectionString, debugQuery) { }

    protected override async Task<int> WriteAsync(string sql, object parameters, CancellationToken cancellationToken = default) {
        var tagged = $"""
            SET XACT_ABORT, NOCOUNT ON;
            DECLARE @starpush_marker uniqueidentifier = NEWID();
            BEGIN TRANSACTION;
            INSERT INTO {SqlServerWriteback.TagTable} (id) VALUES (@starpush_marker);
            DELETE FROM {SqlServerWriteback.TagTable} WHERE id = @starpush_marker;
            SET NOCOUNT OFF;
            {sql.TrimEnd().TrimEnd(';')};
            SET NOCOUNT ON;
            COMMIT TRANSACTION;
            """;
        await using var connection = new SqlConnection(_connectionString);
        return await connection.ExecuteAsync(new CommandDefinition(tagged, parameters, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }
}
