namespace Database.Writeback;

/// <summary>One commit SQL Server captured, and the changes in it that are written back.</summary>
internal sealed class SqlServerCommit(CommitLsn lsn, DateTime at) {
    private readonly List<SqlServerChange> _changes = [];

    public CommitLsn Lsn { get; } = lsn;

    /// <summary>When it was made, in UTC.</summary>
    public DateTime At { get; } = at;

    public void Add(SqlServerChange change) => _changes.Add(change);

    /// <summary>In the order they were made, across tables.</summary>
    public IReadOnlyList<RowChange> Changes => [.. _changes.Order().Select(c => c.Change)];
}
