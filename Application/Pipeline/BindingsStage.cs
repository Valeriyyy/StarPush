using Database.Repositories.Interfaces;
using Database.Writeback;

namespace Application.Pipeline;

public sealed record BindingsStage : StageState {
    public override PipelineStage Stage => PipelineStage.Bindings;
    public BindingStateCounts Counts { get; init; } = new();

    /// <summary>Target Table changes Salesforce refused and nobody has retried or dismissed yet.</summary>
    public int WritebackFailures { get; init; }

    /// <summary>Why Writeback's lag behind the Target Database needs a look, when it does.</summary>
    public WritebackLagWarning? WritebackLagWarning { get; init; }

    /// <summary>Why Writeback cannot run although a Binding is Two-way, or null.</summary>
    public string? WritebackBlockedReason { get; init; }
}
