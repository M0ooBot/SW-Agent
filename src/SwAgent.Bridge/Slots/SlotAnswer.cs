using System.Globalization;
using SwAgent.Bridge.Jobs;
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
}

/// <summary>What the bridge knows of a slot, the input of <see cref="SlotAnswer.For"/>.</summary>
/// <param name="Lifecycle">The slot's lifecycle state (SPEC/01 §5.4, SPEC/02 §8).</param>
/// <param name="Worker">The worker's connection state now: from its last <c>state</c>, else from <c>ready</c>; null before either.</param>
/// <param name="LastKnown">The last connection state any of the slot's workers reported (it outlives a worker): the "as last known" of §5.1.</param>
/// <param name="RecoveryDialog">While waiting for SolidWorks: the title of the dialog recovery holds for, as the worker saw it.</param>
/// <param name="WaitingWaitable">While waiting for SolidWorks with no dialog: still in its first 5 s, when a call waits rather than being answered at once.</param>
/// <param name="PinWaitingFor">The pinned instance the slot waits for while it is not usable yet (SPEC/02 §9.2), or null.</param>
internal sealed record SlotSituation(
    BridgeState Lifecycle,
    ConnectionState? Worker,
    ConnectionState? LastKnown,
    string? RecoveryDialog = null,
    bool WaitingWaitable = false,
    InstanceRef? PinWaitingFor = null);

/// <summary>
/// The one table (SPEC/02 §5.1) that maps a slot's situation to its connection state and to what a SolidWorks
/// tool gets; the first matching row wins. Applied in one place, <see cref="For"/>, by the supervisor's
/// availability and snapshot, and pinned row by row by a unit test. Rows 4, 10 and 11 need the watchdog and
/// arrive with batch B4; until then a recovery held by a dialog keeps Phase A's answer (row 4 below).
/// </summary>
/// <param name="Row">The table's row number (<c>7a</c> is the pin's).</param>
/// <param name="Connection">The connection state reported; null when nothing is known yet.</param>
/// <param name="Call">What a call gets.</param>
/// <param name="What">The <c>what</c> of <c>sw_busy</c> (for <see cref="CallAnswer.Run"/>: <c>ready</c>).</param>
internal sealed record SlotAnswer(string Row, SlotConnection? Connection, CallAnswer Call, string What)
{
    /// <summary>The row that applies.</summary>
    /// <param name="situation">The slot's situation.</param>
    /// <returns>The answer.</returns>
    public static SlotAnswer For(SlotSituation situation)
    {
        ArgumentNullException.ThrowIfNull(situation);
        var last = Of(situation.LastKnown);
        return situation.Lifecycle switch
        {
            BridgeState.Stopping => new("1", last, CallAnswer.Busy, BridgeState.Stopping.What()),
            BridgeState.StartFailed => new("2", last, CallAnswer.Busy, BridgeState.StartFailed.What()),
            BridgeState.LeftOpen => new("3", last, CallAnswer.Busy, BridgeState.LeftOpen.What()),
            // Row 4 (B4 turns its answer into sw_modal_dialog {title, text}): Phase A's sw_busy naming the dialog.
            BridgeState.WaitingForSolidWorks when situation.RecoveryDialog is { } dialog =>
                new("4", SlotConnection.ModalDialog, CallAnswer.Busy, "a SolidWorks dialog is waiting: " + dialog),
            BridgeState.WaitingForSolidWorks =>
                new("5", SlotConnection.Unresponsive, situation.WaitingWaitable ? CallAnswer.Wait : CallAnswer.Busy, BridgeState.WaitingForSolidWorks.What()),
            BridgeState.Recycling => new("6", last, CallAnswer.Wait, BridgeState.Recycling.What()),
            BridgeState.Recovering or BridgeState.Starting => new("7", last, CallAnswer.Wait, situation.Lifecycle.What()),
            BridgeState.NotAnswering => new("7", last, CallAnswer.Busy, BridgeState.NotAnswering.What()),
            BridgeState.Ready when situation.PinWaitingFor is { } pin => new("7a", SlotConnection.NoSolidWorks, CallAnswer.Busy,
                string.Create(CultureInfo.InvariantCulture, $"waiting for the pinned SolidWorks (PID {pin.Pid}) to finish starting")),
            BridgeState.Ready => situation.Worker switch
            {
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
        _ => new WorkerAvailability(false, false, What, since),
    };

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
