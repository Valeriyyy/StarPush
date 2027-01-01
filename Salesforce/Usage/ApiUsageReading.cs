namespace Salesforce.Usage;

/// <summary>What Salesforce last said about the org's API requests in the rolling 24 hours.</summary>
/// <param name="Used">Can exceed <paramref name="Limit"/>: some orgs may go past it.</param>
public sealed record ApiUsageReading(long Used, long Limit, DateTimeOffset At);
