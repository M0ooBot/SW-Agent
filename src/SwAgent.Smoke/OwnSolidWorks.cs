using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SwAgent.Host.Connection;
using SwAgent.Host.Sta;
using SwAgent.Spikes;

namespace SwAgent.Smoke;

/// <summary>
/// A SolidWorks that Smoke started itself (SPEC/01 §2): launched through WMI without
/// activation (it shows its windows, but does not take the foreground), attached by exactly its
/// own process id's moniker, closed at the end only when nothing but Smoke's own documents is
/// open in it. Smoke never touches any other SolidWorks.
/// </summary>
internal sealed class OwnSolidWorks : IDisposable
{
    private static readonly TimeSpan StartTimeout = DisposableSolidWorks.LoadWait;
    private static readonly TimeSpan IdleWait = TimeSpan.FromMinutes(10);
    private static readonly HashSet<int> Own = [];
    private static readonly HashSet<(int Pid, string Title)> Made = [];
    private readonly Process _process;
    private ISldWorks? _app;

    private OwnSolidWorks(StaRunner sta, Process process, DateTimeOffset started, ISldWorks app, string revision, ForegroundWatch foreground, SolidWorksInstall install)
    {
        Sta = sta;
        _process = process;
        Started = started;
        _app = app;
        Revision = revision;
        Foreground = foreground;
        Install = install;
    }

    /// <summary>The STA thread Smoke's own SolidWorks calls run on.</summary>
    public StaRunner Sta { get; }

    /// <summary>The process id.</summary>
    public int Pid => _process.Id;

    /// <summary>Whether the process has exited.</summary>
    public bool HasExited => _process.HasExited;

    /// <summary>The process start time.</summary>
    public DateTimeOffset Started { get; }

    /// <summary><c>RevisionNumber</c>.</summary>
    public string Revision { get; }

    /// <summary>The verified installation used by this process.</summary>
    public SolidWorksInstall Install { get; }

    /// <summary>Whether this SolidWorks has held the foreground since its launch.</summary>
    public ForegroundWatch Foreground { get; }

    /// <summary>Every SolidWorks process running now (read only; nothing is attached to).</summary>
    public static IReadOnlyList<(int Pid, string? Title)> Running()
    {
        var list = new List<(int, string?)>();
        foreach (var p in Process.GetProcessesByName("SLDWORKS"))
        {
            using (p)
            {
                string? title = null;
                try
                {
                    title = p.MainWindowTitle;
                }
                catch (InvalidOperationException)
                {
                    // exited meanwhile
                }
                list.Add((p.Id, title));
            }
        }
        return list;
    }

    /// <summary>
    /// Starts the selected SolidWorks without activation (<see cref="Launch"/>) and waits until its own moniker answers
    /// and it says its start-up has completed (<c>StartupProcessCompleted</c>): a SolidWorks 2026
    /// asked to do work before that showed a box hidden and stopped answering for good (spike runs,
    /// 2026-11-18). On a failure SolidWorks is left running for the user to look at.
    /// </summary>
    /// <param name="sta">The STA thread for Smoke's own calls.</param>
    /// <param name="install">The verified installation to start.</param>
    /// <param name="say">Progress lines.</param>
    /// <returns>The instance.</returns>
    public static async Task<OwnSolidWorks> StartAsync(StaRunner sta, SolidWorksInstall install, Action<string> say)
    {
        // Nothing is started beside a SolidWorks this process did not start: one an earlier run left, or the user's.
        var others = Running().Where(p => !Own.Contains(p.Pid)).Select(p => p.Pid).ToList();
        if (others.Count > 0)
        {
            var left = others.Where(DisposableSolidWorks.IsMarked).ToList();
            throw new InvalidOperationException(
                $"SolidWorks is already running (PID {string.Join(", ", others)}), "
                + (left.Count > 0 ? "at least one of them left by an earlier run: close it by hand once it has finished loading. " : "possibly yours: no run touches it. ")
                + "Nothing is started beside it.");
        }
        var before = ForegroundWatch.DescribeCurrent();
        var clock = Stopwatch.StartNew();
        DisposableSolidWorks.RefuseWrongVersion(install.Exe, install.Major);
        DisposableSolidWorks.RefuseWhenTempIsFull();
        var process = Launch(install.Exe);
        Own.Add(process.Id);
        DisposableSolidWorks.MarkStarted(process.Id, process.StartTime.ToUniversalTime().Ticks);
        var foreground = new ForegroundWatch(process.Id, clock, before);
        try
        {
            var started = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
            // SPEC/11 §14: a known informational startup message is answered by the bridge's rule; any other one is named
            // when the start times out.
            using var dialogs = new SmokeStartupDialogs(process.Id, started, say);
            say($"started SolidWorks {install.Year}, PID {process.Id}, from {install.Exe}; waiting for it to register");
            var (app, revision) = await AttachAsync(sta, process, clock, install.Major, dialogs).ConfigureAwait(false);
            say($"SolidWorks {revision} answered after {clock.Elapsed.TotalSeconds:0} s; waiting for its start-up to complete");
            try
            {
                await WaitForStartupAsync(sta, app, process, clock, dialogs).ConfigureAwait(false);
            }
            catch
            {
                await sta.RunAsync(() => Marshal.FinalReleaseComObject(app)).ConfigureAwait(false);
                throw;
            }
            say($"SolidWorks start-up completed after {clock.Elapsed.TotalSeconds:0} s");
            return new OwnSolidWorks(sta, process, started, app, revision, foreground, install);
        }
        catch
        {
            foreground.Dispose();
            process.Dispose();
            throw;
        }
    }

