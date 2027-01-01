using Application.Usage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Salesforce.Usage;

namespace StarPush.Tests;

/// <summary>When API Usage is asked of Salesforce, and what the UI is told meanwhile.</summary>
public sealed class ApiUsageServiceTests : IDisposable {
    private static readonly TimeSpan JustOver15Minutes = TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(1);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero));
    private readonly IOrgLimitsReader _salesforce = Substitute.For<IOrgLimitsReader>();
    private readonly ServiceProvider _services;
    private readonly ApiUsageTracker _tracker;
    private readonly ApiUsageService _usage;

    public ApiUsageServiceTests() {
        _services = new ServiceCollection().AddTransient(_ => _salesforce).BuildServiceProvider();
        _tracker = new ApiUsageTracker(_time);
        _usage = new ApiUsageService(_tracker, _services.GetRequiredService<IServiceScopeFactory>(), _time,
            NullLogger<ApiUsageService>.Instance);
        Answers(new DailyApiRequests(115_000, 104_982));
    }

    public void Dispose() => _services.Dispose();

    private void Answers(DailyApiRequests? answer) =>
        _salesforce.GetDailyApiRequestsAsync(Arg.Any<CancellationToken>()).Returns(answer);

    private void AskedTimes(int times) =>
        _salesforce.Received(times).GetDailyApiRequestsAsync(Arg.Any<CancellationToken>());

    [Fact]
    public void WithNoReading_TheFirstLookAsksSalesforce_AndALaterOneShowsTheAnswer() {
        _usage.Read();

        Assert.Equal(new ApiUsageReading(10_018, 115_000, _time.GetUtcNow()), _usage.Read().Reading);
        AskedTimes(1);
    }

    [Fact]
    public void AReadingUpTo15MinutesOld_IsNotAskedForAgain() {
        _tracker.RecordReading(10, 100, _tracker.Epoch);
        _time.Advance(TimeSpan.FromMinutes(15));

        _usage.Read();

        AskedTimes(0);
    }

    [Fact]
    public void AnOlderReading_IsAskedForAgain() {
        _tracker.RecordReading(10, 100, _tracker.Epoch);
        _time.Advance(JustOver15Minutes);

        _usage.Read();

        AskedTimes(1);
        Assert.Equal(10_018, _usage.Read().Reading?.Used);
    }

    [Fact]
    public void WhileSalesforceIsBeingAsked_NobodyWaits_AndNobodyAsksTwice() {
        _salesforce.GetDailyApiRequestsAsync(Arg.Any<CancellationToken>())
            .Returns(new TaskCompletionSource<DailyApiRequests?>().Task);

        Assert.Null(_usage.Read().Reading);
        Assert.Null(_usage.Read().Reading);

        AskedTimes(1);
    }

    [Fact]
    public void AfterAFailure_TheLastReadingStays_AndTheNextTryWaits15Minutes() {
        _tracker.RecordReading(10, 100, _tracker.Epoch);
        _time.Advance(JustOver15Minutes);
        _salesforce.GetDailyApiRequestsAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<DailyApiRequests?>(new HttpRequestException("down")));

        _usage.Read();
        Assert.Equal(10, _usage.Read().Reading?.Used);
        _time.Advance(TimeSpan.FromMinutes(14));
        _usage.Read();
        AskedTimes(1);

        _time.Advance(TimeSpan.FromMinutes(1));
        _usage.Read();
        AskedTimes(2);
    }

    [Fact]
    public void AnAnswerWithoutTheLimit_CountsAsAFailure() {
        Answers(null);

        _usage.Read();
        _usage.Read();

        AskedTimes(1);
        Assert.Null(_usage.Read().Reading);
    }

    [Fact]
    public void Clear_ForgetsTheReading_AndTheWaitAfterAFailure() {
        Answers(null);
        _usage.Read();
        Answers(new DailyApiRequests(5_000, 4_000));

        _usage.Clear();
        _usage.Read();

        Assert.Equal(1_000, _usage.Read().Reading?.Used);
    }

    [Fact]
    public async Task AnAnswerForTheOrgBeforeClear_IsIgnored_AndDoesNotHoldUpTheNextOrgs() {
        var old = new TaskCompletionSource<DailyApiRequests?>();
        _salesforce.GetDailyApiRequestsAsync(Arg.Any<CancellationToken>()).Returns(old.Task);
        _usage.Read();
        _usage.Clear();
        Answers(new DailyApiRequests(5_000, 4_000));
        _usage.Read();

        old.SetResult(new DailyApiRequests(100, 1));
        await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.Equal(1_000, _usage.Read().Reading?.Used);
    }
}
