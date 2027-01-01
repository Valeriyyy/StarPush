using Salesforce;
using Salesforce.Clients;
using Salesforce.Usage;

namespace StarPush.Extensions;

public static class SalesforceApiClientExtensions {
    /// <summary>
    /// Registers the REST and Tooling clients, whose requests count against the org's API limit.
    /// </summary>
    /// <remarks>
    /// The order is from the outside in: the token, then retries, then the counting, which has to see every attempt.
    /// </remarks>
    public static IServiceCollection AddSalesforceApiClients(this IServiceCollection services) {
        services.AddTransient<SalesforceAuthHandler>();
        services.AddTransient<ApiUsageHandler>();
        services.AddSingleton<ApiUsageTracker>();

        // No BaseAddress. The org's host is discovered on the first successful token exchange, so at the moment
        // these clients are constructed there may be no org to point at — and Disconnect can replace it without a
        // restart. SalesforceClientBase resolves it per request instead.
        AddClient<SalesforceRestClient>(services);
        AddClient<SalesforceToolingClient>(services);
        return services;
    }

    private static void AddClient<TClient>(IServiceCollection services) where TClient : class =>
        services.AddHttpClient<TClient>(client => client.DefaultRequestHeaders.Add("Accept", "application/json"))
            .AddHttpMessageHandler<SalesforceAuthHandler>()
            .AddPolicyHandler(SalesforcePollyPolicies.RetryWithBackoff())
            .AddHttpMessageHandler<ApiUsageHandler>();
}
