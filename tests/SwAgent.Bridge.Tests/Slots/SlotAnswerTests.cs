using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Watchdog;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Bridge.Tests.Slots;

/// <summary>SPEC/02 §5.1's table, every row, first match wins.</summary>
public sealed class SlotAnswerTests
{
    private static readonly DateTimeOffset Since = new(2026, 11, 19, 9, 0, 0, TimeSpan.Zero);
    private static readonly InstanceRef Pin = new(5151, Since);
    private static readonly SeenDialog Box = new(0x4321, "SOLIDWORKS", "Rebuild errors occurred.", Since);

    private static readonly Dictionary<string, (SlotSituation Situation, string Row, SlotConnection? Connection, CallAnswer Call, string What)> Cases = new()
    {
        ["1"] = (new(BridgeState.Stopping, ConnectionState.Attached, ConnectionState.Attached), "1", SlotConnection.Attached, CallAnswer.Busy, "SW-Agent is shutting down"),
        ["1 with a held call"] = (new(BridgeState.Stopping, ConnectionState.Attached, ConnectionState.Attached, HeldDialog: Box), "1", SlotConnection.ModalDialog, CallAnswer.Busy, "SW-Agent is shutting down"),
        ["2"] = (new(BridgeState.StartFailed, null, ConnectionState.Lost), "2", SlotConnection.Lost, CallAnswer.Busy, "worker failed to start"),
        ["3"] = (new(BridgeState.LeftOpen, ConnectionState.Attached, ConnectionState.Attached), "3", SlotConnection.Attached, CallAnswer.Busy, "SolidWorks was left with documents open or settings changed; restart SolidWorks"),
        ["3, a dialog stayed up with nothing to replay"] = (new(BridgeState.LeftOpen, ConnectionState.Attached, ConnectionState.Attached, LeftOpenCause: LeftOpenCause.DialogStayedUp, LeftOpenDialog: "SOLIDWORKS"), "3", SlotConnection.Attached, CallAnswer.Busy,
            "a SolidWorks dialog (“SOLIDWORKS”) stayed up after a stopped call, with nothing left to undo: answer the dialog in SolidWorks, then use Retry in the SW-Agent tray menu"),
        ["3, unfinished"] = (new(BridgeState.LeftOpen, ConnectionState.Attached, ConnectionState.Attached, LeftOpenCause: LeftOpenCause.Unfinished), "3", SlotConnection.Attached, CallAnswer.Busy, "SolidWorks was left with documents open or settings changed; restart SolidWorks"),
        ["4"] = (new(BridgeState.WaitingForSolidWorks, null, ConnectionState.Attached, RecoveryDialog: Box), "4", SlotConnection.ModalDialog, CallAnswer.ModalDialog, "a SolidWorks dialog is waiting: “SOLIDWORKS”"),
        ["5, its first 5 s"] = (new(BridgeState.WaitingForSolidWorks, null, ConnectionState.Attached, WaitingWaitable: true), "5", SlotConnection.Unresponsive, CallAnswer.Wait, "waiting for SolidWorks to respond"),
        ["5, later"] = (new(BridgeState.WaitingForSolidWorks, null, ConnectionState.Attached), "5", SlotConnection.Unresponsive, CallAnswer.Busy, "waiting for SolidWorks to respond"),
        ["6"] = (new(BridgeState.Recycling, ConnectionState.Attached, ConnectionState.Attached), "6", SlotConnection.Attached, CallAnswer.Wait, "the SolidWorks worker is restarting"),
        ["7 recovering"] = (new(BridgeState.Recovering, null, ConnectionState.NoSolidWorks), "7", SlotConnection.NoSolidWorks, CallAnswer.Wait, "recovering after a stopped call"),
        ["7 recovering after a deadline kill"] = (new(BridgeState.Recovering, null, ConnectionState.Attached, UnresponsiveSinceKill: true), "7", SlotConnection.Unresponsive, CallAnswer.Wait, "recovering after a stopped call"),
        ["7 starting"] = (new(BridgeState.Starting, null, null), "7", null, CallAnswer.Wait, "the SolidWorks worker is starting"),
        ["7 not answering"] = (new(BridgeState.NotAnswering, null, null), "7", null, CallAnswer.Busy, "SolidWorks is not answering"),
        ["7a"] = (new(BridgeState.Ready, ConnectionState.Attached, ConnectionState.Attached, PinWaitingFor: Pin), "7a", SlotConnection.NoSolidWorks, CallAnswer.Busy, "waiting for the pinned SolidWorks (PID 5151) to finish starting"),
        ["8"] = (new(BridgeState.Ready, ConnectionState.NoSolidWorks, ConnectionState.NoSolidWorks), "8", SlotConnection.NoSolidWorks, CallAnswer.Run, "ready"),
        ["8 before any state"] = (new(BridgeState.Ready, null, null), "8", SlotConnection.NoSolidWorks, CallAnswer.Run, "ready"),
        ["9"] = (new(BridgeState.Ready, ConnectionState.Lost, ConnectionState.Lost), "9", SlotConnection.Lost, CallAnswer.Run, "ready"),
        ["10"] = (new(BridgeState.Ready, ConnectionState.Attached, ConnectionState.Attached, HeldDialog: Box), "10", SlotConnection.ModalDialog, CallAnswer.ModalDialog, "a SolidWorks dialog is waiting: “SOLIDWORKS”"),
        ["10 before 11"] = (new(BridgeState.Ready, ConnectionState.Attached, ConnectionState.Attached, HeldDialog: Box, PastDeadline: true), "10", SlotConnection.ModalDialog, CallAnswer.ModalDialog, "a SolidWorks dialog is waiting: “SOLIDWORKS”"),
        ["11"] = (new(BridgeState.Ready, ConnectionState.Attached, ConnectionState.Attached, PastDeadline: true), "11", SlotConnection.Unresponsive, CallAnswer.Busy, "SolidWorks is not responding"),
        ["12"] = (new(BridgeState.Ready, ConnectionState.Attached, ConnectionState.Attached), "12", SlotConnection.Attached, CallAnswer.Run, "ready"),
        ["12, a starting SolidWorks's dialog beside the attached one"] = (new(BridgeState.Ready, ConnectionState.Attached, ConnectionState.Attached, StartupDialog: Box), "12", SlotConnection.Attached, CallAnswer.Run, "ready"),
        ["8a"] = (new(BridgeState.Ready, ConnectionState.NoSolidWorks, ConnectionState.NoSolidWorks, StartupDialog: Box), "8a", SlotConnection.WaitingOnDialog, CallAnswer.ModalDialog,
            "SolidWorks is waiting for an answer to “SOLIDWORKS” before it can finish starting"),
        ["8a before 7a"] = (new(BridgeState.Ready, ConnectionState.NoSolidWorks, ConnectionState.NoSolidWorks, PinWaitingFor: Pin, StartupDialog: Box), "8a", SlotConnection.WaitingOnDialog, CallAnswer.ModalDialog,
            "SolidWorks is waiting for an answer to “SOLIDWORKS” before it can finish starting"),
        ["8a after lost"] = (new(BridgeState.Ready, ConnectionState.Lost, ConnectionState.Lost, StartupDialog: Box), "8a", SlotConnection.WaitingOnDialog, CallAnswer.ModalDialog,
            "SolidWorks is waiting for an answer to “SOLIDWORKS” before it can finish starting"),
        ["8b"] = (new(BridgeState.Ready, ConnectionState.NoSolidWorks, ConnectionState.NoSolidWorks, StartupAnswering: Box), "8b", SlotConnection.NoSolidWorks, CallAnswer.Wait,
            "SolidWorks is starting and shows “SOLIDWORKS”; SW-Agent is checking whether it is a known informational message"),
        ["8b before 7a"] = (new(BridgeState.Ready, ConnectionState.NoSolidWorks, ConnectionState.NoSolidWorks, PinWaitingFor: Pin, StartupAnswering: Box), "8b", SlotConnection.NoSolidWorks, CallAnswer.Wait,
            "SolidWorks is starting and shows “SOLIDWORKS”; SW-Agent is checking whether it is a known informational message"),
        ["12, a starting SolidWorks's dialog being answered beside the attached one"] = (new(BridgeState.Ready, ConnectionState.Attached, ConnectionState.Attached, StartupAnswering: Box), "12", SlotConnection.Attached, CallAnswer.Run, "ready"),
        ["7 while starting, a starting SolidWorks's dialog"] = (new(BridgeState.Starting, null, ConnectionState.NoSolidWorks, StartupDialog: Box), "7", SlotConnection.NoSolidWorks, CallAnswer.Wait, "the SolidWorks worker is starting"),
    };

