using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using Xunit;

namespace SwAgent.Bridge.Tests.Support;

/// <summary>How a <see cref="BridgeUnderTest"/> is built; every part has a test default.</summary>
internal sealed record BridgeSetup
{
    public TimeSpan InlineWindow { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan QueueWait { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan? SessionGrace { get; init; }

    public int CurrentExtensionApi { get; init; } = ExtensionJobs.CurrentExtensionApi;

    public HttpClient? ExtensionFeed { get; init; }

    public IWriteApprovalPresenter? WriteApprovalPresenter { get; init; }

    public TimeSpan? WriteApprovalTimeout { get; init; }

    /// <summary>The safety mode refusals read (SPEC/11 §5); Guarded when null.</summary>
    public ISafetyModeSource? SafetyModes { get; init; }

    public InstanceRef? OpenStepProbeTarget { get; init; }

    public string? KitXml { get; init; }

    public bool TestCommands { get; init; }

    public string? Instance { get; init; }

    /// <summary>Runs before the bridge starts, with its data root (files a start finds).</summary>
    public Action<DataRoot>? BeforeStart { get; init; }

    public DataRoot? ExistingDataRoot { get; init; }

    /// <summary>The user slot's fake worker arguments.</summary>
    public IReadOnlyList<string> WorkerArgs { get; init; } = [];

    public IReadOnlyList<string>? StudyWorkerArgs { get; init; }

    /// <summary>The bridge's own study slot, its SolidWorks a stand-in at this path, and its worker's arguments.</summary>
    public (string Executable, IReadOnlyList<string> WorkerArgs, StudyTimings Timings, TimeSpan IdleClose)? StudyStandIn { get; init; }

    public Func<string>? StudyInputDesktop { get; init; }

    public Func<SwAgent.Win32.Windows.PrivateDesktop, IReadOnlyList<SwAgent.Win32.Windows.TopWindow>>? StudyDesktopWindows { get; init; }

    public Func<DataRoot, ToolResult, ToolResult>? StudyOutcome { get; init; }

    /// <summary>Whether workers may be killed (the product's setting; off by default in these tests).</summary>
    public bool KillEnabled { get; init; }

    /// <summary>One entry per Debug test slot (<c>test-1…</c>): that slot's fake worker arguments.</summary>
    public IReadOnlyList<IReadOnlyList<string>> TestSlots { get; init; } = [];

    public IReadOnlyDictionary<SlotId, InstanceRef> Reservations { get; init; } = new Dictionary<SlotId, InstanceRef>();

    /// <summary>The Debug allow list every slot starts with.</summary>
    public IReadOnlyList<InstanceRef>? AllowedOnly { get; init; }

    /// <summary>The process check behind the pin and the in-flight marker; every process "runs" when null.</summary>
    public Func<int, DateTimeOffset, bool?>? IsRunning { get; init; }
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Whether <c>test_job</c> is listed.</summary>
    public bool TestJobs { get; init; }

    public bool IncludeTestSleep { get; init; } = true;

    /// <summary>Why the user slot takes no pin (as <c>--sw-pid</c> gives it), or null.</summary>
    public string? PinRefused { get; init; }

    /// <summary>The worker timings.</summary>
    public Func<SupervisorOptions, SupervisorOptions>? Supervisor { get; init; }

    /// <summary>The desktop the watchdogs read; an empty one (no SolidWorks windows) when null.</summary>
    public FakeWindows? Windows { get; init; }

    /// <summary>The dialog texts the reader finds; none when null.</summary>
    public FakeDialogText? DialogText { get; init; }

    /// <summary>Called with the host before it starts (a test listens to its notices from the first moment).</summary>
    public Action<BridgeHost>? BeforeHostStart { get; init; }

    /// <summary>What the acknowledger reads and presses (SPEC/11 §14); one that knows no dialog when null.</summary>
    public FakeDialogInspector? DialogInspector { get; init; }

    /// <summary>The Application-log reports the watchdogs read; none (and the real log never read) when null.</summary>
    public FakeAppEvents? AppEvents { get; init; }

    /// <summary>The knowledge updater's options; the compiled pin and Kit and no source (no HTTP) when null.</summary>
    public KnowledgeUpdaterOptions? KnowledgeUpdates { get; init; }

    /// <summary>Whether the standard test package is installed before the start (it is by default).</summary>
    public bool InstallPackage { get; init; } = true;
}

/// <summary>A whole bridge (pipe, sessions, slots with their queues and supervisors, knowledge) over fake workers, on its own pipe and data root.</summary>
internal sealed class BridgeUnderTest : IAsyncDisposable
{
    private readonly TempFolder _temp = new();
    private readonly InstanceSlot? _study;
    private readonly TimeProvider _time;

    private BridgeUnderTest(BridgeSetup setup)
    {
        _time = setup.Time;
        DataRoot = setup.ExistingDataRoot ?? new DataRoot(Path.Combine(_temp.Path, "data"));
        // A named test instance is a test instance in its data root too, as the product's --instance makes it.
        if (setup.Instance is { } instance && DataRoot.Instance is null)
            DataRoot = new DataRoot(DataRoot.Root, instance);
        if (setup.InstallPackage)
            TestPackages.Install(DataRoot);
        var kitXmlPath = Path.Combine(_temp.Path, "SwAgent.Kit.xml");
        if (setup.KitXml is not null)
            File.WriteAllText(kitXmlPath, setup.KitXml);
        PipeName = Endpoints.AgentPipeName(CurrentUser.Sid(), setup.Instance ?? FakeWorkers.NewInstance());
        StartsFile = Path.Combine(_temp.Path, "starts.txt");
        var shape = setup.Supervisor ?? (o => o);
        SupervisorOptions Options(SlotId slot, IReadOnlyList<string> args)
        {
            if (args.Contains("--fake-loaded-child-edit", StringComparer.Ordinal))
                args = [.. args, "--fake-loaded-backups", DataRoot.BackupsDir];
            if (args.Contains("--fake-agent-write", StringComparer.Ordinal) || args.Contains("--fake-paired-edit", StringComparer.Ordinal) ||
                args.Contains("--fake-loaded-restore", StringComparer.Ordinal))
                args = [.. args, "--fake-agent-backups", DataRoot.BackupsDir];
            var options = shape(FakeWorkers.Options(setup.KillEnabled, [.. args, "--fake-starts", StartsFile]));
            return options with { Launch = options.Launch with { Slot = slot } };
        }
        if (setup.StudyWorkerArgs is { } studyArguments)
        {
            var studyConfig = new SlotConfig(SlotId.Study, Options(SlotId.Study, studyArguments));
            _study = new InstanceSlot(studyConfig, DataRoot, null, Log, setup.Time, new ResultCut(DataRoot.ResultsDir, null), null,
                new SchedulerOptions(setup.QueueWait, TimeSpan.FromHours(1), TimeSpan.FromMilliseconds(50)), null, (_, _) => true);
        }
        setup.BeforeStart?.Invoke(DataRoot); // before the host: it reads settings.json when it is built
        Knowledge = new KnowledgeService(DataRoot, null);
        Host = new BridgeHost(new BridgeConfig(
            DataRoot,
            PipeName,
            ToolCatalog.ForBridge(includeTestSleep: setup.IncludeTestSleep, includeTestJob: setup.TestJobs, includeSlotArgument: setup.TestSlots.Count > 0),
            Options(SlotId.User, setup.WorkerArgs),
            Knowledge,
            new KitHelp(kitXmlPath, null),
            Log,
            null,
            setup.Time,
            new SchedulerOptions(setup.QueueWait, TimeSpan.FromHours(1), TimeSpan.FromMilliseconds(50)),
            new DispatcherOptions(setup.InlineWindow),
            TestCommands: setup.TestCommands)
        {
            TestSlots = [.. setup.TestSlots.Select((args, i) => new SlotConfig(SlotId.Test(i + 1), Options(SlotId.Test(i + 1), args),
                AllowedOnly: setup.AllowedOnly, PinRefused: "a test slot takes no pin",
                ReservedInstance: setup.Reservations.GetValueOrDefault(SlotId.Test(i + 1))))],
            AllowedOnly = setup.AllowedOnly,
            SessionGrace = setup.SessionGrace,
            CurrentExtensionApi = setup.CurrentExtensionApi,
            ExtensionFeed = setup.ExtensionFeed,
            WriteApprovalPresenter = setup.WriteApprovalPresenter,
            WriteApprovalTimeout = setup.WriteApprovalTimeout,
            SafetyModeOverride = setup.SafetyModes,
            OpenStepProbeTarget = setup.OpenStepProbeTarget,
            StudyWorker = _study,
            StudyExecutable = setup.StudyStandIn?.Executable,
            StudyWorkerArguments = setup.StudyStandIn?.WorkerArgs ?? [],
            StudyTimings = setup.StudyStandIn?.Timings,
            StudyIdleClose = setup.StudyStandIn?.IdleClose,
            StudyInputDesktop = setup.StudyInputDesktop,
            StudyDesktopWindows = setup.StudyDesktopWindows,
            StudyExecutableCheck = setup.StudyStandIn is null ? null : static _ => true,
            StudyExecutor = _study is { } worker ? async (_, _, dispatch, _, cancel) =>
            {
                var result = await dispatch(worker, worker.Supervisor.Snapshot().Attached!, cancel).ConfigureAwait(false);
                return setup.StudyOutcome?.Invoke(DataRoot, result) ?? result;
            } : null,
            PinRefused = setup.PinRefused,
            IsRunning = setup.IsRunning ?? ((_, _) => true),
            Windows = setup.Windows ?? new FakeWindows(),
            DialogText = setup.DialogText ?? new FakeDialogText(),
            DialogInspector = setup.DialogInspector ?? new FakeDialogInspector(),
            AppEvents = setup.AppEvents,
            KnowledgeUpdates = setup.KnowledgeUpdates ?? new KnowledgeUpdaterOptions(KnowledgePin.Compiled, BuiltKit.Version, "0.1.0-test"),
        });
        Host.QuitRequested += why => QuitRequests.Enqueue(why);
    }

    /// <summary>The fake workers' starts file: a line per start (pid, how it was started).</summary>
    public string StartsFile { get; }

    /// <summary>The lines of <see cref="StartsFile"/>.</summary>
    public IReadOnlyList<string> Starts
    {
        get
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    using var stream = new FileStream(StartsFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    var text = reader.ReadToEnd();
                    return text[..(text.LastIndexOf('\n') + 1)].Split('\n', StringSplitOptions.RemoveEmptyEntries); // whole lines only
                }
                catch (FileNotFoundException)
                {
                    return [];
                }
                catch (IOException) when (attempt < 100)
                {
                    Thread.Sleep(20); // a fake worker is creating it
                }
            }
        }
    }

