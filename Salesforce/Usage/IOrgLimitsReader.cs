namespace Salesforce.Usage;

/// <summary>Asks Salesforce for the org's limits.</summary>
public interface IOrgLimitsReader {
    /// <summary>Null when Salesforce's answer does not include the limit. The request itself counts against it.</summary>
    Task<DailyApiRequests?> GetDailyApiRequestsAsync(CancellationToken cancellationToken = default);
}
