using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Salesforce;
using Salesforce.Auth;
using Salesforce.Clients;
using Salesforce.Usage;
using StarPush.Extensions;
using StarPush.Tests.Support;
using System.Net;

namespace StarPush.Tests;

/// <summary>
/// API Usage and API Share as they come out of real Salesforce calls: the registered clients, with their token and
/// retry handlers, over a fake Salesforce.
/// </summary>
public sealed class ApiUsageCountingTests : IDisposable {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Saved = """[{"id":"001000000000001AAA","success":true,"errors":[]}]""";
    private const string Describe = """{"name":"Account","fields":[]}""";

    private readonly FakeSalesforceApi _salesforce = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 31, 12, 30, 0, TimeSpan.Zero));
    private readonly ServiceProvider _services;
    private readonly ISalesforceTokenClient _tokens = Substitute.For<ISalesforceTokenClient>();
    private readonly IOrgConnectionSource _connections = Substitute.For<IOrgConnectionSource>();

    public ApiUsageCountingTests() {
        _tokens.GetAuthToken(Arg.Any<SalesforceIdentity>(), Arg.Any<CancellationToken>())
            .Returns(new AuthToken { AccessToken = "token" });
        ConnectedTo("https://example.my.salesforce.com");

        _services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<TimeProvider>(_time)
            .AddSingleton(_tokens)
            .AddSingleton(_connections)
            .ConfigureHttpClientDefaults(http => http.ConfigurePrimaryHttpMessageHandler(() => _salesforce))
            .AddSalesforceApiClients()
            .BuildServiceProvider();
    }

    public void Dispose() => _services.Dispose();

    private SalesforceRestClient Rest => _services.GetRequiredService<SalesforceRestClient>();
    private ApiUsageTracker Tracker => _services.GetRequiredService<ApiUsageTracker>();

    private void ConnectedTo(string? orgUrl) =>
        _connections.GetOrgUrlAsync(Arg.Any<CancellationToken>()).Returns(orgUrl);

    private void Disconnect(string? thenConnectTo = null) {
        ConnectedTo(thenConnectTo);
        Tracker.Clear();
    }

    private Task WriteAsync() =>
        Rest.UpdateAsync("Account", [new Dictionary<string, object?> { ["Id"] = "001000000000001AAA" }], Ct);

    [Fact]
    public async Task AResponse_TellsTheOrgsUsage_AndCountsAsOneOfOurs() {
        _salesforce.Answer(HttpStatusCode.OK, Describe, "api-usage=10018/115000");

        await Rest.DescribeAsync("Account", Ct);

        var usage = Tracker.Read();
        Assert.Equal(new ApiUsageReading(10_018, 115_000, _time.GetUtcNow()), usage.Reading);
        Assert.Equal(1, usage.SetupAndChecks);
        Assert.Equal(0, usage.Writeback);
    }

    [Fact]
    public async Task RecordWrites_AreCountedAsWriteback() {
        _salesforce.Answer(HttpStatusCode.OK, Saved).Answer(HttpStatusCode.OK, Saved);

        await WriteAsync();
        await Rest.UpsertAsync("Account", "Row_Key__c", [new Dictionary<string, object?> { ["Row_Key__c"] = "7" }], Ct);

        Assert.Equal(2, Tracker.Read().Writeback);
        Assert.Equal(0, Tracker.Read().SetupAndChecks);
    }

    [Fact]
    public async Task ToolingCalls_AreCountedAsSetupAndChecks() {
        _salesforce.Answer(HttpStatusCode.OK, """{"records":[]}""", "api-usage=5/15000");

        await _services.GetRequiredService<SalesforceToolingClient>().ListChannelsAsync(cancellationToken: Ct);

        Assert.Equal(1, Tracker.Read().SetupAndChecks);
        Assert.Equal(5, Tracker.Read().Reading?.Used);
    }

    /// <summary>Salesforce counts each attempt, not each call StarPush meant to make.</summary>
    [Fact]
    public async Task ARetriedCall_CountsEveryAttemptSalesforceAnswered() {
        _salesforce.Answer(HttpStatusCode.ServiceUnavailable, "down").Answer(HttpStatusCode.OK, Saved);

        await WriteAsync();

        Assert.Equal(2, Tracker.Read().Writeback);
    }

    [Fact]
    public async Task ARefusedSession_CountsBothTheRefusalAndTheSecondTry() {
        _salesforce.Answer(HttpStatusCode.Unauthorized, "[]").Answer(HttpStatusCode.OK, Saved);

        await WriteAsync();

        Assert.Equal(2, Tracker.Read().Writeback);
    }

    [Fact]
    public async Task AnAttemptThatNeverReachedSalesforce_IsNotCounted() {
        _salesforce.Do(() => throw new HttpRequestException("no route")).Answer(HttpStatusCode.OK, Saved);

        await WriteAsync();

        Assert.Equal(1, Tracker.Read().Writeback);
    }

    [Theory]
    [InlineData("api-usage=118000/115000", 118_000L, 115_000L)]
    [InlineData("api-usage=25/5000; per-app-api-usage=17/250(appName=sample-connected-app)", 25L, 5_000L)]
    [InlineData("per-app-api-usage=17/250(appName=sample-connected-app); api-usage=25/5000", 25L, 5_000L)]
    [InlineData("per-app-api-usage=17/250(appName=x),api-usage=25/5000", 25L, 5_000L)]
    public async Task TheOrgsUsage_IsReadFromTheHeader(string header, long used, long limit) {
        _salesforce.Answer(HttpStatusCode.OK, Describe, header);

        await Rest.DescribeAsync("Account", Ct);

        Assert.Equal(new ApiUsageReading(used, limit, _time.GetUtcNow()), Tracker.Read().Reading);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("api-usage=")]
    [InlineData("api-usage=12")]
    [InlineData("api-usage=a/b")]
    [InlineData("api-usage=12/0")]
    [InlineData("api-usage=-5/100")]
    [InlineData("per-app-api-usage=17/250(appName=x)")]
    public async Task AHeaderThatSaysNothingUsable_KeepsTheLastReading_AndTheCallStillWorks(string? header) {
        _salesforce.Answer(HttpStatusCode.OK, Describe, "api-usage=10/100").Answer(HttpStatusCode.OK, Describe, header);

        await Rest.DescribeAsync("Account", Ct);
        Assert.NotNull(await Rest.DescribeAsync("Account", Ct));

        Assert.Equal(10, Tracker.Read().Reading?.Used);
        Assert.Equal(2, Tracker.Read().SetupAndChecks);
    }

    [Fact]
    public async Task CallsOlderThan24Hours_LeaveTheCount() {
        _salesforce.Answer(HttpStatusCode.OK, Saved).Answer(HttpStatusCode.OK, Saved);
        await WriteAsync();
        _time.Advance(TimeSpan.FromHours(20));
        await WriteAsync();
        Assert.Equal(2, Tracker.Read().Writeback);

        _time.Advance(TimeSpan.FromHours(4));

        Assert.Equal(1, Tracker.Read().Writeback);
    }

    [Fact]
    public async Task Clear_ForgetsEverything_AndCountsFromThen() {
        _salesforce.Answer(HttpStatusCode.OK, Saved, "api-usage=10/100");
        await WriteAsync();
        _time.Advance(TimeSpan.FromHours(1));

        Tracker.Clear();

        var usage = Tracker.Read();
        Assert.Null(usage.Reading);
        Assert.Equal(0, usage.Writeback);
        Assert.Equal(_time.GetUtcNow(), usage.CountingSince);
        Assert.False(usage.CountingSinceStart);
    }

    /// <summary>A call already on its way at Disconnect, and its retry, belong to the org that is gone.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("https://other.my.salesforce.com")]
    public async Task AnswersToACallMadeBeforeDisconnect_AreIgnored(string? nextOrg) {
        _salesforce
            .Do(() => {
                Disconnect(nextOrg);
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            })
            .Answer(HttpStatusCode.OK, Saved, "api-usage=10/100");

        await WriteAsync();

        Assert.Null(Tracker.Read().Reading);
        Assert.Equal(0, Tracker.Read().Writeback);
    }

    [Fact]
    public async Task TheOrgsLimits_AreReadFromTheLimitsResource_WhichIsItselfCounted() {
        _salesforce.Answer(HttpStatusCode.OK,
            """{"DailyApiRequests":{"Max":115000,"Remaining":104982},"DailyAsyncApexExecutions":{"Max":1,"Remaining":1}}""");

        var daily = await Rest.GetDailyApiRequestsAsync(Ct);

        Assert.Equal(new DailyApiRequests(115_000, 104_982), daily);
        Assert.Equal("https://example.my.salesforce.com/services/data/v61.0/limits", Assert.Single(_salesforce.Urls));
        Assert.Equal(1, Tracker.Read().SetupAndChecks);
    }

    /// <summary>The call is already addressed to the old org by the time it waits for its token.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("https://other.my.salesforce.com")]
    public async Task ADisconnectWhileACallWaitsForItsToken_StillLeavesTheOldOrgOut(string? nextOrg) {
        _tokens.GetAuthToken(Arg.Any<SalesforceIdentity>(), Arg.Any<CancellationToken>()).Returns(_ => {
            Disconnect(nextOrg);
            return new AuthToken { AccessToken = "token" };
        });
        _salesforce.Answer(HttpStatusCode.OK, Saved, "api-usage=10/100");

        await WriteAsync();

        Assert.Null(Tracker.Read().Reading);
        Assert.Equal(0, Tracker.Read().Writeback);
    }

    [Fact]
    public async Task WhenTheOrgCannotBeLookedUp_TheCallStillWorks() {
        _salesforce.Do(() => {
            _connections.GetOrgUrlAsync(Arg.Any<CancellationToken>())
                .Returns(Task.FromException<string?>(new InvalidOperationException("App Database down")));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Describe) };
        });

        Assert.NotNull(await Rest.DescribeAsync("Account", Ct));
    }
}
