using System.Collections.Concurrent;
using System.IO.Pipes;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Watchdog;
using SwAgent.Bridge.Worker;
using SwAgent.Win32.Windows;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;

namespace SwAgent.Bridge.Tests.Support;

/// <summary>A bridge log kept in memory.</summary>
internal sealed class MemoryLog : IBridgeLog
{
    private readonly ConcurrentQueue<string> _lines = new();

    public IReadOnlyList<string> Lines => [.. _lines];

    public void Event(string name, string detail = "") => _lines.Enqueue(name + " " + detail);

    public bool Has(string name) => _lines.Any(l => l.StartsWith(name + " ", StringComparison.Ordinal));
}

/// <summary>An in-memory worker for the scheduler's tests: records what it is sent, and the test plays the worker's part.</summary>
internal sealed class FakePort : IWorkerPort
{
    private WorkerAvailability _availability = WorkerAvailability.ReadyNow(DateTimeOffset.UtcNow);

    public ConcurrentQueue<RunMessage> Sent { get; } = new();
    public ConcurrentQueue<JobClockMessage> Clocks { get; } = new();

    public ConcurrentQueue<JobId> Cancelled { get; } = new();

    public ConcurrentQueue<(JobId Id, string What)> Deadlines { get; } = new();

    public bool RefuseSends { get; set; }
    public Func<RunMessage, Task<bool>>? WriteRun { get; set; }

    /// <summary>What <see cref="HoldOf"/> answers: the dialog seen and whether it holds the call.</summary>
    public HoldState Hold { get; set; } = HoldState.None;

    public string? NotRunningReason { get; set; }

    public event Action<ProgressMessage>? ProgressReceived;

    public event Action<FindingMessage>? FindingReceived;

    public void Finding(JobId id, JobFinding finding) => FindingReceived?.Invoke(new FindingMessage(id, finding));

    public HoldState HoldOf(JobId jobId) => Hold;

    public void Progress(JobId id, string line) => ProgressReceived?.Invoke(new ProgressMessage(id, line));

    public event Action? AvailabilityChanged;

    public event Action<PhaseMessage>? PhaseReceived;
    public event Action<StageMessage>? StageReceived;

    public void Stage(StageMessage message) => StageReceived?.Invoke(message);
    public event Action<RunStartedMessage>? RunStarted;

    public event Action<ResultMessage>? ResultReceived;

    public event Action<WorkerEnd>? WorkerEnded;

    public WorkerAvailability Availability => Volatile.Read(ref _availability);

    public void SetAvailability(WorkerAvailability availability)
    {
        Volatile.Write(ref _availability, availability);
        AvailabilityChanged?.Invoke();
    }

    public Task<bool> TrySendAsync(RunMessage run, Action sending, TrayStopMode stopMode = TrayStopMode.Legacy)
    {
        if (RefuseSends || !Availability.Ready)
            return Task.FromResult(false);
        sending();
        if (WriteRun is { } write)
            return write(run);
        RunStarted?.Invoke(new(run.JobId));
        Sent.Enqueue(run);
        return Task.FromResult(true);
    }

    public Task CancelAsync(JobId jobId)
    {
        Cancelled.Enqueue(jobId);
        return Task.CompletedTask;
    }

    public void DeadlinePassed(JobId jobId, string what) => Deadlines.Enqueue((jobId, what));

    public void UpdateJobClock(JobClockMessage clock) => Clocks.Enqueue(clock);

    public void Phase(JobId id, JobPhase phase, JobError? callbackError = null) =>
        PhaseReceived?.Invoke(new PhaseMessage(id, phase, callbackError));

    /// <summary>The worker's report that a read-only snippet runs as an observed read (SPEC/11 §6.1).</summary>
    public void Observed(JobId id) => PhaseReceived?.Invoke(new PhaseMessage(id, JobPhase.Preflighting) { Observed = true });

    public void Start(JobId id) => RunStarted?.Invoke(new(id));

    public void Result(ResultMessage result) => ResultReceived?.Invoke(result);

    public void End(WorkerEnd end) => WorkerEnded?.Invoke(end);
}

