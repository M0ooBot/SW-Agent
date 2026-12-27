using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SolidWorks.Interop.sldworks;
using static SwAgent.Spikes.NativeMethods;

namespace SwAgent.Spikes;

/// <summary>
/// What to do when a SolidWorks the harness did not start is already running (SPEC/00: the harness stops and asks
/// the user to close it, or to confirm the spike may run beside it). There is deliberately no default other than
/// <see cref="Refuse"/>: running beside another instance needs a value the caller has to spell out, and the spike
/// programs set it only from an explicit command-line flag.
/// </summary>
public enum ForeignInstancePolicy
{
    /// <summary>Stop before launching anything, and tell the user which instances to close.</summary>
    Refuse = 0,

    /// <summary>The user confirmed the spike may run beside the other instances; it touches only its own PID.</summary>
    RunBesideConfirmedByUser = 1,
}

/// <summary>Thrown by the preflight when another SolidWorks is running and the user has not confirmed.</summary>
public sealed class SolidWorksAlreadyRunningException(IReadOnlyList<SwProcess> running) : InvalidOperationException(Describe(running))
{
    public IReadOnlyList<SwProcess> Running { get; } = running;

    private static string Describe(IReadOnlyList<SwProcess> running)
    {
        var sb = new StringBuilder("SolidWorks is already running. The spike will not start beside it unless you confirm.\n");
        foreach (var p in running)
        {
            sb.Append("  PID ").Append(p.Pid).Append("  ").Append(p.ImagePath ?? "(path not readable: elevated?)");
            if (!string.IsNullOrEmpty(p.MainWindowTitle)) sb.Append("  \"").Append(p.MainWindowTitle).Append('"');
            if (p.StartedByHarness) sb.Append("  [started by an earlier spike run]");
            sb.Append('\n');
        }
        sb.Append("Close it yourself (saving your work), then run the spike again; or, to run beside it, pass ")
          .Append("--run-beside-existing-solidworks: the spike then touches only the instance it starts, by PID.");
        return sb.ToString();
    }
}

/// <summary>Thrown when a launched SolidWorks does not become usable in time. Its windows are listed.</summary>
public sealed class SolidWorksStartException(string message, IReadOnlyList<WindowInfo> windows) : InvalidOperationException(message)
{
    public IReadOnlyList<WindowInfo> Windows { get; } = windows;
}

/// <summary>
/// One SolidWorks instance and the STA its COM pointer lives on (SPEC/00 "Harness").
/// <list type="bullet">
/// <item><see cref="Start"/> launches <c>SLDWORKS.exe</c> of one version, minimised and not activated, records it as
/// the harness's own, and waits for its ROT moniker and a <c>RevisionNumber</c> of the expected major. On timeout it
/// lists the windows SolidWorks shows, by title, and stops; it never answers one.</item>
/// <item><see cref="Attach"/> attaches by moniker to an instance the harness started, and refuses any other PID.</item>
/// <item><see cref="Stop"/> closes only the instance this session started.</item>
/// </list>
/// Every COM call goes through <see cref="Run{T}"/>, on the session's STA.
/// </summary>
public sealed class SwSession
{
    private static readonly TimeSpan DefaultStartTimeout = DisposableSolidWorks.LoadWait;

    private readonly JsonLog _log;
    private readonly Process? _process; // only for an instance this session started: pins the identity for Stop
    private ISldWorks? _app;
    private readonly bool _gracefulOnly;

    private SwSession(Sta sta, JsonLog log, int pid, SwVersion version, ISldWorks? app, string revision, Process? process, long frameHwnd, bool gracefulOnly = false)
    {
        Sta = sta;
        _log = log;
        Pid = pid;
        Version = version;
        _app = app;
        Revision = revision;
        _process = process;
        FrameHwnd = frameHwnd;
        _gracefulOnly = gracefulOnly;
    }

    public Sta Sta { get; }

    public int Pid { get; }

    public SwVersion Version { get; }

    public string Revision { get; }

    /// <summary>The main frame's window handle, read through COM when the session was made.</summary>
    public long FrameHwnd { get; }

    /// <summary>True for the session that launched the instance (and alone may stop it).</summary>
    public bool StartedHere => _process is not null;

    /// <summary>The application pointer. Only for code already running on <see cref="Sta"/>.</summary>
    public ISldWorks App
    {
        get
        {
            if (!Sta.IsCurrent) throw new InvalidOperationException("SolidWorks COM objects may only be used on the session's STA.");
            return _app ?? throw new ObjectDisposedException(nameof(SwSession));
        }
    }

    public Task<T> Run<T>(Func<ISldWorks, T> work) => Sta.Run(() => work(App));

