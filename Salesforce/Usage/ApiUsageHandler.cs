using System.Text.RegularExpressions;

namespace Salesforce.Usage;

/// <summary>
/// Counts every request Salesforce answers, and reads the org's API Usage from the answer's headers.
/// </summary>
/// <remarks>
/// Must be the innermost handler, inside the retry policy, because Salesforce counts every attempt. A request that
/// got no answer is not counted.
/// </remarks>
public sealed partial class ApiUsageHandler(ApiUsageTracker tracker) : DelegatingHandler {
    /// <summary>Marks a request as something other than <see cref="ApiCallCategory.SetupAndChecks"/>.</summary>
    public static readonly HttpRequestOptionsKey<ApiCallCategory> CategoryKey = new("StarPush.ApiCallCategory");

    public const string LimitInfoHeader = "Sforce-Limit-Info";

    private static readonly HttpRequestOptionsKey<int> EpochKey = new("StarPush.ApiUsageEpoch");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken) {
        // Kept on the request, so a retry still belongs to the org the first attempt was addressed to.
        if (!request.Options.TryGetValue(EpochKey, out var epoch)) {
            epoch = tracker.Epoch;
            request.Options.Set(EpochKey, epoch);
        }

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        tracker.CountCall(request.Options.TryGetValue(CategoryKey, out var category) ? category : ApiCallCategory.SetupAndChecks,
            epoch);
        if (response.Headers.TryGetValues(LimitInfoHeader, out var values)
            && ApiUsagePattern().Match(string.Join(",", values)) is { Success: true } match
            && long.TryParse(match.Groups["used"].Value, out var used)
            && long.TryParse(match.Groups["limit"].Value, out var limit) && limit > 0) {
            tracker.RecordReading(used, limit, epoch);
        }

        return response;
    }

    /// <summary>The org's own entry; the header can also carry <c>per-app-api-usage</c>.</summary>
    [GeneratedRegex(@"(?:^|[;,\s])api-usage=(?<used>[0-9]+)/(?<limit>[0-9]+)(?=$|[;,\s])")]
    private static partial Regex ApiUsagePattern();
}
