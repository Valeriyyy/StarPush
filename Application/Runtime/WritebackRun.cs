namespace Application.Runtime;

/// <summary>The Writeback worker's Run State.</summary>
public sealed record WritebackRun {
    public RunState State { get; init; }
    public string? Reason { get; init; }
    public DateTimeOffset? LastAppliedAt { get; init; }
    /// <summary>How far behind the Target Database Writeback is, in a few words; only when that needs a look.</summary>
    public string? Lag { get; init; }
}
