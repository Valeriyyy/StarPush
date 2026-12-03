namespace Application.Runtime;

internal sealed record InboundHealthSnapshot(RunState State, string? Reason, DateTimeOffset? NextAttemptAt, bool Starting,
    DateTimeOffset Since);