    private static async Task<(ISldWorks App, string Revision)> AttachAsync(StaRunner sta, Process process, Stopwatch clock, int major, SmokeStartupDialogs dialogs)
    {
        string problem = "not registered yet";
        while (clock.Elapsed < StartTimeout)
        {
            dialogs.Look();
            if (process.HasExited)
                throw new InvalidOperationException($"SolidWorks (PID {process.Id}) exited with code {process.ExitCode} while starting.");
            var attached = await sta.RunAsync(() => TryAttach(process.Id)).ConfigureAwait(false);
            if (attached.App is { } app)
            {
                if (InstanceRanking.ParseRevision(attached.Revision) is not [var reportedMajor, ..] || reportedMajor != major)
                {
                    await sta.RunAsync(() => Marshal.FinalReleaseComObject(app)).ConfigureAwait(false);
                    throw new InvalidOperationException($"PID {process.Id} reports revision {attached.Revision}; expected {major}.x.");
                }
                return (app, attached.Revision!);
            }
            problem = attached.Problem;
            await Task.Delay(500).ConfigureAwait(false);
        }
        throw new TimeoutException($"SolidWorks (PID {process.Id}) did not answer within {StartTimeout.TotalMinutes:0} min ({dialogs.Waiting ?? problem}). It is left running for you to look at and close.");
    }

    private static async Task WaitForStartupAsync(StaRunner sta, ISldWorks app, Process process, Stopwatch clock, SmokeStartupDialogs dialogs)
    {
        string problem = "StartupProcessCompleted is false";
        while (clock.Elapsed < StartTimeout)
        {
            // A second SolidWorks 2026 on the machine says, once, that it cannot create its journal file and waits for OK
            // before its start-up completes; SolidWorks 2026 may first say its toolbar layout is inconsistent. Both are
            // known informational messages (KnownDialogs), answered by the bridge's rule; any other dialog is left alone.
            dialogs.Look();
            if (process.HasExited)
                throw new InvalidOperationException($"SolidWorks (PID {process.Id}) exited with code {process.ExitCode} while starting.");
            var (completed, why) = await sta.RunAsync(() =>
            {
                try
                {
                    return (app.StartupProcessCompleted, "StartupProcessCompleted is false");
                }
                catch (COMException ex)
                {
                    return (false, $"it rejected StartupProcessCompleted ({ComErrors.Hex(ex.HResult)})");
                }
            }).ConfigureAwait(false);
            if (completed)
                return;
            problem = why;
            await Task.Delay(500).ConfigureAwait(false);
        }
        throw new TimeoutException($"SolidWorks (PID {process.Id}) did not complete its start-up within {StartTimeout.TotalMinutes:0} min ({dialogs.Waiting ?? problem}). It is left running for you to look at and close.");
    }

    /// <summary>Runs <paramref name="work"/> on the STA thread with this instance's application object.</summary>
    public Task<T> RunAsync<T>(Func<ISldWorks, T> work) =>
        Sta.RunAsync(() => work(_app ?? throw new ObjectDisposedException(nameof(OwnSolidWorks))));

    /// <summary>Records an untitled document Smoke itself made, so that it is told from one a person made.</summary>
    public static void Claim(int pid, string title) => Made.Add((pid, title));

