using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Salesforce.Usage;

namespace Application.Usage;

/// <inheritdoc />
/// <remarks>
/// Most readings arrive for free with the requests this application makes anyway (<see cref="ApiUsageHandler"/>).
/// This asks for one only when those have dried up.
/// </remarks>
public sealed class ApiUsageService : IApiUsageService {
    /// <summary>How old a reading may get before Salesforce is asked, and how long to wait after a failed try.</summary>
    public static readonly TimeSpan RefreshAfter = TimeSpan.FromMinutes(15);

    private readonly ApiUsageTracker _tracker;
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly ILogger<ApiUsageService> _logger;

    private readonly object _gate = new();
    /// <summary>Identifies the request in flight; null when there is none.</summary>
    private object? _refresh;
    private DateTimeOffset? _notBefore;

    public ApiUsageService(ApiUsageTracker tracker, IServiceScopeFactory scopes, TimeProvider time,
        ILogger<ApiUsageService> logger) {
        _tracker = tracker;
        _scopes = scopes;
        _time = time;
        _logger = logger;
    }

    public ApiUsageSnapshot Read() {
        var usage = _tracker.Read();
        var now = _time.GetUtcNow();
        if (usage.Reading is { } reading && now - reading.At <= RefreshAfter) {
            return usage;
        }

        var refresh = new object();
        int epoch;
        lock (_gate) {
            if (_refresh is not null || now < _notBefore) {
                return usage;
            }
            _refresh = refresh;
            epoch = _tracker.Epoch;
        }

        _ = RefreshAsync(refresh, epoch);
        return usage;
    }

    public void Clear() {
        lock (_gate) {
            _tracker.Clear();
            _refresh = null;
            _notBefore = null;
        }
    }

    private async Task RefreshAsync(object refresh, int epoch) {
        var succeeded = false;
        try {
            await using var scope = _scopes.CreateAsyncScope();
            var daily = await scope.ServiceProvider.GetRequiredService<IOrgLimitsReader>()
                .GetDailyApiRequestsAsync().ConfigureAwait(false);
            if (daily is { Max: > 0 }) {
                _tracker.RecordReading(daily.Max - daily.Remaining, daily.Max, epoch);
                succeeded = true;
            } else {
                _logger.LogWarning("Salesforce's limits did not include the org's API request limit; API Usage keeps its last reading");
            }
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Salesforce could not be asked for the org's API Usage; it keeps its last reading");
        }

        lock (_gate) {
            // A Disconnect since then has already started over.
            if (ReferenceEquals(_refresh, refresh)) {
                _refresh = null;
                _notBefore = succeeded ? null : _time.GetUtcNow() + RefreshAfter;
            }
        }
    }
}