    public Task Run(Action<ISldWorks> work) => Sta.Run(() => work(App));

    // ---- preflight ---------------------------------------------------------------------------

    /// <summary>
    /// Refuses to go on if any SolidWorks is running, unless the user confirmed running beside it. Reads process
    /// information only; never attaches to or touches another instance.
    /// </summary>
    public static void Preflight(ForeignInstancePolicy policy, JsonLog log) => _ = ReadPreflight(policy, log, null);

    private static IReadOnlyList<SwProcess> ReadPreflight(ForeignInstancePolicy policy, JsonLog log,
        (int Pid, long StartTicks)? allowedExisting)
    {
        ArgumentNullException.ThrowIfNull(log);
        var running = ProcessInfo.SolidWorksProcesses();
        log.Event("preflight", new { policy = policy.ToString(), running });
        if (allowedExisting is { } exact && (running.Count != 1 || running[0].Pid != exact.Pid || running[0].StartTimeUtcTicks != exact.StartTicks))
            throw new InvalidOperationException("The immediate startup inventory does not match the exact authorized SolidWorks generation.");
        if (running.Count == 0) return running;
        // Beside one an earlier run left, nothing starts whatever the user confirmed: it may still be loading.
        if (running.FirstOrDefault(p => DisposableSolidWorks.IsMarked(p.Pid)) is { } left)
            throw new SolidWorksLeftRunningException(left.Pid, "an earlier run started it and it is still running");
        if (policy != ForeignInstancePolicy.RunBesideConfirmedByUser) throw new SolidWorksAlreadyRunningException(running);
        log.Event("preflight.runningBeside", new
        {
            note = "the user confirmed the spike may run beside these instances; it touches only the PID it starts",
            pids = running.Select(p => p.Pid).ToArray(),
        });
        return running;
    }

    // ---- start -------------------------------------------------------------------------------

    /// <summary>
    /// Launches SolidWorks <paramref name="version"/> minimised without activation (<c>SW_SHOWMINNOACTIVE</c>;
    /// whether SolidWorks honours it is logged as the foreground window before and after) and waits for it.
    /// </summary>
    public static async Task<SwSession> Start(
        Sta sta,
        JsonLog log,
        ForeignInstancePolicy policy,
        string runId,
        SwVersion version = SwVersion.Sw2026,
        TimeSpan? timeout = null,
        string? registeredExecutable = null,
        (int Pid, long StartTicks)? allowedExisting = null,
        bool gracefulOnly = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sta);
        ArgumentNullException.ThrowIfNull(log);
        ct.ThrowIfCancellationRequested(); // Ctrl+C during a restart's Stop must never launch another SolidWorks

        string exe = registeredExecutable ?? SwInstalls.Exe(version);
        if (!File.Exists(exe)) throw new FileNotFoundException($"SolidWorks {(int)version} is not installed where expected.", exe);
        ct.ThrowIfCancellationRequested();

        var before = ReadPreflight(policy, log, allowedExisting).Select(p => p.Pid).ToHashSet();
        var foregroundBefore = Win32Windows.Foreground();
        DisposableSolidWorks.RefuseWrongVersion(exe, SwInstalls.Major(version));
        // A temporary folder of this run's own for SolidWorks, and for this process and the ones it starts: SolidWorks keeps
        // virtual components there, and the product code looks for them under its own temporary folder.
        var temp = DisposableSolidWorks.NewTempFolder();
        var (process, startTicks) = Launch(exe, temp);
        int pid = process.Id;
        var own = new OwnTemp(temp, System.Environment.GetEnvironmentVariable("TEMP"), System.Environment.GetEnvironmentVariable("TMP"));
        Temps[pid] = own;
        System.Environment.SetEnvironmentVariable("TEMP", temp);
        System.Environment.SetEnvironmentVariable("TMP", temp);
        DisposableSolidWorks.MarkStarted(pid, startTicks);
        OwnedInstances.Record(new OwnedInstance(pid, startTicks, ProcessInfo.ImagePath(pid) ?? exe, (int)version,
            System.Environment.ProcessId, runId, DateTime.UtcNow, 0));
        log.Event("start.launched", new { pid, exe, version = (int)version, startTimeUtcTicks = startTicks, gracefulOnly, temp,
            showWindow = "SW_SHOWMINNOACTIVE", foregroundBefore });

