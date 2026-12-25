using System.Diagnostics;
using Microsoft.Win32;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike11;
using SwAgent.Spikes.Spike12;

// SPEC/12 (docs/spikes/write-cost-map.md 6 B1): could a checked write re-read only the bystanders that raised a change notice,
// or whose update stamp, save flag or active configuration changed? One disposable SolidWorks per run, started and stopped
// here; only documents this run generated are opened.
const string Usage = """
    Spike12.ChangeNotices <2024|2026> <all | cost | delivery | matrix | hand> [options]
      --cases id,id        only these cases (ids as part.prop-add)        --groups g,g     only these groups
      --states clean,dirty  the documents' save flag before the change     --modes plain,self-cip,cip,gfx,self
      --settle-ms 1500     wait before the second read                    --counts 1,15,50 --repeats 2   (cost)
      --run-beside-existing-solidworks   start although another SolidWorks is running
    The no-change controls of the chosen cases' victims are added to the run. Exit code: 0 a complete run (misses are a
    result), 3 incomplete or no conclusion, 4 another agent holds the measuring lock, 1 a failure.
    Spike12.ChangeNotices selftest                      checks what needs no SolidWorks
    Spike12.ChangeNotices report <rows.jsonl> <folder>  rebuilds the table from a run's rows
    """;
if (args.Length >= 3 && args[0] == "tamper-child")
    return await Child.Run(int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture), args[2], args.Contains("--dry"));
if (args.Length == 1 && args[0] == "selftest")
    return await SelfTest.Run();
if (args.Length == 3 && args[0] == "report")
{
    var planFile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[1]))!, "plan.json");
    var plan = File.Exists(planFile) ? System.Text.Json.JsonSerializer.Deserialize<string[]>(File.ReadAllText(planFile)) : null;
    var rebuilt = Report.Write(args[2], new { rebuiltFrom = args[1] }, Report.ReadRows(args[1]), plan, null, null);
    Console.WriteLine(rebuilt);
    return rebuilt == Report.Complete ? 0 : 3;
}
if (args.Length < 2 || args[1] is not ("all" or "cost" or "delivery" or "matrix" or "hand"))
{
    Console.WriteLine(Usage);
    return 2;
}
var version = SwInstalls.Parse(args[0]);
var command = args[1];
string[]? only = null, groups = null;
string[] states = ["clean", "dirty"], modes = ["plain", "self-cip", "cip", "gfx", "self"];
var counts = new[] { 1, 15, 50 };
int settleMs = 1500, repeats = 2;
var beside = false;
for (var i = 2; i < args.Length; i++)
{
    string Value() => ++i < args.Length ? args[i] : throw new ArgumentException(args[i - 1] + " needs a value.");
    string[] List() => Value().Split(',', StringSplitOptions.RemoveEmptyEntries);
    switch (args[i])
    {
        case "--cases": only = List(); break;
        case "--groups": groups = List(); break;
        case "--states": states = List(); break;
        case "--modes": modes = List(); break;
        case "--counts": counts = List().Select(int.Parse).ToArray(); break;
        case "--repeats": repeats = int.Parse(Value(), System.Globalization.CultureInfo.InvariantCulture); break;
        case "--settle-ms": settleMs = int.Parse(Value(), System.Globalization.CultureInfo.InvariantCulture); break;
        case "--run-beside-existing-solidworks": beside = true; break;
        default: throw new ArgumentException("Unknown option " + args[i]);
    }
}
if (states.Except(["clean", "dirty"]).Any() || modes.Except(["plain", "self-cip", "cip", "gfx", "self"]).Any() ||
    (only ?? []).Except(Case.All.Select(c => c.Id)).Any() || (groups ?? []).Except(Case.All.Select(c => c.Group)).Any())
    throw new ArgumentException("Unknown state, mode, case or group.");
if (command == "hand" && UserPrompt.NotInteractiveReason() is { } reason)
{
    Console.Error.WriteLine(reason);
    return 2;
}

