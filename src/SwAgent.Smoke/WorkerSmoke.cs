using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Host.Sta;
using SwAgent.Win32.Windows;

namespace SwAgent.Smoke;

/// <summary>
/// What the smoke run sees of its SolidWorks between jobs (DESIGN.md §8.2's read stamp): the open
/// documents, the visibility defaults, and the active document.
/// </summary>
/// <param name="Documents">The open documents' paths (titles for unsaved ones), sorted.</param>
/// <param name="Visible">DocumentVisible for part, assembly and drawing.</param>
/// <param name="Active">The active document's path (its title when unsaved), or empty when none.</param>
internal sealed record SessionSnapshot(IReadOnlyList<string> Documents, IReadOnlyList<bool> Visible, string Active)
{
    public static SessionSnapshot Of(ISldWorks app) => new(
        [.. OwnSolidWorks.Documents(app).Select(d => d.Path.Length > 0 ? d.Path : d.Title).Order(StringComparer.OrdinalIgnoreCase)],
        [app.GetDocumentVisible(1), app.GetDocumentVisible(2), app.GetDocumentVisible(3)],
        ActiveOf(app));

    public bool SameAs(SessionSnapshot other) =>
        Documents.SequenceEqual(other.Documents, StringComparer.OrdinalIgnoreCase)
        && Visible.SequenceEqual(other.Visible)
        && string.Equals(Active, other.Active, StringComparison.OrdinalIgnoreCase);

    public override string ToString() =>
        $"[{string.Join(", ", Documents.Select(Path.GetFileName))}] visible={string.Join("/", Visible)} active={(Active.Length > 0 ? Path.GetFileName(Active) : "none")}";

    private static string ActiveOf(ISldWorks app)
    {
        var active = app.ActiveDoc;
        try
        {
            return active is ModelDoc2 doc ? (doc.GetPathName() is { Length: > 0 } path ? path : doc.GetTitle() ?? string.Empty) : string.Empty;
        }
        finally
        {
            if (active is not null && Marshal.IsComObject(active))
                Marshal.ReleaseComObject(active);
        }
    }
}

/// <summary>
/// <c>SwAgent.Smoke worker</c>: the worker (build step 3) against a SolidWorks Smoke starts
/// itself (SPEC/01 §2, §13): attach by <c>--sw-pid</c>, the read tools on closed and open
/// documents, a read of a closed file leaving no hidden document and DocumentVisible as it was
/// (§14 item 4), the journal empty after each job, WSL path forms, the status message, the worker's
/// Phase B parts (the instances report, the heartbeat behind a dialog, a test job; SPEC/02 §4.2,
/// §9.1, §7.3), shutdown.
/// Never run without the user's consent: it shows SolidWorks windows.
/// </summary>
internal static class WorkerSmoke
{
    /// <summary>The worker's test instance name (its data root, logs and journal).</summary>
    internal const string Instance = "smoke";

    /// <summary>What the worker assumes about SolidWorks that this run does not exercise yet; each needs a real run.</summary>
    private static readonly string[] NotYetChecked =
    [
        "a target opened hidden by OpenDoc6 and then loaded by an assembly the user opens during the read: does it close when that assembly closes?",
        "a document opened while DocumentVisible is off reports IModelDoc2.Visible == false",
        "View.ReferencedDocument gives a drawing's views' models (the 'held by a visible document' rule)",
        "a DocumentVisible restore that fails, and is set back by the next read",
        "a kill while OpenDoc6 itself runs, so the recovering worker's bind waits for the dead call (the fixture opens in well under a second)",
        "how often in-context documents are left open by the close rules (reads failing with documents left open)",
    ];
    /// <summary>How long one job may take before the run calls it a failure.</summary>
    internal static readonly TimeSpan JobTimeout = TimeSpan.FromMinutes(5);

    /// <summary><c>SwAgent.Smoke worker</c>.</summary>
    public static Task<int> RunAsync(SmokeOptions options) => RunAsync(options, RunChecksAsync, NotYetChecked);

    /// <summary>
    /// The harness every command that needs SolidWorks shares: the user's consent, Smoke's own
    /// SolidWorks, fresh fixtures, the command's checks,
    /// and the pass/fail table; SolidWorks is closed whatever happens.
    /// </summary>
    /// <param name="options">The command line.</param>
    /// <param name="run">The command's checks.</param>
    /// <param name="notYetChecked">What the command assumes but does not exercise yet, listed after the table.</param>
    /// <returns>The exit code.</returns>
    internal static async Task<int> RunAsync(SmokeOptions options, Func<OwnSolidWorks, SmokeFixtureSet, string, Checks, Task> run, IReadOnlyList<string> notYetChecked)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(run);
        if (Prepare(options, $"""
            SwAgent.Smoke {options.Command}
              Starts SolidWorks {options.SolidWorksYear} through WMI, so it does not take the keyboard focus: its splash, main
              window and welcome screen do appear on screen, behind the window you are working in.
              Builds a part and an assembly in a new folder under %TEMP%\SwAgentSmoke, runs the worker
              (SwAgent.Host) against that SolidWorks only, then closes it. About 1-2 minutes.
              It never attaches to, closes or changes any other SolidWorks.
              Please do not open SolidWorks files while it runs.
            """) is { } refused)
            return refused;
        if (WorkerExe(options) is not { } workerExe)
            return 2;
        if (FindInstall(options) is not { } install)
            return 1;