/// <summary>Helpers for tests that start fake worker processes.</summary>
internal static class FakeWorkers
{
    /// <summary>
    /// The fake worker, where the product's worker is relative to the bridge: worker\SwAgent.Host.exe
    /// under the tests' folder (the test project copies it there).
    /// </summary>
    public static string ExePath { get; } = BridgeConfig.WorkerExePath(AppContext.BaseDirectory);

    /// <summary>Supervisor options with short times for tests.</summary>
    public static SupervisorOptions Options(bool killEnabled, params string[] args) =>
        new(new WorkerLaunch(ExePath, args), killEnabled)
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            ReadyTimeout = TimeSpan.FromSeconds(10),
            ShutdownWait = TimeSpan.FromSeconds(5),
            StopJobWait = TimeSpan.FromSeconds(5),
            RestartBackoff = [TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(150)],
            StableUptime = TimeSpan.FromSeconds(60),
        };

    /// <summary>Waits until a condition holds.</summary>
    public static async Task Until(Func<bool> condition, TimeSpan timeout, string what)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Timed out waiting for: {what}");
            await Task.Delay(25);
        }
    }

    /// <summary>A unique test instance name (pipe, mutex).</summary>
    public static string NewInstance() => "t-" + Guid.NewGuid().ToString("N")[..12];
}

/// <summary>A stand-in shim: connects to the agent pipe and writes a hello.</summary>
internal static class FakeShim
{
    public static async Task<NamedPipeClientStream> ConnectAsync(string pipeName, CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(5000, cancellationToken);
        return pipe;
    }

    public static AgentHello Hello(string? sessionId = null, int protocol = HelloLine.ProtocolVersion, ClientRole role = ClientRole.Agent) =>
        new(role, protocol, "0.1.0", sessionId ?? Guid.NewGuid().ToString(), Core.Paths.CallerPlatform.Wsl, "Ubuntu", "/mnt");
}

/// <summary>The Application log for the event-log watch (issue #12): the tests add SolidWorks crash and hang reports; it counts its reads.</summary>
internal sealed class FakeAppEvents : IAppEventSource
{
    private readonly Lock _gate = new();
    private readonly List<AppEvent> _events = [];
    private long _next = 1000;

    /// <summary>How many times it was read, and the last <c>since</c> and <c>afterRecord</c> asked.</summary>
    public (int Reads, DateTimeOffset? LastSince, long LastAfter) Asked { get; private set; }

    /// <summary>When set, every read throws it.</summary>
    public Exception? Failure { get; set; }

    /// <summary>When set, a read waits for it (a slow Event Log service).</summary>
    public ManualResetEventSlim? Gate { get; set; }

    /// <summary>How many reads were started (counted before <see cref="Gate"/>).</summary>
    public int Calls => Volatile.Read(ref _calls);

    private int _calls;

    private long? _newest;

    /// <summary>Clears the log: its records go and numbering starts again at <paramref name="restartAt"/>.</summary>
    public void Clear(long restartAt = 1)
    {
        lock (_gate)
        {
            _events.Clear();
            _next = restartAt;
            _newest = null;
        }
    }

    /// <summary>Other programs log records: the newest record number moves past SolidWorks' last one.</summary>
    public void Others(int records)
    {
        lock (_gate)
        {
            _next += records * Gap;
            _newest = _next - Gap;
        }
    }

    // Record numbers have gaps in a real log (GetLogInformation's oldest + count is not the newest).
    private const long Gap = 7;

    public long? NewestRecord()
    {
        lock (_gate)
            return _newest;
    }

    /// <summary>Logs an Application Error (1000) for the process.</summary>
    public AppEvent Crash(int pid, DateTimeOffset start, DateTimeOffset at, string module = "slduiu.dll", string code = "c0000005") =>
        Add(id => new AppEvent(id, AppEvent.ApplicationError, at, pid, start, module, code));

    /// <summary>Logs an Application Hang (1002) for the process.</summary>
    public AppEvent Hang(int pid, DateTimeOffset start, DateTimeOffset at) =>
        Add(id => new AppEvent(id, AppEvent.ApplicationHang, at, pid, start, null, null));

