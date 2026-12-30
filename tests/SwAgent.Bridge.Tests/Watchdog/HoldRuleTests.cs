using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Watchdog;
using SwAgent.Core.Jobs;
using Xunit;

namespace SwAgent.Bridge.Tests.Watchdog;

/// <summary>SPEC/02 §5.3's held rule, a dialog being seen (the supervisor asks only then, WorkerSupervisorTests): a heartbeat within 3 s, carrying inComCallSince at least 2 s old.</summary>
public sealed class HoldRuleTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 19, 10, 0, 0, TimeSpan.Zero);
    private static readonly JobId Job = JobId.New();

    private static Heartbeat Beat(JobId job, double? callAge) =>
        new(job, 0, callAge is null ? null : Now, callAge is { } age ? TimeSpan.FromSeconds(age) : null);

    private static bool Held(Heartbeat? beat, double sinceBeat) => HoldRule.IsHeld(Job, beat, TimeSpan.FromSeconds(sinceBeat));

    [Fact]
    public void A_dialog_and_a_fresh_heartbeat_in_a_call_two_seconds_old_is_held()
    {
        Assert.True(Held(Beat(Job, 1), 1));
        Assert.True(Held(Beat(Job, 297), 3)); // 3 s is still fresh
    }

    [Fact]
    public void A_call_under_two_seconds_old_is_not_held_yet()
    {
        Assert.False(Held(Beat(Job, 1.9), 0));
    }

    [Fact]
    public void A_heartbeat_with_no_call_is_not_held()
    {
        // The job loops outside COM: it is killed at its deadline even while a dialog is up.
        Assert.False(Held(Beat(Job, null), 0));
    }

    [Fact]
    public void A_stale_heartbeat_is_not_held()
    {
        Assert.False(Held(Beat(Job, 57), 3.1));
        Assert.False(Held(null, 0));
    }

    [Fact]
    public void Another_jobs_heartbeat_is_not_held()
    {
        Assert.False(Held(Beat(JobId.New(), 60), 0));
    }

    [Fact]
    public void A_clock_set_back_during_a_held_call_leaves_it_held()
    {
        var time = new SteppedBackClock(Now);
        var since = time.GetUtcNow();
        time.Advance(TimeSpan.FromSeconds(5));
        var first = Heartbeat.Next(null, Job, since, time);
        time.SetBack = TimeSpan.FromHours(1);
        time.Advance(TimeSpan.FromSeconds(1));

        var next = Heartbeat.Next(first, Job, since, time);

        Assert.True(HoldRule.IsHeld(Job, next, TimeSpan.Zero));
        Assert.Equal(TimeSpan.FromSeconds(6), next.CallAge);
    }
}
