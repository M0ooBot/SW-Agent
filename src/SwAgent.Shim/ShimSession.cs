using System.Text.Json;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;

namespace SwAgent.Shim;

/// <summary>The shim's connection state (SPEC/02 §10.3).</summary>
internal enum ShimState
{
    /// <summary>Before the client's <c>initialize</c>: the shim answers <c>ping</c> and <c>server/discover</c>, refuses the rest.</summary>
    Uninitialized,

    /// <summary>The hello and the <c>initialize</c> replay are under way; client lines are buffered in order.</summary>
    Connecting,

    /// <summary>Relaying, with in-flight requests tracked.</summary>
    Connected,

    /// <summary>No bridge: the shim answers, and a tool call waits up to 20 s while a start is under way.</summary>
    NoBridge,
}

/// <summary>What a session is built from.</summary>
/// <param name="Hello">The hello sent at each connect (its <c>resumed</c> is set from the second connect on).</param>
/// <param name="Catalog">What <c>initialize</c> and a bridge-less <c>tools/list</c> answer with.</param>
/// <param name="Timings">The waits and intervals.</param>
internal sealed record ShimSessionSetup(AgentHello Hello, ShimCatalog Catalog, ShimTimings Timings);

/// <summary>
/// One agent session (DESIGN.md §6.3, SPEC/02 §10): the reconnecting relay. It reads both directions line by
/// line, looks only at each message's top level (<see cref="McpScan"/>), and passes lines on unchanged. It answers
/// <c>initialize</c> itself and replays it to the bridge at each connect; at a drop it answers the requests in
/// flight and goes back to watching the pipe, triggering the bridge's scheduled task under
/// <see cref="StartPolicy"/>'s rules. It never exits because the bridge is missing; it ends when stdin closes.
/// </summary>
internal sealed class ShimSession : IDisposable
{
    /// <summary>Exit code: the agent closed stdin (or stdout broke).</summary>
    public const int ExitAgentClosed = 0;

    private readonly ShimSessionSetup _setup;
    private readonly Stream _agentIn;
    private readonly TextWriter _log;
    private readonly IPipeProbe _probe;
    private readonly IBridgeConnector _connector;
    private readonly ITaskTrigger _trigger;
    private readonly StartPolicy _policy;
    private readonly TimeProvider _time;
    private readonly LocalServer _local;
    private readonly ShimWriter _writer;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Lock _wakeGate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly List<byte[]> _buffer = [];
    private readonly Dictionary<string, (string IdJson, string Method)> _inFlight = new(StringComparer.Ordinal);
    private readonly Lock _backgroundGate = new();
    private readonly List<Task> _background = [];
    private volatile ShimState _state = ShimState.Uninitialized;
    private volatile string? _negotiated;
    private volatile byte[]? _initializeLine;
    private byte[]? _initializedNotification;
    private Connection? _connection;
    private TaskCompletionSource _connected = NewSignal();
    private volatile BridgeUnavailable? _permanent;
    private volatile NotOwnedHold? _notOwned;
    private long _pipeSeenTicks; // UTC ticks of the last look that found the pipe, 0 for none
    private int _connects;
    private string? _lastHold;
    private bool _missingLogged;
    private TriggerOutcome? _lastTriggerOutcome;
    private volatile bool _looked; // the watcher has looked at the pipe (and triggered, if due) once

    /// <summary>A session over the client's stdio.</summary>
    /// <param name="setup">What it is built from.</param>
    /// <param name="agentIn">The client's requests (stdin).</param>
    /// <param name="agentOut">The answers (stdout); MCP only, nothing else is ever written there.</param>
    /// <param name="log">Diagnostics (stderr).</param>
    /// <param name="probe">Looks for the pipe.</param>
    /// <param name="connector">Connects to it.</param>
    /// <param name="trigger">Starts the bridge's task.</param>
    /// <param name="policy">When to trigger, and what calls get meanwhile.</param>
    /// <param name="time">The clock.</param>
    public ShimSession(ShimSessionSetup setup, Stream agentIn, Stream agentOut, TextWriter log, IPipeProbe probe, IBridgeConnector connector, ITaskTrigger trigger, StartPolicy policy, TimeProvider time)
    {
        _setup = setup ?? throw new ArgumentNullException(nameof(setup));
        _agentIn = agentIn ?? throw new ArgumentNullException(nameof(agentIn));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _connector = connector ?? throw new ArgumentNullException(nameof(connector));
        _trigger = trigger ?? throw new ArgumentNullException(nameof(trigger));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _local = new LocalServer(setup.Catalog);
        _writer = new ShimWriter(agentOut ?? throw new ArgumentNullException(nameof(agentOut)));
        _writer.Broken += Stop;
    }

