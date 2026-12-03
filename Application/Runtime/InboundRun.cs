namespace Application.Runtime;

/// <summary>The inbound worker's Run State, and its counts since the application started.</summary>
public sealed record InboundRun {
    public RunState State { get; init; }
    public string? Reason { get; init; }
    public DateTimeOffset? NextAttemptAt { get; init; }
    public bool Starting { get; init; }

    /// <summary>When the current state was reported: for Running, when the stream was opened.</summary>
    public DateTimeOffset StateSince { get; init; }

    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? LastHeardAt { get; init; }
    public long EventsApplied { get; init; }
    public DateTimeOffset? LastAppliedAt { get; init; }

    public static InboundRun From(IInboundHealth health) => new() {
        State = health.State,
        Reason = health.Reason,
        NextAttemptAt = health.NextAttemptAt,
        Starting = health.Starting,
        StateSince = health.StateSince,
        StartedAt = health.StartedAt,
        LastHeardAt = health.LastHeardAt,
        EventsApplied = health.EventsApplied,
        LastAppliedAt = health.LastAppliedAt
    };
}
