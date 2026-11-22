using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class WriteBoundaryBrokerTests
{
    [Fact]
    public async Task Only_one_matching_ack_releases_the_requested_boundary()
    {
        var broker = new WriteBoundaryBroker(TimeProvider.System);
        var job = JobId.New();
        var identity = new WriteBoundaryIdentity(job, "c_" + job.Value[2..], "session",
            new InstanceRef(42, DateTimeOffset.UtcNow), Guid.NewGuid(), new string('A', 64));
        var token = TestContext.Current.CancellationToken;
        WriteBoundaryRequest? sent = null;
        var pending = broker.CommitAsync(identity, "worker-1", WriteBoundaryStage.Backup, WriteBoundaryStage.Acting,
            message => { sent = Assert.IsType<WriteBoundaryRequest>(message); return true; }, token, token);
        var request = Assert.IsType<WriteBoundaryRequest>(sent);
        var ack = new WriteBoundaryAck(job, identity.ChangeId, request.WorkerGeneration, request.Nonce, request.Next, true);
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
        var broker = new WriteBoundaryBroker(TimeProvider.System);
        var job = JobId.New();
        var identity = new WriteBoundaryIdentity(job, "c_" + job.Value[2..], "session",
            new InstanceRef(42, DateTimeOffset.UtcNow), Guid.NewGuid(), new string('A', 64));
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
                return broker.Receive(new WriteBoundaryAck(job, identity.ChangeId, request.WorkerGeneration,
                    request.Nonce, request.Next, false, "Approval did not match."));
            }, token, token);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => denied);
        Assert.Contains("Approval did not match", error.Message, StringComparison.Ordinal);
    }
}
