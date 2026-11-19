using System.Text.Json;
using System.Threading.Channels;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Shim.Tests.Support;

/// <summary>A pipe probe a test sets.</summary>
internal sealed class FakeProbe : IPipeProbe
{
    private volatile bool _present;

    public bool Present
    {
        get => _present;
        set => _present = value;
    }

    private int _checks;

    public int Checks => Volatile.Read(ref _checks);

    public PipeState Check()
    {
        Interlocked.Increment(ref _checks);
        return _present ? PipeState.Present : PipeState.Absent;
    }
}

/// <summary>A trigger that records its runs and answers what the test says; a started run can make the pipe appear.</summary>
internal sealed class FakeTrigger(FakeProbe probe) : ITaskTrigger
{
    private int _runs;

    public TriggerOutcome Outcome { get; set; } = TriggerOutcome.Started;

    /// <summary>Whether a started run makes the pipe appear (the bridge comes up).</summary>
    public bool StartsBridge { get; set; }

    public int Runs => Volatile.Read(ref _runs);

    /// <summary>While not null and not set, a run blocks inside the trigger (a Task Scheduler that is slow to answer).</summary>
    public ManualResetEventSlim? Gate { get; set; }

    /// <summary>Lets every blocked and later run through.</summary>
    public void Release() => Gate?.Set();

    public (TriggerOutcome Outcome, string Detail) Run()
    {
        Interlocked.Increment(ref _runs);
        Gate?.Wait(TimeSpan.FromSeconds(30));
        if (Outcome == TriggerOutcome.Started && StartsBridge)
            probe.Present = true;
        return (Outcome, "fake");
    }
}

/// <summary>The bridge's end of one connection the shim made.</summary>
internal sealed class FakeBridgeEnd(ChannelStream stream, AgentHello hello)
{
    public ChannelStream Stream { get; } = stream;

    public AgentHello Hello { get; } = hello;

    public async Task<JsonElement> ReadAsync(CancellationToken ct)
    {
        var line = await StreamText.ReadLineAsync(Stream, ct) ?? throw new EndOfStreamException("The shim closed the pipe.");
        return Json.Parse(line);
    }

    public Task SendAsync(string json, CancellationToken ct) => StreamText.WriteAsync(Stream, json + "\n", ct);

    /// <summary>Reads the replayed initialize and answers it with the version it asked for.</summary>
    public async Task<JsonElement> AnswerInitializeAsync(CancellationToken ct, string? version = null)
    {
        var init = await ReadAsync(ct);
        Assert.Equal("initialize", init.GetProperty("method").GetString());
        var id = init.GetProperty("id").GetRawText();
        var asked = init.GetProperty("params").GetProperty("protocolVersion").GetString();
        await SendAsync("""{"jsonrpc":"2.0","id":""" + id + ""","result":{"protocolVersion":""" + "\"" + (version ?? asked) + "\"" + ""","capabilities":{"tools":{"listChanged":true}},"serverInfo":{"name":"sw-agent","version":"bridge"}}}""", ct);
        return init;
    }

    /// <summary>Drops the connection, as a killed bridge does.</summary>
    public void Drop()
    {
        Stream.CloseOutput();
        Stream.CloseInput();
    }
}

/// <summary>A connector that hands the test the bridge's end of each connection, or refuses as the test says.</summary>
internal sealed class FakeConnector : IBridgeConnector
{
    private readonly Channel<FakeBridgeEnd> _ends = Channel.CreateUnbounded<FakeBridgeEnd>();
    private int _attempts;

    public ConnectResult? Failure { get; set; }

    public int Attempts => Volatile.Read(ref _attempts);

    /// <summary>How long each attempt takes before it answers (a busy pipe, a slow hello).</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>The hellos of every attempt, failed ones included.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<AgentHello> Hellos { get; } = new();

    public async Task<ConnectResult> ConnectAsync(AgentHello hello, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _attempts);
        Hellos.Enqueue(hello);
        if (Delay > TimeSpan.Zero)
            await Task.Delay(Delay, cancellationToken);
        if (Failure is { } failure)
            return failure;
        var (shim, bridge) = ChannelStream.CreatePair();
        _ends.Writer.TryWrite(new FakeBridgeEnd(bridge, hello));
        return new ConnectResult(shim, ConnectFailure.None, "");
    }

    public async Task<FakeBridgeEnd> NextAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        return await _ends.Reader.ReadAsync(limit.Token);
    }
}

