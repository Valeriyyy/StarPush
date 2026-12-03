using System.Net;
using System.Text;

namespace StarPush.Tests.Support;

internal sealed class FakeTokenEndpointHandler : HttpMessageHandler {
    private HttpStatusCode _status = HttpStatusCode.OK;
    private string _body = "{}";

    public int RequestCount { get; private set; }
    public Dictionary<string, string> LastForm { get; private set; } = [];
    public List<string> SubjectsSeen { get; } = [];

    public void Respond(HttpStatusCode status, string body) {
        _status = status;
        _body = body;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken) {
        RequestCount++;

        var form = await request.Content!.ReadAsStringAsync(cancellationToken);
        LastForm = form.Split('&')
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(parts => WebUtility.UrlDecode(parts[0]), parts => WebUtility.UrlDecode(parts[1]));

        if (LastForm.TryGetValue("assertion", out var assertion)) {
            SubjectsSeen.Add(SubjectOf(assertion));
        }

        return new HttpResponseMessage(_status) {
            Content = new StringContent(_body, Encoding.UTF8, "application/json")
        };
    }

    private static string SubjectOf(string assertion) {
        var payload = assertion.Split('.')[1].Replace('-', '+').Replace('_', '/');
        var json = Encoding.UTF8.GetString(
            Convert.FromBase64String(payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=')));
        return Newtonsoft.Json.Linq.JObject.Parse(json).Value<string>("sub")!;
    }
}
