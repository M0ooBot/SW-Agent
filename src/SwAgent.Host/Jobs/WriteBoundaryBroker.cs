using SwAgent.Core.Ipc;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The worker's side of the write boundary protocol (DESIGN.md §12.3): one boundary at a time for the reserved STA job.
/// The pipe reader resolves it independently of the STA.
/// </summary>
/// <remarks>
/// Only the bridge decides whether a stage is crossed, and its decision is final. The worker therefore has no timer of its
/// own: a wait that gave up would leave the bridge free to commit a stage the worker never entered (issue #57). The wait
/// ends with the bridge's reply, which the bridge sends within the request's deadline unless the durable write it has
/// already started is slow, or with the pipe closing, after which the durable record alone decides (DESIGN.md §12.10).
/// The bridge's job deadline bounds a bridge that never replies: it stops this worker.
/// </remarks>
internal sealed class WriteBoundaryBroker(int deadlineMs = WriteBoundaryRequest.DefaultDeadlineMs)
{
    private readonly Lock _gate = new();
    private Pending? _pending;

    /// <summary>Requests the next stage and returns once the bridge has made it durable.</summary>
    /// <param name="identity">The approved work item.</param>
    /// <param name="workerGeneration">This worker's generation (its pipe name).</param>
    /// <param name="expected">The durable stage the change is in.</param>
    /// <param name="next">The stage the worker asks to enter.</param>
    /// <param name="send">Queues a message to the bridge; false when the pipe stopped.</param>
    /// <param name="cancelBeforeSend">Checked once, before the request is sent. After that only the bridge's reply or the pipe ends the wait.</param>
    /// <param name="channelClosed">The pipe to the bridge closed.</param>
    /// <exception cref="WriteBoundaryRefusedException">The bridge refused; the stage was not crossed.</exception>
    public async Task CommitAsync(WriteBoundaryIdentity identity, string workerGeneration, WriteBoundaryStage expected,
        WriteBoundaryStage next, Func<IpcMessage, bool> send, CancellationToken cancelBeforeSend, CancellationToken channelClosed)
    {
        var ack = await RequestAsync(new WriteBoundaryRequest(identity, workerGeneration, Guid.NewGuid(), expected, next, deadlineMs),
            send, cancelBeforeSend, channelClosed).ConfigureAwait(false);
        if (!ack.Committed)
            throw new WriteBoundaryRefusedException(next, ack.Reason!);
    }

    /// <summary>Sends one request and waits for its decision, committed or refused.</summary>
    public async Task<WriteBoundaryAck> RequestAsync(WriteBoundaryRequest request, Func<IpcMessage, bool> send,
        CancellationToken cancelBeforeSend, CancellationToken channelClosed)
    {
        cancelBeforeSend.ThrowIfCancellationRequested();
        channelClosed.ThrowIfCancellationRequested();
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
            // Not the job's cancellation: once sent, the bridge may already be committing, and only its reply says whether it did.
            return await pending.Reply.Task.WaitAsync(channelClosed).ConfigureAwait(false);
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

/// <summary>The bridge refused a write boundary: the stage was not crossed and the durable record says so.</summary>
internal sealed class WriteBoundaryRefusedException(WriteBoundaryStage next, string reason)
    : InvalidOperationException($"The bridge refused the write boundary: {reason}")
{
    /// <summary>The stage that was not entered.</summary>
    public WriteBoundaryStage Next { get; } = next;
}
