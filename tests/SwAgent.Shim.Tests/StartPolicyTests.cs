using SwAgent.Core;
using Xunit;

namespace SwAgent.Shim.Tests;

/// <summary>When the shim triggers the bridge's task and what calls get meanwhile (SPEC/02 §10.3, §11.2, §11.3, §11.6).</summary>
public sealed class StartPolicyTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 19, 10, 0, 0, TimeSpan.Zero);

    private bool _quit;
    private StartFailure? _failed;

    /// <summary>A policy whose session has had its first look (before it, a start always counts as under way).</summary>
    private StartPolicy Policy()
    {
        var policy = new StartPolicy(ShimTimings.Default, () => _quit, () => _failed);
        policy.Looked();
        return policy;
    }

    [Fact]
    public void The_spec_values_are_the_defaults()
    {
        var t = ShimTimings.Default;
        Assert.Equal(TimeSpan.FromSeconds(20), t.CallWait);
        Assert.Equal(TimeSpan.FromMilliseconds(100), t.ProbeFirst);
        Assert.Equal(TimeSpan.FromSeconds(1), t.ProbeMax);
        Assert.Equal(TimeSpan.FromSeconds(2), t.ProbeIdle);
        Assert.Equal(TimeSpan.FromSeconds(30), t.TriggerInterval);
        Assert.Equal(TimeSpan.FromMinutes(10), t.TriggerIntervalMax);
        Assert.Equal(TimeSpan.FromSeconds(30), t.StartWindow);
        Assert.Equal(TimeSpan.FromSeconds(2), t.DisabledRetry);
        Assert.Equal(TimeSpan.FromSeconds(30), t.NotOwnedRetry);
        Assert.Equal(TimeSpan.FromMilliseconds(500), t.RunningRetry);
    }

    [Fact]
    public void The_interval_starts_at_30_s_and_doubles_up_to_10_minutes_until_a_bridge_is_reached()
    {
        var policy = Policy();
        var now = T0;
        Assert.True(policy.ShouldTrigger(now));
        var seen = new List<TimeSpan>();
        for (var i = 0; i < 8; i++)
        {
            policy.Triggered(TriggerOutcome.Started, now);
            seen.Add(policy.Interval);
            Assert.False(policy.ShouldTrigger(now + policy.Interval - TimeSpan.FromSeconds(1)));
            now += policy.Interval;
            Assert.True(policy.ShouldTrigger(now));
        }
        Assert.Equal([30, 60, 120, 240, 480, 600, 600, 600], seen.Select(s => (int)s.TotalSeconds));

        policy.Reached();
        Assert.True(policy.ShouldTrigger(now));
        policy.Triggered(TriggerOutcome.Started, now);
        Assert.Equal(TimeSpan.FromSeconds(30), policy.Interval);
    }

    [Fact]
    public void A_start_is_under_way_for_30_s_after_a_trigger_or_a_drop()
    {
        var policy = Policy();
        Assert.False(policy.StartUnderWay(T0));
        policy.Triggered(TriggerOutcome.Started, T0);
        Assert.True(policy.StartUnderWay(T0 + TimeSpan.FromSeconds(29)));
        Assert.False(policy.StartUnderWay(T0 + TimeSpan.FromSeconds(31)));
        policy.Reached();
        policy.Dropped(T0 + TimeSpan.FromSeconds(40));
        Assert.True(policy.StartUnderWay(T0 + TimeSpan.FromSeconds(50)));
        Assert.Equal(BridgeUnavailable.StartingTimedOut(), policy.Answer(T0 + TimeSpan.FromSeconds(50)));
    }

    [Fact]
    public void A_disabled_task_is_an_update_tried_every_2_s_without_doubling()
    {
        var policy = Policy();
        policy.Triggered(TriggerOutcome.Disabled, T0);
        Assert.True(policy.Updating);
        Assert.True(policy.StartUnderWay(T0 + TimeSpan.FromMinutes(5)));
        Assert.Equal(BridgeUnavailable.BeingUpdated(), policy.Answer(T0));
        Assert.False(policy.ShouldTrigger(T0 + TimeSpan.FromSeconds(1)));
        Assert.True(policy.ShouldTrigger(T0 + TimeSpan.FromSeconds(2)));
        policy.Triggered(TriggerOutcome.Disabled, T0 + TimeSpan.FromSeconds(2));
        policy.Triggered(TriggerOutcome.Started, T0 + TimeSpan.FromSeconds(4));
        Assert.False(policy.Updating);
        Assert.Equal(TimeSpan.FromSeconds(30), policy.Interval);
    }

    [Fact]
    public void A_task_running_already_is_looked_at_again_soon_without_touching_the_interval()
    {
        var policy = Policy();
        policy.Triggered(TriggerOutcome.Started, T0);
        policy.Reached();
        policy.Dropped(T0 + TimeSpan.FromMinutes(1));
        // A killed bridge Task Scheduler has not seen end yet: Run would be ignored.
        policy.Triggered(TriggerOutcome.Running, T0 + TimeSpan.FromMinutes(1));
        Assert.True(policy.StartUnderWay(T0 + TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(29)));
        Assert.False(policy.ShouldTrigger(T0 + TimeSpan.FromMinutes(1) + TimeSpan.FromMilliseconds(400)));
        Assert.True(policy.ShouldTrigger(T0 + TimeSpan.FromMinutes(1) + TimeSpan.FromMilliseconds(500)));
        policy.Triggered(TriggerOutcome.Started, T0 + TimeSpan.FromMinutes(1) + TimeSpan.FromMilliseconds(500));
        Assert.Equal(TimeSpan.FromSeconds(30), policy.Interval);
        Assert.Equal(BridgeUnavailable.StartingTimedOut(), policy.Answer(T0 + TimeSpan.FromMinutes(2)));
    }

    [Fact]
    public void A_task_running_for_longer_than_the_start_window_stops_counting_as_a_start_under_way()
    {
        // Review B2 #6: a bridge hung while starting keeps its task Running with no pipe; the shim must not wait and poll forever.
        var policy = Policy();
        policy.Triggered(TriggerOutcome.Running, T0);
        Assert.True(policy.StartUnderWay(T0 + TimeSpan.FromSeconds(29)));
        Assert.True(policy.ShouldTrigger(T0 + TimeSpan.FromMilliseconds(500)));
        policy.Triggered(TriggerOutcome.Running, T0 + TimeSpan.FromSeconds(29.5)); // still running: continuous

        Assert.False(policy.StartUnderWay(T0 + TimeSpan.FromSeconds(30)));
        Assert.Equal(BridgeUnavailable.StartingTimedOut(), policy.Answer(T0 + TimeSpan.FromSeconds(30)));
        // Looked at once per interval now, not every 500 ms.
        Assert.False(policy.ShouldTrigger(T0 + TimeSpan.FromSeconds(30)));
        Assert.False(policy.ShouldTrigger(T0 + TimeSpan.FromSeconds(59)));
        Assert.True(policy.ShouldTrigger(T0 + TimeSpan.FromSeconds(59.5)));
        policy.Triggered(TriggerOutcome.Running, T0 + TimeSpan.FromSeconds(60));
        Assert.False(policy.StartUnderWay(T0 + TimeSpan.FromSeconds(60)));
        Assert.Equal(TimeSpan.FromSeconds(30), policy.Interval); // nothing was run: no doubling

        // Another outcome ends the run of Running; a later Running is young again.
        policy.Triggered(TriggerOutcome.Started, T0 + TimeSpan.FromSeconds(90));
        policy.Triggered(TriggerOutcome.Running, T0 + TimeSpan.FromSeconds(200));
        Assert.True(policy.StartUnderWay(T0 + TimeSpan.FromSeconds(220)));
        Assert.True(policy.ShouldTrigger(T0 + TimeSpan.FromSeconds(200.5)));
    }

    [Fact]
    public void Before_the_first_look_a_start_is_under_way_unless_a_hold_says_none_will_come()
    {
        var policy = new StartPolicy(ShimTimings.Default, () => _quit, () => _failed);
        Assert.True(policy.StartUnderWay(T0));
        _quit = true;
        Assert.False(policy.StartUnderWay(T0));
        _quit = false;
        policy.Looked();
        Assert.False(policy.StartUnderWay(T0));
    }

    [Fact]
    public void A_trigger_in_progress_and_a_pipe_seen_are_starts_under_way()
    {
        var policy = Policy();
        policy.BeginTrigger();
        Assert.True(policy.StartUnderWay(T0 + TimeSpan.FromHours(1)));
        policy.Triggered(TriggerOutcome.Missing, T0);
        Assert.False(policy.StartUnderWay(T0));

        policy.PipeSeen(T0 + TimeSpan.FromMinutes(1));
        Assert.True(policy.StartUnderWay(T0 + TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(29)));
        Assert.False(policy.StartUnderWay(T0 + TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(30)));
        policy.PipeSeen(T0 + TimeSpan.FromMinutes(2));
        policy.Reached();
        Assert.False(policy.StartUnderWay(T0 + TimeSpan.FromMinutes(2)));
    }

    [Fact]
    public void A_missing_task_says_no_start_is_possible()
    {
        var policy = Policy();
        policy.Triggered(TriggerOutcome.Missing, T0);
        Assert.False(policy.StartUnderWay(T0));
        Assert.Equal(BridgeUnavailable.NoStartPossible(), policy.Answer(T0));
    }

    [Fact]
    public void Quit_by_user_holds_every_trigger()
    {
        _quit = true;
        var policy = Policy();
        Assert.False(policy.ShouldTrigger(T0));
        Assert.False(policy.StartUnderWay(T0));
        Assert.Equal(BridgeUnavailable.QuitFromTray(), policy.Answer(T0));
        _quit = false;
        Assert.True(policy.ShouldTrigger(T0));
    }

    [Fact]
    public void A_start_failure_holds_for_10_minutes()
    {
        _failed = new StartFailure(T0, "the pipe is taken");
        var policy = Policy();
        Assert.False(policy.ShouldTrigger(T0 + TimeSpan.FromMinutes(9)));
        Assert.Equal(BridgeUnavailable.StartFailed("the pipe is taken"), policy.Answer(T0 + TimeSpan.FromMinutes(9)));
        Assert.True(policy.ShouldTrigger(T0 + TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public void Every_text_is_the_specs()
    {
        Assert.Equal("SW-Agent is not running and could not be started (its scheduled task is missing; run the dev install again, or start SW-Agent by hand); this session connects by itself once it runs", BridgeUnavailable.NoStartPossible().Message);
        Assert.Equal("SW-Agent was quit from its tray icon; start it again to use the SolidWorks tools (this session connects by itself)", BridgeUnavailable.QuitFromTray().Message);
        Assert.Equal("SW-Agent answered with another MCP protocol version than this session uses; restart the agent session", BridgeUnavailable.ProtocolMismatch().Message);
        Assert.Equal("SW-Agent failed to start: x; this session connects by itself once it runs", BridgeUnavailable.StartFailed("x.").Message);
        Assert.All(new[] { BridgeUnavailable.StartingTimedOut(), BridgeUnavailable.BeingUpdated(), BridgeUnavailable.NoStartPossible(), BridgeUnavailable.QuitFromTray(), BridgeUnavailable.ProtocolMismatch(), BridgeUnavailable.Refused("r"), BridgeUnavailable.PipeNotOwned("d"), BridgeUnavailable.StartFailed("x") },
            why => Assert.DoesNotContain("/mcp", why.Message, StringComparison.Ordinal));
    }
}
