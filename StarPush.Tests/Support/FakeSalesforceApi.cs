using System.Net;
using System.Text;

namespace StarPush.Tests.Support;

/// <summary>Stands in for Salesforce's REST endpoint beneath the real handler chain, answering from a script.</summary>
internal sealed class FakeSalesforceApi : HttpMessageHandler {
    private readonly Queue<Func<HttpResponseMessage>> _script = new();

    public List<string> Urls { get; } = [];

    /// <param name="limitInfo">The <c>Sforce-Limit-Info</c> header's value, or null to leave the header out.</param>
    public FakeSalesforceApi Answer(HttpStatusCode status, string body, string? limitInfo = null) => Do(() => {
        var response = new HttpResponseMessage(status) {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        if (limitInfo is not null) {
            response.Headers.TryAddWithoutValidation("Sforce-Limit-Info", limitInfo);
        }
        return response;
    });

    public FakeSalesforceApi Do(Func<HttpResponseMessage> answer) {
        _script.Enqueue(answer);
        return this;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
        Urls.Add(request.RequestUri!.ToString());
        return Task.FromResult(_script.Dequeue()());
    }
}
