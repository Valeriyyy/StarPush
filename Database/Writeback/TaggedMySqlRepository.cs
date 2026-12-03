using Database.Repositories;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using System.Collections.Concurrent;

namespace Database.Writeback;

/// <summary>
/// A MySQL repository whose every write carries this application's GTID tag, so Writeback skips it (ADR 0008).
/// </summary>
/// <remarks>
/// <c>gtid_next = 'AUTOMATIC:starpush'</c> lasts for the session, but a pooled connection is reset when it is
/// returned, which puts it back to plain <c>AUTOMATIC</c>. So it is set every time a connection is handed out. If it
/// cannot be set (the privilege was revoked, GTID mode turned off), opening the connection fails and so does the
/// write: an untagged write would be echoed back to Salesforce. Unlike a Postgres origin, any number of sessions may
/// carry the tag, so connections are pooled as usual.
/// </remarks>
public sealed class TaggedMySqlRepository : MySqlRepository {
    private static readonly ConcurrentDictionary<string, MySqlDataSource> DataSources = new(StringComparer.Ordinal);

    public TaggedMySqlRepository(ILogger<RepositoryBase> logger, string connectionString, bool debugQuery)
        : base(logger, connectionString, debugQuery, DataSources.GetOrAdd(connectionString, Build)) { }

    private static MySqlDataSource Build(string connectionString) =>
        new MySqlDataSourceBuilder(connectionString)
            .UseConnectionOpenedCallback(async (context, cancellationToken) => {
                await using var command = new MySqlCommand(MySqlWriteback.SetTagSql, context.Connection);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            })
            .Build();
}
