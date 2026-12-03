namespace StarPush.Tests.Support;

/// <summary>
/// Records that a request was attempted and then fails it, so no test can reach a real org.
/// </summary>
internal sealed class BlockingHttpHandler : HttpMessageHandler {
    public bool WasCalled { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
        WasCalled = true;
        throw new HttpRequestException("Salesforce calls are blocked in unit tests.");
    }
}
