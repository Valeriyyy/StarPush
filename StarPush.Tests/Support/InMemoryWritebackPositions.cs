using Database.Writeback;

namespace StarPush.Tests.Support;

/// <summary>The App Database's position store, in memory.</summary>
internal sealed class InMemoryWritebackPositions : IWritebackPositionStore {
    private StoredWritebackPosition? _position;
    private Dictionary<string, WritebackPosition> _starts = new(StringComparer.OrdinalIgnoreCase);

    public Task<StoredWritebackPosition?> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(_position);

    public Task SaveAsync(WritebackPosition position, DateTime at, CancellationToken cancellationToken = default) {
        _position = new StoredWritebackPosition(position, at);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, WritebackPosition>> GetTableStartsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<string, WritebackPosition>>(new Dictionary<string, WritebackPosition>(_starts, StringComparer.OrdinalIgnoreCase));

    public Task SetTableStartsAsync(IReadOnlyDictionary<string, WritebackPosition> starts, CancellationToken cancellationToken = default) {
        _starts = new Dictionary<string, WritebackPosition>(starts, StringComparer.OrdinalIgnoreCase);
        return Task.CompletedTask;
    }

    public Task ClearAsync(CancellationToken cancellationToken = default) {
        _position = null;
        _starts.Clear();
        return Task.CompletedTask;
    }

    public bool EnabledCapture { get; private set; }

    public Task<bool> GetEnabledCaptureAsync(CancellationToken cancellationToken = default) => Task.FromResult(EnabledCapture);

    public Task SetEnabledCaptureAsync(bool enabled, CancellationToken cancellationToken = default) {
        EnabledCapture = enabled;
        return Task.CompletedTask;
    }
}
