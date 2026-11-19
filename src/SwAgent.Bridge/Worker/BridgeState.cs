using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Worker;

/// <summary>
/// The bridge's worker state (SPEC/01 §5.4), as <c>sw_status</c> and the tray report it. While not
/// <see cref="Ready"/>, tools that need SolidWorks answer <c>sw_busy</c> with <see cref="BridgeStates.What"/>;
/// knowledge tools answer in every state.
/// </summary>
internal enum BridgeState
{
    /// <summary>The first worker (or one after Retry) is starting.</summary>
    Starting,

    /// <summary>A worker is ready for jobs.</summary>
    Ready,

    /// <summary>
    /// A start that is not recovering has sent nothing 20 s after it started, ready included: the
    /// worker is waiting for SolidWorks to answer its attach. Reported as <c>starting</c> (SPEC/01 §5.4);
    /// the 60 s start timeout still applies.
    /// </summary>
    NotAnswering,

    /// <summary>After a kill or a crash, until the new worker's <c>ready</c>.</summary>
    Recovering,

    /// <summary>The new worker's probe gets no answer from SolidWorks (<c>recovery {stage: waiting}</c>).</summary>
    WaitingForSolidWorks,

    /// <summary>Replay failed or SolidWorks never answered (<c>recovery {stage: left_open}</c>).</summary>
    LeftOpen,

    /// <summary>The restart cap was reached; tray Retry starts again.</summary>
    StartFailed,

    /// <summary>The bridge is quitting.</summary>
    Stopping,

    /// <summary>
    /// The worker is being replaced between jobs (SPEC/02 §8: its memory or loaded scripts passed their
    /// threshold, or tray Restart worker): no job is sent until the new worker is ready.
    /// </summary>
    Recycling,
}

/// <summary>Names and agent-facing texts of <see cref="BridgeState"/>.</summary>
internal static class BridgeStates
{
    /// <summary>The state as <c>sw_status</c> names it.</summary>
    /// <param name="state">The state.</param>
    /// <returns>The snake_case name.</returns>
    public static string ToWire(this BridgeState state) => state switch
    {
        BridgeState.Starting => "starting",
        BridgeState.Ready => "ready",
        BridgeState.NotAnswering => "starting",
        BridgeState.Recovering => "recovering",
        BridgeState.WaitingForSolidWorks => "waiting_for_solidworks",
        BridgeState.LeftOpen => "left_open",
        BridgeState.StartFailed => "start_failed",
        BridgeState.Stopping => "stopping",
        BridgeState.Recycling => "recycling",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    /// <summary>The <c>what</c> of <c>sw_busy</c> in a state (SPEC/01 §5.4's table where it has one).</summary>
    /// <param name="state">The state.</param>
    /// <returns>The text.</returns>
    public static string What(this BridgeState state) => state switch
    {
        BridgeState.Starting => "the SolidWorks worker is starting",
        BridgeState.Ready => "ready",
        BridgeState.NotAnswering => "SolidWorks is not answering",
        BridgeState.Recovering => "recovering after a stopped call",
        BridgeState.WaitingForSolidWorks => "waiting for SolidWorks to respond",
        BridgeState.LeftOpen => "SolidWorks was left with documents open or settings changed; restart SolidWorks",
        BridgeState.StartFailed => "worker failed to start",
        BridgeState.Stopping => "SW-Agent is shutting down",
        BridgeState.Recycling => "the SolidWorks worker is restarting",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    /// <summary>
    /// The <c>what</c> of <c>left_open</c> (SPEC/01 §5.4) for why recovery ended so: <see cref="What"/>'s for
    /// <see cref="LeftOpenCause.Unfinished"/>; for a dialog that stayed up with nothing to replay (SPEC/02 §6), that dialog,
    /// since nothing was left to undo.
    /// </summary>
    /// <param name="cause">Why, as the worker said.</param>
    /// <param name="dialog">The dialog that stayed up, when the worker named it.</param>
    /// <returns>The text.</returns>
    public static string LeftOpenWhat(LeftOpenCause cause, string? dialog) => cause switch
    {
        LeftOpenCause.DialogStayedUp =>
            $"a SolidWorks dialog{(dialog is null ? "" : $" (“{dialog}”)")} stayed up after a stopped call, with nothing left to undo: answer the dialog in SolidWorks, then use Retry in the SW-Agent tray menu",
        _ => BridgeState.LeftOpen.What(),
    };

    /// <summary>Whether a call waits (up to 5 s) for the worker in this state rather than being answered at once.</summary>
    /// <param name="state">The state.</param>
    /// <returns>
    /// True for the states a worker leaves by itself within seconds. Waiting for SolidWorks can last 30
    /// minutes, and a SolidWorks not answering a start for 20 s already, so those answer at once; the
    /// supervisor makes the first seconds of waiting waitable itself (most waits end in milliseconds).
    /// </returns>
    public static bool IsWaitable(this BridgeState state) =>
        state is BridgeState.Starting or BridgeState.Ready or BridgeState.Recovering or BridgeState.Recycling;
}
