using Application.Runtime;

namespace StarPush.ViewModels;

/// <param name="Stale">
/// Running, but nothing — not even a keepalive — heard from Salesforce for longer than it should take: the stream
/// may be silently dead.
/// </param>
public sealed record InboundRunView(
    RunStateView State,
    string? Reason,
    DateTimeOffset? NextAttemptAt,
    DateTimeOffset? LastHeardAt,
    bool Stale,
    long EventsApplied,
    DateTimeOffset? LastAppliedAt) {

    public static InboundRunView For(InboundRun run, DateTimeOffset now) => new(
        run.Starting ? RunStateView.Starting : WorkerStatusView.ViewOf(run.State),
        run.Starting ? null : run.Reason,
        run.Starting ? null : run.NextAttemptAt,
        run.LastHeardAt,
        IsStale(run, now),
        run.EventsApplied,
        run.LastAppliedAt);

    /// <summary>
    /// Running, with nothing heard since the later of the last word from Salesforce and the stream opening — so a
    /// stream just reopened after a long outage is not called stuck before it has had the chance to speak.
    /// </summary>
    private static bool IsStale(InboundRun run, DateTimeOffset now) {
        if (run.Starting || run.State != RunState.Running) {
            return false;
        }
        var lastSign = run.LastHeardAt is { } heard && heard > run.StateSince ? heard : run.StateSince;
        return now - lastSign > InboundHealth.StaleAfter;
    }
}
