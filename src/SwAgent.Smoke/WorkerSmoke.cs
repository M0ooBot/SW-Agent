using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Core.Paths;
using SwAgent.Host.Sta;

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
/// <c>SwAgent.Smoke worker</c>: the worker (build step 3) against a SolidWorks 2026 Smoke starts
/// itself (SPEC/01 §2, §13): attach by <c>--sw-pid</c>, the read tools on closed and open
/// documents, a read of a closed file leaving no hidden document and DocumentVisible as it was
/// (§14 item 4), the journal empty after each job, WSL path forms, the status message, shutdown.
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
        "how often in-context documents are left open by the close rules (reads failing with documents left open)",
    ];
    /// <summary>How long one job may take before the run calls it a failure.</summary>
    internal static readonly TimeSpan JobTimeout = TimeSpan.FromMinutes(5);

    /// <summary><c>SwAgent.Smoke worker</c>.</summary>
    public static Task<int> RunAsync(SmokeOptions options) => RunAsync(options, RunChecksAsync, NotYetChecked);

    /// <summary>
    /// The harness every command that needs SolidWorks shares: the user's consent, Smoke's own
    /// SolidWorks 2026 (another one running is never touched), fresh fixtures, the command's checks,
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
        Console.WriteLine($"""
            SwAgent.Smoke {options.Command}
              Starts SolidWorks 2026 through WMI, so it does not take the keyboard focus: its splash, main
              window and welcome screen do appear on screen, behind the window you are working in.
              Builds a part and an assembly in a new folder under %TEMP%\SwAgentSmoke, runs the worker
              (SwAgent.Host) against that SolidWorks only, then closes it. About 1-2 minutes.
              It never attaches to, closes or changes any other SolidWorks.
              Please do not open SolidWorks files while it runs.
            """);
        if (!options.Yes && !Confirm("Go on? [y/N] "))
            return 130;

        var others = OwnSolidWorks.Running();
        if (others.Count > 0)
        {
            Console.WriteLine("SolidWorks is already running: " + string.Join(", ", others.Select(o => $"PID {o.Pid} \"{o.Title}\"")));
            Console.WriteLine("Smoke will not touch it, but the worker is pinned to Smoke's own instance with --sw-pid.");
            if (!options.RunBesideExisting && !Confirm("Run beside it? [y/N] "))
                return 3;
        }

        var workerExe = options.WorkerPath ?? Path.Combine(AppContext.BaseDirectory, "SwAgent.Host.exe");
        if (!File.Exists(workerExe))
        {
            Console.Error.WriteLine($"The worker is not at {workerExe}; pass --worker <path to SwAgent.Host.exe>.");
            return 2;
        }

        var checks = new Checks();
        using var sta = new StaRunner("SwAgent.Smoke STA", new ComMessageFilter());
        using var sw = await OwnSolidWorks.StartAsync(sta, Say).ConfigureAwait(false);
        var folder = Path.Combine(Path.GetTempPath(), "SwAgentSmoke", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        try
        {
            var fixtures = await sw.RunAsync(app => SmokeFixtures.Create(app, folder)).ConfigureAwait(false);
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
        checks.Print();
        Console.WriteLine();
        Console.WriteLine("Not checked by this run yet (later Smoke steps, or by hand on Smoke's own SolidWorks):");
        foreach (var open in notYetChecked)
            Console.WriteLine("  - " + open);
        Console.WriteLine($"Worker log: {DataRoot.ForCurrentUser(Instance).LogsDir}");
        return checks.AllPassed ? 0 : 1;
    }

    private static async Task RunChecksAsync(OwnSolidWorks sw, SmokeFixtureSet fixtures, string workerExe, Checks checks)
    {
        var journal = new JournalStore(DataRoot.ForCurrentUser(Instance).JournalPath);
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

        var exitCode = await worker.ShutdownAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        checks.Check("shutdown: the worker exits with 0", exitCode == 0, exitCode is null ? "killed after 30 s" : $"exit code {exitCode}");
    }

    /// <summary>A Windows path on a fixed drive as a WSL caller writes it (default automount).</summary>
    internal static string WslForm(string windowsPath) =>
        "/mnt/" + char.ToLowerInvariant(windowsPath[0]) + windowsPath[2..].Replace('\\', '/');

    private static bool Confirm(string question)
    {
        if (Console.IsInputRedirected)
            return false;
        Console.Write(question);
        return string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A progress line with the time.</summary>
    internal static void Say(string line) => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {line}");
}

/// <summary>The pass/fail table.</summary>
internal sealed class Checks
{
    private readonly List<(string Name, bool Passed, string Detail)> _rows = [];
    private readonly List<(string Name, string Detail)> _notes = [];

    public bool AllPassed => _rows.Count > 0 && _rows.TrueForAll(r => r.Passed);

    public void Check(string name, bool passed, string detail)
    {
        _rows.Add((name, passed, detail));
        Console.WriteLine($"{(passed ? "PASS" : "FAIL")}  {name}  {detail}");
    }

    public void Fail(string name, string detail) => Check(name, false, detail);

    /// <summary>Something the run observed that is neither a pass nor a failure: a known limit, a measurement.</summary>
    public void Note(string name, string detail)
    {
        _notes.Add((name, detail));
        Console.WriteLine($"NOTE  {name}  {detail}");
    }

    public void Print()
    {
        Console.WriteLine();
        foreach (var (name, passed, _) in _rows)
            Console.WriteLine($"{(passed ? "PASS" : "FAIL")}  {name}");
        foreach (var (name, detail) in _notes)
            Console.WriteLine($"NOTE  {name}  {detail}");
        Console.WriteLine($"{_rows.Count(r => r.Passed)} of {_rows.Count} passed");
    }
}
