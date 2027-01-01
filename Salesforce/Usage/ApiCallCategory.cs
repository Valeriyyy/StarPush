namespace Salesforce.Usage;

/// <summary>What an API request of ours was for; how API Share is split.</summary>
public enum ApiCallCategory {
    /// <summary>Everything that is not a record write: describes, Channel setup, reading the org's limits.</summary>
    SetupAndChecks,
    Writeback
}