    /// <summary>
    /// Closes the instance: once it has been idle for the settling time, and only Smoke's own documents are open (saved ones
    /// by <paramref name="isOwn"/>, untitled ones by <see cref="Claim"/>), closes them without saving and ends the idle
    /// process. Never <c>ExitApp</c> (DESIGN.md §7.3, process cleanup): a SolidWorks that exits saves its toolbar layout into
    /// the user's profile, and one killed while it saves leaves the layout inconsistent (the toolbar message at every later
    /// start), so a disposable SolidWorks is ended by killing it while idle, before it starts to save anything. One that
    /// holds another document, or does not become idle, is left running and the run fails naming it.
    /// </summary>
    public async Task StopAsync(Func<string, bool> isOwn, Action<string> say)
    {
        var waited = Stopwatch.StartNew();
        var clock = new DisposableSolidWorks.IdleClock();
        while (true)
        {
            bool idle = await RunAsync(IsIdle).ConfigureAwait(false);
            if (clock.Look(_process, idle))
            {
                var foreign = await RunAsync(app =>
                {
                    var titles = Documents(app);
                    var others = titles.Where(d => d.Path.Length == 0 ? !Made.Contains((Pid, d.Title)) : !isOwn(d.Path)).Select(d => d.Title).ToList();
                    if (others.Count > 0)
                        return others;
                    foreach (var d in titles)
                        app.QuitDoc(d.Title);
                    return others;
                }).ConfigureAwait(false);
                if (foreign.Count > 0)
                    throw LeftRunning($"it has documents open that Smoke did not make ({string.Join(", ", foreign)})");
                // Looked at again right before the kill: closing may have raised a question.
                if (await RunAsync(app => IsIdle(app) && Documents(app).Count == 0).ConfigureAwait(false))
                    break;
                clock = new DisposableSolidWorks.IdleClock();
            }
            if (waited.Elapsed > IdleWait)
                throw LeftRunning("it is not idle");
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }

        await Sta.RunAsync(ReleaseApp).ConfigureAwait(false);
        _process.Kill(entireProcessTree: false);
        await _process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        say($"SolidWorks PID {Pid} ended (idle, its own documents closed without saving; no ExitApp); idle for {clock.Measured.Over.TotalSeconds:0} s with {clock.Measured.Processor.TotalSeconds:0.00} s of processor time; {DisposableSolidWorks.Ended(Pid, endedByRun: true)}");
    }

    private bool IsIdle(ISldWorks app)
    {
        try
        {
            return app.StartupProcessCompleted && DisposableSolidWorks.WindowsIdle(_process);
        }
        catch (COMException)
        {
            return false;
        }
    }

    private InvalidOperationException LeftRunning(string why) =>
        new($"SolidWorks PID {Pid} is left running: {why}. Close it by hand once it has finished loading.");

    /// <summary>The open documents' paths and titles (every wrapper released).</summary>
    public static IReadOnlyList<(string Path, string Title)> Documents(ISldWorks app)
    {
        var list = new List<(string, string)>();
        var raw = app.GetDocuments();
        object?[] items = raw switch
        {
            null => [],
            object?[] many => many,
            _ => [raw],
        };
        foreach (var item in items)
        {
            if (item is ModelDoc2 doc)
                list.Add((doc.GetPathName() ?? string.Empty, doc.GetTitle() ?? string.Empty));
            if (item is not null && Marshal.IsComObject(item))
                Marshal.ReleaseComObject(item);
        }
        return list;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        try
        {
            Sta.RunAsync(ReleaseApp).Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
            // the STA thread already stopped
        }
        Foreground.Dispose();
        _process.Dispose();
    }

    private void ReleaseApp()
    {
        if (_app is not null && Marshal.IsComObject(_app))
            Marshal.FinalReleaseComObject(_app);
        _app = null;
    }

    private static (ISldWorks? App, string? Revision, string Problem) TryAttach(int pid)
    {
        object? bound;
        try
        {
            bound = RunningObjectTable.TryBind(pid);
        }
        catch (COMException ex)
        {
            return (null, null, $"the Running Object Table could not be read ({ComErrors.Hex(ex.HResult)})");
        }
        if (bound is null)
            return (null, null, "its moniker is not in the Running Object Table yet");
        if (bound is not ISldWorks app)
        {
            Marshal.ReleaseComObject(bound);
            return (null, null, "its object does not answer for ISldWorks yet");
        }
        try
        {
            if (app.GetProcessID() != pid)
                throw new InvalidOperationException($"The moniker for PID {pid} answered as another process.");
            return (app, app.RevisionNumber(), string.Empty);
        }
        catch (COMException ex)
        {
            Marshal.FinalReleaseComObject(app);
            return (null, null, $"it rejected a call while starting ({ComErrors.Hex(ex.HResult)})");
        }
    }

