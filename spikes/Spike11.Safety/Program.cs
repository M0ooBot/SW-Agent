using System.Diagnostics;
using Microsoft.Win32;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike11;

// SPEC/11 S0: the safety-mode spikes. One disposable SolidWorks per run, started and stopped here, beside any other
// SolidWorks (the user's, other builders'), which it never touches. Fixtures and logs go under SWAGENT_SPIKES_ROOT
// (C:\SwAgentSpikes\spec11 for these runs).
//   Spike11.Safety <2024|2026> s0a [--hold-minutes N] [--reuse <dir>]   the #26 fixture, opened and held for a bridge
//   Spike11.Safety <2024|2026> probes | s0b,s0c,s0d     the save-veto, hidden-export and lightweight probes
//   Spike11.Safety <2024|2026> s3 --reuse <s0a dir> [--hold-minutes N]   S3 acceptance: the #26 fixture plus a lightweight one, held
//   Spike11.Safety <2024|2026> s4a-export | s4a-reparse | s4a-context [--hold-minutes N]   the S4a acceptance fixtures, held for a bridge
//   Spike11.Safety <2024|2026> s4b-loaded | s4b-session [--hold-minutes N]   the S4b acceptance fixtures, held for a bridge
//   Spike11.Safety <2024|2026> s6-standalone | s6-gaps [--hold-minutes N]   the S6 follow-up fixtures (docs/spikes/spec11-s6-route-gaps.md)
if (args.Length < 2 || args.Contains("--help", StringComparer.Ordinal))
{
    Console.WriteLine("Spike11.Safety <2024|2026> <s0a | probes | s0b,s0c,s0d (any of them, comma-separated)> [--hold-minutes N] [--reuse <earlier s0a fixture folder>]");
    return 2;
}
var version = SwInstalls.Parse(args[0]);
string command = args[1];
string[] steps = command == "probes" ? ["s0c", "s0d", "s0b"] : command.Split(',');
if (steps.Any(s => s is not ("s0a" or "s0a-advise" or "s0a-simple" or "s0b" or "s0c" or "s0d" or "s3" or "s4a-export" or "s4a-reparse" or "s4a-context" or "s4b-loaded" or "s4b-session" or "s6-standalone" or "s6-gaps")) ||
    (steps.Any(s => s.StartsWith("s0a", StringComparison.Ordinal) || s == "s3" || s.StartsWith("s4a", StringComparison.Ordinal) || s.StartsWith("s4b", StringComparison.Ordinal) || s.StartsWith("s6", StringComparison.Ordinal)) && steps.Length > 1))
    throw new ArgumentException($"Unknown command {command}.");
int holdMinutes = 120;
string? reuse = null;
string[] adviseOrder = [];
string[] unloadAddIns = [];
for (int i = 2; i + 1 < args.Length; i += 2)
{
    switch (args[i])
    {
        case "--hold-minutes": holdMinutes = int.Parse(args[i + 1], System.Globalization.CultureInfo.InvariantCulture); break;
        case "--reuse": reuse = Path.GetFullPath(args[i + 1]); break;
        case "--order": adviseOrder = args[i + 1].Split(','); break;
        case "--unload-addins": unloadAddIns = args[i + 1].Split(','); break;
        case "--events": Fixture26.EventFilter = [.. args[i + 1].Split(',')]; break;
        default: throw new ArgumentException($"Unknown option {args[i]}.");
    }
}

