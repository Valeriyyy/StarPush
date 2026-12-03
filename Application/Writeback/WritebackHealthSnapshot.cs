using Application.Runtime;
using Database.Writeback;

namespace Application.Writeback;

internal sealed record WritebackHealthSnapshot(RunState State, string? Reason, WritebackLag? Lag, DateTimeOffset? LastAppliedAt);