    /// <summary>
    /// Starts SolidWorks through WMI (<c>Win32_Process.Create</c>), asked to show minimised and not
    /// activated (<c>SW_SHOWMINNOACTIVE</c>; SolidWorks shows its windows normally all the same, but
    /// behind the user's), the install folder as working directory. Not as Smoke's own
    /// child: a process started from the foreground process's chain may take the foreground, and
    /// SolidWorks started that way held it for most of each run (Smoke runs, 2026-11-18); started by
    /// WMI's host it has no such right. It runs as the same user in the same session, so its moniker
    /// is in the Running Object Table Smoke and the worker read. The process id WMI returns is
    /// opened at once and checked to be a SLDWORKS process started after the request whose parent is
    /// WMI's host (<see cref="WmiParentProblem"/>), so a reused id is never taken for it.
    /// </summary>
    private static Process Launch(string exe)
    {
        var asked = DateTime.Now; // Process.StartTime is local time
        uint code;
        int pid;
        using (var startupClass = new ManagementClass("Win32_ProcessStartup"))
        using (var startup = startupClass.CreateInstance())
        using (var processes = new ManagementClass("Win32_Process"))
        using (var input = processes.GetMethodParameters("Create"))
        {
            startup["ShowWindow"] = SwShowMinNoActive;
            input["CommandLine"] = "\"" + exe + "\"";
            input["CurrentDirectory"] = Path.GetDirectoryName(exe);
            input["ProcessStartupInformation"] = startup;
            using var output = processes.InvokeMethod("Create", input, null);
            code = Convert.ToUInt32(output["ReturnValue"], CultureInfo.InvariantCulture);
            pid = code == 0 ? (int)Convert.ToUInt32(output["ProcessId"], CultureInfo.InvariantCulture) : 0;
        }
        if (code != 0)
            throw new InvalidOperationException($"WMI could not start {exe}: Win32_Process.Create returned {code}.");

        Process process;
        try
        {
            process = Process.GetProcessById(pid);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException($"SolidWorks (PID {pid}) exited as soon as it started.", ex);
        }
        try
        {
            _ = process.Handle; // held from here on, so the id cannot be reused while Smoke runs
            if (!string.Equals(process.ProcessName, "SLDWORKS", StringComparison.OrdinalIgnoreCase) || process.StartTime < asked.AddSeconds(-1))
                throw new InvalidOperationException($"PID {pid} is {process.ProcessName}, started {process.StartTime:O}: not the SolidWorks Smoke asked WMI to start at {asked:O}.");
            if (WmiParentProblem(pid, process.StartTime) is { } problem)
                throw new InvalidOperationException($"PID {pid} is not the SolidWorks Smoke asked WMI to start: {problem}. It is left alone.");
            return process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Why <paramref name="pid"/> is not a process WMI's host started, or null when it is: its
    /// parent must be a <c>WmiPrvSE</c> process that started before it (a parent id reused since
    /// would have started later). A parent whose start time cannot be read (WMI's host runs as a
    /// service account) is judged by its name.
    /// </summary>
    private static string? WmiParentProblem(int pid, DateTime started)
    {
        uint? parentId = null;
        using (var searcher = new ManagementObjectSearcher(string.Create(CultureInfo.InvariantCulture, $"SELECT ParentProcessId FROM Win32_Process WHERE ProcessId = {pid}")))
        using (var found = searcher.Get())
        {
            foreach (var item in found)
            {
                using (item)
                    parentId ??= Convert.ToUInt32(item["ParentProcessId"], CultureInfo.InvariantCulture);
            }
        }
        if (parentId is not { } parent)
            return "WMI does not know its parent process";
        Process parentProcess;
        try
        {
            parentProcess = Process.GetProcessById((int)parent);
        }
        catch (ArgumentException)
        {
            return $"its parent, PID {parent}, has exited";
        }
        using (parentProcess)
        {
            if (!string.Equals(parentProcess.ProcessName, "WmiPrvSE", StringComparison.OrdinalIgnoreCase))
                return $"its parent is {parentProcess.ProcessName} (PID {parent}), not WMI's host WmiPrvSE";
            try
            {
                if (parentProcess.StartTime > started)
                    return $"its parent PID {parent} started after it, so that id was reused";
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // a service account's process: its name is what can be checked
            }
        }
        return null;
    }

    private const ushort SwShowMinNoActive = 7;
}