// Another agent is timing on this PC: a second SolidWorks would spoil its figures, and it ours.
const string MeasuringLock = @"C:\SwAgentBuild\write-speed-measuring.lock";
if (File.Exists(MeasuringLock))
{
    Console.Error.WriteLine("Not started: " + MeasuringLock + " exists. Run again when that measurement has finished.");
    return 4;
}

var runId = SpikePaths.NewRunId($"spike12-{command}-{(int)version}");
var folder = SpikePaths.FixturesFolder(runId);
var runFolder = SpikePaths.RunFolder(runId);
Directory.CreateDirectory(runFolder);
var rowsPath = Path.Combine(runFolder, "rows.jsonl");
using var log = new JsonLog("spike12").To(Console.Out).ToFile(Path.Combine(runFolder, "spike12.jsonl"));
using var cancelled = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    if (cancelled.IsCancellationRequested) return;
    e.Cancel = true;
    cancelled.Cancel();
};
log.Event("run.begin", new { runId, command, version = (int)version, states, modes, only, groups, folder, runFolder });
using var watch = new DialogWatch(log);
using var sta = new Sta("spike12-sta", log, TimeSpan.FromSeconds(30));
SwSession? session = null;
ChildProcess? child = null;
var rows = new List<Row>();
object? cost = null, delivery = null;
string? revision = null;
var total = Stopwatch.StartNew();
bool? renamePreference = null;
var exit = 0;
// The matrix runs this run means to make: written before the first, so a run that stops short is seen to have.
var selected = Case.All.Where(c => (only is null || only.Contains(c.Id)) && (groups is null || groups.Contains(c.Group))).ToList();
selected = selected.Concat(Case.All.Where(c => selected.Any(s => !s.Control && s.ControlId == c.Id))).Distinct().ToList();
var runs = command is "all" or "matrix"
    ? (from mode in modes from state in states from test in selected select (Test: test, State: state, Mode: mode)).ToList()
    : [];
var steps = command == "hand" ? HandStep.All.Where(s => only is null || only.Contains(s.Victim + "." + s.Id)).ToList() : [];
if (command == "hand")
{
    runs = (from state in states
            from test in steps.Select(s => new Case(s.Victim + ".hand-" + s.Id, "by-hand", s.Victim, "hand", Active: true))
                .Concat(steps.Select(s => s.Victim).Distinct().Select(v => Case.All.Single(c => c.Id == v + ".ctl-nothing-active")))
            select (Test: test, State: state, Mode: "hand")).ToList();
}
var planned = runs.Select(r => r.Test.Id + "|" + r.State + "|" + r.Mode).ToArray();
File.WriteAllText(Path.Combine(runFolder, "plan.json"), System.Text.Json.JsonSerializer.Serialize(planned));
string Save() => Report.Write(runFolder,
    new { runId, command, version = (int)version, revision, states, modes, settleMs, minutes = Math.Round(total.Elapsed.TotalMinutes, 1) },
    rows, planned, delivery, cost);
