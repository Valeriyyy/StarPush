using Newtonsoft.Json;
using System.Net;
using System.Text;

namespace StarPush.Tests.Support;

/// <summary>
/// A scripted Tooling API: answers each request from the last route whose fragment its path contains, records every request, and
/// fails any request nothing was scripted for, so a test cannot silently depend on an unplanned call.
/// </summary>
internal sealed class FakeTooling : HttpMessageHandler {
    private readonly List<(HttpMethod Method, string PathSuffix, Func<string?, HttpResponseMessage> Respond)> _routes = [];

    public List<(HttpMethod Method, string Path, string? Body)> Requests { get; } = [];

    public FakeTooling On(HttpMethod method, string pathSuffix, Func<string?, HttpResponseMessage> respond) {
        _routes.Add((method, pathSuffix, respond));
        return this;
    }

    public FakeTooling On(HttpMethod method, string pathSuffix, HttpStatusCode status, object? body = null) =>
        On(method, pathSuffix, _ => Json(status, body));

    public static HttpResponseMessage Json(HttpStatusCode status, object? body) => new(status) {
        Content = new StringContent(body is null ? "" : JsonConvert.SerializeObject(body), Encoding.UTF8,
            "application/json")
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken) {
        var path = System.Web.HttpUtility.UrlDecode(request.RequestUri!.PathAndQuery);
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request.Method, path, body));

        // Deletes are scripted as succeeding unless a test says otherwise.
        var route = _routes.LastOrDefault(r => r.Method == request.Method && path.Contains(r.PathSuffix, StringComparison.Ordinal));
        if (route.Respond is not null) {
            return route.Respond(body);
        }
        if (request.Method == HttpMethod.Delete) {
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        throw new InvalidOperationException($"No scripted Tooling response for {request.Method} {path}");
    }
}
