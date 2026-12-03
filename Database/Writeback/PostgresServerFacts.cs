namespace Database.Writeback;

internal sealed record PostgresServerFacts {
    public string WalLevel { get; init; } = "";
    public int MaxSlots { get; init; }
    public int UsedSlots { get; init; }
    public bool HasSlot { get; init; }
    public bool HasPublication { get; init; }
    public bool HasOrigin { get; init; }
    public string UserName { get; init; } = "";
    public bool IsSuperuser { get; init; }
    public bool CanTag { get; init; }
    public bool CanCreateOrigin { get; init; }
    public bool CanCreatePublication { get; init; }
}
