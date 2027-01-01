using Application.Writeback;
using Database.Writeback;
using DTO;

namespace Application.Bindings;

/// <summary>Everything decided about one Binding's Writeback.</summary>
internal sealed class WritebackAssessment {
    public List<WritebackIssueDTO> Issues { get; } = [];
    public List<string> Warnings { get; } = [];

    /// <summary>What to know before changing which fields are written back.</summary>
    public List<string> MappingWarnings { get; } = [];
    public List<WritebackFieldAssessment> Fields { get; } = [];
    public List<WritebackRequiredFieldDTO> RequiredFields { get; } = [];
    public List<string> KeyColumnCandidates { get; set; } = [];
    public List<string> ExternalIdFields { get; set; } = [];

    /// <summary>Why Two-way cannot be chosen at all; null when it can.</summary>
    public string? UnavailableReason { get; set; }

    /// <summary>Why nothing could be decided right now (Salesforce or the database unreachable); null when it could.</summary>
    public string? CheckUnavailable { get; set; }

    /// <summary>What the database prerequisites are checked with; null when something before them already failed.</summary>
    public (IWritebackCapability Capability, WritebackEndpoints Endpoints)? Environment { get; set; }

    /// <summary>What the worker runs, set only when there are no issues.</summary>
    public WritebackBindingPlan? Plan { get; set; }

    public void Issue(string message, string? sql = null) => Issues.Add(new WritebackIssueDTO { Message = message, Sql = sql });
}