        // A failure from here on (cancellation included) abandons the process just launched. A timeout while it shows
        // a window is left for the user: that may be a licence or recovery dialog they must see (the message says so).
        // One that never registered in the ROT and never showed a window is still starting, and is left running too: a
        // SolidWorks ended while it loads leaves its add-in question behind for the user's next start. One that did
        // either goes through Stop like any instance: ended only once it has finished loading, with no foreign document.
        bool leaveRunning = false;
        var seen = new LaunchState();
        try
        {
            return await WaitUntilUsable(sta, log, process, pid, version, before, timeout ?? DefaultStartTimeout, seen, () => leaveRunning = true, gracefulOnly, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!leaveRunning)
        {
            await Abandon(sta, log, process, pid, version, seen, ex, gracefulOnly).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>What a launched process was seen to do while Start waited for it (set from two threads).</summary>
    private sealed class LaunchState
    {
        private volatile bool _registered;
        private volatile bool _showedWindow;

        public bool Registered => _registered;

        public bool ShowedWindow => _showedWindow;

        public void SawMoniker() => _registered = true;

        /// <summary>Whether SolidWorks ever answered with <c>StartupProcessCompleted</c> False.</summary>
        public bool StartupPendingSeen { get; private set; }

        public void SawStartupPending() => StartupPendingSeen = true;

        public void Look(int pid)
        {
            if (!_showedWindow && Win32Windows.TopLevelOf(pid, visibleOnly: true).Count > 0) _showedWindow = true;
        }
    }

    private static async Task Abandon(Sta sta, JsonLog log, Process process, int pid, SwVersion version, LaunchState seen, Exception why, bool gracefulOnly)
    {
        if (process.HasExited)
        {
            OwnedInstances.Remove(pid);
            EndTemp(log, pid, keep: true); // it died while starting: its folder is kept, with whatever it wrote there
            log.Event("start.abandoned", new { pid, path = "already exited", exitCode = process.ExitCode, reason = why.Message, type = why.GetType().Name });
            process.Dispose();
            return;
        }

        seen.Look(pid);
        if (!seen.Registered)
        {
            // Start only sampled the table between attempts: look once more, by name (nothing is bound). An answer
            // that does not come quickly counts as registered, so the process then goes through Stop.
            try
            {
                if (await sta.Run(() => RunningObjectTable.IsRegistered(pid)).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false))
                    seen.SawMoniker();
            }
            catch (Exception ex)
            {
                log.Event("start.abandon.monikerCheckFailed", new { pid, error = ex.Message, type = ex.GetType().Name });
                seen.SawMoniker();
            }
        }
        if (!seen.Registered && !seen.ShowedWindow)
        {
            log.Event("start.abandoned", new { pid, path = "left running: still starting (never registered in the ROT and never showed a window)",
                reason = why.Message, type = why.GetType().Name });
            process.Dispose();
            throw new SolidWorksLeftRunningException(pid, "it is still starting", why);
        }

        log.Event("start.abandoned", new
        {
            pid,
            path = "Stop: it registered in the ROT or showed a window, so something may be open in it",
            seen.Registered,
            seen.ShowedWindow,
            reason = why.Message,
            type = why.GetType().Name,
        });
        ISldWorks? app = null;
        if (seen.Registered)
        {
            try
            {
                app = await sta.Run(() =>
                {
                    object? found = RunningObjectTable.TryGet(pid);
                    if (found is ISldWorks sw) return sw;
                    Snap.Release(found);
                    return null;
                }).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or COMException or InvalidOperationException)
            {
                log.Event("start.abandon.noPointer", new { pid, error = ex.Message });
            }
        }
        // Without a pointer the documents cannot be read, so Stop asks the user rather than ending the process.
        var abandoned = new SwSession(sta, log, pid, version, app, "", process, 0, gracefulOnly) { _idleWait = DisposableSolidWorks.LoadWait };
        await abandoned.Stop().ConfigureAwait(false);
    }

    private static async Task<SwSession> WaitUntilUsable(
        Sta sta, JsonLog log, Process process, int pid, SwVersion version, HashSet<int> before, TimeSpan limit,
        LaunchState seen, Action leaveRunning, bool gracefulOnly, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        string? lastProblem = null;
        while (clock.Elapsed < limit)
        {
            seen.Look(pid);
            ct.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                OwnedInstances.Remove(pid);
                // It died while starting: its folder is kept, with whatever it wrote there.
                EndTemp(log, pid, keep: true);
                var appeared = ProcessInfo.SolidWorksProcesses().Where(p => !before.Contains(p.Pid)).ToList();
                log.Event("start.exitedEarly", new { pid, exitCode = process.ExitCode, appeared });
                throw new SolidWorksStartException(
                    $"SLDWORKS.exe (PID {pid}) exited with code {process.ExitCode} before registering. " +
                    (appeared.Count > 0
                        ? $"Other SolidWorks processes appeared meanwhile ({string.Join(", ", appeared.Select(a => a.Pid))}); the harness did not start them by PID and will not touch them."
                        : "No other SolidWorks process appeared."),
                    []);
            }

            try
            {
                // Bounded: a SolidWorks stuck behind a start-up dialog may never answer a call it has accepted.
                var (attached, problem) = await sta.Run(() => TryConnect(pid, seen)).WaitAsync(limit - clock.Elapsed, ct).ConfigureAwait(false);
                if (attached is { } ok)
                {
                    if (ok.Major != SwInstalls.Major(version))
                    {
                        log.Event("start.wrongVersion", new { pid, revision = ok.Revision, expectedMajor = SwInstalls.Major(version) });
                        await sta.Run(() => Snap.Release(ok.App)).ConfigureAwait(false);
                        // Start's catch abandons the process (through Stop: it registered).
                        throw new SolidWorksStartException($"PID {pid} reports revision {ok.Revision}, not {SwInstalls.Major(version)}.x.", []);
                    }

                    OwnedInstances.Record(OwnedInstances.Read(pid)! with { FrameHwnd = ok.FrameHwnd });
                    var frame = ok.FrameHwnd != 0 ? Win32Windows.Describe(new IntPtr(ok.FrameHwnd)) : null;
                    log.Event("start.ready", new
                    {
                        pid,
                        revision = ok.Revision,
                        seconds = Math.Round(clock.Elapsed.TotalSeconds, 2),
                        frame,
                        foregroundAfter = Win32Windows.Foreground(),
                        tookForeground = Win32Windows.Foreground().Pid == pid,
                        startupPendingSeen = seen.StartupPendingSeen,
                    });
                    return new SwSession(sta, log, pid, version, ok.App, ok.Revision, process, ok.FrameHwnd, gracefulOnly);
                }
                lastProblem = problem;
            }
            catch (COMException ex)
            {
                lastProblem = $"0x{ex.HResult:X8} {ex.Message}";
            }
            catch (TimeoutException)
            {
                lastProblem = "a call into SolidWorks was accepted and never returned";
                break;
            }
            await Task.Delay(500, ct).ConfigureAwait(false);
        }

        var windows = Win32Windows.TopLevelOf(pid, visibleOnly: true);
        log.Event("start.timeout", new { pid, seconds = limit.TotalSeconds, lastProblem, windows, leftRunning = windows.Count > 0 });
        if (windows.Count > 0) leaveRunning();
        throw new SolidWorksStartException(
            $"SolidWorks (PID {pid}) did not become usable within {limit.TotalMinutes:0.#} min ({lastProblem}). " +
            (windows.Count > 0
                ? "It shows: " + string.Join("; ", windows.Select(w => $"\"{w.Title}\" [{w.ClassName}]")) + ". The harness never answers these; please look at that window and close SolidWorks yourself."
                : "It showed no window; the log says how the harness ended it."),
            windows);
    }