        var checks = new Checks();
        await RunSuiteAsync(run, workerExe, install, checks).ConfigureAwait(false);
        checks.Print();
        Console.WriteLine();
        Console.WriteLine("Not checked by this run yet (later Smoke steps, or by hand on Smoke's own SolidWorks):");
        foreach (var open in notYetChecked)
            Console.WriteLine("  - " + open);
        Console.WriteLine($"Worker log: {DataRoot.ForCurrentUser(Instance).LogsDir}");
        return checks.AllPassed ? 0 : 1;
    }

    /// <summary>
    /// What every command that starts SolidWorks asks first: the user's consent (unless <c>--yes</c>), and, when a
    /// SolidWorks Smoke did not start is running, whether to run beside it (never touched; unless
    /// <c>--run-beside-existing-solidworks</c>).
    /// </summary>
    /// <param name="options">The command line.</param>
    /// <param name="intro">What the run does, shown first.</param>
    /// <returns>Null to go on; else the exit code.</returns>
    internal static int? Prepare(SmokeOptions options, string intro)
    {
        ArgumentNullException.ThrowIfNull(options);
        Console.WriteLine(intro);
        if (!options.Yes && !Confirm("Go on? [y/N] "))
            return 130;
        var others = OwnSolidWorks.Running();
        if (others.Count > 0)
        {
            Console.WriteLine("SolidWorks is already running: " + string.Join(", ", others.Select(o => $"PID {o.Pid} \"{o.Title}\"")));
            Console.WriteLine("Smoke will not touch it: every worker Smoke runs is limited to Smoke's own instances (--sw-pid or the Debug allow list).");
            if (!options.RunBesideExisting && !Confirm("Run beside it? [y/N] "))
                return 3;
        }
        return null;
    }

    /// <summary>The worker executable Smoke drives directly, or null (said why) when it is missing.</summary>
    /// <param name="options">The command line.</param>
    /// <returns>Its path.</returns>
    internal static string? WorkerExe(SmokeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var workerExe = options.WorkerPath ?? Path.Combine(AppContext.BaseDirectory, "SwAgent.Host.exe");
        if (File.Exists(workerExe))
            return workerExe;
        Console.Error.WriteLine($"The worker is not at {workerExe}; pass --worker <path to SwAgent.Host.exe>.");
        return null;
    }

    internal static SolidWorksInstall? FindInstall(SmokeOptions options)
    {
        try
        {
            return SolidWorksInstall.Find(options.SolidWorksYear);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Cannot start SolidWorks {options.SolidWorksYear}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// One suite of checks against a SolidWorks Smoke starts for it: fresh fixtures, the checks, and
    /// SolidWorks closed whatever happens. A failure to start is a failed check, not a crash.
    /// </summary>
    /// <param name="run">The checks.</param>
    /// <param name="workerExe">The worker Smoke drives directly.</param>
    /// <param name="install">The verified SolidWorks installation to start.</param>
    /// <param name="checks">Where the rows go.</param>
    /// <returns>A task that ends when SolidWorks is closed.</returns>
    internal static async Task RunSuiteAsync(Func<OwnSolidWorks, SmokeFixtureSet, string, Checks, Task> run, string workerExe, SolidWorksInstall install, Checks checks)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(checks);
        using var sta = new StaRunner("SwAgent.Smoke STA", new ComMessageFilter());
        OwnSolidWorks sw;
        try
        {
            sw = await OwnSolidWorks.StartAsync(sta, install, Say).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A smoke run reports what broke instead of crashing.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            checks.Fail($"SolidWorks {install.Year} started for this suite", $"{ex.GetType().Name}: {ex.Message}");
            return;
        }
        using (sw)
        {
            var folder = NewFixtureFolder();
            try
            {
                var fixtures = await sw.RunAsync(app => SmokeFixtures.Create(app, folder, install)).ConfigureAwait(false);
                Say($"fixtures in {folder}");
                await run(sw, fixtures, workerExe, checks).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // A smoke run reports what broke instead of crashing.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                checks.Fail("run", $"{ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                await sw.StopAsync(path => path.Length == 0 || path.StartsWith(folder, StringComparison.OrdinalIgnoreCase), Say).ConfigureAwait(false);
            }
            checks.Note("SolidWorks and the foreground (SPEC/01 §2: started without activation)", sw.Foreground.Describe());
        }
    }

    /// <summary>A new, not yet created folder for a run's fixtures under %TEMP%\SwAgentSmoke.</summary>
    /// <returns>Its path.</returns>
    internal static string NewFixtureFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), "SwAgentSmoke");
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var folder = Path.Combine(root, stamp);
        for (var n = 2; Directory.Exists(folder); n++)
            folder = Path.Combine(root, $"{stamp}-{n}");
        return folder;
    }

    internal static async Task RunChecksAsync(OwnSolidWorks sw, SmokeFixtureSet fixtures, string workerExe, Checks checks)
    {
        var journal = new JournalStore(DataRoot.ForCurrentUser(Instance).JournalPath(SlotId.User));
        var baseline = await sw.RunAsync(SessionSnapshot.Of).ConfigureAwait(false);
        Say($"baseline: {baseline}");

        await using var worker = await WorkerDriver.StartAsync(workerExe, sw.Pid, Instance).ConfigureAwait(false);
        var ready = await worker.ReadyAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
        checks.Check("ready: attached to Smoke's own SolidWorks",
            ready.State == ConnectionState.Attached && worker.LastState?.SwPid == sw.Pid && worker.LastState?.SwStart == sw.Started,
            $"state {ready.State}, pid {worker.LastState?.SwPid}, start {worker.LastState?.SwStart:O}, revision {worker.LastState?.Revision}");

        async Task<JsonElement?> Tool(string name, string tool, object payload, CallerInfo? caller = null, ErrorCode? expectError = null)
        {
            var (result, phases) = await worker.RunToolAsync(tool, payload, caller ?? CallerInfo.Windows, JobTimeout).ConfigureAwait(false);
            if (expectError is { } code)
            {
                checks.Check(name, !result.Ok && result.Error!.Code == code, result.Ok ? "succeeded" : $"{result.Error!.Code.ToWire()}: {result.Error.Message}");
                return null;
            }
            var detail = result.Ok
                ? $"{result.Value!.Value.GetProperty("summary").GetString()} (phases {string.Join(",", phases)}, {result.Timing.TotalMs} ms)"
                : $"{result.Error!.Code.ToWire()}: {result.Error.Message}";
            checks.Check(name, result.Ok, detail);
            return result.Ok ? result.Value : null;
        }

        async Task SessionUnchanged(string after)
        {
            var now = await sw.RunAsync(SessionSnapshot.Of).ConfigureAwait(false);
            checks.Check($"{after}: no hidden document left, DocumentVisible and the active document as before", now.SameAs(baseline), $"before {baseline}; after {now}");
            var entries = journal.Load()?.EntriesFor(sw.Pid, sw.Started) ?? [];
            checks.Check($"{after}: journal empty", entries.Count == 0, $"{entries.Count} entries");
        }

        var partTree = await Tool("sw_feature_tree on the closed part", "sw_feature_tree", new { file = fixtures.Part }).ConfigureAwait(false);
        if (partTree is { } tree)
        {
            var types = tree.GetProperty("rows").EnumerateArray().Select(r => r[1].GetString()).ToList();
            checks.Check("the part's tree has its two extrusions and its cut, by type", SmokeFixtures.HasPartFeatureTypes(types), string.Join(", ", types));
        }
        await SessionUnchanged("after the closed part").ConfigureAwait(false);

        var filtered = await Tool("sw_feature_tree with a filter", "sw_feature_tree", new { file = fixtures.Part, filter = "cut" }).ConfigureAwait(false);
        if (filtered is { } f)
        {
            var rows = f.GetProperty("rows").EnumerateArray().ToList();
            checks.Check("the filter keeps only matching rows", rows.Count > 0 && rows.TrueForAll(r => (r[0].GetString() + r[1].GetString()).Contains("cut", StringComparison.OrdinalIgnoreCase)), $"{rows.Count} rows");
        }

        await Tool("sw_feature_tree on the closed assembly", "sw_feature_tree", new { file = fixtures.Assembly }).ConfigureAwait(false);
        await SessionUnchanged("after the closed assembly (its part included)").ConfigureAwait(false);

        var references = await Tool("sw_references of the assembly", "sw_references", new { file = fixtures.Assembly }).ConfigureAwait(false);
        if (references is { } refs)
        {
            var rows = refs.GetProperty("rows").EnumerateArray().ToList();
            checks.Check("the assembly references the part, which exists",
                rows.Exists(r => string.Equals(r[0].GetString(), fixtures.Part, StringComparison.OrdinalIgnoreCase) && r[2].GetBoolean()),
                string.Join("; ", rows.Select(r => r.GetRawText())));
        }
        await SessionUnchanged("after sw_references").ConfigureAwait(false);

        var wslPart = WslForm(fixtures.Part);
        var wslRefs = await Tool("a WSL caller's /mnt path", "sw_references", new { file = WslForm(fixtures.Assembly) }, CallerInfo.Wsl("Ubuntu")).ConfigureAwait(false);
        if (wslRefs is { } w)
        {
            var paths = w.GetProperty("rows").EnumerateArray().Select(r => r[0].GetString()).ToList();
            checks.Check("paths come back in the WSL caller's style", paths.Contains(wslPart, StringComparer.Ordinal), string.Join(", ", paths));
        }

        // SPEC/01 §14 item 15: SolidWorks documents on the WSL file system are refused before anything is opened.
        await Tool("a part under \\\\wsl.localhost is invalid_argument", "sw_feature_tree", new { file = @"\\wsl.localhost\Ubuntu\home\smoke\part.SLDPRT" }, expectError: ErrorCode.InvalidArgument).ConfigureAwait(false);
        await Tool("an assembly under \\\\wsl$ is invalid_argument", "sw_references", new { file = @"\\wsl$\Ubuntu\home\smoke\assembly.SLDASM" }, expectError: ErrorCode.InvalidArgument).ConfigureAwait(false);
        await Tool("a drawing at a WSL caller's /home path is invalid_argument", "sw_feature_tree", new { file = "/home/smoke/drawing.SLDDRW" }, CallerInfo.Wsl("Ubuntu"), ErrorCode.InvalidArgument).ConfigureAwait(false);
        await SessionUnchanged("after the WSL paths were refused").ConfigureAwait(false);

        await Tool("a missing file is invalid_argument", "sw_feature_tree", new { file = Path.Combine(fixtures.Folder, "missing.SLDPRT") }, expectError: ErrorCode.InvalidArgument).ConfigureAwait(false);
        await Tool("a relative path is invalid_argument", "sw_feature_tree", new { file = "part.SLDPRT" }, expectError: ErrorCode.InvalidArgument).ConfigureAwait(false);

        // An open document is read in place and stays open.
        var opened = await sw.RunAsync(app =>
        {
            int errors = 0, warnings = 0;
            var doc = app.OpenDoc6(fixtures.Part, 1, 0, string.Empty, ref errors, ref warnings);
            var ok = doc is not null;
            if (doc is not null)
                Marshal.ReleaseComObject(doc);
            return ok;
        }).ConfigureAwait(false);
        checks.Check("Smoke opened the part visibly", opened, fixtures.Part);
        await Tool("sw_feature_tree on the open part", "sw_feature_tree", new { file = fixtures.Part }).ConfigureAwait(false);
        var stillOpen = await sw.RunAsync(app => OwnSolidWorks.Documents(app).Any(d => string.Equals(d.Path, fixtures.Part, StringComparison.OrdinalIgnoreCase))).ConfigureAwait(false);
        checks.Check("an open document is read in place and left open", stillOpen, "");
        await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(false); // one idle status tick
        checks.Check("status names the active document",
            worker.LastStatus?.ActiveDocument is { } active && string.Equals(active.Path, fixtures.Part, StringComparison.OrdinalIgnoreCase),
            worker.LastStatus is { } s ? $"{s.OpenDocuments} open, active {s.ActiveDocument?.Path ?? "none"}, as of {s.AsOf:O}" : "no status");
        await sw.RunAsync(app =>
        {
            app.QuitDoc(fixtures.Part);
            return true;
        }).ConfigureAwait(false);

        await PhaseBWorkerAsync(sw, worker, checks, journal).ConfigureAwait(false);

        var exitCode = await worker.ShutdownAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        checks.Check("shutdown: the worker exits with 0", exitCode == 0, exitCode is null ? "killed after 30 s" : $"exit code {exitCode}");

        await ReplayScopeAgainstSolidWorksAsync(sw, fixtures, checks, baseline).ConfigureAwait(false);
        await KillInsideAHiddenOpenAsync(sw, fixtures, workerExe, checks, journal, baseline).ConfigureAwait(false);
        await ReplayHoldsWhileADialogIsUpAsync(sw, fixtures, workerExe, checks, journal, baseline).ConfigureAwait(false);
    }

    /// <summary>
    /// The worker's Phase B parts against Smoke's own SolidWorks (SPEC/02 §4.2, §9.1, §7.3), through the
    /// worker alone (batch B1; the bridge's use of them is later batches'): the <c>instances</c> report
    /// lists Smoke's SolidWorks as usable, read without a bind; a <c>messageBox</c> test job's
    /// <c>SendMsgToUser2</c> call is held behind its box and the heartbeat says so (<c>inComCallSince</c>,
    /// spike 1's signal through the STA thread's message-only window), until Smoke answers its own box; a
    /// <c>setCommandInProgress</c> test job leaves the journal empty.
    /// </summary>
    private static async Task PhaseBWorkerAsync(OwnSolidWorks sw, WorkerDriver worker, Checks checks, JournalStore journal)
    {
        var instances = await worker.MessageAsync<InstancesMessage>(m => m.List.Any(i => i.Pid == sw.Pid), TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        var own = instances.List.Single(i => i.Pid == sw.Pid);
        checks.Check("instances: Smoke's SolidWorks is listed, in the Running Object Table, usable, with its start time and version",
            own.InRot && own.Usable && own.Start == sw.Started &&
            Version.TryParse(own.ExeVersion, out var exeVersion) && exeVersion.Major == sw.Install.Major,
            $"{own}");

        var dialogs = new Win32DialogDetector();
        if (dialogs.FindModal(sw.Pid) is { } before)
        {
            checks.Fail("no dialog is up before the messageBox test job", $"'{before.Name}' is up");
            return;
        }
        const string text = "SW-Agent Smoke: the worker's call waits behind this box; Smoke answers it itself.";
        var job = await worker.SendTestJobAsync("messageBox", new { text }).ConfigureAwait(false);
        var dialog = await SmokeDialogs.WaitForFixtureAsync(sw.Pid, text).ConfigureAwait(false);
        checks.Check("the messageBox test job's box is up", dialog is not null, dialog is null ? dialogs.Describe(sw.Pid) : $"'{dialog.Name}'");
        if (dialog is null)
            return;

        // Only heartbeats sent once the box is up count: those received before it was seen are passed
        // over, and so is the next one, which may have been on its way already. Every later one is held.
        var skipped = worker.SkipReceived();
        await worker.MessageAsync<HeartbeatMessage>(h => h.JobId == job, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        var beats = new List<HeartbeatMessage>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(4))
            beats.Add(await worker.MessageAsync<HeartbeatMessage>(h => h.JobId == job, TimeSpan.FromSeconds(5)).ConfigureAwait(false));
        var held = beats.Where(h => h.InComCallSince is not null).ToList();
        checks.Check("every heartbeat sent while the call waits behind the box carries inComCallSince",
            beats.Count >= 3 && held.Count == beats.Count && held.All(h => h.InComCallSince <= DateTimeOffset.UtcNow),
            $"{beats.Count} heartbeats in {clock.Elapsed.TotalSeconds:0.0} s after the box was seen ({skipped} earlier messages passed over), {held.Count} held; since {string.Join(", ", held.Select(h => h.InComCallSince!.Value.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)))}");

        var answered = await SmokeDialogs.PressOkAsync(sw.Pid, dialog, text, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        var (result, _) = await worker.ResultAsync(job, JobTimeout).ConfigureAwait(false);
        checks.Check("Smoke answered the box and the test job finished ok", answered && result.Ok, result.Ok ? result.Value!.Value.GetProperty("summary").GetString() ?? "" : $"{result.Error!.Code.ToWire()}: {result.Error.Message}");

        var (command, _) = await worker.ResultAsync(await worker.SendTestJobAsync("setCommandInProgress", new { holdMs = 200 }).ConfigureAwait(false), JobTimeout).ConfigureAwait(false);
        var left = journal.Load()?.EntriesFor(sw.Pid, sw.Started) ?? [];
        checks.Check("a setCommandInProgress test job sets it back and leaves the journal empty", command.Ok && left.Count == 0,
            command.Ok ? $"{command.Value!.Value.GetProperty("summary").GetString()}; {left.Count} entries" : $"{command.Error!.Code.ToWire()}: {command.Error.Message}");
    }

    /// <summary>
    /// What replay's scope rests on (SPEC/01 §6), against Smoke's own SolidWorks, with no worker:
    /// (a) the paths <c>GetDocumentDependencies2</c> gives for the fixture assembly, without and with
    /// the search rules, are in the form replay compares them in (the open documents' <c>GetPathName</c>,
    /// ignoring case), read through the worker's own <see cref="SldWorksHiddenDocHost"/>; (b)
    /// <c>QuitDoc</c> on a part an open assembly references leaves it open (replay closes newest first
    /// and relies on a held part staying until its assembly is gone). Smoke opens the assembly visibly
    /// and closes it and the part after.
    /// </summary>
    private static async Task ReplayScopeAgainstSolidWorksAsync(OwnSolidWorks sw, SmokeFixtureSet fixtures, Checks checks, SessionSnapshot baseline)
    {
        var found = await sw.RunAsync(app =>
        {
            static string Flat(object? value) => value is object[] items ? string.Join(" | ", items.Select(i => i?.ToString() ?? "null")) : value?.ToString() ?? "null";
            var raw = Flat(app.GetDocumentDependencies2(fixtures.Assembly, true, false, false));
            var searched = Flat(app.GetDocumentDependencies2(fixtures.Assembly, true, true, false));
            var host = new SldWorksHiddenDocHost(app, sw.Pid, sw.Started);
            var dependencies = host.Dependencies(fixtures.Assembly);

            int errors = 0, warnings = 0;
            var doc = app.OpenDoc6(fixtures.Assembly, 2, 0, string.Empty, ref errors, ref warnings);
            if (doc is null)
                return (raw, searched, dependencies, Listed: (IReadOnlyList<OpenDocument>)[], PartLoaded: false, PartAfterQuit: false, Problem: $"OpenDoc6 failed: errors {errors}, warnings {warnings}");
            Marshal.ReleaseComObject(doc);
            var listed = host.OpenDocuments();
            var partLoaded = listed.Any(d => string.Equals(d.Path, fixtures.Part, StringComparison.OrdinalIgnoreCase));
            app.QuitDoc(fixtures.Part); // what replay does to a part whose assembly is still open
            var partAfterQuit = host.OpenDocuments().Any(d => string.Equals(d.Path, fixtures.Part, StringComparison.OrdinalIgnoreCase));
            app.QuitDoc(fixtures.Assembly);
            app.QuitDoc(fixtures.Part);
            return (raw, searched, dependencies, Listed: listed, PartLoaded: partLoaded, PartAfterQuit: partAfterQuit, Problem: (string?)null);
        }).ConfigureAwait(false);

        checks.Note("GetDocumentDependencies2 of the fixture assembly", $"without search rules: {found.raw}; with them: {found.searched}; open documents' GetPathName: {string.Join(", ", found.Listed.Select(d => $"{d.Path} (visible={d.Visible})"))}");
        if (found.Problem is { } problem)
        {
            checks.Fail("Smoke opened the assembly visibly (replay's scope checks)", problem);
            return;
        }
        var loadedPaths = found.Listed.Select(d => d.Path).Where(p => p.Length > 0 && !string.Equals(p, fixtures.Assembly, StringComparison.OrdinalIgnoreCase)).ToList();
        checks.Check("replay's scope of the assembly is its part, in the form replay compares (GetPathName, ignoring case)",
            found.dependencies.Count > 0 && found.dependencies.All(p => loadedPaths.Contains(p, StringComparer.OrdinalIgnoreCase)) && loadedPaths.All(p => found.dependencies.Contains(p, StringComparer.OrdinalIgnoreCase)),
            $"scope {string.Join(", ", found.dependencies)}; loaded with the assembly {string.Join(", ", loadedPaths)}");
        checks.Check("the part is loaded with the assembly", found.PartLoaded, fixtures.Part);
        checks.Check("QuitDoc on the part while its assembly is open leaves it open", found.PartLoaded && found.PartAfterQuit, found.PartAfterQuit ? "still open" : "closed");
        var now = await sw.RunAsync(SessionSnapshot.Of).ConfigureAwait(false);
        checks.Check("after the scope checks: the session as before", now.SameAs(baseline), $"before {baseline}; after {now}");
    }

    /// <summary>
    /// Kill after the hidden assembly and its dependencies are durably observed. The next worker
    /// must recover the observed documents and report ready with an empty journal.
    /// A kill before ownership is captured is covered by replay tests with disputed documents.
    /// </summary>
    private static async Task KillInsideAHiddenOpenAsync(OwnSolidWorks sw, SmokeFixtureSet fixtures, string workerExe, Checks checks, JournalStore journal, SessionSnapshot baseline)
    {
        if (!await LeaveAKilledHiddenOpenAsync(sw, fixtures, workerExe, checks, journal, baseline, "").ConfigureAwait(false))
            return;

        var recovering = await WorkerDriver.StartAsync(workerExe, sw.Pid, Instance, Endpoints.WorkerRecoveringSwitch).ConfigureAwait(false);
        await using (recovering.ConfigureAwait(false))
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var ready = await recovering.ReadyAsync(TimeSpan.FromMinutes(2)).ConfigureAwait(false);
            var stages = Stages(recovering);
            checks.Check("the recovering worker waits, replays and is done before ready (not left_open)",
                ready.State == ConnectionState.Attached && stages == "Waiting, Replaying, Done", $"{stages}; ready {ready.State} after {clock.Elapsed.TotalSeconds:0.0} s");
            await ReplayedAsync(sw, checks, journal, baseline, "after replay").ConfigureAwait(false);
            checks.Note("what the dialog check saw in SolidWorks' windows during replay", WorkerLogLine("recovery.windows") ?? "no recovery.windows line in the worker log");
            var exit = await recovering.ShutdownAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            checks.Check("shutdown: the recovering worker exits with 0", exit == 0, exit is null ? "killed after 30 s" : $"exit code {exit}");
        }
    }

    /// <summary>
    /// SPEC/01 §5.4, §6 (DESIGN.md §7.4 step 3): replay holds while a dialog owned by SolidWorks'
    /// frame is up. Smoke leaves a killed hidden open again, raises a box in its own SolidWorks
    /// (<c>SendMsgToUser2</c>, from a second thread of its own, as spike 1 step 5 did), starts the
    /// recovering worker, which must report waiting with the box's title and replay nothing while it
    /// is up; then Smoke answers its own box (a posted OK, no keyboard or focus) and the worker
    /// replays and is ready.
    /// </summary>
    private static async Task ReplayHoldsWhileADialogIsUpAsync(OwnSolidWorks sw, SmokeFixtureSet fixtures, string workerExe, Checks checks, JournalStore journal, SessionSnapshot baseline)
    {
        var dialogs = new Win32DialogDetector();
        if (dialogs.FindModal(sw.Pid) is { } before)
        {
            checks.Fail("no dialog is up before Smoke raises its own", $"'{before.Name}' is up; Smoke answers only a box it raised itself");
            return;
        }
        if (!await LeaveAKilledHiddenOpenAsync(sw, fixtures, workerExe, checks, journal, baseline, " (again, for the dialog hold)").ConfigureAwait(false))
            return;

        using var boxThread = new StaRunner("SwAgent.Smoke box STA", new ComMessageFilter());
        const string text = "SW-Agent Smoke: replay must wait while this box is up; Smoke answers it itself.";
        var box = boxThread.RunAsync(() => SmokeDialogs.Raise(sw.Pid, text));
        var dialog = await SmokeDialogs.WaitForFixtureAsync(sw.Pid, text, box).ConfigureAwait(false);
        checks.Check("the Win32 check sees SendMsgToUser2's box as a dialog over a disabled frame",
            dialog is not null && dialogs.FindModal(sw.Pid)?.Hwnd == dialog.Hwnd,
            dialog is null ? $"not seen; windows: {dialogs.Describe(sw.Pid)}" : $"'{dialog.Name}' ({dialog.ClassName}); windows: {dialogs.Describe(sw.Pid)}");
        if (dialog is null)
            return; // the box stays up for whoever looks; SolidWorks is closed at the end of the run

        var recovering = await WorkerDriver.StartAsync(workerExe, sw.Pid, Instance, Endpoints.WorkerRecoveringSwitch).ConfigureAwait(false);
        await using (recovering.ConfigureAwait(false))
        {
            var held = await recovering.RecoveryAsync(r => r.Stage == RecoveryStage.Waiting && r.Dialog is not null, TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            var during = await sw.RunAsync(SessionSnapshot.Of).ConfigureAwait(false);
            var entries = journal.Load()?.EntriesFor(sw.Pid, sw.Started) ?? [];
            checks.Check("replay holds while the box is up: waiting names it, nothing replayed 3 s later",
                held.Dialog == dialog.Name && entries.Count > 0 && during.Documents.Contains(fixtures.Assembly, StringComparer.OrdinalIgnoreCase)
                    && !recovering.Recovery.Any(r => r.Stage == RecoveryStage.Replaying),
                $"waiting for '{held.Dialog}'; {during}; {entries.Count} journal entries; stages so far {Stages(recovering)}");

            var answered = await SmokeDialogs.PressOkAsync(sw.Pid, dialog, text, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            var answer = await box.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            checks.Check("Smoke answered its own box (a posted OK)", answered, $"{answered}; SendMsgToUser2 returned {answer}");

            var ready = await recovering.ReadyAsync(TimeSpan.FromMinutes(2)).ConfigureAwait(false);
            var stages = Stages(recovering);
            checks.Check("once the box is gone the worker replays and is ready",
                ready.State == ConnectionState.Attached && stages == $"Waiting, Waiting ('{dialog.Name}'), Replaying, Done", stages);
            await ReplayedAsync(sw, checks, journal, baseline, "after the held replay").ConfigureAwait(false);
            var exit = await recovering.ShutdownAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            checks.Check("shutdown: the held worker exits with 0", exit == 0, exit is null ? "killed after 30 s" : $"exit code {exit}");
        }
    }

    private static string Stages(WorkerDriver worker) =>
        string.Join(", ", worker.Recovery.Select(r => r.Stage + (r.Dialog is { } d ? $" ('{d}')" : "")));

    private static async Task ReplayedAsync(OwnSolidWorks sw, Checks checks, JournalStore journal, SessionSnapshot baseline, string after)
    {
        var now = await sw.RunAsync(SessionSnapshot.Of).ConfigureAwait(false);
        checks.Check($"{after}: no hidden document (the part included), DocumentVisible restored, the session as before the kill", now.SameAs(baseline), $"before {baseline}; after {now}");
        var left = journal.Load()?.EntriesFor(sw.Pid, sw.Started) ?? [];
        checks.Check($"{after}: journal empty", left.Count == 0, $"{left.Count} entries");
    }

    /// <summary>
    /// Starts a worker that holds its hidden opens (<c>--test-delay-open</c>), reads the closed fixture
    /// assembly with it, and kills it once the immediate inventory durably records that assembly.
    /// An earlier kill would leave ambiguous documents that replay must preserve.
    /// </summary>
    private static async Task<bool> LeaveAKilledHiddenOpenAsync(OwnSolidWorks sw, SmokeFixtureSet fixtures, string workerExe, Checks checks, JournalStore journal, SessionSnapshot baseline, string label)
    {
        var killed = await WorkerDriver.StartAsync(workerExe, sw.Pid, Instance, "--test-delay-open", "120").ConfigureAwait(false);
        await using (killed.ConfigureAwait(false))
        {
            await killed.ReadyAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            var job = await killed.SendToolAsync("sw_feature_tree", new { file = fixtures.Assembly }, CallerInfo.Windows).ConfigureAwait(false);
            await killed.PhaseAsync(job, JobPhase.OpeningDocument, TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            var recorded = false;
            for (var waited = TimeSpan.Zero; !recorded && waited < TimeSpan.FromMinutes(1); waited += TimeSpan.FromMilliseconds(250))
            {
                await Task.Delay(250).ConfigureAwait(false);
                recorded = journal.Load()?.EntriesFor(sw.Pid, sw.Started).OfType<ScopedHiddenOpenEntry>()
                    .Any(entry => entry.OwnedPaths?.Contains(fixtures.Assembly, StringComparer.OrdinalIgnoreCase) == true) == true;
            }
            checks.Check($"the hidden open has durably recorded the assembly before the kill{label}", recorded, fixtures.Assembly);
            if (!recorded)
                return false;
            await killed.KillAsync().ConfigureAwait(false);
        }

        var left = await sw.RunAsync(SessionSnapshot.Of).ConfigureAwait(false);
        var entries = journal.Load()?.EntriesFor(sw.Pid, sw.Started) ?? [];
        var asFound = left.Documents.Contains(fixtures.Assembly, StringComparer.OrdinalIgnoreCase) && left.Visible.SequenceEqual(baseline.Visible)
            && entries.OfType<ScopedHiddenOpenEntry>().Any(entry => entry.OwnedPaths?.Contains(fixtures.Assembly, StringComparer.OrdinalIgnoreCase) == true);
        checks.Check($"the kill left the recorded assembly loaded with the visibility defaults restored{label}", asFound,
            $"{left}; journal: {string.Join(", ", entries.Select(e => e.GetType().Name))}");
        return asFound;
    }

    /// <summary>The last line of today's worker logs (Smoke's instance) with this event, or null.</summary>
    internal static string? WorkerLogLine(string eventName)
    {
        var logs = DataRoot.ForCurrentUser(Instance).LogsDir;
        if (!Directory.Exists(logs))
            return null;
        string? last = null;
        foreach (var path in Directory.GetFiles(logs, "worker-*.log").Order(StringComparer.Ordinal))
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (line.Contains(" " + eventName + " ", StringComparison.Ordinal))
                    last = line;
            }
        }
        return last;
    }

    /// <summary>A Windows path on a fixed drive as a WSL caller writes it (default automount).</summary>
    internal static string WslForm(string windowsPath) =>
        "/mnt/" + char.ToLowerInvariant(windowsPath[0]) + windowsPath[2..].Replace('\\', '/');

    internal static bool Confirm(string question)
    {
        if (Console.IsInputRedirected)
            return false;
        Console.Write(question);
        return string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A progress line with the time.</summary>
    internal static void Say(string line) => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {line}");
}

/// <summary>
/// The pass/fail table. Rows go into the current section (a suite or a case, with the acceptance item it checks);
/// a section that could not run yet is listed as waiting, with why, and counts as neither passed nor failed.
/// </summary>
internal sealed class Checks
{
    private readonly List<(string Section, string Name, bool Passed, string Detail)> _rows = [];
    private readonly List<(string Section, string Name, string Detail)> _notes = [];
    private readonly List<string> _sections = [];
    private readonly Dictionary<string, string> _waiting = new(StringComparer.Ordinal);
    private string _section = "";

    /// <summary>Whether there was at least one check and every one passed (waiting sections aside).</summary>
    public bool AllPassed => _rows.Count > 0 && _rows.TrueForAll(r => r.Passed);

    /// <summary>Whether a section was left waiting.</summary>
    public bool AnyWaiting => _waiting.Count > 0;

    /// <summary>Starts a section: the rows after it belong to it.</summary>
    /// <param name="name">The section, such as "B§17.5 journal".</param>
    public void Section(string name)
    {
        _section = name;
        if (!_sections.Contains(name))
            _sections.Add(name);
        Console.WriteLine();
        Console.WriteLine("== " + name);
    }

    /// <summary>Ends the current section: the rows and notes after it belong to the run as a whole.</summary>
    public void EndSection() => _section = "";

    /// <summary>A section that does not run in this build, and why.</summary>
    /// <param name="name">The section.</param>
    /// <param name="why">Why it waits.</param>
    public void Waiting(string name, string why)
    {
        if (!_sections.Contains(name))
            _sections.Add(name);
        _waiting[name] = why;
        Console.WriteLine();
        Console.WriteLine($"== {name}: WAITING ({why})");
    }

    public void Check(string name, bool passed, string detail)
    {
        _rows.Add((_section, name, passed, detail));
        Console.WriteLine($"{(passed ? "PASS" : "FAIL")}  {name}  {detail}");
    }

    public void Fail(string name, string detail) => Check(name, false, detail);

    /// <summary>Something the run observed that is neither a pass nor a failure: a known limit, a measurement.</summary>
    public void Note(string name, string detail)
    {
        _notes.Add((_section, name, detail));
        Console.WriteLine($"NOTE  {name}  {detail}");
    }

    public void Print()
    {
        Console.WriteLine();
        foreach (var section in (string[])["", .. _sections])
        {
            if (section.Length > 0)
                Console.WriteLine("== " + section + (_waiting.TryGetValue(section, out var why) ? $": WAITING ({why})" : ""));
            foreach (var (_, name, passed, _) in _rows.Where(r => r.Section == section))
                Console.WriteLine($"{(passed ? "PASS" : "FAIL")}  {name}");
            foreach (var (_, name, detail) in _notes.Where(n => n.Section == section))
                Console.WriteLine($"NOTE  {name}  {detail}");
        }
        if (_sections.Count > 1)
        {
            Console.WriteLine();
            Console.WriteLine("| Section | Result | Checks passed |");
            Console.WriteLine("|---|---|---|");
            foreach (var section in _sections)
            {
                var rows = _rows.Where(r => r.Section == section).ToList();
                var result = _waiting.ContainsKey(section) ? "waiting" : rows.Count == 0 ? "no checks" : rows.TrueForAll(r => r.Passed) ? "PASS" : "FAIL";
                Console.WriteLine($"| {section} | {result} | {rows.Count(r => r.Passed)} of {rows.Count} |");
            }
        }
        Console.WriteLine($"{_rows.Count(r => r.Passed)} of {_rows.Count} passed" + (_waiting.Count > 0 ? $"; {_waiting.Count} section(s) waiting" : ""));
    }
}
