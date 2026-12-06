using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class WriteBoundaryBrokerTests
{
    private static WriteBoundaryIdentity Identity()
    {
        var job = JobId.New();
        return new WriteBoundaryIdentity(job, "c_" + job.Value[2..], "session",
            new InstanceRef(42, DateTimeOffset.UtcNow), Guid.NewGuid(), new string('A', 64));
    }

    [Fact]
    public async Task Only_one_matching_ack_releases_the_requested_boundary()
    {
        var broker = new WriteBoundaryBroker();
        var identity = Identity();
        var token = TestContext.Current.CancellationToken;
        WriteBoundaryRequest? sent = null;
        var pending = broker.CommitAsync(identity, "worker-1", WriteBoundaryStage.Backup, WriteBoundaryStage.Acting,
            message => { sent = Assert.IsType<WriteBoundaryRequest>(message); return true; }, token, token);
        var request = Assert.IsType<WriteBoundaryRequest>(sent);
        Assert.Equal(WriteBoundaryRequest.DefaultDeadlineMs, request.DeadlineMs);
        var ack = new WriteBoundaryAck(identity.JobId, identity.ChangeId, request.WorkerGeneration, request.Nonce, request.Next, true);
        Assert.False(broker.Receive(ack with { WorkerGeneration = "worker-2" }));
        Assert.False(broker.Receive(ack with { Nonce = Guid.NewGuid() }));
        Assert.False(broker.Receive(ack with { JobId = JobId.New() }));
        Assert.False(broker.Receive(ack with { Next = WriteBoundaryStage.Verifying }));
        Assert.False(pending.IsCompleted);
        Assert.True(broker.Receive(ack));
        Assert.False(broker.Receive(ack));
        await pending;
    }

    [Fact]
    public async Task Closing_the_pipe_or_refusing_never_allows_a_write_to_proceed()
    {
        var broker = new WriteBoundaryBroker();
        var identity = Identity();
        var token = TestContext.Current.CancellationToken;
        using var closing = CancellationTokenSource.CreateLinkedTokenSource(token);
        var cancelled = broker.CommitAsync(identity, "worker-1", WriteBoundaryStage.Backup, WriteBoundaryStage.Acting,
            _ => true, token, closing.Token);
        closing.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        var denied = broker.CommitAsync(identity, "worker-1", WriteBoundaryStage.Backup, WriteBoundaryStage.Acting,
            message =>
            {
                var request = Assert.IsType<WriteBoundaryRequest>(message);
                return broker.Receive(new WriteBoundaryAck(identity.JobId, identity.ChangeId, request.WorkerGeneration,
                    request.Nonce, request.Next, false, "Approval did not match."));
            }, token, token);
        var error = await Assert.ThrowsAsync<WriteBoundaryRefusedException>(() => denied);
        Assert.Equal(WriteBoundaryStage.Acting, error.Next);
        Assert.Contains("Approval did not match", error.Message, StringComparison.Ordinal);
    }

    // #57: the bridge may already be committing once the request is out, so only its reply ends the wait. No timer, and not the
    // job's cancellation, may let the worker decide the outcome itself.
    [Fact]
    public async Task A_sent_request_waits_for_the_decision_after_the_job_is_cancelled()
    {
        var broker = new WriteBoundaryBroker(deadlineMs: 50);
        var identity = Identity();
        var token = TestContext.Current.CancellationToken;
        using var job = CancellationTokenSource.CreateLinkedTokenSource(token);
        WriteBoundaryRequest? sent = null;
        var pending = broker.CommitAsync(identity, "worker-1", WriteBoundaryStage.Acting, WriteBoundaryStage.Verifying,
            message => { sent = Assert.IsType<WriteBoundaryRequest>(message); return true; }, job.Token, token);
        Assert.Equal(50, sent!.DeadlineMs);
        await job.CancelAsync();
        await Task.Delay(200, token); // well past the requested deadline
        Assert.False(pending.IsCompleted);
        Assert.True(broker.Receive(new WriteBoundaryAck(identity.JobId, identity.ChangeId, sent.WorkerGeneration, sent.Nonce,
            sent.Next, true)));
        await pending;
    }

    [Fact]
    public async Task A_job_cancelled_before_the_request_sends_nothing()
    {
        var broker = new WriteBoundaryBroker();
        using var job = new CancellationTokenSource();
        await job.CancelAsync();
        var sent = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => broker.CommitAsync(Identity(), "worker-1",
            WriteBoundaryStage.Backup, WriteBoundaryStage.Acting, _ => sent = true, job.Token, TestContext.Current.CancellationToken));
        Assert.False(sent);
    }
}
