namespace Database.Writeback;

/// <summary>One Capture SQL Server keeps in this database (a "capture instance"), whoever made it.</summary>
internal sealed record SqlServerCapture {
    public required string Instance { get; init; }

    /// <summary>The captured table's object id. It changes when a table is dropped and made again.</summary>
    public required int SourceId { get; init; }

    /// <summary>
    /// Every commit from here on is in this Capture. Set when it is made, and raised when the server's cleanup deletes
    /// older changes.
    /// </summary>
    public required CommitLsn Start { get; init; }

    public required DateTime CreatedAt { get; init; }

    /// <summary>The captured columns in the order the update mask counts them.</summary>
    public required IReadOnlyList<string> Columns { get; init; }

    public bool IsTag => Instance == SqlServerWriteback.TagInstance;

    /// <summary>Whether this application made it, for a Target Table.</summary>
    public bool IsOurs => !IsTag && Instance.StartsWith(SqlServerWriteback.InstancePrefix, StringComparison.Ordinal);

    public bool Holds(IReadOnlyList<string> columns) =>
        columns.All(c => Columns.Contains(c, StringComparer.OrdinalIgnoreCase));

    public bool HoldsExactly(IReadOnlyList<string> columns) => Columns.Count == columns.Count && Holds(columns);
}