try
{
    session = await SwSession.Start(sta, log, beside ? ForeignInstancePolicy.RunBesideConfirmedByUser : ForeignInstancePolicy.Refuse,
        runId, version, timeout: TimeSpan.FromMinutes(5), registeredExecutable: RegisteredExecutable(version), ct: cancelled.Token);
    revision = session.Revision;
    watch.Pin(session.Pid);
    OwnDocuments.ClaimFolder(Path.Combine(Path.GetTempPath(), $"swx{session.Pid}"));
    var probe = new Probe(session, log, watch, folder, runFolder, cancelled.Token);
    // A user preference the rename cases set and put back; kept here too, for a child that dies in between.
    renamePreference = await session.Run(app => app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swExtRefUpdateCompNames));

    if (command is "all" or "cost")
    {
        cost = await Cost.Run(probe, counts, repeats);
        Save();
    }
    if (command != "cost")
    {
        var fixtures = new Fixtures12(folder);
        await probe.Run("fixtures.build", app => fixtures.Build(probe, app), minutes: 20);
        child = ChildProcess.Start(System.Environment.ProcessPath!,
            ["tamper-child", session.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture), folder], log, "tamper");
        if (command is "all" or "delivery")
        {
            delivery = await Delivery.Run(probe, fixtures, child);
            Save();
        }
        var matrix = new Matrix(probe, fixtures, child, rowsPath);
        rows = matrix.Rows;
        if (command == "hand")
        {
            await UserPrompt.Step(log, "intro",
                "Bring the spike's SolidWorks up from the taskbar (the one with part, asm, drw ... under " + folder + "). " +
                "In each step do only what is asked, in the document that is already active.", false, cancelled.Token);
        }
        foreach (var (test, state, mode) in runs)
        {
            cancelled.Token.ThrowIfCancellationRequested();
            Func<Task<Tamper.Changed>>? byHand = null;
            if (mode == "hand")
            {
                byHand = async () =>
                {
                    var start = Stopwatch.GetTimestamp();
                    var saw = "";
                    if (test.Control)
                        await Task.Delay(TimeSpan.FromSeconds(10), cancelled.Token);
                    else
                    {
                        var step = steps.Single(s => s.Victim + ".hand-" + s.Id == test.Id);
                        saw = await UserPrompt.Step(log, step.Id, step.Ask, true, cancelled.Token);
                    }
                    return new Tamper.Changed(saw, start, Stopwatch.GetTimestamp(), null);
                };
            }
            await matrix.Run(test, state, mode, settleMs, byHand);
        }
    }
    log.Event("run.done", new { minutes = Math.Round(total.Elapsed.TotalMinutes, 1) });
    var status = Save();
    if (runs.Count > 0 && status != Report.Complete)
        exit = 3;
    if (Delivery.NoEvidence(delivery))
        exit = 3;
    return exit;
}
catch (OperationCanceledException)
{
    log.Event("run.cancelled");
    return 130;
}
catch (Exception ex)
{
    log.Event("run.failed", new { error = ex.ToString() });
    return 1;
}
finally
{
    // Nothing here may throw: SolidWorks may be gone, and the result and the last lines must still be written.
    void Try(string what, Action act)
    {
        try { act(); }
        catch (Exception ex) { log.Event("run.cleanupFailed", new { what, error = ex.Message }); }
    }
    Try("child", () => child?.Dispose());
    Try("result", () => Save());
    if (session is not null)
    {
        var alive = false;
        Try("process", () =>
        {
            using var process = Process.GetProcessById(session.Pid);
            alive = !process.HasExited;
        });
        if (alive)
        {
            try
            {
                await session.Run(app =>
                {
                    if (renamePreference is { } value)
                        app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swExtRefUpdateCompNames, value);
                    app.CommandInProgress = false;
                    Probe.CloseAllOwn(app, log);
                }).WaitAsync(TimeSpan.FromMinutes(5));
            }
            catch (Exception ex) { log.Event("run.closeFailed", new { error = ex.Message }); }
        }
        try { await session.Stop(); }
        catch (Exception ex) { log.Event("run.stopFailed", new { error = ex.Message }); }
    }
    Try("dialogs", () => log.Event("run.dialogs", new { seen = watch.Seen }));
    Try("report", () => Console.Error.WriteLine(SessionReport.LeftRunning(runId, log)));
    Console.Error.WriteLine("Result: " + Path.Combine(runFolder, "result.md"));
}

static string RegisteredExecutable(SwVersion version)
{
    var key = $@"SOFTWARE\SolidWorks\SOLIDWORKS {(int)version}\Setup";
    using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
    using var setup = machine.OpenSubKey(key);
    if (setup?.GetValue("SolidWorks Folder") is not string folder || !Path.IsPathFullyQualified(folder))
        throw new InvalidOperationException($@"No absolute SolidWorks Folder in HKLM\{key}.");
    var executable = Path.Combine(folder, "SLDWORKS.exe");
    var file = FileVersionInfo.GetVersionInfo(executable);
    if (file.FileMajorPart != SwInstalls.Major(version))
        throw new InvalidOperationException($"Unexpected registered SolidWorks executable version {file.FileVersion}.");
    return executable;
}
