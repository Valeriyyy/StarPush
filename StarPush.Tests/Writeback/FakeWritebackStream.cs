using Database.Writeback;

namespace StarPush.Tests.Writeback;

internal sealed class FakeWritebackStream(FakeWritebackCapability owner) : IWritebackChangeStream {
    public async IAsyncEnumerable<ChangeTransaction> ReadAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) {
        while (await owner.Pending.Reader.WaitToReadAsync(cancellationToken)) {
            while (owner.Pending.Reader.TryRead(out var transaction)) {
                lock (owner.Gate) {
                    owner.Unconfirmed.Add(transaction);
                }
                yield return transaction;
            }
        }
    }

    public Task ConfirmAsync(WritebackPosition position, CancellationToken cancellationToken = default) {
        lock (owner.Gate) {
            owner.Confirmed.Add(position);
            owner.Unconfirmed.RemoveAll(t => Order(t.Position) <= Order(position));
            foreach (var waiter in owner.ConfirmWaiters.Where(w => Order(w.Position) <= Order(position)).ToList()) {
                waiter.Done.TrySetResult();
                owner.ConfirmWaiters.Remove(waiter);
            }
        }
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>The harness numbers its positions, so they can be compared here.</summary>
    private static long Order(WritebackPosition position) => long.Parse(position.Value);
}
