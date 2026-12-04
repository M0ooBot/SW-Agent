using Microsoft.Extensions.Time.Testing;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class BridgeJobClockTests
{
    [Fact]
    public void An_active_dialog_renews_the_lease_beyond_the_old_deadline_and_then_grace_runs()
    {
        var time = new FakeTimeProvider();
        var id = JobId.New();
        var clock = new BridgeJobClock(id, 1000, time);
        var remaining = TimeSpan.FromMilliseconds(500);
        time.Advance(remaining);

        for (var revision = 1; revision <= 6; revision++)
        {
            var now = time.GetUtcNow();
            clock.Apply(new JobClockMessage(id, revision, now, now + remaining, Paused: true));
            time.Advance(TimeSpan.FromSeconds(3));
            Assert.False(clock.LeaseExpired);
            Assert.Equal(remaining, clock.Remaining);
        }

        var resumed = time.GetUtcNow();
        clock.Apply(new JobClockMessage(id, 7, resumed, resumed.AddSeconds(30), Paused: false));
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(TimeSpan.FromSeconds(28), clock.Remaining);
    }

    [Fact]
    public void Stale_frames_and_a_replacement_job_cannot_revive_a_lost_lease()
    {
        var time = new FakeTimeProvider();
        var id = JobId.New();
        var clock = new BridgeJobClock(id, 2000, time);
        var started = time.GetUtcNow();
        clock.Apply(new JobClockMessage(id, 2, started, started.AddSeconds(5), Paused: true));
        time.Advance(TimeSpan.FromSeconds(2));
        clock.Apply(new JobClockMessage(id, 1, started, started.AddSeconds(1), Paused: false));
        clock.Apply(new JobClockMessage(JobId.New(), 3, started, started.AddSeconds(1), Paused: false));
        Assert.Equal(TimeSpan.FromSeconds(5), clock.Remaining);

        time.Advance(JobClockMessage.Lease);
        Assert.True(clock.LeaseExpired);
        var returned = time.GetUtcNow();
        clock.Apply(new JobClockMessage(id, 4, returned, returned.AddSeconds(30), Paused: false));
        Assert.True(clock.LeaseExpired);
        Assert.Equal(TimeSpan.Zero, clock.Remaining);

        var next = JobId.New();
        var replacement = new BridgeJobClock(next, 2000, time);
        replacement.Apply(new JobClockMessage(id, 5, returned, returned.AddSeconds(30), Paused: false));
        Assert.Equal(TimeSpan.FromSeconds(2), replacement.Remaining);
    }

    [Fact]
    public void A_fresh_clock_snapshot_cannot_reverse_explicit_input_release()
    {
        var time = new FakeTimeProvider();
        var id = JobId.New();
        var clock = new BridgeJobClock(id, 2000, time);
        using var hold = new FrameInputHold(Environment.ProcessId, 0, TimeSpan.FromSeconds(2), (_, _) => { }, clock);
        hold.Release("release-input");

        var now = time.GetUtcNow();
        clock.Apply(new JobClockMessage(id, 1, now, now.AddSeconds(30), Paused: false));
        Assert.Equal(TimeSpan.FromSeconds(30), clock.Remaining);
        Assert.False(hold.IsHolding);
        Assert.Equal("release-input", hold.Reason);
    }

    [Fact]
    public void Transit_time_does_not_extend_a_running_deadline_or_a_lease()
    {
        var time = new FakeTimeProvider();
        var id = JobId.New();
        var clock = new BridgeJobClock(id, 2000, time);
        var sampled = time.GetUtcNow();
        time.Advance(TimeSpan.FromSeconds(2));
        clock.Apply(new JobClockMessage(id, 1, sampled, sampled.AddSeconds(8), Paused: false));
        Assert.Equal(TimeSpan.FromSeconds(6), clock.Remaining);

        time.Advance(JobClockMessage.Lease - TimeSpan.FromSeconds(2));
        Assert.True(clock.LeaseExpired);
    }
}
