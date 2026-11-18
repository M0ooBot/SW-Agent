namespace SwAgent.Shim;

/// <summary>
/// Why this session has no bridge: told to the agent in the no-bridge server's <c>instructions</c>
/// and in every <c>bridge_unavailable</c> tool result (SPEC/01 §11, DESIGN.md §10.5).
/// </summary>
/// <param name="Summary">One short sentence: what is wrong.</param>
/// <param name="Instructions">The MCP server instructions for the session.</param>
/// <param name="Message">The <c>error.message</c> of each tool call: what is wrong and what to do.</param>
internal sealed record BridgeUnavailable(string Summary, string Instructions, string Message)
{
    private const string Reconnect = "Tell the user; once SW-Agent runs, reconnect this MCP server (/mcp, then reconnect) and call the tool again.";

    /// <summary>No bridge answered on the pipe.</summary>
    /// <returns>The reason.</returns>
    public static BridgeUnavailable NotRunning() => new(
        "SW-Agent is not running.",
        "SW-Agent is not running. Start it, then /mcp → reconnect.",
        "SW-Agent is not running, so its tools cannot answer in this session. " + Reconnect);

    /// <summary>The bridge answered the hello with a refusal.</summary>
    /// <param name="reason">The bridge's reason.</param>
    /// <returns>The reason.</returns>
    public static BridgeUnavailable Refused(string reason) => new(
        "The SW-Agent bridge refused this session.",
        $"SW-Agent refused this session: {OneLine(reason)} Fix that, then /mcp → reconnect.",
        $"The SW-Agent bridge refused this session: {OneLine(reason)} " + Reconnect);

    /// <summary>Connecting or the hello failed (no answer in time, a broken pipe, a reply that is not a hello reply).</summary>
    /// <param name="what">What went wrong, one sentence.</param>
    /// <returns>The reason.</returns>
    public static BridgeUnavailable Failed(string what) => new(
        "SW-Agent could not be reached.",
        $"SW-Agent could not be reached: {OneLine(what)} Check that it runs, then /mcp → reconnect.",
        $"SW-Agent could not be reached: {OneLine(what)} " + Reconnect);

    private static string OneLine(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length == 0 || line.EndsWith('.') ? line : line + ".";
    }
}