    private sealed record Connected(ISldWorks App, string Revision, int Major, long FrameHwnd);

    /// <summary>One attempt, on the STA: the PID's moniker, then RevisionNumber and the frame handle. Returns null
    /// and why while SolidWorks is not ready (no moniker yet, or it rejected the QueryInterface while starting).</summary>
    private static (Connected? Connected, string Problem) TryConnect(int pid, LaunchState seen)
    {
        object? found = RunningObjectTable.TryGet(pid);
        if (found is null) return (null, "moniker not in the Running Object Table yet");
        seen.SawMoniker();
        if (found is not ISldWorks app)
        {
            Snap.Release(found);
            return (null, "the moniker's object did not answer QueryInterface for ISldWorks (still starting?)");
        }
        try
        {
            int comPid = app.GetProcessID();
            if (comPid != pid) throw new InvalidOperationException($"The moniker for PID {pid} answered with PID {comPid}.");
            string revision = app.RevisionNumber();
            int major = int.TryParse(revision.Split('.')[0], out int m) ? m : -1;
            long frame = 0;
            object? f = null;
            try
            {
                f = app.Frame();
                if (f is IFrame fr) frame = fr.GetHWndx64();
            }
            finally { Snap.Release(f); }
            // Not usable before its start-up has completed: a SendMsgToUser2 box raised 7-13 s after a start that
            // had answered RevisionNumber came up hidden, ownerless, and SolidWorks stopped answering for good (first
            // real runs, 2026-11-18). Whether waiting for this is what prevents that is for the next run to show.
            if (!app.StartupProcessCompleted)
            {
                seen.SawStartupPending();
                Snap.Release(app);
                return (null, "SolidWorks says its start-up has not completed (StartupProcessCompleted False)");
            }
            return (new Connected(app, revision, major, frame), "");
        }
        catch
        {
            Snap.Release(app);
            throw;
        }
    }

