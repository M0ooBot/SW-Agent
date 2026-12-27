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
      --preset pilot       16 runs, dirty, plain: does the full read report "content" on each changed document?
      --preset decide      38 cases, dirty, one mode (--modes plain or self-cip); a miss is run again by itself
      --preset decide-clean  decide's cases on clean documents and the saved-again ones, for the narrower rule
      --check-flag         the check's cheap reads are made with CommandInProgress held
      --stop-on-miss       a clean change that nothing tells of is run again at once; a repeat ends the run
      --cases id,id        only these cases (ids as part.prop-add)        --groups g,g     only these groups
      --states clean,dirty  the documents' save flag before the change     --modes plain,self-cip,cip,gfx,self
      --settle-ms 1500     wait before the second read                    --counts 1,15,50 --repeats 2   (cost)
      --run-beside-existing-solidworks   start although another SolidWorks is running
    The no-change controls of the chosen cases' victims are added to the run. Exit code: 0 a complete run (misses are a
    result), 3 incomplete or no conclusion, 1 a failure.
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
    var plan = File.Exists(planFile) ? System.Text.Json.JsonSerializer.Deserialize<Plan>(File.ReadAllText(planFile), Report.Line) : null;
    var rebuilt = Report.Write(args[2], new { rebuiltFrom = args[1] }, Report.ReadRows(args[1]), plan?.Runs, null, null, plan?.Preset);
    Console.WriteLine(rebuilt);
    return Report.Sound(rebuilt) ? 0 : 3;
}
if (args.Length < 2 || args[1] is not ("all" or "cost" or "delivery" or "matrix" or "hand"))
{
    Console.WriteLine(Usage);
    return 2;
}
var version = SwInstalls.Parse(args[0]);
var command = args[1];
string[]? only = null, groups = null;
string? preset = null;
var stopOnMiss = false;
var checkFlag = false;
string[]? chosenStates = null, chosenModes = null;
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
        case "--preset": preset = Value(); break;
        case "--stop-on-miss": stopOnMiss = true; break;
        case "--check-flag": checkFlag = true; break;
        case "--states": chosenStates = List(); break;
        case "--modes": chosenModes = List(); break;
        case "--counts": counts = List().Select(int.Parse).ToArray(); break;
        case "--repeats": repeats = int.Parse(Value(), System.Globalization.CultureInfo.InvariantCulture); break;
        case "--settle-ms": settleMs = int.Parse(Value(), System.Globalization.CultureInfo.InvariantCulture); break;
        case "--run-beside-existing-solidworks": beside = true; break;
        default: throw new ArgumentException("Unknown option " + args[i]);
    }
}
if (preset is not null)
{
    var clean = preset == "decide-clean";
    if (!Case.Presets.TryGetValue(clean ? "decide" : preset, out var ids) || command != "matrix" || only is not null || groups is not null || chosenStates is not null ||
        chosenModes is { Length: not 1 } || chosenModes is not null && chosenModes[0] is not ("plain" or "self-cip") ||
        preset == "pilot" && chosenModes is not null && chosenModes[0] != "plain")
        throw new ArgumentException("--preset pilot or decide goes with matrix and no case, group or state; decide takes --modes plain or self-cip.");
    only = clean ? [.. ids, .. Case.Transient] : ids;
    chosenStates = [clean ? "clean" : "dirty"];
    chosenModes ??= ["plain"];
}
string[] states = chosenStates ?? ["clean", "dirty"], modes = chosenModes ?? ["plain", "self-cip", "cip", "gfx", "self"];
if (states.Except(["clean", "dirty"]).Any() || modes.Except(["plain", "self-cip", "cip", "gfx", "self"]).Any() ||
    (only ?? []).Except(command == "hand" ? HandStep.All.Select(s => s.Victim + "." + s.Id) : Case.All.Select(c => c.Id)).Any() || (groups ?? []).Except(Case.All.Select(c => c.Group)).Any())
    throw new ArgumentException("Unknown state, mode, case or group.");
