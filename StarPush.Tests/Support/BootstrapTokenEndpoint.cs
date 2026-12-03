using System.Net;
using System.Text;

namespace StarPush.Tests.Support;

/// <summary>Stands in for Salesforce's token endpoint and keeps the last form it was posted.</summary>
internal sealed class BootstrapTokenEndpoint : HttpMessageHandler {
    public Dictionary<string, string> LastForm { get; private set; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken) {
        var form = await request.Content!.ReadAsStringAsync(cancellationToken);
        LastForm = form.Split('&')
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(parts => WebUtility.UrlDecode(parts[0]), parts => WebUtility.UrlDecode(parts[1]));

        return new HttpResponseMessage(HttpStatusCode.OK) {
            Content = new StringContent(
                """{"access_token":"00Dxx!token","instance_url":"https://example.my.salesforce.com","id":"https://login.salesforce.com/id/00D000000000001AAA/005000000000001AAA","refresh_token":"r","token_type":"Bearer"}""",
                Encoding.UTF8, "application/json")
        };
    }
}
