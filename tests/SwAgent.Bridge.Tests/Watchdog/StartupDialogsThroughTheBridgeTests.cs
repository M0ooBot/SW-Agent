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
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { WorkerArgs = Starting, Windows = windows, DialogText = text, DialogInspector = inspector });
        var notices = new ConcurrentQueue<string>();
        bridge.Host.Notice += notices.Enqueue;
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
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { WorkerArgs = Starting, Windows = windows, DialogText = text, DialogInspector = inspector });
        var notices = new ConcurrentQueue<string>();
        bridge.Host.Notice += notices.Enqueue;
        await using var agent = await bridge.ConnectAsync();

        await Until(() => !inspector.Presses.IsEmpty, "the press");
        await Until(() => bridge.Host.Supervisor.Snapshot().Health?.Warnings.Any(w => w.Kind == HealthKind.Acknowledged) == true, "the health entry");
        var (status, _) = await agent.CallAsync("sw_status");
        Assert.NotEqual("waiting_on_dialog", status["connection"]!.GetValue<string>());
        var entry = Assert.Single(status["health"]!["warnings"]!.AsArray(), w => w!["kind"]!.GetValue<string>() == "acknowledged")!;
        Assert.Equal((Pid, "SOLIDWORKS Design", KnownDialogs.ToolbarInconsistentText, "toolbar-inconsistent", false),
            (entry["pid"]!.GetValue<int>(), entry["title"]!.GetValue<string>(), entry["text"]!.GetValue<string>(), entry["pattern"]!.GetValue<string>(), entry["restart"]!.GetValue<bool>()));
        Assert.Equal("ok", status["health"]!["state"]!.GetValue<string>()); // a record, not a warning
        await Until(() => notices.Any(n => n.StartsWith("SW-Agent clicked OK on: “SOLIDWORKS Design”", StringComparison.Ordinal)), "the tray's notice");
        Assert.Equal((box, "OK"), Assert.Single(inspector.Presses));
        Assert.True(bridge.Log.Has("dialog.acknowledged"));
        Assert.True(bridge.Log.Has("health.warning"));
    }
}