    public static TheoryData<string> Rows() => [.. Cases.Keys];

    [Theory]
    [MemberData(nameof(Rows))]
    public void Each_row_maps_the_situation_to_its_connection_and_answer(string name)
    {
        var (situation, row, connection, call, what) = Cases[name];
        var answer = SlotAnswer.For(situation);
        Assert.Equal((row, connection, call, what), (answer.Row, answer.Connection, answer.Call, answer.What));
    }

    [Fact]
    public void A_stop_waiting_for_a_held_calls_dialog_names_it_while_calls_are_told_SW_Agent_is_shutting_down()
    {
        var answer = SlotAnswer.For(new SlotSituation(BridgeState.Stopping, ConnectionState.Attached, ConnectionState.Attached, HeldDialog: Box));
        Assert.Equal(Box, answer.Dialog); // sw_status's and status.json's dialog (SPEC/02 §6: ModalDialog meanwhile)
        var availability = answer.ToAvailability(Since);
        Assert.Equal((false, false, (SeenDialog?)null, "SW-Agent is shutting down"), (availability.Ready, availability.Waitable, availability.Dialog, availability.What)); // sw_busy, not sw_modal_dialog
        Assert.Null(SlotAnswer.For(new SlotSituation(BridgeState.Stopping, ConnectionState.Attached, ConnectionState.Attached)).Dialog);
    }

