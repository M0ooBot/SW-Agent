using SwAgent.Bridge.Watchdog;
using SwAgent.Core.Jobs;
using Xunit;

namespace SwAgent.Bridge.Tests.Watchdog;

/// <summary>SPEC/02 §5.3's held rule: a dialog seen, a heartbeat within 3 s, carrying inComCallSince at least 2 s old.</summary>
public sealed class HoldRuleTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 19, 10, 0, 0, TimeSpan.Zero);
    private static readonly JobId Job = JobId.New();

    [Fact]
    public void A_dialog_and_a_fresh_heartbeat_in_a_call_two_seconds_old_is_held()
    {
        Assert.True(HoldRule.IsHeld(true, Job, new Heartbeat(Job, Now.AddSeconds(-1), Now.AddSeconds(-2)), Now));
        Assert.True(HoldRule.IsHeld(true, Job, new Heartbeat(Job, Now.AddSeconds(-3), Now.AddMinutes(-5)), Now)); // 3 s is still fresh
    }

    [Fact]
    public void No_dialog_holds_nothing()
    {
        Assert.False(HoldRule.IsHeld(false, Job, new Heartbeat(Job, Now, Now.AddMinutes(-1)), Now));
    }

    [Fact]
    public void A_call_under_two_seconds_old_is_not_held_yet()
    {
        Assert.False(HoldRule.IsHeld(true, Job, new Heartbeat(Job, Now, Now.AddSeconds(-1.9)), Now));
    }

    [Fact]
    public void A_heartbeat_with_no_call_is_not_held()
    {
        // The job loops outside COM: it is killed at its deadline even while a dialog is up.
        Assert.False(HoldRule.IsHeld(true, Job, new Heartbeat(Job, Now, null), Now));
    }

    [Fact]
    public void A_stale_heartbeat_is_not_held()
    {
        Assert.False(HoldRule.IsHeld(true, Job, new Heartbeat(Job, Now.AddSeconds(-3.1), Now.AddMinutes(-1)), Now));
        Assert.False(HoldRule.IsHeld(true, Job, null, Now));
    }

    [Fact]
    public void Another_jobs_heartbeat_is_not_held()
    {
        Assert.False(HoldRule.IsHeld(true, Job, new Heartbeat(JobId.New(), Now, Now.AddMinutes(-1)), Now));
    }
}
