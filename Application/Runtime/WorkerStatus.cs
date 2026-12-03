using Database.Models;

namespace Application.Runtime;

/// <summary>What both directions of syncing are doing now, and what has happened lately, as domain data.</summary>
public sealed record WorkerStatus {
    public required InboundRun Inbound { get; init; }

    /// <summary>Null when Writeback is Idle: no Binding is Two-way, so there is nothing to say about it.</summary>
    public WritebackRun? Writeback { get; init; }

    /// <summary>The Incidents of the last 24 hours, latest first.</summary>
    public IReadOnlyList<Incident> RecentIncidents { get; init; } = [];

    /// <summary>Inbound Failures waiting for the user, however old.</summary>
    public int InboundFailures { get; init; }

    /// <summary>Writeback Failures waiting for the user.</summary>
    public int WritebackFailures { get; init; }
}
