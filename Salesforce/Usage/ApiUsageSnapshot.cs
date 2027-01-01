namespace Salesforce.Usage;

/// <summary>API Usage and API Share at one moment.</summary>
/// <param name="Reading">Null until Salesforce has said.</param>
/// <param name="CountingSince">When the two counts began, however long ago; they cover at most 24 hours.</param>
/// <param name="CountingSinceStart">False when a Disconnect, not the application starting, began the counts.</param>
public sealed record ApiUsageSnapshot(ApiUsageReading? Reading, long Writeback, long SetupAndChecks,
    DateTimeOffset CountingSince, bool CountingSinceStart, DateTimeOffset ReadAt);
