using SwAgent.Core.Errors;

namespace SwAgent.Shim;

/// <summary>
/// What the shim answers a tool call with when it cannot relay it (SPEC/02 §10.3, §10.4, DESIGN.md §10.5): the
/// error code, a short summary and the message for the agent. One text per case; none of them asks for
/// <c>/mcp</c> → reconnect, since the shim reconnects by itself.
/// </summary>
/// <param name="Code">The error code (<c>bridge_unavailable</c> or <c>bridge_restarted</c>).</param>
/// <param name="Summary">One short sentence: what is wrong.</param>
/// <param name="Message">The <c>error.message</c>: what is wrong and what to do.</param>
internal sealed record BridgeUnavailable(ErrorCode Code, string Summary, string Message)
{
    /// <summary>A start was under way and no bridge answered within the call's 20 s.</summary>
    /// <returns>The answer.</returns>
    public static BridgeUnavailable StartingTimedOut() => Unavailable(
        "SW-Agent is starting.",
        "SW-Agent is starting and did not answer within 20 s; try again in a moment");

    /// <summary>The scheduled task is disabled: a dev install or an update is swapping files.</summary>
    /// <returns>The answer.</returns>
    public static BridgeUnavailable BeingUpdated() => Unavailable(
        "SW-Agent is being updated.",
        "SW-Agent is being updated; try again in a moment");

    /// <summary>No start is possible: the scheduled task is missing.</summary>
    /// <returns>The answer.</returns>
    public static BridgeUnavailable NoStartPossible() => Unavailable(
        "SW-Agent is not running.",
        "SW-Agent is not running and could not be started (its scheduled task is missing; run the dev install again, or start SW-Agent by hand); this session connects by itself once it runs");

    /// <summary>The last start failed (<c>start-failed.json</c>, SPEC/02 §11.6).</summary>
    /// <param name="reason">Its reason.</param>
    /// <returns>The answer.</returns>
    public static BridgeUnavailable StartFailed(string reason) => Unavailable(
        "SW-Agent failed to start.",
        $"SW-Agent failed to start: {OneLine(reason).TrimEnd('.')}; this session connects by itself once it runs");

    /// <summary>The user quit SW-Agent from its tray icon (<c>quit-by-user.json</c>, SPEC/02 §11.3).</summary>
    /// <returns>The answer.</returns>
    public static BridgeUnavailable QuitFromTray() => Unavailable(
        "SW-Agent was quit from its tray icon.",
        "SW-Agent was quit from its tray icon; start it again to use the SolidWorks tools (this session connects by itself)");

    /// <summary>The bridge refused the hello (SPEC/01 §11): its reason says what to do (restart the agent session, or update SW-Agent).</summary>
    /// <param name="reason">The bridge's reason.</param>
    /// <returns>The answer.</returns>
    public static BridgeUnavailable Refused(string reason) => Unavailable(
        "The SW-Agent bridge refused this session.",
        $"The SW-Agent bridge refused this session: {OneLine(reason)}");

    /// <summary>The bridge answered the replayed <c>initialize</c> with an error or another protocol version (SPEC/02 §10.2).</summary>
    /// <returns>The answer.</returns>
    public static BridgeUnavailable ProtocolMismatch() => Unavailable(
        "SW-Agent speaks another MCP protocol version.",
        "SW-Agent answered with another MCP protocol version than this session uses; restart the agent session");

    /// <summary>
    /// The pipe's owner check failed. Besides another user's pipe, that happens when SW-Agent runs elevated and
    /// this agent does not (an elevated process's objects belong to Administrators), or the other way round.
    /// </summary>
    /// <param name="detail">The exception message.</param>
    /// <returns>The answer.</returns>
    public static BridgeUnavailable PipeNotOwned(string detail) => Unavailable(
        "SW-Agent could not be reached.",
        $"SW-Agent could not be reached: the SW-Agent pipe is not owned by this user ({OneLine(detail).TrimEnd('.')}); this happens when SW-Agent and this agent run at different elevation (one as administrator): run both at the same level");

    /// <summary>The bridge went away while a call ran (SPEC/02 §10.3); it may or may not have finished.</summary>
    /// <returns>The answer.</returns>
    public static BridgeUnavailable Restarted() => new(
        ErrorCode.BridgeRestarted,
        "SW-Agent restarted while this call ran.",
        "SW-Agent restarted while this call ran; retry it");

    private static BridgeUnavailable Unavailable(string summary, string message) => new(ErrorCode.BridgeUnavailable, summary, message);

    private static string OneLine(string text) => text.ReplaceLineEndings(" ").Trim();
}
