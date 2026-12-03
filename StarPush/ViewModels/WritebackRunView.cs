using Application.Runtime;

namespace StarPush.ViewModels;

/// <param name="Lag">How far behind the Target Database Writeback is, in a few words; only when that is worth a look.</param>
public sealed record WritebackRunView(
    RunStateView State,
    string? Reason,
    DateTimeOffset? LastAppliedAt,
    string? Lag) {

    public static WritebackRunView For(WritebackRun run) => new(
        WorkerStatusView.ViewOf(run.State),
        run.Reason,
        run.LastAppliedAt,
        run.Lag);
}
