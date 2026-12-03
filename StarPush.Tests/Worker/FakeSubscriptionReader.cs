using Grpc.Core;
using GrpcClient;

namespace StarPush.Tests.Worker;

internal sealed class FakeSubscriptionReader : IAsyncStreamReader<FetchResponse> {
    private readonly FakeSubscription _owner;
    private readonly CancellationToken _callToken;

    public FakeSubscriptionReader(FakeSubscription owner, CancellationToken callToken) {
        _owner = owner;
        _callToken = callToken;
    }

    public FetchResponse Current { get; private set; } = null!;

    public async Task<bool> MoveNext(CancellationToken cancellationToken) {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_callToken, cancellationToken);
        FetchResponse? next;
        try {
            next = await _owner.NextAsync(linked.Token).ConfigureAwait(false);
        } catch (OperationCanceledException) when (_callToken.IsCancellationRequested) {
            // What a real gRPC call does when the token it was opened with is cancelled.
            throw new RpcException(new Status(StatusCode.Cancelled, "Call canceled by the client."));
        }
        if (next is null) {
            return false;
        }
        Current = next;
        return true;
    }
}
