using System.IO;
using System.IO.Pipes;
using SwAgent.Bridge.Pipes;
using SwAgent.Bridge.Timing;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Mcp;

/// <summary>
/// The agent pipe (DESIGN.md §6.2, SPEC/01 §11): <c>\\.\pipe\SwAgent-&lt;SID&gt;[-&lt;instance&gt;]</c>, made by
/// <see cref="SecurePipe"/>: remote clients rejected, a DACL that admits the current user's SID only
/// (NETWORK denied), the first instance exclusive so no other process can own the name. Each
/// connection opens with the hello, read byte by byte up to its newline; the client is then checked to
/// run as the current user (by impersonating it) and dropped otherwise; the bridge answers
/// <c>{ok:true}</c> or <c>{ok:false, reason}</c>, then hands the raw stream to the connection's MCP
/// session. Connections are served concurrently. Protocol 2 (SPEC/02 §10.5): each agent connection is
/// registered in the <see cref="SessionRegistry"/>, which resumes a known session id; a connection with
/// the <c>test</c> role (Debug bridges with <c>--test-commands</c> only) runs one Debug pipe command.
/// </summary>
/// <param name="pipeName">The pipe name (<see cref="Endpoints.AgentPipeName"/>).</param>
/// <param name="serve">Serves one accepted connection's MCP session until it ends.</param>
/// <param name="log">The bridge log.</param>
/// <param name="sessions">The session registry.</param>
internal sealed class AgentPipeServer(
    string pipeName,
    Func<AgentSession, Stream, CancellationToken, Task> serve,
    IBridgeLog log,
    SessionRegistry sessions)
{
    /// <summary>How long a connection has to send its hello.</summary>
    public static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(10);

    public ServicePipeSession? ServiceClients { get; init; }

    public BridgeObservations? Monitor { get; init; }

#if DEBUG
    /// <summary>The Debug pipe commands, or null when the <c>test</c> role is refused (Debug builds only: a Release bridge refuses the role always).</summary>
    public TestCommands? TestCommands { get; init; }

#endif
    private readonly Lock _gate = new();
    private readonly HashSet<Task> _connections = [];
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task Ready => _ready.Task;

    /// <summary>Accepts connections until cancelled, then waits for the open ones to end.</summary>
    /// <param name="cancellationToken">Stops accepting and ends every session.</param>
    /// <param name="acceptAfter">Optional update commit signal before accepting any client.</param>
    /// <returns>A task that ends when the server has stopped.</returns>
    /// <exception cref="IOException">The pipe name is taken (another bridge, or a squatter).</exception>
    public async Task RunAsync(CancellationToken cancellationToken, Task? acceptAfter = null)
    {
        var first = true;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var pipe = SecurePipe.CreateServer(pipeName, SecurePipe.UnlimitedInstances, firstInstance: first);
                _ready.TrySetResult();
                first = false;
                try
                {
                    if (acceptAfter is not null)
                        await acceptAfter.WaitAsync(cancellationToken).ConfigureAwait(false);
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

#if DEBUG
        var servesTestRole = TestCommands is not null;
#else
        const bool servesTestRole = false;
#endif
        if (Refusal(hello, servesTestRole, ServiceClients is not null, Monitor is not null) is { } reason)
        {
            log.Event("session.refused", $"{hello.Role} protocol={hello.Protocol} client={hello.Client}: {reason}");
            await TryRefuseAsync(pipe, reason).ConfigureAwait(false);
            return;
        }

        var agreement = hello.Service is { } registration ? ServicePipeSession.Negotiate(registration) : null;
        if (agreement is not null)
        {
            await ServiceClients!.ServeAsync(hello, agreement, pipe, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(HelloTimeout);
            await HelloLine.WriteAsync(pipe, new HelloReply(true), limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            log.Event("session.lostAtHello", ex.GetType().Name);
            return;
        }

#if DEBUG
        if (hello.Role == ClientRole.Test)
        {
            await ServeTestCommandAsync(pipe, cancellationToken).ConfigureAwait(false);
            return;
        }
#endif

        if (hello.Role == ClientRole.Monitor)
        {
            await Monitor!.ServeAsync(pipe, cancellationToken).ConfigureAwait(false);
            return;
        }

        var session = new AgentSession(hello.SessionId, hello.ToCallerInfo(), hello.Client);
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var lease = sessions.Open(hello, () =>
        {
            try
            {
                connection.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // that connection has ended already
            }
        });
        log.Event("session.open", $"{session.SessionId} caller={session.Caller.Kind} distro={session.Caller.Distro ?? "-"} client={session.Client} protocol={hello.Protocol} resumed={hello.Resumed == true}");
        try
        {
            await serve(session with { Initialized = lease.Initialized, Lifetime = lease.Lifetime }, pipe, connection.Token).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // One session failing must not stop the others or the server.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (!connection.IsCancellationRequested)
                log.Event("session.failed", $"{session.SessionId}: {ex.GetType().Name}: {ex.Message}");
        }
        log.Event("session.closed", session.SessionId);
    }

#if DEBUG
    private async Task ServeTestCommandAsync(Stream pipe, CancellationToken cancellationToken)
    {
        try
        {
            await TestCommands!.ServeAsync(pipe, log, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            log.Event("test.lost", ex.GetType().Name);
        }
    }
#endif

    /// <summary>
    /// Why a hello is refused, or null to accept it (DESIGN.md §6.2: the current and the previous protocol).
    /// Agents are served; the <c>test</c> role only by a Debug bridge with <c>--test-commands</c>.
    /// </summary>
    /// <param name="hello">The hello.</param>
    /// <param name="testCommands">Whether this bridge takes Debug pipe commands.</param>
    /// <param name="serviceClients">Whether this bridge accepts service connections.</param>
    /// <returns>The reason, or null.</returns>
    /// <param name="monitor">Whether this bridge serves monitor subscriptions.</param>
    internal static string? Refusal(AgentHello hello, bool testCommands = false, bool serviceClients = false, bool monitor = false)
    {
        ArgumentNullException.ThrowIfNull(hello);
        if (hello.Protocol != HelloLine.ProtocolVersion && hello.Protocol != HelloLine.ProtocolVersion - 1)
        {
            return hello.Protocol < HelloLine.ProtocolVersion
                ? $"this session's shim is older than the bridge (protocol {hello.Protocol}; the bridge speaks {HelloLine.ProtocolVersion}); restart the agent session"
                : $"this session's shim is newer than the bridge (protocol {hello.Protocol}; the bridge speaks {HelloLine.ProtocolVersion}); update SW-Agent";
        }
        if (hello.Role == ClientRole.App)
        {
            if (!serviceClients)
                return "this bridge does not serve service clients";
            if (hello.Service is not { } service || ServicePipeSession.Negotiate(service) is null)
                return "no common service protocol version and CAD operation";
            return null;
        }
        if (hello.Role == ClientRole.Test)
            return testCommands ? null : "the 'test' role is served only by a Debug bridge started with --test-commands";
        if (hello.Role == ClientRole.Monitor && monitor)
            return null;
        if (hello.Role != ClientRole.Agent)
            return $"the '{hello.Role.ToString().ToLowerInvariant()}' role is not served by this bridge yet (Phase B serves agents)";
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
