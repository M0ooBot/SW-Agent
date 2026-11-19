using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Tray;
using SwAgent.Bridge.Watchdog;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Bridge.Tests.Tray;

/// <summary>The tray's status line (SPEC/02 §14): the dialog holding a call, a kill waiting for one, a hung window.</summary>
public sealed class TrayStatusLineTests
{
    private static readonly DateTimeOffset When = new(2026, 11, 19, 9, 0, 0, TimeSpan.Zero);
    private static readonly SeenDialog Box = new(0x4321, "SOLIDWORKS", null, When);

    private static SupervisorSnapshot Snapshot(SeenDialog? held = null) =>
        new(BridgeState.Ready, When, null, null, 77, "0.1.0", ConnectionState.Attached, new StateMessage(ConnectionState.Attached, 4242, When, "34.0.0"), null,
            SlotAnswer.For(new SlotSituation(BridgeState.Ready, ConnectionState.Attached, ConnectionState.Attached, HeldDialog: held)));

    [Fact]
    public void It_names_the_dialog_holding_the_call()
    {
        Assert.Equal("Attached to SolidWorks 34.0.0 (PID 4242)", TrayIcon.StatusLine(Snapshot()));
        Assert.Equal("SolidWorks dialog waiting: “SOLIDWORKS”", TrayIcon.StatusLine(Snapshot(Box)));
    }

    [Fact]
    public void A_kill_waiting_for_the_dialog_says_which_to_answer()
    {
        Assert.Equal("SW-Agent will stop its call when you answer “SOLIDWORKS” in SolidWorks", TrayIcon.StatusLine(Snapshot(Box) with { KillWaitsFor = Box }));
    }

    [Fact]
    public void Stop_now_is_offered_unless_a_kill_already_waits_for_a_dialog_or_SW_Agent_quits()
    {
        Assert.True(TrayIcon.StopNowEnabled(Snapshot(), quitting: false));
        Assert.False(TrayIcon.StopNowEnabled(Snapshot(Box) with { KillWaitsFor = Box }, quitting: false));
        Assert.False(TrayIcon.StopNowEnabled(Snapshot(), quitting: true)); // asked, the stop not begun yet
        Assert.False(TrayIcon.StopNowEnabled(Snapshot() with { State = BridgeState.Stopping }, quitting: false));
    }

    [Fact]
    public void A_hung_main_window_is_added_and_changes_nothing_else()
    {
        Assert.Equal("Attached to SolidWorks 34.0.0 (PID 4242) · SolidWorks is not responding", TrayIcon.StatusLine(Snapshot() with { NotResponding = true }));
    }
}
