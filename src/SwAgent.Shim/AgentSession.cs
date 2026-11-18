using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;

namespace SwAgent.Shim;

/// <summary>
/// One agent session (SPEC/01 §11): connect once to the bridge and relay, or, with no bridge,
/// answer as the minimal MCP server until stdin closes.
/// </summary>
internal static class AgentSession
{
    /// <summary>Exit code: the agent closed stdin.</summary>
    public const int ExitAgentClosed = 0;

    /// <summary>Exit code: the bridge's pipe dropped, so the session ends (reconnecting is Phase B).</summary>
    public const int ExitBridgeClosed = 1;

    /// <summary>Runs the session.</summary>
    /// <param name="caller">Who is calling, sent in the hello.</param>
    /// <param name="pipeName">The agent pipe to connect to.</param>
    /// <param name="agentIn">The agent's requests (stdin).</param>
    /// <param name="agentOut">The answers (stdout); MCP only, nothing else is ever written there.</param>
    /// <param name="log">Diagnostics (stderr).</param>
    /// <param name="cancellationToken">Stops the session.</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> RunAsync(CallerInfo caller, string pipeName, Stream agentIn, Stream agentOut, TextWriter log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(log);
        var sessionId = Guid.NewGuid().ToString();
        var hello = new AgentHello(ClientRole.Agent, HelloLine.ProtocolVersion, ShimVersion.Text, sessionId, caller.Kind, caller.Distro, caller.Automount);

        var link = await BridgeConnector.ConnectAsync(pipeName, hello, cancellationToken).ConfigureAwait(false);
        if (link.Pipe is { } pipe)
        {
            await using (pipe.ConfigureAwait(false))
            {
                log.WriteLine($"SwAgent.Shim {ShimVersion.Text}: session {sessionId} connected to the bridge; relaying.");
                var end = await Relay.RunAsync(agentIn, agentOut, pipe, cancellationToken).ConfigureAwait(false);
                if (end == RelayEnd.BridgeClosed)
                {
                    log.WriteLine("SwAgent.Shim: the bridge's pipe closed; the session ends. Reconnect the MCP server to start a new one.");
                    return ExitBridgeClosed;
                }
                return ExitAgentClosed;
            }
        }

        var why = link.Unavailable!;
        log.WriteLine($"SwAgent.Shim {ShimVersion.Text}: no bridge; answering as the no-bridge server. {why.Message}");
        var server = new NoBridgeServer(ToolCatalog.LoadEmbedded(), why, ShimVersion.Text);
        await server.RunAsync(agentIn, agentOut, cancellationToken).ConfigureAwait(false);
        return ExitAgentClosed;
    }
}

/// <summary>The shim's version, as sent in the hello and <c>serverInfo</c>.</summary>
internal static class ShimVersion
{
    /// <summary>Major.minor.patch of the assembly version (the repository's &lt;Version&gt;).</summary>
    public static string Text { get; } = (typeof(ShimVersion).Assembly.GetName().Version ?? new Version(0, 0, 0)).ToString(3);
}
