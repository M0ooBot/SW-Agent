using System.IO;
using System.Text.Json.Nodes;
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
/// <param name="grants">Controls availability of the service grant tool.</param>
/// <param name="extensions">Session-local extension discovery and notifications.</param>
internal sealed class McpSessionHost(ToolCatalog catalog, ToolDispatcher dispatcher, string version, ServiceGrants? grants = null,
    ExtensionCatalog? extensions = null)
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
            Filters = new McpServerFilters
            {
                Message = new McpMessageFilters
                {
                    OutgoingFilters = [next => async (context, ct) =>
                    {
                        await next(context, ct).ConfigureAwait(false);
                        if (context.JsonRpcMessage is JsonRpcResponse { Result: JsonObject response } &&
                            response.ContainsKey("protocolVersion") && response.ContainsKey("serverInfo"))
                            session.Initialized?.Invoke(context.Server.ClientInfo?.Name);
                    }],
                },
            },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) =>
                {
                    var shared = catalog.ListFor(grants?.DeveloperEnabled == true);
                    return ValueTask.FromResult(extensions?.ListFor(shared, session.SessionId) ?? shared);
                },
                // SPEC/02 §10.6: progress only for a call that carries _meta.progressToken.
                CallToolHandler = async (request, ct) =>
                {
                    var name = request.Server.ClientInfo?.Name;
                    session.Initialized?.Invoke(name);
                    return await dispatcher.CallAsync(session with { McpClientName = name }, request.Params!, ct,
                        request.Params?.ProgressToken is { } token ? new McpProgress(request.Server, token) : null).ConfigureAwait(false);
                },
            },
        };
        var transport = new StreamServerTransport(pipe, pipe, ServerName);
        await using (transport.ConfigureAwait(false))
        {
            var server = McpServer.Create(transport, options);
            await using (server.ConfigureAwait(false))
            {
                using var end = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var notifications = System.Threading.Channels.Channel.CreateBounded<bool>(1);
                void ToolsChanged() => notifications.Writer.TryWrite(true);
                if (grants is not null)
                    grants.ToolListChanged += ToolsChanged;
                using var extensionConnection = extensions?.Connect(session.SessionId, ToolsChanged);
                var notify = NotifyToolChangesAsync(server, notifications.Reader, end.Token);
                try
                {
                    await server.RunAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // the bridge is stopping
                }
                finally
                {
                    if (grants is not null)
                        grants.ToolListChanged -= ToolsChanged;
                    await end.CancelAsync().ConfigureAwait(false);
                    try { await notify.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (end.IsCancellationRequested) { }
                    catch (IOException) { /* The pipe closed before the notification could be sent. */ }
                }
            }
        }
    }

    private static async Task NotifyToolChangesAsync(McpServer server,
        System.Threading.Channels.ChannelReader<bool> changes, CancellationToken cancellationToken)
    {
        await foreach (var _ in changes.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            if (server.ClientInfo is not null)
                await server.SendNotificationAsync(NotificationMethods.ToolListChangedNotification, cancellationToken).ConfigureAwait(false);
    }

    // notifications/progress for one call's token, through the session's server.
    private sealed class McpProgress(McpServer server, ProgressToken token) : IProgressSink
    {
        public Task SendAsync(int progress, string message) =>
            server.NotifyProgressAsync(token, new ModelContextProtocol.ProgressNotificationValue { Progress = progress, Message = message });
    }
}
