using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Watchdog;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Bridge.Tests.Watchdog;

/// <summary>
/// The health history through a whole bridge over fake workers, a recorded desktop and a recorded Application log
/// (issue #12): what the watchdog saw and what a job result said reach the next agent call through <c>sw_status</c>,
/// and an internal fault is not a lost SolidWorks.
/// </summary>
public sealed class HealthThroughTheBridgeTests
{
    private const int Pid = 4242;
    private const string RollbackText = "One of the components of this assembly is in rollback state. The assembly is inaccessible now.";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly DateTimeOffset Started = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero); // the fake worker's SolidWorks

    private static Task Until(Func<bool> condition, string what) => FakeWorkers.Until(condition, Wait, what);

    private static string[] Attached => ["--fake-attached", Pid.ToString(CultureInfo.InvariantCulture)];

    private static JsonObject Health(JsonObject status) => status["health"]!.AsObject();

    private static string Summary(JsonObject status) => status["summary"]!.GetValue<string>();

    [Fact]
    public async Task A_call_solidworks_faulted_inside_is_sw_faulted_and_sw_status_recommends_a_restart_while_still_attached()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { WorkerArgs = Attached });
        var notices = new ConcurrentQueue<string>();
        bridge.Host.Notice += notices.Enqueue;
        await using var agent = await bridge.ConnectAsync();

        var (before, _) = await agent.CallAsync("sw_status");
        Assert.Equal("ok", Health(before)["state"]!.GetValue<string>());
        Assert.Empty(Health(before)["warnings"]!.AsArray());

        var (faulted, isError) = await agent.CallAsync("sw_query", new { code = "fault" });
        Assert.True(isError);
        Assert.Equal("sw_faulted", faulted["error"]!["code"]!.GetValue<string>());

        var (status, _) = await agent.CallAsync("sw_status");
        Assert.Equal("attached", status["connection"]!.GetValue<string>()); // not lost: SolidWorks still runs
        var health = Health(status);
        Assert.Equal(("restart_recommended", Pid), (health["state"]!.GetValue<string>(), health["pid"]!.GetValue<int>()));
        Assert.Equal(Started, DateTimeOffset.Parse(health["started"]!.GetValue<string>(), CultureInfo.InvariantCulture));
        var fault = Assert.Single(health["warnings"]!.AsArray())!;
        Assert.Equal(("fault", Pid, true), (fault["kind"]!.GetValue<string>(), fault["pid"]!.GetValue<int>(), fault["restart"]!.GetValue<bool>()));
        Assert.Contains("0x80010105", fault["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("Health: restart recommended", Summary(status), StringComparison.Ordinal);
        Assert.Contains(notices, n => n.Contains("restart SolidWorks", StringComparison.Ordinal));
        Assert.True(bridge.Log.Has("health.warning"));

        // Sticky: a later call works, and sw_status still says so.
        var (later, laterError) = await agent.CallAsync("sw_query", new { code = "1" });
        Assert.False(laterError, later.ToJsonString());
        var (still, _) = await agent.CallAsync("sw_status");
        Assert.Equal("restart_recommended", Health(still)["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_fault_a_job_reported_under_another_code_is_recorded_from_its_finding_and_told_once()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { WorkerArgs = Attached });
        var notices = new ConcurrentQueue<string>();
        bridge.Host.Notice += notices.Enqueue;
        await using var agent = await bridge.ConnectAsync();

        var (failed, isError) = await agent.CallAsync("sw_query", new { code = "fault-in-preflight" });
        Assert.True(isError);
        Assert.Equal("preflight_failed", failed["error"]!["code"]!.GetValue<string>()); // the code the bridge's change records rely on stays

        await Until(() => bridge.Host.Supervisor.Snapshot().Health?.State == HealthState.RestartRecommended, "the fault");
        var (status, _) = await agent.CallAsync("sw_status");
        Assert.Equal("fault", Assert.Single(Health(status)["warnings"]!.AsArray())!["kind"]!.GetValue<string>());
        Assert.Equal("attached", status["connection"]!.GetValue<string>());
        await Until(() => !notices.IsEmpty, "the tray notice");
        Assert.Single(notices, n => n.Contains("RPC_E_SERVERFAULT", StringComparison.Ordinal) || n.Contains("restart SolidWorks", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_fault_a_job_caught_and_carried_on_past_is_a_warning_with_no_tray_notice()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { WorkerArgs = Attached });
        var notices = new ConcurrentQueue<string>();
        bridge.Host.Notice += notices.Enqueue;
        await using var agent = await bridge.ConnectAsync();

        var (value, isError) = await agent.CallAsync("sw_query", new { code = "fault-caught" });
        Assert.False(isError, value.ToJsonString());
        await Until(() => bridge.Host.Supervisor.Snapshot().Health?.State == HealthState.Warning, "the warning");
        var (status, _) = await agent.CallAsync("sw_status");
        var health = Health(status);
        Assert.Equal(("warning", true), (health["state"]!.GetValue<string>(), health["attached"]!.GetValue<bool>()));
        var caught = Assert.Single(health["warnings"]!.AsArray())!;
        Assert.Equal(("caught_fault", false), (caught["kind"]!.GetValue<string>(), caught["restart"]!.GetValue<bool>()));
        Assert.Contains("a job caught and carried on past", Summary(status), StringComparison.Ordinal);
        Assert.DoesNotContain(notices, n => n.Contains("SolidWorks", StringComparison.Ordinal) && n.Contains("restart", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_rollback_lock_dialog_is_named_while_up_and_kept_after_it_closes()
    {
        var windows = new FakeWindows();
        windows.Frame(Pid);
        var text = new FakeDialogText();
        text.Set(FakeWindows.DialogOf(Pid), RollbackText);
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { WorkerArgs = Attached, Windows = windows, DialogText = text });
        await using var agent = await bridge.ConnectAsync();
        var supervisor = bridge.Host.Supervisor;

        windows.Dialog(Pid, "SOLIDWORKS");
        await Until(() => supervisor.Snapshot().UserDialog?.Text is not null, "the dialog's text");
        await Until(() => supervisor.Snapshot().Health?.State == HealthState.RestartRecommended, "the health warning");
        var (up, _) = await agent.CallAsync("sw_status");
        Assert.Equal(("SOLIDWORKS", RollbackText), (up["userDialog"]!["title"]!.GetValue<string>(), up["userDialog"]!["text"]!.GetValue<string>()));
        Assert.Contains("locked in rollback state", Summary(up), StringComparison.Ordinal);
        Assert.DoesNotContain("reads of open documents go on", Summary(up), StringComparison.Ordinal);
        Assert.DoesNotContain("Health:", Summary(up), StringComparison.Ordinal); // the dialog is said once

        windows.Close(Pid);
        await Until(() => supervisor.Snapshot().UserDialog is null, "the dialog closed");
        var (after, _) = await agent.CallAsync("sw_status");
        Assert.Null(after["userDialog"]);
        var warning = Assert.Single(Health(after)["warnings"]!.AsArray())!;
        Assert.Equal(("dialog", "assembly-rollback-lock", RollbackText),
            (warning["kind"]!.GetValue<string>(), warning["pattern"]!.GetValue<string>(), warning["text"]!.GetValue<string>()));
        Assert.Contains("Health: restart recommended: SolidWorks showed “SOLIDWORKS”", Summary(after), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_hang_window_is_reported_after_solidworks_answers_again()
    {
        var windows = new FakeWindows();
        windows.Frame(Pid);
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { WorkerArgs = Attached, Windows = windows });
        await using var agent = await bridge.ConnectAsync();
        var supervisor = bridge.Host.Supervisor;

        windows.Hang(Pid, true);
        await Until(() => supervisor.Snapshot().NotResponding, "the hang");
        windows.Hang(Pid, false);
        await Until(() => supervisor.Snapshot() is { NotResponding: false, Health.Warnings: [{ Until: not null }] }, "the hang's end");

        var (status, _) = await agent.CallAsync("sw_status");
        var health = Health(status);
        Assert.Equal("warning", health["state"]!.GetValue<string>());
        var hang = Assert.Single(health["warnings"]!.AsArray())!;
        Assert.Equal(("hang", false, false), (hang["kind"]!.GetValue<string>(), hang["ongoing"]!.GetValue<bool>(), hang["restart"]!.GetValue<bool>()));
        Assert.True(hang["seconds"]!.GetValue<long>() >= 1);
        Assert.Contains("Health: SolidWorks stopped responding 1 time lately", Summary(status), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_crash_windows_logged_for_the_attached_solidworks_reaches_sw_status_and_the_user()
    {
        var events = new FakeAppEvents();
        events.Crash(Pid + 1, Started, Started.AddHours(1)); // another SolidWorks
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { WorkerArgs = Attached, AppEvents = events });
        var notices = new ConcurrentQueue<string>();
        bridge.Host.Notice += notices.Enqueue;
        await using var agent = await bridge.ConnectAsync();
        events.Crash(Pid, Started, Started.AddHours(1)); // read within the watchdog's next interval

        await Until(() => bridge.Host.Supervisor.Snapshot().Health?.State == HealthState.RestartRecommended, "the crash report");
        var (status, _) = await agent.CallAsync("sw_status");
        var crash = Assert.Single(Health(status)["warnings"]!.AsArray())!;
        Assert.Equal(("crash", Pid), (crash["kind"]!.GetValue<string>(), crash["pid"]!.GetValue<int>()));
        Assert.Contains("slduiu.dll", crash["message"]!.GetValue<string>(), StringComparison.Ordinal);
        await Until(() => notices.Any(n => n.Contains("Windows logged a crash of SolidWorks", StringComparison.Ordinal)), "the tray notice");
    }
}

/// <summary>Which SolidWorks a job's fault is credited to (issue #12).</summary>
public sealed class FaultedInstanceTests
{
    private static readonly DateTimeOffset Started = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_solidworks_attached_when_the_job_was_sent_wins_then_the_attached_one_then_the_last_one()
    {
        var job = SwAgent.Core.Jobs.JobId.New();
        var sentTo = new InstanceRef(1, Started);
        var attached = new StateMessage(ConnectionState.Attached, 2, Started, "34.0.0");
        Assert.Equal(sentTo, WorkerSupervisor.FaultedInstance((job, sentTo), job, attached, (3, Started)));
        // A job sent while no SolidWorks was attached (no record of it), or another job's record: the attached one.
        Assert.Equal(new InstanceRef(2, Started), WorkerSupervisor.FaultedInstance(null, job, attached, (3, Started)));
        Assert.Equal(new InstanceRef(2, Started), WorkerSupervisor.FaultedInstance((SwAgent.Core.Jobs.JobId.New(), sentTo), job, attached, (3, Started)));
        // Not attached now: the last one attached; none known: none.
        Assert.Equal(new InstanceRef(3, Started), WorkerSupervisor.FaultedInstance(null, job, new StateMessage(ConnectionState.Lost), (3, Started)));
        Assert.Null(WorkerSupervisor.FaultedInstance(null, job, null, null));
    }
}
