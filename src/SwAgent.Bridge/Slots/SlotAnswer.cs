using System.Globalization;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Watchdog;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Slots;

/// <summary>A slot's connection state as <c>sw_status</c> and <c>status.json</c> name it (DESIGN.md §7.1, SPEC/02 §5.1).</summary>
internal enum SlotConnection
{
    /// <summary>No usable SolidWorks: <c>no_solidworks</c>.</summary>
    NoSolidWorks,

    /// <summary>Attached and answering: <c>attached</c>.</summary>
    Attached,

    /// <summary>The attached SolidWorks went away: <c>lost</c>.</summary>
    Lost,

    /// <summary>A job is past its deadline, or recovery waits for SolidWorks to answer, with no dialog: <c>unresponsive</c>.</summary>
    Unresponsive,

    /// <summary>A SolidWorks dialog holds a call or recovery: <c>modal_dialog</c>.</summary>
    ModalDialog,

    /// <summary>
    /// Nothing is attached, and a SolidWorks the slot could attach to shows a dialog while it starts that SW-Agent does not
    /// answer (SPEC/11 §14): <c>waiting_on_dialog</c>. It finishes starting only once someone answers.
    /// </summary>
    WaitingOnDialog,
}

/// <summary>What a call that needs the slot gets.</summary>
internal enum CallAnswer
{
    /// <summary>Queued and sent to the worker as usual (DESIGN.md §10.2); the worker answers <c>sw_not_running</c> or <c>sw_lost</c> itself when it has no SolidWorks.</summary>
    Run,

    /// <summary>Queued: it waits its 5 s for the slot, then <c>sw_busy</c> with the row's <c>what</c>.</summary>
    Wait,

    /// <summary><c>sw_busy</c> with the row's <c>what</c> at once.</summary>
    Busy,

    /// <summary><c>sw_modal_dialog {title, text}</c> at once, with the row's dialog (rows 4 and 10: the answer will not come within 5 s).</summary>
    ModalDialog,
}

/// <summary>What the bridge knows of a slot, the input of <see cref="SlotAnswer.For"/>.</summary>
/// <param name="Lifecycle">The slot's lifecycle state (SPEC/01 §5.4, SPEC/02 §8).</param>
/// <param name="Worker">The worker's connection state now: from its last <c>state</c>, else from <c>ready</c>; null before either.</param>
/// <param name="LastKnown">The last connection state any of the slot's workers reported (it outlives a worker): the "as last known" of §5.1.</param>
/// <param name="RecoveryDialog">While waiting for SolidWorks: the dialog recovery holds for (the watchdog's when it sees it, else the worker's title).</param>
/// <param name="WaitingWaitable">While waiting for SolidWorks with no dialog: still in its first 5 s, when a call waits rather than being answered at once.</param>
/// <param name="PinWaitingFor">The pinned instance the slot waits for while it is not usable yet (SPEC/02 §9.2), or null.</param>
/// <param name="HeldDialog">The dialog that holds the running job's call (SPEC/02 §5.3), or null; while stopping, the one the stop waits for (§6).</param>
/// <param name="PastDeadline">The running job is past its deadline, not held, and its kill is under way (until the kill ends).</param>
/// <param name="UnresponsiveSinceKill">
/// A deadline kill ended the last worker and the next one has not reached its recovery stage or ready yet: the
/// "as last known" connection is <c>unresponsive</c> meanwhile (SPEC/02 §6).
/// </param>
/// <param name="LeftOpenCause">In <c>left_open</c>: why recovery ended so, as the worker said (row 3's text follows from it).</param>
/// <param name="LeftOpenDialog">In <c>left_open</c> because a dialog stayed up: its title, as the worker named it.</param>
/// <param name="StartupDialog">A dialog a starting SolidWorks shows while nothing is attached, which the acknowledger left alone (SPEC/11 §14), or null.</param>
/// <param name="StartupAnswering">A dialog a starting SolidWorks shows while nothing is attached, which the acknowledger is still reading or answering, or null.</param>
internal sealed record SlotSituation(
    BridgeState Lifecycle,
    ConnectionState? Worker,
    ConnectionState? LastKnown,
    SeenDialog? RecoveryDialog = null,
    bool WaitingWaitable = false,
    InstanceRef? PinWaitingFor = null,
    SeenDialog? HeldDialog = null,
    bool PastDeadline = false,
    bool UnresponsiveSinceKill = false,
    LeftOpenCause LeftOpenCause = LeftOpenCause.Unfinished,
    string? LeftOpenDialog = null,
    SeenDialog? StartupDialog = null,
    SeenDialog? StartupAnswering = null);

