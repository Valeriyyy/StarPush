using Application.Runtime;
using Database.Writeback;

namespace Application.Writeback;

/// <summary>The one <see cref="IWritebackHealth"/>, written by the Writeback worker.</summary>
public sealed class WritebackHealth : IWritebackHealth {
    private volatile Snapshot _current = new(RunState.Idle, null, null, null);

    private sealed record Snapshot(RunState State, string? Reason, WritebackLag? Lag, DateTimeOffset? LastAppliedAt);

    public RunState State => _current.State;
    public string? Reason => _current.Reason;
    public WritebackLag? Lag => _current.Lag;
    public DateTimeOffset? LastAppliedAt => _current.LastAppliedAt;

    public void Set(RunState state, string? reason = null) =>
        _current = _current with { State = state, Reason = reason, Lag = state is RunState.Idle ? null : _current.Lag };

    public void Applied(DateTimeOffset at) => _current = _current with { LastAppliedAt = at };

    public void SetLag(WritebackLag? lag) => _current = _current with { Lag = lag };
}