    public IReadOnlyList<AppEvent> SolidWorksEvents(DateTimeOffset since, long afterRecord)
    {
        Interlocked.Increment(ref _calls);
        Gate?.Wait(TimeSpan.FromSeconds(30));
        lock (_gate)
        {
            Asked = (Asked.Reads + 1, since, afterRecord);
            if (Failure is { } failure)
                throw failure;
            return [.. _events.Where(e => e.At >= since && e.RecordId > afterRecord).OrderBy(e => e.RecordId)];
        }
    }

    private AppEvent Add(Func<long, AppEvent> make)
    {
        lock (_gate)
        {
            var report = make(_next);
            _newest = _next;
            _next += Gap;
            _events.Add(report);
            return report;
        }
    }
}

/// <summary>
/// A recorded desktop for the watchdog (SPEC/02 §16: recorded window snapshots): the tests set the top-level windows,
/// their captions and which are hung; every process "runs" unless listed as gone.
/// </summary>
internal sealed class FakeWindows : IWindowSource
{
    private readonly Lock _gate = new();
    private List<TopWindow> _windows = [];
    private readonly Dictionary<nint, string> _captions = [];
    private readonly HashSet<nint> _hung = [];

    public HashSet<int> Gone { get; } = [];

    /// <summary>A SolidWorks frame (0x100 + pid) for this process, enabled, no dialog.</summary>
    public void Frame(int pid, string caption = "SOLIDWORKS Premium 2026")
    {
        lock (_gate)
        {
            _windows = [new TopWindow(FrameOf(pid), pid, 0, FrameOf(pid), true, true, false, "SWFrame")];
            _captions[FrameOf(pid)] = caption;
        }
    }

    /// <summary>A modal box over the frame: the frame disabled, the box (0x200 + pid) owned by it.</summary>
    public void Dialog(int pid, string title, string className = "#32770")
    {
        var frame = FrameOf(pid);
        var box = DialogOf(pid);
        lock (_gate)
        {
            _windows = [new TopWindow(box, pid, frame, frame, true, true, false, className), new TopWindow(frame, pid, 0, frame, true, false, false, "SWFrame")];
            _captions[box] = title;
            _captions[frame] = "SOLIDWORKS Premium 2026";
        }
    }

    /// <summary>
    /// A starting SolidWorks's box (SPEC/11 §14), as SolidWorks 2026 shows its toolbar message: the splash (0x300 + pid),
    /// shown and disabled, owning the box (0x200 + pid); no frame yet.
    /// </summary>
    public void StartupDialog(int pid, string title = "SOLIDWORKS Design")
    {
        var splash = SplashOf(pid);
        var box = DialogOf(pid);
        lock (_gate)
        {
            _windows = [new TopWindow(box, pid, splash, splash, true, true, false, "#32770"), new TopWindow(splash, pid, 0, splash, true, false, false, "Afx:splash")];
            _captions[box] = title;
            _captions[splash] = "splash";
        }
    }

    /// <summary>A window's caption.</summary>
    public void SetCaption(nint hwnd, string caption)
    {
        lock (_gate)
            _captions[hwnd] = caption;
    }

    /// <summary>A starting SolidWorks's splash alone (its box answered).</summary>
    public void Splash(int pid)
    {
        lock (_gate)
            _windows = [new TopWindow(SplashOf(pid), pid, 0, SplashOf(pid), true, true, false, "Afx:splash")];
    }

    public static nint SplashOf(int pid) => 0x300000 + pid;

    /// <summary>A recorded snapshot as it is.</summary>
    public void Set(IReadOnlyList<TopWindow> windows)
    {
        lock (_gate)
            _windows = [.. windows];
    }

    /// <summary>The frame alone again (the box answered).</summary>
    public void Close(int pid) => Frame(pid);

    public void Hang(int pid, bool hung)
    {
        lock (_gate)
        {
            if (hung)
                _hung.Add(FrameOf(pid));
            else
                _hung.Remove(FrameOf(pid));
        }
    }

    public static nint FrameOf(int pid) => 0x100000 + pid;

    public static nint DialogOf(int pid) => 0x200000 + pid;

    public IReadOnlyList<TopWindow> TopLevel()
    {
        lock (_gate)
            return [.. _windows];
    }