/// <summary>
/// A <see cref="ShimSession"/> over in-memory stdio, a fake pipe, connector and trigger, short timings, and a
/// temp data root for the marker files: the state machine without processes or pipes.
/// </summary>
internal sealed class ShimRig : IAsyncDisposable
{
    public const string Initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"rig","version":"1"}}}""";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "swagent-shim-rig-" + Guid.NewGuid().ToString("N"));
    private readonly ChannelStream _agentIn;
    private readonly ChannelStream _agentOut;
    private readonly CancellationTokenSource _stop = new();
    private readonly LockedLog _logText = new();

    public ShimRig(ShimTimings? timings = null)
    {
        Directory.CreateDirectory(_root);
        DataRoot = new DataRoot(_root);
        Probe = new FakeProbe();
        Trigger = new FakeTrigger(Probe);
        Timings = timings ?? Fast;
        var quit = BridgeStartMarkers.QuitByUserPath(DataRoot);
        var failed = BridgeStartMarkers.StartFailedPath(DataRoot);
        var policy = new StartPolicy(Timings, () => File.Exists(quit), () => BridgeStartMarkers.ReadStartFailed(failed));
        (Client, _agentIn) = ChannelStream.CreatePair();
        (_agentOut, ClientOut) = ChannelStream.CreatePair();
        var hello = new AgentHello(ClientRole.Agent, HelloLine.ProtocolVersion, "0.1.0", SessionId, CallerPlatform.Windows);
        Log = _logText;
        Session = new ShimSession(new ShimSessionSetup(hello, ShimCatalog.BuiltIn("0.1.0"), Timings), _agentIn, _agentOut, Log, Probe, Connector, Trigger, policy, TimeProvider.System);
    }

    /// <summary>Timings short enough for unit tests, in the spec's proportions.</summary>
    public static ShimTimings Fast { get; } = new()
    {
        CallWait = TimeSpan.FromSeconds(1.5),
        ProbeFirst = TimeSpan.FromMilliseconds(10),
        ProbeMax = TimeSpan.FromMilliseconds(50),
        ProbeIdle = TimeSpan.FromMilliseconds(100),
        TriggerInterval = TimeSpan.FromMilliseconds(600),
        TriggerIntervalMax = TimeSpan.FromSeconds(5),
        StartWindow = TimeSpan.FromSeconds(2),
        DisabledRetry = TimeSpan.FromMilliseconds(100),
        NotOwnedRetry = TimeSpan.FromSeconds(1),
        ReplayTimeout = TimeSpan.FromSeconds(3),
    };

    public string SessionId { get; } = Guid.NewGuid().ToString();

    public DataRoot DataRoot { get; }

    public ShimTimings Timings { get; }

    public FakeProbe Probe { get; }

    public FakeTrigger Trigger { get; }

    public FakeConnector Connector { get; } = new();

    public ShimSession Session { get; }

    public TextWriter Log { get; }

    public string LogText => _logText.ToString();

    /// <summary>The client writes requests here.</summary>
    public ChannelStream Client { get; }

    /// <summary>The client reads answers here.</summary>
    public ChannelStream ClientOut { get; }

    public Task<int>? Running { get; private set; }

    public ShimRig Start()
    {
        Running = Task.Run(() => Session.RunAsync(_stop.Token));
        return this;
    }

    public Task SendAsync(string json, CancellationToken ct) => StreamText.WriteAsync(Client, json + "\n", ct);

    public async Task<JsonElement> ReadAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var line = await StreamText.ReadLineAsync(ClientOut, limit.Token) ?? throw new EndOfStreamException("The shim closed stdout. Log: " + LogText);
        return Json.Parse(line);
    }

    /// <summary>Sends initialize and reads the shim's answer.</summary>
    public async Task<JsonElement> InitializeAsync(CancellationToken ct, string request = Initialize)
    {
        await SendAsync(request, ct);
        var answer = await ReadAsync(ct);
        Assert.Equal(1, answer.GetProperty("id").GetInt32());
        return answer.GetProperty("result");
    }

    /// <summary>Waits for the shim's next connect, answers the replay and reads the list_changed it sends the client.</summary>
    public async Task<FakeBridgeEnd> AcceptAsync(CancellationToken ct)
    {
        var bridge = await Connector.NextAsync(ct);
        await bridge.AnswerInitializeAsync(ct);
        var changed = await ReadAsync(ct);
        Assert.Equal("notifications/tools/list_changed", changed.GetProperty("method").GetString());
        return bridge;
    }

    public void WriteQuitByUser() => BridgeStartMarkers.WriteQuitByUser(BridgeStartMarkers.QuitByUserPath(DataRoot), DateTimeOffset.UtcNow);

    public static JsonElement FailureBody(JsonElement answer)
    {
        var result = answer.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        return Json.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
    }

    public async ValueTask DisposeAsync()
    {
        Trigger.Release();
        Client.CloseOutput();
        if (Running is { } running)
        {
            try
            {
                await running.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                await _stop.CancelAsync();
            }
        }
        Session.Dispose();
        _stop.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // a marker being written as the test ends
        }
    }
}

/// <summary>The shim's log in a test: written from the session's threads while the test reads it, every access under one lock.</summary>
internal sealed class LockedLog : TextWriter
{
    private readonly System.Text.StringBuilder _text = new();
    private readonly Lock _gate = new();

    public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

    public override void Write(char value)
    {
        lock (_gate)
            _text.Append(value);
    }

    public override void Write(string? value)
    {
        lock (_gate)
            _text.Append(value);
    }

    public override void Write(char[] buffer, int index, int count)
    {
        lock (_gate)
            _text.Append(buffer, index, count);
    }

    public override void WriteLine(string? value)
    {
        lock (_gate)
            _text.Append(value).Append(NewLine);
    }

    public override string ToString()
    {
        lock (_gate)
            return _text.ToString();
    }
}
