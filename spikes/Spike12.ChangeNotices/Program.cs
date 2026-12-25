using System.Diagnostics;
using Microsoft.Win32;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike11;
using SwAgent.Spikes.Spike12;

// SPEC/12 (docs/spikes/write-cost-map.md 6 B1): could a checked write re-read only the bystanders that raised a change notice,
// or whose update stamp, save flag or active configuration changed? One disposable SolidWorks per run, started and stopped
// here; only documents this run generated are opened.
const string Usage = """
    Spike12.ChangeNotices <2024|2026> <all | cost | delivery | matrix | hand> [options]
      --cases id,id        only these cases (ids as part.prop-add)        --groups g,g     only these groups
      --states clean,dirty  the documents' save flag before the change     --modes plain,cip,gfx,self
      --settle-ms 1500     wait before the second read                    --counts 1,15,50 --repeats 3   (cost)
      --run-beside-existing-solidworks   start although another SolidWorks is running
    Spike12.ChangeNotices selftest                      checks what needs no SolidWorks
    Spike12.ChangeNotices report <rows.jsonl> <folder>  rebuilds the table from a run's rows
    """;
if (args.Length >= 3 && args[0] == "tamper-child")
    return await Child.Run(int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture), args[2], args.Contains("--dry"));
if (args.Length == 1 && args[0] == "selftest")
    return await SelfTest.Run();
if (args.Length == 3 && args[0] == "report")
{
    Report.Write(args[2], new { rebuiltFrom = args[1] }, Report.ReadRows(args[1]), null, null);
    return 0;
}
if (args.Length < 2 || args[1] is not ("all" or "cost" or "delivery" or "matrix" or "hand"))
{
    Console.WriteLine(Usage);
    return 2;
}
var version = SwInstalls.Parse(args[0]);
var command = args[1];
string[]? only = null, groups = null;
string[] states = ["clean", "dirty"], modes = ["plain", "cip", "gfx", "self"];
var counts = new[] { 1, 15, 50 };
int settleMs = 1500, repeats = 3;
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
if (states.Except(["clean", "dirty"]).Any() || modes.Except(["plain", "cip", "gfx", "self"]).Any() ||
    (only ?? []).Except(Case.All.Select(c => c.Id)).Any() || (groups ?? []).Except(Case.All.Select(c => c.Group)).Any())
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
using var watch = new DialogWatch(log);
using var sta = new Sta("spike12-sta", log, TimeSpan.FromSeconds(30));
SwSession? session = null;
ChildProcess? child = null;
var rows = new List<Row>();
object? cost = null, delivery = null;
string? revision = null;
var total = Stopwatch.StartNew();
void Save() => Report.Write(runFolder,
    new { runId, command, version = (int)version, revision, states, modes, settleMs, minutes = Math.Round(total.Elapsed.TotalMinutes, 1) },
    rows, delivery, cost);
try
{
    session = await SwSession.Start(sta, log, beside ? ForeignInstancePolicy.RunBesideConfirmedByUser : ForeignInstancePolicy.Refuse,
        runId, version, timeout: TimeSpan.FromMinutes(5), registeredExecutable: RegisteredExecutable(version), ct: cancelled.Token);
    revision = session.Revision;
    watch.Pin(session.Pid);
    OwnDocuments.ClaimFolder(Path.Combine(Path.GetTempPath(), $"swx{session.Pid}"));
    var probe = new Probe(session, log, watch, folder, runFolder, cancelled.Token);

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
        if (command is "all" or "matrix")
        {
            var cases = Case.All.Where(c => (only is null || only.Contains(c.Id)) && (groups is null || groups.Contains(c.Group))).ToList();
            foreach (var mode in modes)
                foreach (var state in states)
                    foreach (var test in cases)
                    {
                        cancelled.Token.ThrowIfCancellationRequested();
                        await matrix.Run(test, state, mode, settleMs);
                    }
        }
        if (command == "hand")
        {
            await UserPrompt.Step(log, "intro",
                "Bring the spike's SolidWorks up from the taskbar (the one with part, asm, drw ... under " + folder + "). " +
                "In each step do only what is asked, in the document that is already active.", false, cancelled.Token);
            foreach (var state in states)
                foreach (var step in HandStep.All.Where(s => only is null || only.Contains(s.Victim + "." + s.Id)))
                {
                    var test = new Case(step.Victim + ".hand-" + step.Id, "by-hand", step.Victim, "hand", Active: true);
                    await matrix.Run(test, state, "hand", settleMs, byHand: async () =>
                    {
                        var start = Stopwatch.GetTimestamp();
                        var saw = await UserPrompt.Step(log, step.Id, step.Ask, true, cancelled.Token);
                        return new Changed("", "done by hand" + (saw.Length > 0 ? ": " + saw : ""), start, Stopwatch.GetTimestamp(), null);
                    });
                }
        }
    }
    log.Event("run.done", new { minutes = Math.Round(total.Elapsed.TotalMinutes, 1) });
    return 0;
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
    child?.Dispose();
    Save();
    if (session is not null)
    {
        if (!Process.GetProcessById(session.Pid).HasExited)
        {
            try { await session.Run(app => Probe.CloseAllOwn(app, log)).WaitAsync(TimeSpan.FromMinutes(5)); }
            catch (Exception ex) { log.Event("run.closeFailed", new { error = ex.Message }); }
        }
        await session.Stop();
    }
    log.Event("run.dialogs", new { seen = watch.Seen });
    Console.Error.WriteLine(SessionReport.LeftRunning(runId, log));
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
