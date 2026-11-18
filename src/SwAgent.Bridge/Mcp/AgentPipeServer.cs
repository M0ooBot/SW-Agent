using System.IO;
using System.IO.Pipes;
using SwAgent.Bridge.Pipes;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Mcp;

/// <summary>
/// The agent pipe (DESIGN.md §6.2, SPEC/01 §11): <c>\\.\pipe\SwAgent-&lt;SID&gt;[-&lt;instance&gt;]</c>, made by
/// <see cref="SecurePipe"/>: remote clients rejected, a DACL that admits the current user's SID only
/// (NETWORK denied), the first instance exclusive so no other process can own the name. Each
/// connection opens with the hello, read byte by byte up to its newline; the client is then checked to
/// run as the current user (by impersonating it) and dropped otherwise; the bridge answers
/// <c>{ok:true}</c> or <c>{ok:false, reason}</c>, then hands the raw stream to the connection's MCP
/// session. Connections are served concurrently.
/// </summary>
/// <param name="pipeName">The pipe name (<see cref="Endpoints.AgentPipeName"/>).</param>
/// <param name="serve">Serves one accepted connection's MCP session until it ends.</param>
/// <param name="log">The bridge log.</param>
internal sealed class AgentPipeServer(string pipeName, Func<AgentSession, Stream, CancellationToken, Task> serve, IBridgeLog log)
{
    /// <summary>How long a connection has to send its hello.</summary>
    public static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private readonly HashSet<Task> _connections = [];

    /// <summary>Accepts connections until cancelled, then waits for the open ones to end.</summary>
    /// <param name="cancellationToken">Stops accepting and ends every session.</param>
    /// <returns>A task that ends when the server has stopped.</returns>
    /// <exception cref="IOException">The pipe name is taken (another bridge, or a squatter).</exception>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var first = true;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var pipe = SecurePipe.CreateServer(pipeName, SecurePipe.UnlimitedInstances, firstInstance: first);
                first = false;
                try
                {
                    await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    break;
                }
                catch (IOException ex)
                {
                    // A client that connected and vanished at once: drop it and keep listening.
                    log.Event("pipe.acceptFailed", ex.Message);
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    continue;
                }
                Track(HandleAsync(pipe, cancellationToken));
            }
        }
        finally
        {
            Task[] open;
            lock (_gate)
                open = [.. _connections];
            await Task.WhenAll(open).ConfigureAwait(false);
        }
    }

    private void Track(Task connection)
    {
        lock (_gate)
            _connections.Add(connection);
        _ = connection.ContinueWith(
            t =>
            {
                lock (_gate)
                    _connections.Remove(t);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        await using var _ = pipe.ConfigureAwait(false);
        AgentHello hello;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(HelloTimeout);
            hello = await HelloLine.ReadHelloAsync(pipe, limit.Token).ConfigureAwait(false);
        }
        catch (IpcProtocolException ex)
        {
            log.Event("session.badHello", ex.Message);
            await TryRefuseAsync(pipe, "the hello was not valid: " + ex.Message).ConfigureAwait(false);
            return;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            log.Event("session.noHello", ex.GetType().Name);
            return;
        }

        if (!SecurePipe.ClientIsCurrentUser(pipe))
        {
            log.Event("session.otherUser", $"session {hello.SessionId}: the client does not run as the bridge's user; dropped");
            return;
        }

        if (Refusal(hello) is { } reason)
        {
            log.Event("session.refused", $"{hello.Role} protocol={hello.Protocol} client={hello.Client}: {reason}");
            await TryRefuseAsync(pipe, reason).ConfigureAwait(false);
            return;
        }

        var session = new AgentSession(hello.SessionId, hello.ToCallerInfo(), hello.Client);
        try
        {
            await HelloLine.WriteAsync(pipe, new HelloReply(true), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            log.Event("session.lostAtHello", ex.GetType().Name);
            return;
        }

        log.Event("session.open", $"{session.SessionId} caller={session.Caller.Kind} distro={session.Caller.Distro ?? "-"} client={session.Client}");
        try
        {
            await serve(session, pipe, cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // One session failing must not stop the others or the server.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (!cancellationToken.IsCancellationRequested)
                log.Event("session.failed", $"{session.SessionId}: {ex.GetType().Name}: {ex.Message}");
        }
        log.Event("session.closed", session.SessionId);
    }

    /// <summary>Why a hello is refused, or null to accept it (DESIGN.md §6.2: the current and the previous protocol).</summary>
    /// <param name="hello">The hello.</param>
    /// <returns>The reason, or null.</returns>
    internal static string? Refusal(AgentHello hello)
    {
        ArgumentNullException.ThrowIfNull(hello);
        if (hello.Protocol != HelloLine.ProtocolVersion && hello.Protocol != HelloLine.ProtocolVersion - 1)
        {
            return hello.Protocol < HelloLine.ProtocolVersion
                ? $"this session's shim is older than the bridge (protocol {hello.Protocol}; the bridge speaks {HelloLine.ProtocolVersion}); restart the agent session"
                : $"this session's shim is newer than the bridge (protocol {hello.Protocol}; the bridge speaks {HelloLine.ProtocolVersion}); update SW-Agent";
        }
        if (hello.Role != ClientRole.Agent)
            return $"the '{hello.Role.ToString().ToLowerInvariant()}' role is not served by this bridge yet (Phase A serves agents)";
        return null;
    }

    private async Task TryRefuseAsync(Stream pipe, string reason)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await HelloLine.WriteAsync(pipe, new HelloReply(false, reason), limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            log.Event("session.refusalNotSent", ex.GetType().Name);
        }
    }
}