/// <summary>
/// The one table (SPEC/02 §5.1) that maps a slot's situation to its connection state and to what a SolidWorks
/// tool gets; the first matching row wins. Applied in one place, <see cref="For"/>, by the supervisor's
/// availability and snapshot, and pinned row by row by a unit test. Rows 4, 10 and 11 take the watchdog's findings
/// (SPEC/02 §5.2, §5.3): a dialog holding recovery or the running job's call, a job past its deadline being killed. Row 8a
/// (SPEC/11 §14) takes a starting SolidWorks's dialog the acknowledger left alone while nothing is attached: the call is
/// told about the dialog at once rather than waiting for an attach that cannot come. Row 8b is the moment before: the
/// acknowledger is reading the dialog or answering a known message, and a call waits.
/// </summary>
/// <param name="Row">The table's row number (<c>7a</c> is the pin's, <c>8a</c> and <c>8b</c> a starting SolidWorks's dialog).</param>
/// <param name="Connection">The connection state reported; null when nothing is known yet.</param>
/// <param name="Call">What a call gets.</param>
/// <param name="What">The <c>what</c> of <c>sw_busy</c> (for <see cref="CallAnswer.Run"/>: <c>ready</c>).</param>
/// <param name="Dialog">For <see cref="CallAnswer.ModalDialog"/>: the dialog; in row 1, the one a stop waits for (the call is told <c>sw_busy</c>).</param>
internal sealed record SlotAnswer(string Row, SlotConnection? Connection, CallAnswer Call, string What, SeenDialog? Dialog = null)
{
    /// <summary>Row 11's <c>what</c> (DESIGN.md §7.1).</summary>
    public const string NotResponding = "SolidWorks is not responding";

    /// <summary>The row that applies.</summary>
    /// <param name="situation">The slot's situation.</param>
    /// <returns>The answer.</returns>
    public static SlotAnswer For(SlotSituation situation)
    {
        ArgumentNullException.ThrowIfNull(situation);
        var last = situation.UnresponsiveSinceKill ? SlotConnection.Unresponsive : Of(situation.LastKnown);
        return situation.Lifecycle switch
        {
            // While the stop waits for a dialog that holds the running call (SPEC/02 §6), the connection is modal_dialog
            // and the dialog is the one to answer; a call is still told that SW-Agent is shutting down.
            BridgeState.Stopping => new("1", situation.HeldDialog is null ? last : SlotConnection.ModalDialog, CallAnswer.Busy, BridgeState.Stopping.What(), situation.HeldDialog),
            BridgeState.StartFailed => new("2", last, CallAnswer.Busy, BridgeState.StartFailed.What()),
            BridgeState.LeftOpen => new("3", last, CallAnswer.Busy, BridgeStates.LeftOpenWhat(situation.LeftOpenCause, situation.LeftOpenDialog)),
            BridgeState.WaitingForSolidWorks when situation.RecoveryDialog is { } dialog =>
                new("4", SlotConnection.ModalDialog, CallAnswer.ModalDialog, DialogWhat(dialog), dialog),
            BridgeState.WaitingForSolidWorks =>
                new("5", SlotConnection.Unresponsive, situation.WaitingWaitable ? CallAnswer.Wait : CallAnswer.Busy, BridgeState.WaitingForSolidWorks.What()),
            BridgeState.Recycling => new("6", last, CallAnswer.Wait, BridgeState.Recycling.What()),
            BridgeState.Recovering or BridgeState.Starting => new("7", last, CallAnswer.Wait, situation.Lifecycle.What()),
            BridgeState.NotAnswering => new("7", last, CallAnswer.Busy, BridgeState.NotAnswering.What()),
            BridgeState.Ready when situation.StartupDialog is { } starting && situation.Worker != ConnectionState.Attached =>
                new("8a", SlotConnection.WaitingOnDialog, CallAnswer.ModalDialog, StartupWhat(starting), starting),
            BridgeState.Ready when situation.StartupAnswering is { } answering && situation.Worker != ConnectionState.Attached =>
                new("8b", last, CallAnswer.Wait, AnsweringWhat(answering)),
            BridgeState.Ready when situation.PinWaitingFor is { } pin => new("7a", SlotConnection.NoSolidWorks, CallAnswer.Busy,
                string.Create(CultureInfo.InvariantCulture, $"waiting for the pinned SolidWorks (PID {pin.Pid}) to finish starting")),
            BridgeState.Ready => situation.Worker switch
            {
                ConnectionState.Attached when situation.HeldDialog is { } held => new("10", SlotConnection.ModalDialog, CallAnswer.ModalDialog, DialogWhat(held), held),
                ConnectionState.Attached when situation.PastDeadline => new("11", SlotConnection.Unresponsive, CallAnswer.Busy, NotResponding),
                ConnectionState.Attached => new("12", SlotConnection.Attached, CallAnswer.Run, BridgeState.Ready.What()),
                ConnectionState.Lost => new("9", SlotConnection.Lost, CallAnswer.Run, BridgeState.Ready.What()),
                _ => new("8", SlotConnection.NoSolidWorks, CallAnswer.Run, BridgeState.Ready.What()),
            },
            _ => throw new ArgumentOutOfRangeException(nameof(situation), situation.Lifecycle, "a lifecycle state the table does not know"),
        };
    }

