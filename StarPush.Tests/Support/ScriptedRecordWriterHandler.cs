using System.Net;
using System.Text;

namespace StarPush.Tests.Support;

internal sealed class ScriptedRecordWriterHandler : HttpMessageHandler {
    private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();
    public List<(HttpMethod Method, string Url, string Body, HttpRequestMessage Request)> Requests { get; } = [];

    public ScriptedRecordWriterHandler Respond(HttpStatusCode status, string body) {
        _responses.Enqueue((status, body));
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken) {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request.Method, request.RequestUri!.ToString(), body, request));
        var (status, responseBody) = _responses.Dequeue();
        return new HttpResponseMessage(status) { Content = new StringContent(responseBody, Encoding.UTF8, "application/json") };
    }
}
