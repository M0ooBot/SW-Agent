using System.IO;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SwAgent.Bridge.Mcp;

/// <summary>
/// One MCP server session per agent connection (DESIGN.md §6.2), on the official SDK's stream
/// transport over the pipe the hello left: <c>initialize</c> (never waiting on SolidWorks), the shared
/// tool list, and tool calls through <see cref="ToolDispatcher"/>. The SDK negotiates the protocol
/// version.
/// </summary>
/// <param name="catalog">The tools.</param>
/// <param name="dispatcher">Answers tool calls.</param>
/// <param name="version">The bridge's version, for <c>serverInfo</c>.</param>
internal sealed class McpSessionHost(ToolCatalog catalog, ToolDispatcher dispatcher, string version)
{
    /// <summary>The server name in <c>serverInfo</c>.</summary>
    public const string ServerName = "sw-agent";

    /// <summary>Serves one session until the client closes the pipe or the bridge stops.</summary>
    /// <param name="session">The session.</param>
    /// <param name="pipe">The pipe, positioned after the hello reply.</param>
    /// <param name="cancellationToken">Stops the session.</param>
    /// <returns>A task that ends with the session.</returns>
    public async Task ServeAsync(AgentSession session, Stream pipe, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(pipe);
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = ServerName, Version = version },
            ServerInstructions = ToolCatalog.Instructions,
            // listChanged: the shim sends notifications/tools/list_changed after each reconnect and promises it in its own
            // initialize answer (SPEC/02 §10.2); the bridge offers the same tools capability.
            Capabilities = new ServerCapabilities { Tools = new ToolsCapability { ListChanged = true } },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(catalog.List),
                CallToolHandler = async (request, ct) => await dispatcher.CallAsync(session, request.Params!, ct).ConfigureAwait(false),
            },
        };
        var transport = new StreamServerTransport(pipe, pipe, ServerName);
        await using (transport.ConfigureAwait(false))
        {
            var server = McpServer.Create(transport, options);
            await using (server.ConfigureAwait(false))
            {
                try
                {
                    await server.RunAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // the bridge is stopping
                }
            }
        }
    }
}
