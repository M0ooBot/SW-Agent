using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class WriteBoundaryWireTests
{
    private static WriteBoundaryRequest Request(int deadlineMs)
    {
        var job = JobId.New();
        var identity = new WriteBoundaryIdentity(job, "c_" + job.Value[2..], "session",
            new InstanceRef(42, DateTimeOffset.UnixEpoch.AddDays(1)), Guid.NewGuid(), new string('A', 64));
        return new WriteBoundaryRequest(identity, "worker-1", Guid.NewGuid(), WriteBoundaryStage.Backup, WriteBoundaryStage.Acting, deadlineMs);
    }

    [Fact]
    public void A_request_carries_its_decision_deadline_across_the_pipe()
    {
        var request = Request(WriteBoundaryRequest.DefaultDeadlineMs);
        var again = Assert.IsType<WriteBoundaryRequest>(IpcSerializer.Deserialize(IpcSerializer.Serialize(request)));
        Assert.Equal(request, again);
        Assert.Equal(20_000, again.DeadlineMs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(WriteBoundaryRequest.MaxDeadlineMs + 1)]
    public void A_request_without_a_usable_deadline_is_refused(int deadlineMs)
    {
        var error = Assert.Throws<IpcProtocolException>(() => Request(deadlineMs).Validate());
        Assert.Contains("deadline", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(WriteBoundaryRequest.MaxDeadlineMs)]
    public void The_deadline_limits_are_inclusive(int deadlineMs) => Request(deadlineMs).Validate();
}