    public string Caption(nint hwnd)
    {
        lock (_gate)
            return _captions.GetValueOrDefault(hwnd) ?? "";
    }

    public bool IsHung(nint hwnd)
    {
        lock (_gate)
            return _hung.Contains(hwnd);
    }

    public bool IsRunning(int pid, DateTimeOffset start)
    {
        lock (_gate)
            return !Gone.Contains(pid);
    }
}

/// <summary>
/// A dialog inspector for tests (SPEC/11 §14): what each window shows, who owns it, and the presses it was asked for. A
/// pressed window closes, unless <see cref="StaysOpen"/>; a window it was not told about shows nothing (and is not open).
/// </summary>
internal sealed class FakeDialogInspector : IDialogInspector
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<nint, (int Pid, DialogControls Controls)> _dialogs = new();

    public System.Collections.Concurrent.ConcurrentQueue<(nint Hwnd, string Button)> Presses { get; } = new();

    /// <summary>When set, a press is not delivered.</summary>
    public bool RefusePress { get; set; }

    /// <summary>When set, a press is sent but not confirmed (a dialog that did not handle it in time).</summary>
    public bool UnconfirmedPress { get; set; }

    /// <summary>When set, a pressed dialog stays open.</summary>
    public bool StaysOpen { get; set; }

    /// <summary>Called with a dialog that closed because it was pressed (a test closes its window too).</summary>
    public Action<nint>? Closed { get; set; }

    public void Show(nint hwnd, int pid, string title, string text, params DialogButton[] buttons) =>
        _dialogs[hwnd] = (pid, new DialogControls(title, text, buttons, []));

    public void Show(nint hwnd, int pid, DialogControls controls) => _dialogs[hwnd] = (pid, controls);

    /// <summary>Called after each read with the window and how many reads it has had (a test changes the dialog under it).</summary>
    public Action<nint, int>? AfterInspect { get; set; }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<nint, int> _reads = new();

    public DialogControls? Inspect(nint hwnd)
    {
        var controls = _dialogs.TryGetValue(hwnd, out var dialog) ? dialog.Controls : null;
        AfterInspect?.Invoke(hwnd, _reads.AddOrUpdate(hwnd, 1, (_, n) => n + 1));
        return controls;
    }

    public DialogPress Press(nint hwnd, DialogControls decided, string button)
    {
        if (!_dialogs.TryGetValue(hwnd, out var current) || !decided.SameAs(current.Controls))
            return DialogPress.Refuse("the dialog no longer shows what was decided on"); // as the real one
        Presses.Enqueue((hwnd, button));
        if (RefusePress)
            return DialogPress.Refuse("refused by the test");
        if (!StaysOpen && _dialogs.TryRemove(hwnd, out _))
            Closed?.Invoke(hwnd);
        return UnconfirmedPress ? new DialogPress(PressResult.Unknown, "not confirmed by the test") : new DialogPress(PressResult.Delivered, "the test's click");
    }

    public bool IsOpen(nint hwnd) => _dialogs.ContainsKey(hwnd);

    public int? ProcessOf(nint hwnd) => _dialogs.TryGetValue(hwnd, out var dialog) ? dialog.Pid : null;
}

/// <summary>A dialog reader for tests: a text per window, or a read that blocks until released, or fails.</summary>
internal sealed class FakeDialogText : IDialogTextReader
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<nint, string?> _texts = new();

    /// <summary>When set, a read waits for it (a SolidWorks whose UI thread does not answer).</summary>
    public SemaphoreSlim? Gate { get; set; }

    public int Reads => _reads;

    private int _reads;

    public void Set(nint hwnd, string? text) => _texts[hwnd] = text;

    /// <summary>When set, a read throws (UI Automation failing).</summary>
    public bool Throw { get; set; }

    public string? Read(nint hwnd)
    {
        Interlocked.Increment(ref _reads);
        Gate?.Wait(TimeSpan.FromSeconds(30));
        if (Throw)
            throw new InvalidOperationException("fake: the read failed");
        return _texts.TryGetValue(hwnd, out var text) ? text : "";
    }
}
