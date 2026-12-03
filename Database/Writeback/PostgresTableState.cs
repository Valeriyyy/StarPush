namespace Database.Writeback;

internal sealed record PostgresTableState {
    public string ReplicaIdentity { get; init; } = "";
    public bool CanAlter { get; init; }
    public bool InPublication { get; init; }
}
