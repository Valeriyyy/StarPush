using Application.Usage;
using NSubstitute;
using Salesforce.Usage;
using StarPush.ViewModels;

namespace StarPush.Tests;

/// <summary>What the left nav shows of API Usage and API Share.</summary>
public class ApiUsageViewTests {
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTime ConnectedAt = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly IApiUsageService _usage = Substitute.For<IApiUsageService>();

    private ApiUsageView View(ApiUsageReading? reading, DateTimeOffset? since = null, bool sinceStart = true) {
        _usage.Read().Returns(new ApiUsageSnapshot(reading, 1_100, 140, since ?? Now.AddDays(-3), sinceStart, Now));
        return ApiUsageView.For(ConnectedAt, _usage)!;
    }

    private static ApiUsageReading Reading(long used, long limit = 100_000, int minutesOld = 3) =>
        new(used, limit, Now.AddMinutes(-minutesOld));

    [Fact]
    public void BeforeTheOrgConnectionHasEverConnected_NothingIsShown_AndSalesforceIsNotAsked() {
        Assert.Null(ApiUsageView.For(null, _usage));

        _usage.DidNotReceive().Read();
    }

    [Fact]
    public void AReading_IsShownWithWhatIsLeft_AndOurShare() {
        var view = View(Reading(10_018, 115_000));

        Assert.Equal((10_018, 115_000, 104_982), (view.Used, view.Limit, view.Left));
        Assert.Equal(8, view.Percent);
        Assert.Equal(Now.AddMinutes(-3), view.UpdatedAt);
        Assert.Equal((1_240, 1_100, 140), (view.Share, view.ShareWriteback, view.ShareSetupAndChecks));
    }

    [Fact]
    public void ConnectedButNothingReadYet_HasNoNumbersForTheOrg_ButStillOurShare() {
        var view = View(null);

        Assert.Null(view.Used);
        Assert.Null(view.Limit);
        Assert.Null(view.Left);
        Assert.Null(view.Percent);
        Assert.Null(view.UpdatedAt);
        Assert.False(view.Stale);
        Assert.Equal(ApiUsageLevel.Normal, view.Level);
        Assert.Equal(1_240, view.Share);
    }

    [Theory]
    [InlineData(79_999, ApiUsageLevel.Normal)]
    [InlineData(80_000, ApiUsageLevel.Warning)]
    [InlineData(94_999, ApiUsageLevel.Warning)]
    [InlineData(95_000, ApiUsageLevel.Error)]
    [InlineData(118_000, ApiUsageLevel.Error)]
    public void TheLevel_RisesAt80And95Percent(long used, ApiUsageLevel level) {
        Assert.Equal(level, View(Reading(used)).Level);
    }

    [Fact]
    public void PastTheLimit_TheNumbersAreTrue_TheBarIsFull_AndNothingIsLeft() {
        var view = View(Reading(118_000, 115_000));

        Assert.Equal((118_000, 115_000, 0), (view.Used, view.Limit, view.Left));
        Assert.Equal(100, view.Percent);
    }

    [Theory]
    [InlineData(30, false)]
    [InlineData(31, true)]
    public void AReadingOver30MinutesOld_IsStale(int minutesOld, bool stale) {
        Assert.Equal(stale, View(Reading(1, minutesOld: minutesOld)).Stale);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UntilOurCountCovers24Hours_ItSaysSinceWhen(bool sinceStart) {
        var view = View(Reading(1), Now.AddHours(-2), sinceStart);

        Assert.Equal(Now.AddHours(-2), view.ShareSince);
        Assert.Equal(sinceStart, view.ShareSinceStart);
    }

    [Fact]
    public void OnceOurCountCovers24Hours_ItNeedsNoQualifying() {
        Assert.Null(View(Reading(1), Now.AddHours(-24)).ShareSince);
    }
}