if (command == "hand" && UserPrompt.NotInteractiveReason() is { } reason)
{
    Console.Error.WriteLine(reason);
    return 2;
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
// Another agent times writes on this PC: the two take turns through this file, so a second SolidWorks spoils no figures.
using var turn = new MeasuringLock(@"C:\SwAgentBuild\write-speed-measuring.lock", log);
using var watch = new DialogWatch(log);
using var sta = new Sta("spike12-sta", log, TimeSpan.FromSeconds(30));
SwSession? session = null;
ChildProcess? child = null;
var rows = new List<Row>();
object? cost = null;
System.Text.Json.Nodes.JsonObject? delivery = null;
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
var planned = runs.Select(r => r.Test.Id + "|" + r.State + "|" + r.Mode).ToList();
void WritePlan() => File.WriteAllText(Path.Combine(runFolder, "plan.json"),
    System.Text.Json.JsonSerializer.Serialize(new Plan(preset, [.. planned]), Report.Line));
WritePlan();
string Save() => Report.Write(runFolder,
    new { runId, command, version = (int)version, revision, states, modes, checkFlag, settleMs, minutes = Math.Round(total.Elapsed.TotalMinutes, 1) },
    rows, planned, delivery, cost, preset);
try
{
    await turn.Take(cancelled.Token);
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
        // Delivery opens the part's session.
        var victims = runs.Select(r => r.Test.Victim).Append("part").ToList();
        await probe.Run("fixtures.build", app => fixtures.Build(probe, app, victims), minutes: 20);
        child = ChildProcess.Start(System.Environment.ProcessPath!,
            ["tamper-child", session.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture), folder], log, "tamper");
        if (command is "all" or "delivery")
        {
            delivery = await Delivery.Run(probe, fixtures, child, () => turn.YieldIfDue(cancelled.Token));
            Save();
        }
        var matrix = new Matrix(probe, fixtures, child, rowsPath, checkFlag);
        rows = matrix.Rows;
        if (command == "hand")
        {
            await UserPrompt.Step(log, "intro",
                "Bring the spike's SolidWorks up from the taskbar (the one with part, asm, drw ... under " + folder + "). " +
                "In each step do only what is asked, in the document that is already active.", false, cancelled.Token);
        }
        // A step by hand, and whether it was done: one that could not be done must not count as a change.
        async Task<bool> ByHand(string id, string ask)
        {
            await UserPrompt.Step(log, id, ask, false, cancelled.Token);
            return await UserPrompt.YesNo(log, id, "Did you do exactly that?", cancelled.Token);
        }
        async Task One(Case test, string state, string mode, int attempt)
        {
            await turn.YieldIfDue(cancelled.Token);
            Func<Task<Tamper.Changed>>? byHand = null;
            Func<Task>? first = null;
            if (mode == "hand")
            {
                var step = steps.SingleOrDefault(s => s.Victim + ".hand-" + s.Id == test.Id);
                var prepared = true;
                if (step?.First is { } before)
                    first = async () => prepared = await ByHand(step.Id + " (first)", before);
                byHand = async () =>
                {
                    var start = Stopwatch.GetTimestamp();
                    var done = true;
                    if (step is null)
                        await Task.Delay(TimeSpan.FromSeconds(10), cancelled.Token);
                    else
                        done = await ByHand(step.Id, step.Ask);
                    return new Tamper.Changed("", start, Stopwatch.GetTimestamp(), done && prepared ? null : "the step was not done by hand");
                };
            }
            await matrix.Run(test, state, mode, settleMs, byHand, first, attempt);
        }

        foreach (var (test, state, mode) in runs)
        {
            cancelled.Token.ThrowIfCancellationRequested();
            await One(test, state, mode, 0);
            if ((preset == "decide-clean" || stopOnMiss) && state == "clean" && rows.Count > 0 && Report.NarrowMiss(rows[^1]))
            {
                planned.Add(test.Id + "|" + state + "|" + mode + "|again");
                WritePlan();
                await One(test, state, mode, 1);
                if (stopOnMiss && Report.NarrowMiss(rows[^1]))
                {
                    log.Event("run.stoppedOnMiss", new { test = test.Id, state, mode });
                    break;
                }
            }
        }
        // decide: each run with a miss is made again by itself, so that a chance one is told from a repeatable one.
        if (preset == "decide")
        {
            var missed = runs.Where(r => rows.Any(row => row.Attempt == 0 && row.Key == r.Test.Id + "|" + r.State + "|" + r.Mode &&
                row.Misses.Length > 0)).ToList();
            planned.AddRange(missed.Select(r => r.Test.Id + "|" + r.State + "|" + r.Mode + "|again"));
            WritePlan();
            foreach (var (test, state, mode) in missed)
            {
                cancelled.Token.ThrowIfCancellationRequested();
                await One(test, state, mode, 1);
            }
        }
    }
    log.Event("run.done", new { minutes = Math.Round(total.Elapsed.TotalMinutes, 1) });
    var status = Save();
    if (runs.Count > 0 && !Report.Sound(status))
        exit = 3;
    if (Delivery.Failed(delivery))
        exit = 3;
    if (preset == "pilot" && Report.PilotFailures(rows).Length > 0)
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
    // The lock goes only after SolidWorks has.
    Try("lock", turn.Dispose);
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

/// <summary>What a run set out to do, written beside its rows.</summary>
internal sealed record Plan(string? Preset, string[] Runs);
