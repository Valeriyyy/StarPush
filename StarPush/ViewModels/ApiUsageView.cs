using Application.Usage;
using Salesforce.Usage;

namespace StarPush.ViewModels;

/// <summary>
/// API Usage and API Share under the application's name in the left nav. Also the answer of
/// <c>GET api/api-usage</c>, which the nav polls.
/// </summary>
/// <param name="Used">Null, like everything else about the org, until Salesforce has said.</param>
/// <param name="Left">Never below zero, though <paramref name="Used"/> may pass <paramref name="Limit"/>.</param>
/// <param name="Percent">How full the bar is, 0 to 100.</param>
/// <param name="StaleAt">
/// When the reading will be old enough that refreshing it must be failing. A time rather than a flag, so the nav
/// still notices when it can no longer reach this application.
/// </param>
/// <param name="ShareSince">When our count began, or null once it covers the full 24 hours.</param>
/// <param name="ShareSinceStart">Our count began when the application started, rather than at a Disconnect.</param>
public sealed record ApiUsageView(
    long? Used,
    long? Limit,
    long? Left,
    int? Percent,
    ApiUsageLevel Level,
    DateTimeOffset? UpdatedAt,
    DateTimeOffset? StaleAt,
    long Share,
    long ShareWriteback,
    long ShareSetupAndChecks,
    DateTimeOffset? ShareSince,
    bool ShareSinceStart) {

    private const int WarningPercent = 80;
    private const int ErrorPercent = 95;
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(30);

    /// <summary>Null, which hides it, until the Org Connection has connected once: there is no org to speak of.</summary>
    public static ApiUsageView? For(DateTime? orgLastConnectedAt, IApiUsageService service) {
        if (orgLastConnectedAt is null) {
            return null;
        }

        var usage = service.Read();
        var reading = usage.Reading;
        return new ApiUsageView(
            reading?.Used,
            reading?.Limit,
            reading is null ? null : Math.Max(0, reading.Limit - reading.Used),
            reading is null ? null : (int)Math.Min(100, reading.Used * 100 / reading.Limit),
            LevelOf(reading),
            reading?.At,
            reading?.At + StaleAfter,
            usage.Writeback + usage.SetupAndChecks,
            usage.Writeback,
            usage.SetupAndChecks,
            usage.ReadAt - usage.CountingSince < ApiUsageTracker.Window ? usage.CountingSince : null,
            usage.CountingSinceStart);
    }

    private static ApiUsageLevel LevelOf(ApiUsageReading? reading) =>
        reading is null ? ApiUsageLevel.Normal
        : reading.Used * 100 >= reading.Limit * ErrorPercent ? ApiUsageLevel.Error
        : reading.Used * 100 >= reading.Limit * WarningPercent ? ApiUsageLevel.Warning
        : ApiUsageLevel.Normal;
}
