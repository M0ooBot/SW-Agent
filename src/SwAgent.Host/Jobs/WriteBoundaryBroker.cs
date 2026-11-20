using SwAgent.Core.Ipc;

namespace SwAgent.Host.Jobs;

/// <summary>One boundary wait for the reserved STA job. The pipe reader can resolve it independently of the STA.</summary>
internal sealed class WriteBoundaryBroker(TimeProvider time)
{
    private readonly Lock _gate = new();
    private Pending? _pending;

    public async Task CommitAsync(WriteBoundaryIdentity identity, string workerGeneration, WriteBoundaryStage expected,
        WriteBoundaryStage next, Func<IpcMessage, bool> send, CancellationToken jobCancel, CancellationToken channelClosed)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(jobCancel, channelClosed);
        cancel.Token.ThrowIfCancellationRequested();
        var request = new WriteBoundaryRequest(identity, workerGeneration, Guid.NewGuid(), expected, next);
        request.Validate();
        var pending = new Pending(request);
        lock (_gate)
        {
            if (_pending is not null)
                throw new InvalidOperationException("A write boundary is already awaiting acknowledgement.");
            _pending = pending;
        }
        try
        {
            if (!send(request))
                throw new IOException("The private bridge pipe stopped before the write boundary request.");
            var ack = await pending.Reply.Task.WaitAsync(TimeSpan.FromSeconds(20), time, cancel.Token).ConfigureAwait(false);
            if (!ack.Committed)
                throw new InvalidOperationException($"The bridge refused the write boundary: {ack.Reason}");
            cancel.Token.ThrowIfCancellationRequested();
        }
        finally
        {
            lock (_gate)
                _pending = null;
        }
    }

    public bool Receive(WriteBoundaryAck ack)
    {
        lock (_gate)
        {
            if (_pending is not { Request: var request } pending || ack.Nonce != request.Nonce ||
                ack.JobId != request.Identity.JobId || ack.ChangeId != request.Identity.ChangeId ||
                ack.WorkerGeneration != request.WorkerGeneration || ack.Next != request.Next)
                return false;
            return pending.Reply.TrySetResult(ack);
        }
    }

    private sealed record Pending(WriteBoundaryRequest Request)
    {
        public TaskCompletionSource<WriteBoundaryAck> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