    /// <summary>The scheduler's view of this answer.</summary>
    /// <param name="since">Since when the slot is in its state.</param>
    /// <returns>The availability.</returns>
    public WorkerAvailability ToAvailability(DateTimeOffset since) => Call switch
    {
        CallAnswer.Run => WorkerAvailability.ReadyNow(since),
        CallAnswer.Wait => new WorkerAvailability(false, true, What, since),
        CallAnswer.ModalDialog => new WorkerAvailability(false, false, What, Dialog?.Since ?? since) { Dialog = Dialog, DialogHoldsRecovery = Row == "4", DialogHoldsStart = Row == "8a" },
        _ => new WorkerAvailability(false, false, What, since),
    };

    /// <summary>The <c>what</c> of a row whose dialog waits (rows 4 and 10), as the tray's status line and <c>sw_status</c> say it.</summary>
    /// <param name="dialog">The dialog.</param>
    /// <returns>The text.</returns>
    public static string DialogWhat(SeenDialog dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        return $"a SolidWorks dialog is waiting: “{dialog.Title}”";
    }

    /// <summary>The <c>what</c> of row 8a: a starting SolidWorks waits for an answer to a dialog (SPEC/11 §14).</summary>
    /// <param name="dialog">The dialog.</param>
    /// <returns>The text.</returns>
    public static string StartupWhat(SeenDialog dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        return $"SolidWorks is waiting for an answer to “{dialog.Title}” before it can finish starting";
    }

    /// <summary>The <c>what</c> of row 8b: the acknowledger is reading a starting SolidWorks's dialog, or answering a known message (SPEC/11 §14).</summary>
    /// <param name="dialog">The dialog.</param>
    /// <returns>The text.</returns>
    public static string AnsweringWhat(SeenDialog dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        return $"SolidWorks is starting and shows “{dialog.Title}”; SW-Agent is checking whether it is a known informational message";
    }

    /// <summary>A connection state's wire name.</summary>
    /// <param name="connection">The state.</param>
    /// <returns>The snake_case name.</returns>
    public static string ToWire(SlotConnection connection) => connection switch
    {
        SlotConnection.NoSolidWorks => "no_solidworks",
        SlotConnection.Attached => "attached",
        SlotConnection.Lost => "lost",
        SlotConnection.Unresponsive => "unresponsive",
        SlotConnection.ModalDialog => "modal_dialog",
        SlotConnection.WaitingOnDialog => "waiting_on_dialog",
        _ => throw new ArgumentOutOfRangeException(nameof(connection), connection, null),
    };

    private static SlotConnection? Of(ConnectionState? state) => state switch
    {
        ConnectionState.Attached => SlotConnection.Attached,
        ConnectionState.Lost => SlotConnection.Lost,
        ConnectionState.NoSolidWorks => SlotConnection.NoSolidWorks,
        _ => null,
    };
}
