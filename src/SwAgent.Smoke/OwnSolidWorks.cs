using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SwAgent.Host.Connection;
using SwAgent.Host.Sta;

namespace SwAgent.Smoke;

/// <summary>
/// A SolidWorks 2026 that Smoke started itself (SPEC/01 §2): launched through WMI without
/// activation (it shows its windows, but does not take the foreground), attached by exactly its
/// own process id's moniker, closed at the end only when nothing but Smoke's own documents is
/// open in it. Smoke never touches any other SolidWorks.
/// </summary>
internal sealed class OwnSolidWorks : IDisposable
{
    /// <summary>SolidWorks 2026 on the development machine (SPEC/01 §1).</summary>
    public const string Exe = @"C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (3)\SLDWORKS.exe";

    /// <summary>The major of <c>RevisionNumber</c> for 2026.</summary>
    public const int Major = 34;

    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(3);
    private readonly Process _process;
    private ISldWorks? _app;

    private OwnSolidWorks(StaRunner sta, Process process, DateTimeOffset started, ISldWorks app, string revision, ForegroundWatch foreground)
    {
        Sta = sta;
        _process = process;
        Started = started;
        _app = app;
        Revision = revision;
        Foreground = foreground;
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
    /// Starts SolidWorks 2026 without activation (<see cref="Launch"/>) and waits until its own moniker answers
    /// and it says its start-up has completed (<c>StartupProcessCompleted</c>): a SolidWorks 2026
    /// asked to do work before that showed a box hidden and stopped answering for good (spike runs,
    /// 2026-11-18). On a failure SolidWorks is left running for the user to look at.
    /// </summary>
    /// <param name="sta">The STA thread for Smoke's own calls.</param>
    /// <param name="say">Progress lines.</param>
    /// <returns>The instance.</returns>
    public static async Task<OwnSolidWorks> StartAsync(StaRunner sta, Action<string> say)
    {
        if (!File.Exists(Exe))
            throw new FileNotFoundException("SolidWorks 2026 is not installed where SPEC/01 §1 says.", Exe);
        var before = ForegroundWatch.DescribeCurrent();
        var clock = Stopwatch.StartNew();
        var process = Launch();
        var foreground = new ForegroundWatch(process.Id, clock, before);
        try
        {
            var started = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
            say($"started SolidWorks 2026, PID {process.Id}; waiting for it to register");
            var (app, revision) = await AttachAsync(sta, process, clock).ConfigureAwait(false);
            say($"SolidWorks {revision} answered after {clock.Elapsed.TotalSeconds:0} s; waiting for its start-up to complete");
            try
            {
                await WaitForStartupAsync(sta, app, process, clock, say).ConfigureAwait(false);
            }
            catch
            {
                await sta.RunAsync(() => Marshal.FinalReleaseComObject(app)).ConfigureAwait(false);
                throw;
            }
            say($"SolidWorks start-up completed after {clock.Elapsed.TotalSeconds:0} s");
            return new OwnSolidWorks(sta, process, started, app, revision, foreground);
        }
        catch
        {
            foreground.Dispose();
            process.Dispose();
            throw;
        }
    }

    private static async Task<(ISldWorks App, string Revision)> AttachAsync(StaRunner sta, Process process, Stopwatch clock)
    {
        string problem = "not registered yet";
        while (clock.Elapsed < StartTimeout)
        {
            if (process.HasExited)
                throw new InvalidOperationException($"SolidWorks (PID {process.Id}) exited with code {process.ExitCode} while starting.");
            var attached = await sta.RunAsync(() => TryAttach(process.Id)).ConfigureAwait(false);
            if (attached.App is { } app)
            {
                if (InstanceRanking.ParseRevision(attached.Revision) is not [Major, ..])
                {
                    await sta.RunAsync(() => Marshal.FinalReleaseComObject(app)).ConfigureAwait(false);
                    throw new InvalidOperationException($"PID {process.Id} reports revision {attached.Revision}, not {Major}.x.");
                }
                return (app, attached.Revision!);
            }
            problem = attached.Problem;
            await Task.Delay(500).ConfigureAwait(false);
        }
        throw new TimeoutException($"SolidWorks (PID {process.Id}) did not answer within {StartTimeout.TotalMinutes:0} min ({problem}). It is left running for you to look at and close.");
    }

    private static async Task WaitForStartupAsync(StaRunner sta, ISldWorks app, Process process, Stopwatch clock, Action<string> say)
    {
        string problem = "StartupProcessCompleted is false";
        while (clock.Elapsed < StartTimeout)
        {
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
            // A second SolidWorks 2026 on the machine says, once, that it cannot create its journal file (the first
            // instance holds it) and waits for OK before its start-up completes. Only in an instance Smoke started, only
            // that box, read and answered by Win32 (SmokeDialogs).
            if (SmokeDialogs.FindSecondSessionJournalBox(process.Id) is var box and not 0)
            {
                say($"SolidWorks PID {process.Id} shows its second-session box (\"{SmokeDialogs.SecondSessionJournalBox} … Another session of SOLIDWORKS may already be running\"); Smoke answers OK, as it started this instance");
                if (!await SmokeDialogs.PressButtonAsync(box, "OK", TimeSpan.FromSeconds(10)).ConfigureAwait(false))
                    throw new InvalidOperationException($"SolidWorks (PID {process.Id}) kept its second-session journal box up after OK. It is left running for you to look at and close.");
                continue;
            }
            await Task.Delay(500).ConfigureAwait(false);
        }
        throw new TimeoutException($"SolidWorks (PID {process.Id}) did not complete its start-up within {StartTimeout.TotalMinutes:0} min ({problem}). It is left running for you to look at and close.");
    }

    /// <summary>Runs <paramref name="work"/> on the STA thread with this instance's application object.</summary>
    public Task<T> RunAsync<T>(Func<ISldWorks, T> work) =>
        Sta.RunAsync(() => work(_app ?? throw new ObjectDisposedException(nameof(OwnSolidWorks))));

    /// <summary>
    /// Closes the instance: if only <paramref name="isOwn"/> documents are open, closes them without
    /// saving and exits SolidWorks; otherwise leaves it running and says so. Waits a minute for it
    /// to exit, then ends the process only if it still shows nothing but Smoke's own documents.
    /// </summary>
    public async Task StopAsync(Func<string, bool> isOwn, Action<string> say)
    {
        var foreign = await RunAsync(app =>
        {
            var titles = Documents(app);
            var others = titles.Where(d => !isOwn(d.Path)).Select(d => d.Title).ToList();
            if (others.Count > 0)
                return others;
            foreach (var d in titles)
                app.QuitDoc(d.Title);
            app.ExitApp();
            return others;
        }).ConfigureAwait(false);

        if (foreign.Count > 0)
        {
            say($"SolidWorks PID {Pid} has documents open that Smoke did not make ({string.Join(", ", foreign)}); it is left running. Please save them and close it yourself.");
            return;
        }

        await Sta.RunAsync(ReleaseApp).ConfigureAwait(false);
        using var wait = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        try
        {
            await _process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
            say($"SolidWorks PID {Pid} exited");
        }
        catch (OperationCanceledException)
        {
            say($"SolidWorks PID {Pid} did not exit within a minute after ExitApp with only Smoke's documents open; ending it.");
            _process.Kill(entireProcessTree: false);
            await _process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        }
    }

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
    private static Process Launch()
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
            input["CommandLine"] = "\"" + Exe + "\"";
            input["CurrentDirectory"] = Path.GetDirectoryName(Exe);
            input["ProcessStartupInformation"] = startup;
            using var output = processes.InvokeMethod("Create", input, null);
            code = Convert.ToUInt32(output["ReturnValue"], CultureInfo.InvariantCulture);
            pid = code == 0 ? (int)Convert.ToUInt32(output["ProcessId"], CultureInfo.InvariantCulture) : 0;
        }
        if (code != 0)
            throw new InvalidOperationException($"WMI could not start {Exe}: Win32_Process.Create returned {code}.");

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
