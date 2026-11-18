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

    /// <summary>After a kill or a crash, until the new worker's <c>ready</c>.</summary>
    Recovering,

    /// <summary>The new worker's probe gets no answer from SolidWorks (<c>recovery {stage: waiting}</c>).</summary>
    WaitingForSolidWorks,

    /// <summary>Replay failed or SolidWorks never answered (<c>recovery {stage: left_open}</c>).</summary>
    LeftOpen,

    /// <summary>The restart cap was reached; tray Retry starts again.</summary>
    StartFailed,

    /// <summary>The worker is being replaced at its own request (SPEC/01 §8.2).</summary>
    Replacing,

    /// <summary>The bridge is quitting.</summary>
    Stopping,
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
        BridgeState.Recovering => "recovering",
        BridgeState.WaitingForSolidWorks => "waiting_for_solidworks",
        BridgeState.LeftOpen => "left_open",
        BridgeState.StartFailed => "start_failed",
        BridgeState.Replacing => "replacing",
        BridgeState.Stopping => "stopping",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    /// <summary>The <c>what</c> of <c>sw_busy</c> in a state (SPEC/01 §5.4's table where it has one).</summary>
    /// <param name="state">The state.</param>
    /// <returns>The text.</returns>
    public static string What(this BridgeState state) => state switch
    {
        BridgeState.Starting => "the SolidWorks worker is starting",
        BridgeState.Ready => "ready",
        BridgeState.Recovering => "recovering after a stopped call",
        BridgeState.WaitingForSolidWorks => "waiting for SolidWorks to respond; a SolidWorks dialog may be waiting: answer No",
        BridgeState.LeftOpen => "SolidWorks was left with documents open or settings changed; restart SolidWorks",
        BridgeState.StartFailed => "worker failed to start",
        BridgeState.Replacing => "the SolidWorks worker is being replaced",
        BridgeState.Stopping => "SW-Agent is shutting down",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    /// <summary>Whether a call waits (up to 5 s) for the worker in this state rather than being answered at once.</summary>
    /// <param name="state">The state.</param>
    /// <returns>True for the states a worker leaves by itself within seconds; waiting for SolidWorks can last 30 minutes, so it answers at once.</returns>
    public static bool IsWaitable(this BridgeState state) =>
        state is BridgeState.Starting or BridgeState.Ready or BridgeState.Recovering or BridgeState.Replacing;
}