    [Fact]
    public void The_table_has_every_row()
    {
        string[] rows = ["1", "2", "3", "4", "5", "6", "7", "7a", "8", "8a", "8b", "9", "10", "11", "12"];
        Assert.Equal(rows.Order(StringComparer.Ordinal), Cases.Values.Select(c => c.Row).Distinct().Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Every_lifecycle_state_has_a_row()
    {
        foreach (var state in Enum.GetValues<BridgeState>())
            Assert.NotNull(SlotAnswer.For(new SlotSituation(state, null, null)));
    }

    [Fact]
    public void The_scheduler_sees_run_as_ready_wait_as_waitable_and_busy_as_neither()
    {
        Assert.Equal(WorkerAvailability.ReadyNow(Since), new SlotAnswer("12", SlotConnection.Attached, CallAnswer.Run, "ready").ToAvailability(Since));
        Assert.Equal(new WorkerAvailability(false, true, "x", Since), new SlotAnswer("6", null, CallAnswer.Wait, "x").ToAvailability(Since));
        Assert.Equal(new WorkerAvailability(false, false, "y", Since), new SlotAnswer("1", null, CallAnswer.Busy, "y").ToAvailability(Since));
    }

    [Fact]
    public void Rows_4_and_10_carry_their_dialog_to_the_scheduler_which_answers_sw_modal_dialog_with_title_and_text()
    {
        var held = SlotAnswer.For(new SlotSituation(BridgeState.Ready, ConnectionState.Attached, ConnectionState.Attached, HeldDialog: Box)).ToAvailability(Since.AddMinutes(-1));
        Assert.Equal((false, false, Box, false, Box.Since), (held.Ready, held.Waitable, held.Dialog, held.DialogHoldsRecovery, held.Since));
        var recovery = SlotAnswer.For(new SlotSituation(BridgeState.WaitingForSolidWorks, null, null, RecoveryDialog: Box)).ToAvailability(Since);
        Assert.True(recovery.DialogHoldsRecovery);

        var json = JobResults.ModalDialog(Box, recovery: false).ToJson();
        Assert.Equal("sw_modal_dialog", json["error"]!["code"]!.GetValue<string>());
        Assert.Equal(("SOLIDWORKS", "Rebuild errors occurred."), (json["error"]!["title"]!.GetValue<string>(), json["error"]!["text"]!.GetValue<string>()));
        Assert.Contains("answers only known informational messages, never a question", json["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        var pending = JobResults.ModalDialog(Box with { Text = null }, recovery: true).ToJson();
        Assert.Null(pending["error"]!["text"]); // the reader has not read it yet
    }

    [Fact]
    public void Row_8a_carries_a_starting_solidworks_dialog_to_the_scheduler_which_says_the_start_waits_for_it()
    {
        var starting = SlotAnswer.For(new SlotSituation(BridgeState.Ready, ConnectionState.NoSolidWorks, ConnectionState.NoSolidWorks, StartupDialog: Box)).ToAvailability(Since);
        Assert.Equal((false, false, Box, false, true), (starting.Ready, starting.Waitable, starting.Dialog, starting.DialogHoldsRecovery, starting.DialogHoldsStart));
        var json = JobResults.ModalDialog(Box, recovery: false, starting: true).ToJson();
        Assert.Equal("sw_modal_dialog", json["error"]!["code"]!.GetValue<string>());
        Assert.Contains("cannot finish starting", json["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(("SOLIDWORKS", "Rebuild errors occurred."), (json["error"]!["title"]!.GetValue<string>(), json["error"]!["text"]!.GetValue<string>()));
    }

    [Fact]
    public void The_connection_wire_names_are_designs()
    {
        Assert.Equal(["no_solidworks", "attached", "lost", "unresponsive", "modal_dialog", "waiting_on_dialog"], Enum.GetValues<SlotConnection>().Select(SlotAnswer.ToWire));
    }

    [Fact]
    public void The_error_codes_have_one_unique_snake_case_wire_name_each()
    {
        var names = Enum.GetValues<ErrorCode>().Select(c => c.ToWire()).ToList();
        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
        Assert.All(names, n => Assert.Matches("^[a-z]+(_[a-z]+)*$", n));
        Assert.Contains("sw_modal_dialog", names);
        Assert.Contains("bridge_restarted", names);
    }
}