    /// <summary>The state now (for tests and the log).</summary>
    public ShimState State => _state;

    /// <summary>Runs the session until stdin closes (or stdout breaks, or <paramref name="cancellationToken"/>).</summary>
    /// <param name="cancellationToken">Stops the session.</param>
    /// <returns>The exit code.</returns>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        var ct = linked.Token;
        _log.WriteLine($"SwAgent.Shim {_setup.Hello.Client}: session {_setup.Hello.SessionId}; {_setup.Catalog.Source} tool list; watching for SW-Agent.");
        var watcher = Task.Run(() => WatchAsync(ct), CancellationToken.None);
        var reading = Task.Run(() => ReadClientAsync(ct), CancellationToken.None);
        var stopped = new TaskCompletionSource();
        using (ct.Register(() => stopped.TrySetResult()))
            await Task.WhenAny(reading, stopped.Task).ConfigureAwait(false);

        // Stdin closed: the session is over. A read of a console or anonymous-pipe stdin cannot be cancelled,
        // so a reader still blocked is left behind; the process exits right after.
        Stop();
        await Quietly(watcher).ConfigureAwait(false);
        Task[] background;
        lock (_backgroundGate)
            background = [.. _background];
        foreach (var task in background)
            await Quietly(task).ConfigureAwait(false);
        if (_connection is { } connection)
            await connection.DisposeAsync().ConfigureAwait(false);
        _log.WriteLine("SwAgent.Shim: the session ended (stdin closed).");
        return ExitAgentClosed;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        Stop();
        _writer.Dispose();
        _gate.Dispose();
        _wake.Dispose();
        _stop.Dispose();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task Quietly(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // the session is ending
        }
    }

    private static byte[] Framed(byte[] line)
    {
        var framed = new byte[line.Length + 1];
        line.CopyTo(framed, 0);
        framed[^1] = (byte)'\n';
        return framed;
    }

    private void Stop()
    {
        try
        {
            _stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // already disposed: stopped
        }
    }

    private void Wake()
    {
        lock (_wakeGate)
        {
            if (_wake.CurrentCount == 0)
                _wake.Release();
        }
    }

    private void Track(Task task)
    {
        lock (_backgroundGate)
        {
            _background.RemoveAll(t => t.IsCompleted);
            _background.Add(task);
        }
    }

    // ------------------------------------------------------------------ client → shim

    private async Task ReadClientAsync(CancellationToken ct)
    {
        var reader = new LineReader(_agentIn, LocalServer.MaxLineBytes);
        while (!ct.IsCancellationRequested)
        {
            LineRead read;
            try
            {
                read = await reader.ReadAsync(ct).ConfigureAwait(false);
            }
            catch (IOException)
            {
                return; // a broken stdin: the client has gone
            }
            switch (read.Kind)
            {
                case LineKind.End:
                    return;
                case LineKind.Overlong:
                    await _writer.WriteLineAsync(LocalServer.Overlong()).ConfigureAwait(false);
                    continue;
                default:
                    await OnClientLineAsync(read.Bytes, ct).ConfigureAwait(false);
                    break;
            }
        }
    }

    private async Task OnClientLineAsync(byte[] line, CancellationToken ct)
    {
        var answers = new List<byte[]>();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await HandleLockedAsync(line, answers, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
        await _writer.WriteLinesAsync(answers).ConfigureAwait(false);
    }

    /// <summary>Handles one client line; the caller holds the gate. Lines for the client are added to <paramref name="answers"/>.</summary>
    private async Task HandleLockedAsync(byte[] line, List<byte[]> answers, CancellationToken ct)
    {
        var scan = McpScan.Scan(line);
        var single = scan.Single;
        switch (_state)
        {
            case ShimState.Connecting:
                _buffer.Add(line);
                return;
            case ShimState.Connected:
                await RelayLockedAsync(line, scan, answers).ConfigureAwait(false);
                return;
        }

        if (_negotiated is not null && single is { Kind: MessageKind.Notification, Method: "notifications/initialized" })
        {
            _initializedNotification ??= line;
            return;
        }
        if (_negotiated is not null && single is { Kind: MessageKind.Request, Method: "tools/call", Id: not null } && ShouldWait())
        {
            var deadline = _time.GetUtcNow() + _setup.Timings.CallWait;
            Track(Task.Run(() => WaitThenRelayAsync(line, deadline, ct), CancellationToken.None));
            return;
        }

        var answer = _local.Handle(line, new LocalState(_negotiated, AnswerNow()));
        if (answer.Negotiated is { } negotiated)
        {
            _negotiated = negotiated;
            _initializeLine = line;
            _state = ShimState.NoBridge;
            _log.WriteLine($"SwAgent.Shim: initialize answered (protocol {negotiated}).");
            Wake();
        }
        if (answer.Answer is { } bytes)
            answers.Add(bytes);
    }

    private async Task RelayLockedAsync(byte[] line, ScannedLine scan, List<byte[]> answers)
    {
        var single = scan.Single;
        if (single is { Kind: MessageKind.Request, Method: "server/discover" or "initialize" })
        {
            // server/discover is never relayed (SPEC/02 §10.2); initialize was answered once already.
            if (_local.Handle(line, new LocalState(_negotiated, AnswerNow())).Answer is { } answer)
                answers.Add(answer);
            return;
        }
        var connection = _connection!;
        if (single is { Kind: MessageKind.Notification, Method: "notifications/initialized" })
        {
            _initializedNotification ??= line;
            if (connection.InitializedSent)
                return;
            connection.InitializedSent = true;
        }
        foreach (var message in scan.Messages)
        {
            if (message is { Kind: MessageKind.Request, Id: { } id })
                _inFlight[id.Key] = (id.Json, message.Method!);
        }
        await SendLockedAsync(connection, line).ConfigureAwait(false);
    }

    private async Task SendLockedAsync(Connection connection, byte[] line)
    {
        try
        {
            await connection.Pipe.WriteAsync(Framed(line), connection.Stop.Token).ConfigureAwait(false);
            await connection.Pipe.FlushAsync(connection.Stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The pipe broke: the reader sees it end and answers what was in flight, this line included.
            _log.WriteLine($"SwAgent.Shim: writing to the bridge failed ({ex.Message}).");
            connection.Cancel();
        }
    }

    private bool ShouldWait()
    {
        if (_permanent is not null || _notOwned is not null)
            return false;
        if (!_looked)
            return true; // the session has only just started: its first look at the pipe, and its trigger, are under way
        var now = _time.GetUtcNow();
        if (_policy.StartUnderWay(now))
            return true;
        // The pipe is there and a connect is due (a connect that failed for a moment, or one about to begin).
        var seen = Interlocked.Read(ref _pipeSeenTicks);
        return seen != 0 && now.UtcTicks - seen < _setup.Timings.StartWindow.Ticks && _policy.Hold(now) is null;
    }

    private BridgeUnavailable AnswerNow()
    {
        if (_permanent is { } permanent)
            return permanent;
        if (_notOwned is { } notOwned)
            return notOwned.Answer;
        return _policy.Answer(_time.GetUtcNow());
    }

    /// <summary>A tool call made with no bridge while a start is under way: waits for the connection up to the deadline, then is relayed as it is, or answered.</summary>
    private async Task WaitThenRelayAsync(byte[] line, DateTimeOffset deadline, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var connected = Volatile.Read(ref _connected).Task;
                var remaining = deadline - _time.GetUtcNow();
                if (remaining > TimeSpan.Zero)
                    await Task.WhenAny(connected, Task.Delay(remaining, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                var answers = new List<byte[]>();
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (_state is ShimState.Connected or ShimState.Connecting)
                    {
                        await HandleLockedAsync(line, answers, ct).ConfigureAwait(false);
                    }
                    else if (_time.GetUtcNow() >= deadline || !ShouldWait())
                    {
                        if (_local.Handle(line, new LocalState(_negotiated, AnswerNow())).Answer is { } answer)
                            answers.Add(answer);
                    }
                    else
                    {
                        continue; // woken by a connection that has dropped again: wait on
                    }
                }
                finally
                {
                    _gate.Release();
                }
                await _writer.WriteLinesAsync(answers).ConfigureAwait(false);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // the session is ending
        }
    }

    // ------------------------------------------------------------------ watching the pipe

    private async Task WatchAsync(CancellationToken ct)
    {
        var timings = _setup.Timings;
        var delay = timings.ProbeFirst;
        while (!ct.IsCancellationRequested)
        {
            if (_permanent is not null)
            {
                _log.WriteLine("SwAgent.Shim: no longer watching for SW-Agent in this session.");
                return;
            }
            if (State is ShimState.Connected or ShimState.Connecting)
            {
                await WaitWakeAsync(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                delay = timings.ProbeFirst;
                continue;
            }

            var now = _time.GetUtcNow();
            if (_notOwned is { } notOwned && now < notOwned.Until)
            {
                await WaitWakeAsync(notOwned.Until - now, ct).ConfigureAwait(false);
                continue;
            }

            if (_probe.Check() == PipeState.Present)
            {
                Interlocked.Exchange(ref _pipeSeenTicks, now.UtcTicks);
                _looked = true;
                if (_negotiated is null)
                {
                    // Not before the client's initialize: a session the bridge would count for a client that never initializes.
                    await WaitWakeAsync(timings.ProbeIdle, ct).ConfigureAwait(false);
                    continue;
                }
                if (await ConnectAsync(ct).ConfigureAwait(false))
                {
                    delay = timings.ProbeFirst;
                    continue;
                }
                await WaitWakeAsync(delay, ct).ConfigureAwait(false);
                delay = Min(delay * 2, timings.ProbeMax);
                continue;
            }

            var triggered = await MaybeTriggerAsync(now).ConfigureAwait(false);
            _looked = true;
            if (triggered)
                delay = timings.ProbeFirst;
            var wait = _policy.StartUnderWay(_time.GetUtcNow()) ? delay : timings.ProbeIdle;
            delay = Min(delay * 2, timings.ProbeMax);
            await WaitWakeAsync(wait, ct).ConfigureAwait(false);
        }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private async Task WaitWakeAsync(TimeSpan timeout, CancellationToken ct) =>
        await _wake.WaitAsync(timeout, ct).ConfigureAwait(false);

    private async Task<bool> MaybeTriggerAsync(DateTimeOffset now)
    {
        var hold = _policy.Hold(now);
        var holdText = hold?.What;
        if (holdText != _lastHold)
        {
            _lastHold = holdText;
            _log.WriteLine(hold is null ? "SwAgent.Shim: nothing holds the start back any more." : $"SwAgent.Shim: not starting SW-Agent ({hold.What}).");
        }
        if (!_policy.ShouldTrigger(now))
            return false;

        _policy.BeginTrigger();
        var (outcome, detail) = await Task.Run(_trigger.Run).ConfigureAwait(false);
        _policy.Triggered(outcome, _time.GetUtcNow());
        if (outcome == TriggerOutcome.Missing)
        {
            if (!_missingLogged)
                _log.WriteLine($"SwAgent.Shim: SW-Agent's scheduled task is missing ({detail}); it cannot be started from here. Watching for it.");
            _missingLogged = true;
        }
        else if (outcome != _lastTriggerOutcome || outcome == TriggerOutcome.Started)
        {
            _log.WriteLine(outcome == TriggerOutcome.Started
                ? $"SwAgent.Shim: started SW-Agent's scheduled task: {outcome} ({detail})."
                : $"SwAgent.Shim: SW-Agent's scheduled task was not run: {outcome} ({detail}).");
        }
        _lastTriggerOutcome = outcome;
        return outcome == TriggerOutcome.Started;
    }

    // ------------------------------------------------------------------ connecting

    private async Task<bool> ConnectAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_state != ShimState.NoBridge)
                return false;
            _state = ShimState.Connecting;
        }
        finally
        {
            _gate.Release();
        }

        var number = ++_connects;
        var hello = _setup.Hello with { Resumed = number > 1 ? true : null };
        var result = await _connector.ConnectAsync(hello, ct).ConfigureAwait(false);
        if (result.Failure != ConnectFailure.None)
        {
            NoteConnectFailure(result);
            await FailConnectingAsync().ConfigureAwait(false);
            return false;
        }

        var pipe = result.Pipe!;
        var reader = new LineReader(pipe, LocalServer.MaxLineBytes);
        var early = new List<byte[]>();
        string? problem;
        try
        {
            (problem, var mismatch) = await ReplayInitializeAsync(pipe, reader, number, early, ct).ConfigureAwait(false);
            if (mismatch)
            {
                _permanent = BridgeUnavailable.ProtocolMismatch();
                _log.WriteLine($"SwAgent.Shim: {problem}; this session stays without SW-Agent (restart the agent session).");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            problem = $"the bridge did not answer initialize within {_setup.Timings.ReplayTimeout.TotalSeconds:0} s";
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or JsonException)
        {
            problem = "the pipe broke during the initialize replay: " + ex.Message;
        }
        if (problem is not null)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            if (_permanent is null)
                _log.WriteLine($"SwAgent.Shim: connecting failed ({problem}); trying again.");
            await FailConnectingAsync().ConfigureAwait(false);
            return false;
        }

        var connection = new Connection(pipe, reader);
        var answers = new List<byte[]>();
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            _connection = connection;
            _state = ShimState.Connected;
            if (_initializedNotification is { } initialized)
            {
                connection.InitializedSent = true;
                await SendLockedAsync(connection, initialized).ConfigureAwait(false);
            }
            // The tool list may have changed since the client last read it (harmless when it has not).
            answers.Add(LocalServer.ListChanged());
            answers.AddRange(early);
            var buffered = _buffer.ToArray();
            _buffer.Clear();
            foreach (var line in buffered)
                await HandleLockedAsync(line, answers, ct).ConfigureAwait(false);
            _policy.Reached();
            _notOwned = null;
            Interlocked.Exchange(ref _pipeSeenTicks, 0);
            Volatile.Read(ref _connected).TrySetResult();
        }
        finally
        {
            _gate.Release();
        }
        await _writer.WriteLinesAsync(answers).ConfigureAwait(false);
        Track(Task.Run(() => ReadBridgeAsync(connection, ct), CancellationToken.None));
        _log.WriteLine($"SwAgent.Shim: connected to SW-Agent (connect {number}{(number > 1 ? ", resumed" : "")}); relaying.");
        return true;
    }

    private async Task<(string? Problem, bool Mismatch)> ReplayInitializeAsync(Stream pipe, LineReader reader, int number, List<byte[]> early, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_setup.Timings.ReplayTimeout);
        var id = InitializeReplay.Id(number);
        var replay = InitializeReplay.Rewrite(_initializeLine, id, _negotiated!);
        await pipe.WriteAsync(Framed(replay), limit.Token).ConfigureAwait(false);
        await pipe.FlushAsync(limit.Token).ConfigureAwait(false);
        while (true)
        {
            var read = await reader.ReadAsync(limit.Token).ConfigureAwait(false);
            if (read.Kind == LineKind.End)
                return ("the bridge closed the pipe before it answered initialize", false);
            if (read.Kind == LineKind.Overlong)
                return ($"the bridge sent a line longer than {LocalServer.MaxLineBytes} bytes", false);
            if (McpScan.Scan(read.Bytes).Single is { Kind: MessageKind.Response, Id: { } answered } && answered.Key == id.Key)
            {
                // The bridge's response is dropped: the client has the shim's.
                var wrong = InitializeReplay.CheckAnswer(read.Bytes, _negotiated!);
                return (wrong, wrong is not null);
            }
            early.Add(read.Bytes); // anything the bridge said first goes to the client once connected
        }
    }

    private void NoteConnectFailure(ConnectResult result)
    {
        switch (result.Failure)
        {
            case ConnectFailure.Refused:
                _permanent = BridgeUnavailable.Refused(result.Detail);
                _log.WriteLine($"SwAgent.Shim: SW-Agent refused this session ({result.Detail}); not retried.");
                break;
            case ConnectFailure.NotOwned:
                _notOwned = new NotOwnedHold(_time.GetUtcNow() + _setup.Timings.NotOwnedRetry, BridgeUnavailable.PipeNotOwned(result.Detail));
                _log.WriteLine($"SwAgent.Shim: the SW-Agent pipe is not this user's ({result.Detail}); trying again in {_setup.Timings.NotOwnedRetry.TotalSeconds:0} s.");
                break;
            default:
                _log.WriteLine($"SwAgent.Shim: connecting failed ({result.Detail}); trying again.");
                break;
        }
    }

    /// <summary>Back to no bridge after a failed connect: the lines buffered meanwhile are handled as no-bridge lines, in order.</summary>
    private async Task FailConnectingAsync()
    {
        var answers = new List<byte[]>();
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            _state = ShimState.NoBridge;
            var buffered = _buffer.ToArray();
            _buffer.Clear();
            foreach (var line in buffered)
                await HandleLockedAsync(line, answers, _stop.Token).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
        await _writer.WriteLinesAsync(answers).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ bridge → client

    private async Task ReadBridgeAsync(Connection connection, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, connection.Stop.Token);
        try
        {
            while (true)
            {
                var read = await connection.Reader.ReadAsync(linked.Token).ConfigureAwait(false);
                if (read.Kind == LineKind.End)
                    break;
                if (read.Kind == LineKind.Overlong)
                {
                    _log.WriteLine($"SwAgent.Shim: the bridge sent a line longer than {LocalServer.MaxLineBytes} bytes; dropping the connection.");
                    break;
                }
                var answered = McpScan.Scan(read.Bytes).Messages.Where(m => m is { Kind: MessageKind.Response, Id: not null }).ToList();
                if (answered.Count > 0)
                {
                    await _gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        foreach (var message in answered)
                            _inFlight.Remove(message.Id!.Key);
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }
                await _writer.WriteLineAsync(read.Bytes).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // the connection was given up (a write to it failed)
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // the pipe broke: a drop
        }
        if (!ct.IsCancellationRequested)
            await OnDropAsync(connection).ConfigureAwait(false);
    }

    /// <summary>The pipe dropped: every request in flight is answered at once, then forgotten (SPEC/02 §10.3).</summary>
    private async Task OnDropAsync(Connection connection)
    {
        var answers = new List<byte[]>();
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(_connection, connection))
                return;
            _connection = null;
            _state = ShimState.NoBridge;
            Volatile.Write(ref _connected, NewSignal());
            _policy.Dropped(_time.GetUtcNow());
            var quit = _policy.QuitByUser;
            foreach (var (idJson, method) in _inFlight.Values)
            {
                answers.Add(method == "tools/call"
                    ? LocalServer.ToolFailure(idJson, quit ? BridgeUnavailable.QuitFromTray() : BridgeUnavailable.Restarted())
                    : LocalServer.Error(idJson, LocalServer.InternalError, "SW-Agent restarted while this request ran; retry it", ErrorCode.BridgeRestarted.ToWire()));
            }
            _inFlight.Clear();
        }
        finally
        {
            _gate.Release();
        }
        await connection.DisposeAsync().ConfigureAwait(false);
        _log.WriteLine($"SwAgent.Shim: the SW-Agent pipe dropped; {answers.Count} request(s) in flight answered; watching for SW-Agent again.");
        await _writer.WriteLinesAsync(answers).ConfigureAwait(false);
        Wake();
    }

    /// <summary>A pipe owned by another user or elevation: what calls get, and when to try again.</summary>
    private sealed record NotOwnedHold(DateTimeOffset Until, BridgeUnavailable Answer);

    /// <summary>One connection to the bridge.</summary>
    private sealed class Connection(Stream pipe, LineReader reader) : IAsyncDisposable
    {
        public Stream Pipe { get; } = pipe;

        public LineReader Reader { get; } = reader;

        public CancellationTokenSource Stop { get; } = new();

        /// <summary>Whether the client's <c>notifications/initialized</c> went on this connection (once per connection).</summary>
        public bool InitializedSent { get; set; }

        public void Cancel()
        {
            try
            {
                Stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // disposed: already ended
            }
        }

        public async ValueTask DisposeAsync()
        {
            Cancel();
            await Pipe.DisposeAsync().ConfigureAwait(false);
            Stop.Dispose();
        }
    }
}
