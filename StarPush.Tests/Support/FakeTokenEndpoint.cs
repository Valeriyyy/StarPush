using NSubstitute;
using System.Net;

namespace StarPush.Tests.Support;

/// <summary>
/// A token endpoint that records what it was sent and answers however the test asks it to.
/// </summary>
internal sealed class FakeTokenEndpoint {
    private readonly FakeTokenEndpointHandler _handler = new();

    public IHttpClientFactory Factory { get; }

    public FakeTokenEndpoint() {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(_handler, disposeHandler: false));
        Factory = factory;
    }

    public int RequestCount => _handler.RequestCount;
    public Dictionary<string, string> LastForm => _handler.LastForm;
    public List<string> SubjectsSeen => _handler.SubjectsSeen;

    public void RespondWithToken(int? expiresInSeconds = null) =>
        _handler.Respond(HttpStatusCode.OK, BuildTokenBody(expiresInSeconds));

    public void RespondWithError(string body) => _handler.Respond(HttpStatusCode.BadRequest, body);

    private static string BuildTokenBody(int? expiresInSeconds) {
        var expiresIn = expiresInSeconds is null ? "" : $",\"expires_in\":{expiresInSeconds}";
        return "{\"access_token\":\"00Dxx!token\"," +
               "\"instance_url\":\"https://example.my.salesforce.com\"," +
               "\"id\":\"https://login.salesforce.com/id/00D000000000001AAA/005000000000001AAA\"," +
               "\"token_type\":\"Bearer\"" + expiresIn + "}";
    }
}
