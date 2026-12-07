using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Watchdog;
using Xunit;

namespace SwAgent.Bridge.Tests.Watchdog;

/// <summary>
/// A SolidWorks that shows a dialog while it starts, through a whole bridge over a fake worker, a recorded desktop and a
/// fake dialog inspector (SPEC/11 §14): a known informational message is answered, recorded in the health history and
/// told in the tray; any other dialog is left alone and reported as <c>waiting_on_dialog</c>, and a call is told about it.
/// </summary>
public sealed class StartupDialogsThroughTheBridgeTests
{
    private const int Pid = 4242;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    // The fake worker sees the SolidWorks, still starting: nothing is attached.
    private static readonly string[] Starting = ["--fake-instances", "4242", "--fake-unusable", "4242"];

    private static Task Until(Func<bool> condition, string what) => FakeWorkers.Until(condition, Wait, what);

    [Fact]
    public async Task An_ok_cancel_dialog_holding_the_start_is_never_answered_and_is_reported_as_waiting_on_dialog()
    {
        var windows = new FakeWindows();
        windows.StartupDialog(Pid, "SOLIDWORKS");
        var text = new FakeDialogText();
        text.Set(FakeWindows.DialogOf(Pid), "Do you want to load SOLIDWORKS Simulation?");
        var inspector = new FakeDialogInspector();
        inspector.Show(FakeWindows.DialogOf(Pid), Pid, "SOLIDWORKS", "Do you want to load SOLIDWORKS Simulation?",
            new DialogButton("OK", true), new DialogButton("Cancel", true));
        var notices = new ConcurrentQueue<string>();
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            WorkerArgs = Starting, Windows = windows, DialogText = text, DialogInspector = inspector, BeforeHostStart = host => host.Notice += notices.Enqueue,
        });
        await using var agent = await bridge.ConnectAsync();

        JsonObject status = [];
        await Until(() =>
        {
            (status, _) = agent.CallAsync("sw_status").GetAwaiter().GetResult();
            return status["connection"]?.GetValue<string>() == "waiting_on_dialog" && status["dialog"]?["text"] is not null;
        }, "waiting_on_dialog with the dialog's text");
        Assert.Equal(("SOLIDWORKS", "Do you want to load SOLIDWORKS Simulation?"), (status["dialog"]!["title"]!.GetValue<string>(), status["dialog"]!["text"]!.GetValue<string>()));
        Assert.Contains("cannot finish starting", status["summary"]!.GetValue<string>(), StringComparison.Ordinal);

        var (call, isError) = await agent.CallAsync("sw_query", new { code = "1" });
        Assert.True(isError);
        Assert.Equal("sw_modal_dialog", call["error"]!["code"]!.GetValue<string>()); // told at once, not a silent wait for an attach
        Assert.Contains("cannot finish starting", call["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);

        await Until(() => notices.Any(n => n.Contains("is waiting for an answer", StringComparison.Ordinal)), "the tray's notice");
        Assert.Single(notices, n => n.Contains("is waiting for an answer", StringComparison.Ordinal));
        Assert.Empty(inspector.Presses);
        Assert.True(bridge.Log.Has("dialog.leftAlone"));
    }

    [Fact]
    public async Task The_toolbar_message_holding_the_start_is_answered_recorded_and_told_once()
    {
        var windows = new FakeWindows();
        windows.StartupDialog(Pid);
        var box = FakeWindows.DialogOf(Pid);
        var text = new FakeDialogText();
        text.Set(box, KnownDialogs.ToolbarInconsistentText);
        var inspector = new FakeDialogInspector { Closed = _ => windows.Splash(Pid) };
        inspector.Show(box, Pid, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, new DialogButton("OK", true));
        var notices = new ConcurrentQueue<string>();
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            WorkerArgs = Starting, Windows = windows, DialogText = text, DialogInspector = inspector, BeforeHostStart = host => host.Notice += notices.Enqueue,
        });
        await using var agent = await bridge.ConnectAsync();

        await Until(() => !inspector.Presses.IsEmpty, "the press");
        await Until(() => bridge.Host.Supervisor.Snapshot().Health?.Warnings.Any(w => w.Kind == HealthKind.Acknowledged) == true, "the health entry");
        var (status, _) = await agent.CallAsync("sw_status");
        // Once the box is answered, the start may already be past its connection answer (null) or on to attaching: either is not waiting.
        Assert.NotEqual("waiting_on_dialog", status["connection"]?.GetValue<string>());
        var entry = Assert.Single(status["health"]!["warnings"]!.AsArray(), w => w!["kind"]!.GetValue<string>() == "acknowledged")!;
        Assert.Equal((Pid, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, "toolbar-inconsistent", false),
            (entry["pid"]!.GetValue<int>(), entry["title"]!.GetValue<string>(), entry["text"]!.GetValue<string>(), entry["pattern"]!.GetValue<string>(), entry["restart"]!.GetValue<bool>()));
        Assert.Equal("ok", status["health"]!["state"]!.GetValue<string>()); // a record, not a warning
        await Until(() => notices.Any(n => n.StartsWith("SW-Agent clicked", StringComparison.Ordinal)), "the tray's notice");
        Assert.True(notices.Count(n => n.StartsWith("SW-Agent clicked OK on “SOLIDWORKS Design” (SolidWorks PID 4242, a known informational message). It said: Toolbar information", StringComparison.Ordinal)) == 1,
            string.Join(" | ", notices));
        Assert.Equal((box, "OK"), Assert.Single(inspector.Presses));
        Assert.True(bridge.Log.Has("dialog.acknowledged"));
        Assert.True(bridge.Log.Has("health.warning"));
    }

    [Fact]
    public async Task A_solidworks_that_has_started_but_refused_the_attach_is_not_watched_as_starting()
    {
        // Its frame may not even be shown on this desktop; what matters is the worker's reason (review I4).
        var windows = new FakeWindows();
        windows.StartupDialog(Pid, "Save As");
        var inspector = new FakeDialogInspector();
        inspector.Show(FakeWindows.DialogOf(Pid), Pid, "Save As", "Save the document?", new DialogButton("Save", true), new DialogButton("Cancel", true));
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            WorkerArgs = ["--fake-instances", "4242", "--fake-refused", "4242"], Windows = windows, DialogInspector = inspector,
        });
        await using var agent = await bridge.ConnectAsync();
        await Until(() => bridge.Host.Supervisor.Snapshot().Instances?.List.Count == 1, "the instances report");
        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken); // several watchdog looks
        var (status, _) = await agent.CallAsync("sw_status");
        Assert.Equal("no_solidworks", status["connection"]!.GetValue<string>());
        Assert.Null(status["dialog"]);
        Assert.Empty(inspector.Presses);
        Assert.False(bridge.Log.Has("watchdog.startupDialog"));
    }

    [Fact]
    public async Task While_a_starting_solidworks_is_pinned_another_ones_dialog_is_not_the_slots_state()
    {
        var windows = new FakeWindows();
        const int other = 5151;
        var box = FakeWindows.DialogOf(other);
        windows.StartupDialog(other, "SOLIDWORKS");
        var inspector = new FakeDialogInspector();
        inspector.Show(box, other, "SOLIDWORKS", "Load SOLIDWORKS Simulation again?", new DialogButton("Yes", true), new DialogButton("No", true));
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            WorkerArgs = ["--fake-instances", "4242,5151", "--fake-unusable", "4242,5151"], Windows = windows, DialogInspector = inspector,
        });
        await using var agent = await bridge.ConnectAsync();
        await Until(() => agent.CallAsync("sw_status").GetAwaiter().GetResult().Item1["connection"]?.GetValue<string>() == "waiting_on_dialog",
            "unpinned: the other one's startup dialog is the slot's state");

        Assert.Null(await bridge.Host.PinAsync(new SwAgent.Core.Ipc.InstanceRef(Pid, new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero))));
        JsonObject status = [];
        await Until(() =>
        {
            (status, _) = agent.CallAsync("sw_status").GetAwaiter().GetResult();
            return status["connection"]?.GetValue<string>() == "no_solidworks";
        }, "pinned to the one showing nothing: waiting for it, not on the other one's dialog");
        Assert.Null(status["dialog"]);
        Assert.Contains("waiting for the pinned SolidWorks (PID 4242)", status["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(inspector.Presses);
    }
}