    /// <summary>CreateProcess with SW_SHOWMINNOACTIVE, no inherited handles, the install folder as working directory.</summary>
    private static (Process Process, long StartTicks) Launch(string exe, string temp)
    {
        var si = new STARTUPINFO
        {
            cb = Marshal.SizeOf<STARTUPINFO>(),
            dwFlags = STARTF_USESHOWWINDOW,
            wShowWindow = SW_SHOWMINNOACTIVE,
        };
        char[] cmd = ("\"" + exe + "\"\0").ToCharArray();
        const uint UnicodeEnvironment = 0x00000400;
        var environment = GCHandle.Alloc(DisposableSolidWorks.EnvironmentWithTemp(temp), GCHandleType.Pinned);
        PROCESS_INFORMATION pi;
        try
        {
            if (!CreateProcess(exe, cmd, IntPtr.Zero, IntPtr.Zero, false, UnicodeEnvironment, environment.AddrOfPinnedObject(),
                    Path.GetDirectoryName(exe), ref si, out pi))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), $"Could not start {exe}.");
        }
        finally { environment.Free(); }
        try
        {
            var process = Process.GetProcessById(pi.dwProcessId);
            _ = process.Handle; // opened now, while pi.hProcess still pins the PID: later checks see this very process
            long ticks = ProcessInfo.StartTimeUtcTicks(process) ?? throw new InvalidOperationException("Cannot read the start time of the process just launched.");
            return (process, ticks);
        }
        finally
        {
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
        }
    }

    // ---- attach ------------------------------------------------------------------------------

    /// <summary>
    /// Attaches to the instance with <paramref name="pid"/> by its moniker, only if the harness started it. Each
    /// phase (moniker found, process id read through COM, revision read) is logged as it completes, so a run that
    /// blocks shows where. A call SolidWorks rejects is retried every 250 ms until <paramref name="timeout"/>.
    /// </summary>
    public static async Task<SwSession> Attach(Sta sta, JsonLog log, int pid, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sta);
        ArgumentNullException.ThrowIfNull(log);
        var owned = OwnedInstances.Require(pid);
        var version = (SwVersion)owned.VersionYear;
        var limit = timeout ?? TimeSpan.FromMinutes(30);
        var clock = Stopwatch.StartNew();
        log.Event("attach.begin", new { pid });

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                var session = await sta.Run(() =>
                {
                    var found = RunningObjectTable.TryGet(pid);
                    if (found is null)
                    {
                        log.Event("attach.noMoniker", new { pid, monikers = RunningObjectTable.SolidWorksMonikers() });
                        throw new InvalidOperationException($"No {RunningObjectTable.MonikerName(pid)} in the Running Object Table.");
                    }
                    log.Event("attach.monikerBound", new { pid, attempt, ms = clock.ElapsedMilliseconds });
                    if (found is not ISldWorks app)
                    {
                        // QueryInterface is a call into SolidWorks too: busy, it can be rejected like any other.
                        Snap.Release(found);
                        throw new QueryInterfaceFailedException();
                    }
                    log.Event("attach.queryInterface", new { pid, ms = clock.ElapsedMilliseconds });
                    try
                    {
                        int comPid = app.GetProcessID();
                        if (comPid != pid) throw new InvalidOperationException($"The moniker for PID {pid} answered with PID {comPid}.");
                        log.Event("attach.processIdRead", new { pid, ms = clock.ElapsedMilliseconds });
                        string revision = app.RevisionNumber();
                        log.Event("attach.done", new { pid, revision, ms = clock.ElapsedMilliseconds });
                        return new SwSession(sta, log, pid, version, app, revision, null, owned.FrameHwnd);
                    }
                    catch
                    {
                        Snap.Release(app);
                        throw;
                    }
                }).ConfigureAwait(false);
                return session;
            }
            catch (Exception ex) when ((ex is QueryInterfaceFailedException || (ex is COMException && ComErrors.IsRejected(ex.HResult)))
                                       && clock.Elapsed < limit)
            {
                log.Event("attach.rejected", new { pid, attempt, hresult = $"0x{ex.HResult:X8}", ms = clock.ElapsedMilliseconds });
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }
    }

    // ---- documents that are not the harness's -----------------------------------------------

    /// <summary>True once the started process has exited (always false for a session that attached).</summary>
    public bool HasExited => _process?.HasExited ?? false;

    /// <summary>The open documents the harness does not own (<see cref="OwnDocuments"/>), or null if they cannot be
    /// known: SolidWorks did not answer within <paramref name="timeout"/>, is gone, or could not say completely which
    /// documents are open (an unreadable <see cref="Snapshot"/>). Callers treat null like foreign documents.</summary>
    public async Task<IReadOnlyList<DocState>?> ReadForeignDocuments(TimeSpan timeout)
    {
        if (_app is null || HasExited) return null;
        try
        {
            var snapshot = await Sta.Run(() => Snap.Of(App)).WaitAsync(timeout).ConfigureAwait(false);
            var foreign = snapshot.Pid == Pid ? OwnDocuments.ForeignOrUnknown(snapshot) : null;
            if (foreign is null)
                _log.Event("session.documentsUnreadable", new { pid = Pid, snapshotPid = snapshot.Pid, snapshot.Errors });
            return foreign;
        }
        catch (Exception ex) when (ex is TimeoutException or COMException or InvalidComObjectException)
        {
            _log.Event("session.documentsUnreadable", new { pid = Pid, error = ex.Message });
            return null;
        }
    }

    /// <summary>
    /// Returns true once no foreign document is open in this instance, false if the process exits meanwhile. Until
    /// then it asks the user, in the terminal, to save and close their documents themselves, or, while SolidWorks
    /// does not answer, to look at it and close it themselves: the harness cannot then see whether their work is in
    /// it, so it touches nothing.
    /// </summary>
    public async Task<bool> WaitUntilNoForeignDocuments(string context)
    {
        var foreign = await ReadForeignDocuments(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        if (foreign is { Count: 0 }) return true;
        if (HasExited) return false;

        _log.Event("session.foreignDocuments", new { pid = Pid, context, foreign, readable = foreign is not null });
        bool exited = false;
        await UserPrompt.WaitUntil(_log, "foreignDocuments",
            () => foreign is null
                ? (SpikeBoxUp()
                    ? $"The SolidWorks the spike started (PID {Pid}) is held by the spike's own message box \"{Dialogs.Marker}\" " +
                      $"({context}), which the spike could not close itself. Please click OK on that box, and only that one."
                    : $"The SolidWorks the spike started (PID {Pid}) is not answering, or would not say which documents are open " +
                      $"({context}), so the spike cannot tell whether a document of yours is open in it, and will not close it. " +
                      "Please look at that window, save anything of yours, then close that SolidWorks yourself " +
                      "(from Task Manager if it does not respond).")
                : $"The SolidWorks the spike started (PID {Pid}) has documents open that the spike did not make ({context}):\n" +
                  string.Join("\n", foreign.Select(d => $"  - {d.Title}  {d.Path}")) + "\n" +
                  "The spike will not close, save or discard them, and will not close that SolidWorks while they are open. " +
                  "Please switch to it, save them if you want to keep them, and close them yourself.",
            async () =>
            {
                if (HasExited)
                {
                    exited = true;
                    return true;
                }
                foreign = await ReadForeignDocuments(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                return foreign is { Count: 0 };
            }).ConfigureAwait(false);
        return !exited;
    }

    // ---- stop / detach -----------------------------------------------------------------------

    /// <summary>
    /// Closes the instance this session started, and nothing else. While a document the harness does not own is
    /// open (or SolidWorks does not answer, so that cannot be ruled out), it closes, saves, exits and kills nothing:
    /// it asks the user and waits (<see cref="WaitUntilNoForeignDocuments"/>). Then it closes the harness's own
    /// documents without saving (<c>QuitDoc</c>) and ends that one idle process, held by handle since launch, by killing
    /// it: never <c>ExitApp</c> first (DESIGN.md §7.3, process cleanup), since a SolidWorks that exits saves its toolbar
    /// layout into the user's profile, and one killed while it saves leaves the layout inconsistent. A process that has
    /// already exited (a crash) is only recorded. A graceful-only session (qualification runs whose evidence is a clean
    /// exit) calls <c>ExitApp</c> from a readable empty inventory and never kills.
    /// </summary>
    public async Task Stop(TimeSpan? exitWait = null)
    {
        if (_process is null)
            throw new InvalidOperationException($"This session attached to PID {Pid}; only the session that started it may stop it.");
        if (_process.HasExited)
        {
            _log.Event("stop.alreadyExited", new { pid = Pid, exitCode = _process.ExitCode });
            await Finish().ConfigureAwait(false);
            return;
        }
        OwnedInstances.Require(Pid);
        _log.Event("stop.begin", new { pid = Pid, gracefulOnly = _gracefulOnly });

        // What is not idle yet (still loading, a dialog, a document that will not close) is waited out, then left running.
        var waited = Stopwatch.StartNew();
        while (!_process.HasExited)
        {
            if (!_gracefulOnly && !await WaitUntilNoForeignDocuments("the spike is closing it").ConfigureAwait(false)) break;

            string outcome;
            try { outcome = await Sta.Run(CloseOwnDocumentsAndExit).WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false); }
            catch (TimeoutException) { outcome = "COM call timed out"; }
            catch (Exception ex) { outcome = $"COM call failed: {ex.Message}"; }
            _log.Event(_gracefulOnly ? "stop.exitApp" : "stop.closedOwn", new { pid = Pid, outcome });
            if (outcome is "foreign" or "unreadable" or "documents still open" or NotIdle)
            {
                if (_gracefulOnly && outcome != NotIdle) break;
                if (waited.Elapsed > _idleWait) await LeaveRunning(outcome).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                continue; // ask again; nothing was closed
            }
            if (!_gracefulOnly && outcome.StartsWith("closed ", StringComparison.Ordinal))
            {
                // Looked at again right before the kill: closing may have raised a question.
                if (!await IsIdle().ConfigureAwait(false)) continue;
                // Idle, with only its own documents closed: ended at once, before it could start saving its layout.
                _log.Event("stop.killedIdle", new { pid = Pid, reason = "a disposable SolidWorks is ended without ExitApp",
                    processorSeconds = _idle.Measured.Processor.TotalSeconds, overSeconds = _idle.Measured.Over.TotalSeconds });
                _endedByStop = true;
                _process.Kill(entireProcessTree: false);
                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                break;
            }

            using (var cts = new CancellationTokenSource(exitWait ?? TimeSpan.FromSeconds(60)))
            {
                try { await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
            // A graceful-only session asked it to exit: it ended because of the run.
            _endedByStop |= _gracefulOnly && _process.HasExited && outcome.StartsWith("ExitApp sent", StringComparison.Ordinal);
            if (_process.HasExited || _gracefulOnly) break;

            var windows = Win32Windows.TopLevelOf(Pid, visibleOnly: true);
            var foreign = await ReadForeignDocuments(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            if (foreign is { Count: 0 } && await IsIdle().ConfigureAwait(false))
            {
                _log.Event("stop.forcedKill", new { pid = Pid, reason = "did not exit after ExitApp; no foreign document open", windows });
                _endedByStop = true;
                _process.Kill(entireProcessTree: false);
                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                break;
            }
            _log.Event("stop.notKilled", new { pid = Pid, reason = foreign is null ? "SolidWorks does not answer" : "foreign documents open, or not idle", windows });
            if (waited.Elapsed > _idleWait) await LeaveRunning("it does not answer, or is not idle").ConfigureAwait(false);
        }
        await Finish().ConfigureAwait(false);
    }

    private const string NotIdle = "not idle";
    private TimeSpan _idleWait = TimeSpan.FromMinutes(10);
    private readonly DisposableSolidWorks.IdleClock _idle = new();
    private bool _endedByStop;

    private sealed record OwnTemp(string Folder, string? Temp, string? Tmp);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, OwnTemp> Temps = new();

    /// <summary>Once that SolidWorks has ended: this process gets its temporary folder back and the run's one is removed.</summary>
    private static void EndTemp(JsonLog log, int pid, bool keep = false)
    {
        DisposableSolidWorks.Unwatch(pid);
        if (!Temps.TryRemove(pid, out var own))
            return;
        System.Environment.SetEnvironmentVariable("TEMP", own.Temp);
        System.Environment.SetEnvironmentVariable("TMP", own.Tmp);
        log.Event("stop.temporaryFiles", new { pid, what = keep
            ? $"{own.Folder} left: another SolidWorks appeared and may be using it, or it ended by itself"
            : DisposableSolidWorks.RemoveTempFolder(own.Folder) });
    }

    /// <summary>On the STA: finished loading, its windows idle, and both without a break for the settling time.</summary>
    private bool IdleOnSta()
    {
        return _idle.Look(_process!, App.StartupProcessCompleted && DisposableSolidWorks.WindowsIdle(_process!));
    }

    private async Task<bool> IsIdle()
    {
        if (_app is null) return false;
        try { return await Sta.Run(IdleOnSta).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or COMException or InvalidComObjectException) { return false; }
    }

    /// <summary>Gives the process up, still running and still recorded as the harness's own, and fails the run naming it.</summary>
    private async Task LeaveRunning(string why)
    {
        _log.Event("stop.leftRunning", new { pid = Pid, why });
        await ReleaseApp().ConfigureAwait(false);
        _process!.Dispose();
        throw new SolidWorksLeftRunningException(Pid, why);
    }

    /// <summary>Whether the spike's own box is up in this instance (Win32 only, so it works while COM is blocked).</summary>
    private bool SpikeBoxUp()
    {
        try { return Dialogs.Find(Pid).Count > 0; }
        catch (Exception ex) when (ex is NotStartedByHarnessException or InvalidOperationException) { return false; }
    }

    /// <summary>On the STA: QuitDoc every document the harness owns, then (graceful-only) ExitApp; or, touching nothing, "foreign" if
    /// a document it does not own is open and "unreadable" if the open documents cannot all be read (unknown counts
    /// as foreign).</summary>
    private string CloseOwnDocumentsAndExit()
    {
        if (_gracefulOnly && _app is null) return "unreadable";
        var app = App;
        if (!IdleOnSta()) return NotIdle;
        var snapshot = Snap.Of(app);
        var foreign = snapshot.Pid == Pid ? OwnDocuments.ForeignOrUnknown(snapshot) : null;
        if (foreign is null)
        {
            _log.Event("stop.documentsUnreadable", new { pid = Pid, snapshotPid = snapshot.Pid, snapshot.Errors });
            return "unreadable";
        }
        if (foreign.Count > 0) return "foreign";
        if (_gracefulOnly && snapshot.Documents.Count > 0) return "documents still open";
        foreach (var doc in snapshot.Documents)
        {
            try { app.QuitDoc(doc.Title); }
            catch (COMException ex) { _log.Event("stop.quitDocFailed", new { doc.Title, hresult = $"0x{ex.HResult:X8}" }); }
        }
        if (!_gracefulOnly)
            return app.GetDocumentCount() == 0 ? $"closed {snapshot.Documents.Count} own documents" : "documents still open";
        app.ExitApp();
        return $"ExitApp sent after closing {snapshot.Documents.Count} own documents";
    }

    private async Task Finish()
    {
        await ReleaseApp().ConfigureAwait(false);
        var process = _process!;
        bool exited = process.HasExited;
        if (exited)
            // One that ended by itself may have crashed: its folder is kept, with whatever it wrote there.
            EndTemp(_log, Pid, keep: !_endedByStop && !_gracefulOnly);
        if (exited || !_gracefulOnly)
        {
            OwnedInstances.Remove(Pid);
            OwnDocuments.ForgetInstance(Pid);
        }
        _log.Event("stop.done", new { pid = Pid, exited, gracefulOnly = _gracefulOnly,
            exitCode = exited ? process.ExitCode : (int?)null });
        process.Dispose();
    }

    /// <summary>Releases this session's pointer; SolidWorks keeps running. For sessions that attached.</summary>
    public Task Detach() => ReleaseApp();

    private async Task ReleaseApp()
    {
        var app = _app;
        _app = null;
        if (app is null) return;
        try { await Sta.Run(() => Snap.Release(app)).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
        catch (TimeoutException) { _log.Event("session.releaseTimedOut", new { pid = Pid }); }
        catch (Exception ex) { _log.Event("session.releaseFailed", new { pid = Pid, error = ex.Message }); }
    }
}

/// <summary>A SolidWorks the harness started that it would not end. Nothing is to be started beside it.</summary>
internal sealed class SolidWorksLeftRunningException(int pid, string why, Exception? inner = null)
    : Exception($"SolidWorks (PID {pid}) is left running: {why}. Close it by hand once it has finished loading; never end it while it starts.", inner);

/// <summary>The ROT object did not answer QueryInterface for ISldWorks: SolidWorks busy, or rejecting the call.</summary>
internal sealed class QueryInterfaceFailedException()
    : Exception("QueryInterface for ISldWorks failed (SolidWorks busy, or rejecting calls).");

/// <summary>HRESULTs the harness reads.</summary>
public static class ComErrors
{
    /// <summary>RPC_E_CALL_REJECTED.</summary>
    public const int CallRejected = unchecked((int)0x80010001);

    /// <summary>RPC_E_SERVERCALL_RETRYLATER.</summary>
    public const int ServerCallRetryLater = unchecked((int)0x8001010A);

    public static bool IsRejected(int hr) => hr is CallRejected or ServerCallRetryLater;

    /// <summary>The server process or its connection is gone.</summary>
    public static bool IsDisconnected(int hr) => unchecked((uint)hr) is 0x80010007u or 0x8001000Au or 0x80010108u
        or 0x80010012u or 0x800706BAu or 0x800706BEu or 0x800706BFu;

    public static string Hex(int hr) => $"0x{hr:X8}";
}
