namespace Salesforce.Usage;

/// <summary>
/// The org's API request limit as Salesforce's limits resource states it. "Daily" is Salesforce's name for a
/// rolling 24 hours.
/// </summary>
public sealed record DailyApiRequests(long Max, long Remaining);