    /// <summary>What asked the bridge to quit, in order (the application would end on the first).</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> QuitRequests { get; } = new();

    public MemoryLog Log { get; } = new();

    public DataRoot DataRoot { get; }

    public string PipeName { get; }

    public BridgeHost Host { get; }

    /// <summary>The bridge's knowledge lookups.</summary>
    public KnowledgeService Knowledge { get; }

    public static Task<BridgeUnderTest> StartAsync(TimeSpan? inlineWindow = null, TimeSpan? queueWait = null, string? kitXml = null, params string[] workerArgs) =>
        StartAsync(inlineWindow, queueWait, kitXml, testCommands: false, beforeStart: null, workerArgs);

    /// <summary>Starts a bridge with the Debug pipe commands on, or with files placed in its data root before it starts.</summary>
    public static Task<BridgeUnderTest> StartAsync(TimeSpan? inlineWindow, TimeSpan? queueWait, string? kitXml, bool testCommands, Action<DataRoot>? beforeStart, params string[] workerArgs) =>
        StartAsync(new BridgeSetup
        {
            InlineWindow = inlineWindow ?? TimeSpan.FromSeconds(20),
            QueueWait = queueWait ?? TimeSpan.FromSeconds(5),
            KitXml = kitXml,
            TestCommands = testCommands,
            BeforeStart = beforeStart,
            WorkerArgs = workerArgs,
        });

