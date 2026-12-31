namespace Database.Writeback;

/// <summary>
/// Where this application keeps the Writeback Position for an engine whose database does not keep it for a reader
/// (MySQL, ADR 0008; SQL Server, ADR 0009). In the App Database, next to the inbound Checkpoints. Postgres does not use it: its replication
/// slot keeps the position.
/// </summary>
public interface IWritebackPositionStore {
    /// <summary>The confirmed Writeback Position, or null when Writeback is not armed.</summary>
    Task<StoredWritebackPosition?> GetAsync(CancellationToken cancellationToken = default);

    /// <param name="at">When the change at this position was made, so the lag can be told in time.</param>
    Task SaveAsync(WritebackPosition position, DateTime at, CancellationToken cancellationToken = default);

    /// <summary>
    /// For each Two-way Target Table (as <see cref="WritebackTable.ToString"/> names it), where in the change
    /// stream it became Two-way. Its changes from before then are never written back.
    /// </summary>
    Task<IReadOnlyDictionary<string, WritebackPosition>> GetTableStartsAsync(CancellationToken cancellationToken = default);

    /// <summary>Replaces every table's start with these.</summary>
    Task SetTableStartsAsync(IReadOnlyDictionary<string, WritebackPosition> starts, CancellationToken cancellationToken = default);

    /// <summary>Forgets the position and every table's start: Writeback is no longer armed.</summary>
    Task ClearAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether this application turned the database's own change capture on (SQL Server), and so should turn it off
    /// again. Not forgotten by <see cref="ClearAsync"/>: it outlives any one arming.
    /// </summary>
    Task<bool> GetEnabledCaptureAsync(CancellationToken cancellationToken = default);

    Task SetEnabledCaptureAsync(bool enabled, CancellationToken cancellationToken = default);
}
