using Npgsql.Replication;
using Npgsql.Replication.PgOutput;
using Npgsql.Replication.PgOutput.Messages;
using NpgsqlTypes;
using System.Runtime.CompilerServices;

namespace Database.Writeback;

internal sealed class PostgresWritebackStream : IWritebackChangeStream {
    private readonly LogicalReplicationConnection _connection;

    public PostgresWritebackStream(LogicalReplicationConnection connection) => _connection = connection;

    public async IAsyncEnumerable<ChangeTransaction> ReadAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default) {
        var slot = new PgOutputReplicationSlot(PostgresWriteback.SlotName);
        var options = new PgOutputReplicationOptions(PostgresWriteback.PublicationName, PgOutputProtocolVersion.V1, binary: true);

        List<RowChange>? changes = null;
        var ours = false;

        await foreach (var message in _connection.StartReplication(slot, options, cancellationToken).ConfigureAwait(false)) {
            switch (message) {
                case BeginMessage:
                    changes = [];
                    ours = false;
                    break;

                case OriginMessage origin:
                    // This application's own write, tagged by its session: never sent back.
                    ours = origin.OriginName == PostgresWriteback.OriginName;
                    break;

                case InsertMessage insert:
                    changes?.Add(new RowChange {
                        Table = TableOf(insert.Relation),
                        Kind = RowChangeKind.Insert,
                        NewValues = (await ReadRow(insert.NewRow, insert.Relation, cancellationToken).ConfigureAwait(false)).Values
                    });
                    break;

                case FullUpdateMessage update: {
                    var before = await ReadRow(update.OldRow, update.Relation, cancellationToken).ConfigureAwait(false);
                    var after = await ReadRow(update.NewRow, update.Relation, cancellationToken).ConfigureAwait(false);
                    changes?.Add(new RowChange {
                        Table = TableOf(update.Relation), Kind = RowChangeKind.Update,
                        OldValues = before.Values, NewValues = after.Values, UnchangedColumns = after.Unchanged
                    });
                    break;
                }

                case IndexUpdateMessage update: {
                    // An update before REPLICA IDENTITY FULL took effect: no old row, so nothing can be ruled out.
                    await ReadRow(update.Key, update.Relation, cancellationToken).ConfigureAwait(false);
                    var after = await ReadRow(update.NewRow, update.Relation, cancellationToken).ConfigureAwait(false);
                    changes?.Add(new RowChange {
                        Table = TableOf(update.Relation), Kind = RowChangeKind.Update,
                        NewValues = after.Values, UnchangedColumns = after.Unchanged
                    });
                    break;
                }

                case UpdateMessage update: {
                    var after = await ReadRow(update.NewRow, update.Relation, cancellationToken).ConfigureAwait(false);
                    changes?.Add(new RowChange {
                        Table = TableOf(update.Relation), Kind = RowChangeKind.Update,
                        NewValues = after.Values, UnchangedColumns = after.Unchanged
                    });
                    break;
                }

                case FullDeleteMessage delete:
                    changes?.Add(new RowChange {
                        Table = TableOf(delete.Relation), Kind = RowChangeKind.Delete,
                        OldValues = (await ReadRow(delete.OldRow, delete.Relation, cancellationToken).ConfigureAwait(false)).Values,
                        NewValues = new Dictionary<string, object?>()
                    });
                    break;

                case KeyDeleteMessage delete:
                    changes?.Add(new RowChange {
                        Table = TableOf(delete.Relation), Kind = RowChangeKind.Delete,
                        OldValues = (await ReadRow(delete.Key, delete.Relation, cancellationToken).ConfigureAwait(false)).Values,
                        NewValues = new Dictionary<string, object?>()
                    });
                    break;

                case CommitMessage commit:
                    var position = new WritebackPosition(commit.TransactionEndLsn.ToString());
                    if (ours || changes is not { Count: > 0 }) {
                        // Nothing to send, so nothing to wait for: let the server release it straight away.
                        await ConfirmAsync(position, cancellationToken).ConfigureAwait(false);
                    } else {
                        yield return new ChangeTransaction { Changes = changes, Position = position };
                    }
                    changes = null;
                    break;
            }
        }
    }

    public async Task ConfirmAsync(WritebackPosition position, CancellationToken cancellationToken = default) {
        _connection.SetReplicationStatus(NpgsqlLogSequenceNumber.Parse(position.Value));
        await _connection.SendStatusUpdate(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    private static WritebackTable TableOf(RelationMessage relation) => new(relation.Namespace, relation.RelationName);

    /// <summary>Reads a whole tuple: it has to be consumed before the next message, whether or not it is used.</summary>
    private static async Task<(Dictionary<string, object?> Values, HashSet<string> Unchanged)> ReadRow(
        ReplicationTuple tuple, RelationMessage relation, CancellationToken cancellationToken) {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        var unchanged = new HashSet<string>(StringComparer.Ordinal);
        var i = 0;
        await foreach (var value in tuple.WithCancellation(cancellationToken).ConfigureAwait(false)) {
            var column = relation.Columns[i++].ColumnName;
            if (value.IsUnchangedToastedValue) {
                unchanged.Add(column);
                values[column] = null;
            } else if (value.IsDBNull) {
                values[column] = null;
            } else {
                values[column] = await value.Get(cancellationToken).ConfigureAwait(false);
            }
        }
        return (values, unchanged);
    }
}