    /// <summary>Starts a bridge as the setup says, and waits until every slot's worker is ready.</summary>
    public static async Task<BridgeUnderTest> StartAsync(BridgeSetup setup)
    {
        ArgumentNullException.ThrowIfNull(setup);
        var bridge = new BridgeUnderTest(setup);
        if (bridge._study is { } study)
        {
            study.Start();
            await FakeWorkers.Until(() => study.Supervisor.Snapshot() is { State: BridgeState.Ready, Attached: not null },
                TimeSpan.FromSeconds(15), "the dedicated fake study worker to attach");
        }
        setup.BeforeHostStart?.Invoke(bridge.Host);
        _ = bridge.Host.Start();
        await FakeWorkers.Until(() => bridge.Host.Slots.All.All(s => s.Supervisor.Snapshot().State == BridgeState.Ready), TimeSpan.FromSeconds(30), "every slot's worker to be ready");
        await FakeWorkers.Until(() => bridge.Knowledge.Problem != KnowledgeService.LoadingProblem, TimeSpan.FromSeconds(30), "the knowledge queue's first operation");
        return bridge;
    }

    /// <summary>Connects a fake shim and opens an MCP client session over the pipe.</summary>
    public async Task<Client> ConnectAsync(string? sessionId = null, bool? resumed = null, string? clientName = null,
        string? protocolVersion = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = await HelloAsync(FakeShim.Hello(sessionId) with { Resumed = resumed });
        var options = clientName is null && protocolVersion is null ? null :
            new McpClientOptions { ClientInfo = new Implementation { Name = clientName ?? "test", Version = "1" },
                ProtocolVersion = protocolVersion };
        var mcp = await McpClient.CreateAsync(new StreamClientTransport(pipe, pipe), options, cancellationToken: ct);
        return new Client(pipe, mcp);
    }