string runId = SpikePaths.NewRunId($"spike11-{command.Replace(',', '-')}-{(int)version}");
string folder = SpikePaths.FixturesFolder(runId);
string runFolder = SpikePaths.RunFolder(runId);
Directory.CreateDirectory(runFolder);
using var log = new JsonLog("spike11").To(Console.Out).ToFile(Path.Combine(runFolder, "spike11.jsonl"));
using var cancelled = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    if (cancelled.IsCancellationRequested) return;
    e.Cancel = true;
    cancelled.Cancel();
};
log.Event("run.begin", new { runId, command, version = (int)version, folder, runFolder });
using var watch = new DialogWatch(log);
using var sta = new Sta("spike11-sta", log, TimeSpan.FromSeconds(10));
SwSession? session = null;
try
{
    session = await SwSession.Start(sta, log, ForeignInstancePolicy.RunBesideConfirmedByUser, runId, version,
        timeout: TimeSpan.FromMinutes(5), registeredExecutable: RegisteredExecutable(version), gracefulOnly: true,
        ct: cancelled.Token);
    watch.Pin(session.Pid);
    // Virtual components of this instance live as temporary copies under %TEMP%\swx<pid>\VC~~ (S0a).
    OwnDocuments.ClaimFolder(Path.Combine(Path.GetTempPath(), $"swx{session.Pid}"));
    log.Event("session.ready", new { session.Pid, session.Revision, startTicks = OwnedInstances.Require(session.Pid).StartTimeUtcTicks });
    foreach (var addIn in unloadAddIns)
    {
        // Session only: ISldWorks.UnloadAddIn leaves the add-in's startup setting alone.
        int unloaded = await session.Run(app => app.UnloadAddIn(addIn));
        log.Event("session.addInUnloaded", new { addIn, unloaded });
    }
    var probe = new Probe(session, log, watch, folder, runFolder, cancelled.Token);
    foreach (string step in steps)
    {
        switch (step)
        {
            case "s0a": await Fixture26.Run(probe, holdMinutes, reuse); break;
            case "s0a-simple": await Fixture26.AdviseSimple(probe); break;
            case "s0a-advise": await Fixture26.Advise(probe, reuse ?? throw new ArgumentException("s0a-advise needs --reuse."), adviseOrder); break;
            case "s0b": await SaveVeto.Run(probe); break;
            case "s0c": await HiddenExport.Run(probe); break;
            case "s0d": await Lightweight.Run(probe); break;
            case "s3": await ObservedReadFixture.Run(probe, holdMinutes, reuse); break;
            case "s4a-export": await S4aFixtures.Export(probe, holdMinutes); break;
            case "s4a-reparse": await S4aFixtures.Reparse(probe, holdMinutes); break;
            case "s4a-context": await S4aFixtures.Context(probe, holdMinutes); break;
            case "s4b-loaded": await S4bFixtures.Loaded(probe, holdMinutes); break;
            case "s4b-session": await S4bFixtures.Session(probe, holdMinutes); break;
            case "s6-standalone": await S4aFixtures.Standalone(probe, holdMinutes); break;
            case "s6-gaps": await S4aFixtures.Gaps(probe, holdMinutes); break;
        }
    }
    log.Event("run.done");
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
    if (session is not null)
    {
        try { await session.Run(app => Probe.CloseAllOwn(app, log)).WaitAsync(TimeSpan.FromMinutes(2)); }
        catch (Exception ex) { log.Event("run.closeFailed", new { error = ex.Message }); }
        await session.Stop();
    }
    log.Event("run.dialogs", new { seen = watch.Seen });
    Console.Error.WriteLine(SessionReport.LeftRunning(runId, log));
}

static string RegisteredExecutable(SwVersion version)
{
    string key = $@"SOFTWARE\SolidWorks\SOLIDWORKS {(int)version}\Setup";
    using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
    using var setup = machine.OpenSubKey(key);
    if (setup?.GetValue("SolidWorks Folder") is not string folder || !Path.IsPathFullyQualified(folder))
        throw new InvalidOperationException($@"No absolute SolidWorks Folder in HKLM\{key}.");
    string executable = Path.Combine(folder, "SLDWORKS.exe");
    var file = FileVersionInfo.GetVersionInfo(executable);
    if (file.FileMajorPart != SwInstalls.Major(version))
        throw new InvalidOperationException($"Unexpected registered SolidWorks executable version {file.FileVersion}.");
    return executable;
}