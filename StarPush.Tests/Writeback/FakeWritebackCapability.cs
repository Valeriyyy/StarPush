using Database.Repositories.Interfaces;
using Database.Writeback;
using System.Threading.Channels;

namespace StarPush.Tests.Writeback;

/// <summary>
/// An engine capability whose change stream replays scripted transactions and records what is confirmed,
/// armed and disarmed.
/// </summary>
internal sealed class FakeWritebackCapability : IWritebackCapability {
    internal readonly Channel<ChangeTransaction> Pending = Channel.CreateUnbounded<ChangeTransaction>();
    internal readonly List<ChangeTransaction> Unconfirmed = [];
    internal readonly object Gate = new();
    internal readonly List<(WritebackPosition Position, TaskCompletionSource Done)> ConfirmWaiters = [];

    public List<WritebackPosition> Confirmed { get; } = [];
    public List<IReadOnlyList<WritebackTable>> Armed { get; } = [];
    public int Disarmed { get; private set; }
    public int StreamsOpened { get; private set; }
    public List<WritebackPrerequisite> Prerequisites { get; } = [];
    public List<string> Log { get; } = [];

    private string? _loseThePosition;
    private string? _missChanges;
    private readonly TaskCompletionSource _tagRemoved = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task TagRemoved => _tagRemoved.Task;

    public void Enqueue(ChangeTransaction transaction) => Pending.Writer.TryWrite(transaction);

    /// <summary>The next stream opened finds its position gone, as after a purged binlog or invalidated slot.</summary>
    public void LoseThePositionOnNextOpen(string message) => _loseThePosition = message;

    /// <summary>The next stream opened had to replace what it reads without an overlap; the position is still good.</summary>
    public void MissChangesOnNextOpen(string message) => _missChanges = message;

    public Task WaitForConfirm(WritebackPosition position) {
        lock (Gate) {
            if (Confirmed.Contains(position)) {
                return Task.CompletedTask;
            }
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ConfirmWaiters.Add((position, done));
            return done.Task;
        }
    }

    public Task<string?> GetUnavailableReasonAsync(string connectionString, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    public Task<IReadOnlyList<WritebackPrerequisite>> CheckPrerequisitesAsync(WritebackEndpoints endpoints,
        IReadOnlyList<WritebackSource> sources, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<WritebackPrerequisite>>(Prerequisites);

    public Task PrepareTagAsync(WritebackEndpoints endpoints, CancellationToken cancellationToken = default) {
        lock (Gate) {
            Log.Add("tag");
        }
        return Task.CompletedTask;
    }

    public Task ArmAsync(WritebackEndpoints endpoints, IReadOnlyList<WritebackSource> sources,
        CancellationToken cancellationToken = default) {
        lock (Gate) {
            Armed.Add([.. sources.Select(s => s.Table)]);
            Log.Add("arm");
        }
        return Task.CompletedTask;
    }

    public Task DisarmAsync(WritebackEndpoints endpoints, CancellationToken cancellationToken = default) {
        lock (Gate) {
            Disarmed++;
            Log.Add("disarm");
        }
        return Task.CompletedTask;
    }

    public Task RemoveTagAsync(WritebackEndpoints endpoints, CancellationToken cancellationToken = default) {
        lock (Gate) {
            Log.Add("untag");
        }
        _tagRemoved.TrySetResult();
        return Task.CompletedTask;
    }

    public Task<IWritebackChangeStream> OpenStreamAsync(WritebackEndpoints endpoints,
        IReadOnlyList<WritebackSource> sources, CancellationToken cancellationToken = default) {
        lock (Gate) {
            if (_loseThePosition is { } lost) {
                _loseThePosition = null;
                throw new WritebackPositionLostException(lost);
            }
            if (_missChanges is { } missed) {
                _missChanges = null;
                throw new WritebackChangesMissedException(missed);
            }
            StreamsOpened++;
            // A reopened stream resends everything not yet confirmed, as a replication slot does.
            foreach (var unconfirmed in Unconfirmed.ToList()) {
                Pending.Writer.TryWrite(unconfirmed);
            }
            Unconfirmed.Clear();
        }
        return Task.FromResult<IWritebackChangeStream>(new FakeWritebackStream(this));
    }

    public IRepository CreateTaggedRepository(string connectionString) => throw new NotSupportedException();

    public Task<WritebackLag?> GetLagAsync(WritebackEndpoints endpoints, CancellationToken cancellationToken = default) =>
        Task.FromResult<WritebackLag?>(new WritebackLag { Bytes = 0 });

    public Task<string?> ProveReplicationCredentialAsync(string replicationConnectionString,
        CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
}