    /// <summary>Connects, sends a hello and checks it was accepted; the pipe is at the first byte after the reply.</summary>
    public async Task<NamedPipeClientStream> HelloAsync(AgentHello hello)
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = await FakeShim.ConnectAsync(PipeName, ct);
        await HelloLine.WriteAsync(pipe, hello, ct);
        var reply = await HelloLine.ReadReplyAsync(pipe, ct);
        Assert.True(reply.Ok, reply.Reason);
        return pipe;
    }

#if DEBUG
    /// <summary>Sends one Debug pipe command (SPEC/02 §16) and returns its answer line.</summary>
    public async Task<JsonElement> CommandAsync(string command)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var pipe = await HelloAsync(new AgentHello(ClientRole.Test, HelloLine.ProtocolVersion, "test", Guid.NewGuid().ToString()));
        await pipe.WriteAsync(System.Text.Encoding.UTF8.GetBytes(command + "\n"), ct);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(130));
        var bytes = new List<byte>();
        var one = new byte[1];
        while (await pipe.ReadAsync(one, limit.Token) == 1 && one[0] != (byte)'\n')
            bytes.Add(one[0]);
        using var document = JsonDocument.Parse(bytes.ToArray());
        return document.RootElement.Clone();
    }
#endif

    public async ValueTask DisposeAsync()
    {
        var stopped = StopAsync();
        // A stop with a job in flight waits for it on the bridge's clock. A test that fails while its fake clock holds a
        // job would wait here for ever and never report the failure, so a slow stop lets that clock run at real speed.
        if (_time is FakeTimeProvider clock)
        {
            var step = TimeSpan.FromMilliseconds(250);
            while (await Task.WhenAny(stopped, Task.Delay(step)) != stopped)
                clock.Advance(step);
        }
        await stopped;
        _temp.Dispose();

        async Task StopAsync()
        {
            await Host.DisposeAsync();
            if (_study is { } study)
                await study.DisposeAsync();
        }
    }

    /// <summary>An MCP client over a pipe.</summary>
    internal sealed class Client(NamedPipeClientStream pipe, McpClient mcp) : IAsyncDisposable
    {
        public McpClient Mcp => mcp;

        /// <summary>Calls a tool and returns its JSON result and whether the call was marked as an error.</summary>
        public async Task<(JsonObject Result, bool IsError)> CallAsync(string tool, object? arguments = null, TimeSpan? timeout = null)
        {
            var (text, isError) = await CallTextAsync(tool, arguments, timeout);
            return (JsonNode.Parse(text)!.AsObject(), isError);
        }

        /// <summary>Calls a tool and returns its result text as sent (what the result cap measures) and whether the call was marked as an error.</summary>
        public async Task<(string Text, bool IsError)> CallTextAsync(string tool, object? arguments = null, TimeSpan? timeout = null)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            limit.CancelAfter(timeout ?? TimeSpan.FromSeconds(60));
            var args = arguments is null
                ? new Dictionary<string, object?>()
                : JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))!;
            var result = await mcp.CallToolAsync(tool, args, cancellationToken: limit.Token);
            return (Assert.IsType<TextContentBlock>(result.Content[0]).Text, result.IsError == true);
        }

        public async ValueTask DisposeAsync()
        {
            await mcp.DisposeAsync();
            await pipe.DisposeAsync();
        }
    }
}
