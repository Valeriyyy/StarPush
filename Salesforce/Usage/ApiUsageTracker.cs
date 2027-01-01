namespace Salesforce.Usage;

/// <summary>
/// Holds the org's last API Usage reading and counts the requests this application makes (API Share). In memory
/// only, so the counts begin again with the application.
/// </summary>
/// <remarks>
/// Each Disconnect starts a new <see cref="Epoch"/>. Whoever records something passes the epoch its request was
/// made in, so an answer still on its way when the org is replaced is not taken for the new org's.
/// </remarks>
public sealed class ApiUsageTracker {
    /// <summary>The window Salesforce's limit covers. Requests are counted per hour, so ours is accurate to the hour.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);

    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private readonly Dictionary<(DateTimeOffset Hour, ApiCallCategory Category), long> _counts = [];
    private ApiUsageReading? _reading;
    private DateTimeOffset _since;
    private bool _sinceStart = true;
    private int _epoch;

    public ApiUsageTracker(TimeProvider time) {
        _time = time;
        _since = time.GetUtcNow();
    }

    public int Epoch {
        get { lock (_gate) { return _epoch; } }
    }

    public void CountCall(ApiCallCategory category, int epoch) {
        lock (_gate) {
            if (epoch != _epoch) {
                return;
            }
            Prune();
            var now = _time.GetUtcNow();
            var key = (now.AddTicks(-(now.Ticks % TimeSpan.TicksPerHour)), category);
            _counts[key] = _counts.GetValueOrDefault(key) + 1;
        }
    }

    public void RecordReading(long used, long limit, int epoch) {
        lock (_gate) {
            if (epoch == _epoch) {
                _reading = new ApiUsageReading(used, limit, _time.GetUtcNow());
            }
        }
    }

    public ApiUsageSnapshot Read() {
        lock (_gate) {
            Prune();
            return new ApiUsageSnapshot(_reading, Count(ApiCallCategory.Writeback), Count(ApiCallCategory.SetupAndChecks),
                _since, _sinceStart, _time.GetUtcNow());
        }
    }

    /// <summary>Forgets the reading and the counts, because the org they belong to is gone.</summary>
    public void Clear() {
        lock (_gate) {
            _epoch++;
            _reading = null;
            _counts.Clear();
            _since = _time.GetUtcNow();
            _sinceStart = false;
        }
    }

    private long Count(ApiCallCategory category) =>
        _counts.Where(c => c.Key.Category == category).Sum(c => c.Value);

    private void Prune() {
        var oldest = _time.GetUtcNow() - Window;
        foreach (var key in _counts.Keys.Where(k => k.Hour <= oldest).ToList()) {
            _counts.Remove(key);
        }
    }
}
