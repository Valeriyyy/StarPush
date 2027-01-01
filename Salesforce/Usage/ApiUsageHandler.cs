using Microsoft.Extensions.Logging;
using Salesforce.Auth;
using System.Text.RegularExpressions;

namespace Salesforce.Usage;

/// <summary>
/// Counts every request Salesforce answers, and reads the org's API Usage from the answer's headers.
/// </summary>
/// <remarks>
/// Must be the innermost handler, inside the retry policy, because Salesforce counts every attempt. A request that
/// got no answer is not counted.
/// </remarks>
public sealed partial class ApiUsageHandler(ApiUsageTracker tracker, IOrgConnectionSource connections,
    ILogger<ApiUsageHandler> logger) : DelegatingHandler {
    /// <summary>Marks a request as something other than <see cref="ApiCallCategory.SetupAndChecks"/>.</summary>
    public static readonly HttpRequestOptionsKey<ApiCallCategory> CategoryKey = new("StarPush.ApiCallCategory");

    private const string LimitInfoHeader = "Sforce-Limit-Info";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken) {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        // Read before asking which org is connected: Disconnect forgets the org first and clears the tracker last, so
        // either the org no longer matches or the epoch has passed.
        var epoch = tracker.Epoch;
        if (await IsForConnectedOrgAsync(request, cancellationToken).ConfigureAwait(false)) {
            Record(request, response, epoch);
        }

        return response;
    }

    /// <summary>
    /// False for an answer from an org that was disconnected, or replaced, after the request was addressed to it.
    /// </summary>
    private async Task<bool> IsForConnectedOrgAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
        try {
            var orgUrl = await connections.GetOrgUrlAsync(cancellationToken).ConfigureAwait(false);
            return Uri.TryCreate(orgUrl, UriKind.Absolute, out var org)
                && string.Equals(org.Host, request.RequestUri?.Host, StringComparison.OrdinalIgnoreCase);
        } catch (Exception ex) {
            // Salesforce has answered; a count is not worth losing that answer over.
            logger.LogDebug(ex, "The connected org could not be read; this request is left out of API Usage");
            return false;
        }
    }

    private void Record(HttpRequestMessage request, HttpResponseMessage response, int epoch) {
        tracker.CountCall(request.Options.TryGetValue(CategoryKey, out var category) ? category : ApiCallCategory.SetupAndChecks,
            epoch);
        if (response.Headers.TryGetValues(LimitInfoHeader, out var values)
            && ApiUsagePattern().Match(string.Join(",", values)) is { Success: true } match
            && long.TryParse(match.Groups["used"].Value, out var used)
            && long.TryParse(match.Groups["limit"].Value, out var limit) && limit > 0) {
            tracker.RecordReading(used, limit, epoch);
        }
    }

    /// <summary>The org's own entry; the header can also carry <c>per-app-api-usage</c>.</summary>
    [GeneratedRegex(@"(?:^|[;,\s])api-usage=(?<used>[0-9]+)/(?<limit>[0-9]+)(?=$|[;,\s])")]
    private static partial Regex ApiUsagePattern();
}
