using Microsoft.Extensions.Time.Testing;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using Xunit;

namespace SwAgent.Bridge.Tests.Worker;

public sealed class WriteBoundaryDeadlineTests
{
    private static WriteBoundaryRequest Request(int deadlineMs)
    {
        var job = JobId.New();
        var identity = new WriteBoundaryIdentity(job, "c_" + job.Value[2..], "session",
            new InstanceRef(42, DateTimeOffset.UnixEpoch.AddDays(1)), Guid.NewGuid(), new string('A', 64));
        return new WriteBoundaryRequest(identity, "worker-1", Guid.NewGuid(), WriteBoundaryStage.Backup, WriteBoundaryStage.Acting, deadlineMs);
    }

    [Fact]
    public void A_decision_at_the_deadline_itself_is_allowed_and_one_tick_later_is_refused()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 8, 0, 0, TimeSpan.Zero));
        var deadline = WriteBoundaryDeadline.Start(clock, Request(1000));
        Assert.Equal(TimeSpan.FromSeconds(1), deadline.LockWait);

        clock.Advance(TimeSpan.FromMilliseconds(400));
        Assert.Equal(TimeSpan.FromMilliseconds(600), deadline.LockWait);
        Assert.False(deadline.HasPassed);

        clock.Advance(TimeSpan.FromMilliseconds(600));
        Assert.Equal(TimeSpan.Zero, deadline.Remaining);
        Assert.Equal(TimeSpan.Zero, deadline.LockWait);
        Assert.False(deadline.HasPassed);

        clock.Advance(TimeSpan.FromTicks(1));
        Assert.True(deadline.HasPassed);
        Assert.Equal(TimeSpan.Zero, deadline.LockWait);
    }

    [Fact]
    public void A_verifying_deadline_never_refuses_and_waits_for_locks_without_a_cap()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 8, 0, 0, TimeSpan.Zero));
        var deadline = WriteBoundaryDeadline.Start(clock, Request(1000) with
        {
            Expected = WriteBoundaryStage.Acting, Next = WriteBoundaryStage.Verifying,
        });
        Assert.False(deadline.Binding);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.False(deadline.HasPassed);
        Assert.Equal(Timeout.InfiniteTimeSpan, deadline.LockWait);
    }

    [Fact]
    public void A_refusal_names_the_stage_that_was_not_entered_and_the_deadline()
    {
        var deadline = WriteBoundaryDeadline.Start(TimeProvider.System, Request(20_000));
        Assert.Equal("The bridge did not decide the verifying boundary within 20 s of the request, so the change did not enter verifying.",
            deadline.Refusal(WriteBoundaryStage.Verifying));
        Assert.Contains("within 0.5 s", WriteBoundaryDeadline.Start(TimeProvider.System, Request(500)).Refusal(WriteBoundaryStage.Acting),
            StringComparison.Ordinal);
    }
}
