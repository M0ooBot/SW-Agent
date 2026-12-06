using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike11;
using SwAgent.Spikes.Spike51;

// Issue #51: subscribing several handlers to an assembly document's events crashes SolidWorks the first time per
// session. One disposable SolidWorks per run, started and stopped here, beside any other SolidWorks (the user's,
// other builders'), which it never touches. Fixtures and logs go under SWAGENT_SPIKES_ROOT.
//   Spike51.EventSink <2024|2026> build-simple                 a two-part assembly, saved, for later sessions
//   Spike51.EventSink <2024|2026> build-26                     the #26-shaped fixture (Spike11 Fixture26), saved
//   Spike51.EventSink <2024|2026> matrix --variant V --target simple|fixture26 --reuse <fixture folder>
//       open the fixture in this fresh session, subscribe variant V to the first assembly (the session's first
//       document event subscription), wait, raise custom-property and selection events, count the callbacks,
//       subscribe the next assemblies (fixture26), then unsubscribe everything.
if (args.Length < 2 || args.Contains("--help", StringComparer.Ordinal))
{
    Console.WriteLine("Spike51.EventSink <2024|2026> <build-simple | build-26 | build-drawing | matrix> [--variant V] [--target simple|fixture26|drawing] [--reuse dir] [--settle-seconds N] [--pre-delay-ms N]");
    return 2;
}
var version = SwInstalls.Parse(args[0]);
string command = args[1];
string variant = "interop15", target = "simple";
string? reuse = null;
int settle = 8, preDelayMs = 0;
for (int i = 2; i + 1 < args.Length; i += 2)
{
    switch (args[i])
    {
        case "--variant": variant = args[i + 1]; break;
        case "--target": target = args[i + 1]; break;
        case "--reuse": reuse = Path.GetFullPath(args[i + 1]); break;
        case "--settle-seconds": settle = int.Parse(args[i + 1], System.Globalization.CultureInfo.InvariantCulture); break;
        case "--pre-delay-ms": preDelayMs = int.Parse(args[i + 1], System.Globalization.CultureInfo.InvariantCulture); break;
        default: throw new ArgumentException($"Unknown option {args[i]}.");
    }
}
if (command is not ("build-simple" or "build-26" or "build-drawing" or "matrix")) throw new ArgumentException($"Unknown command {command}.");
if (command == "matrix" && ((reuse is null && target is not ("simple-built" or "simple-s0")) || !Variants.All.Contains(variant) || target is not ("simple" or "simple-built" or "simple-s0" or "fixture26" or "drawing")))
    throw new ArgumentException("matrix needs --reuse, a known --variant and --target simple|fixture26.");

string runId = SpikePaths.NewRunId($"spike51-{command}-{(command == "matrix" ? variant.Replace('+', '_') + "-" + target + "-" : "")}{(int)version}");
string folder = SpikePaths.FixturesFolder(runId);
string runFolder = SpikePaths.RunFolder(runId);
Directory.CreateDirectory(runFolder);
using var log = new JsonLog("spike51").To(Console.Out).ToFile(Path.Combine(runFolder, "spike51.jsonl"));
using var cancelled = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    if (cancelled.IsCancellationRequested) return;
    e.Cancel = true;
    cancelled.Cancel();
};
log.Event("run.begin", new { runId, command, variant, target, reuse, version = (int)version, folder, runFolder });
using var watch = new DialogWatch(log);
using var sta = new Sta("spike51-sta", log, TimeSpan.FromSeconds(10));
SwSession? session = null;
try
{
    session = await SwSession.Start(sta, log, ForeignInstancePolicy.RunBesideConfirmedByUser, runId, version,
        timeout: TimeSpan.FromMinutes(5), registeredExecutable: RegisteredExecutable(version), gracefulOnly: true,
        ct: cancelled.Token);
    watch.Pin(session.Pid);
    OwnDocuments.ClaimFolder(Path.Combine(Path.GetTempPath(), $"swx{session.Pid}"));
    log.Event("session.ready", new { session.Pid, session.Revision, startTicks = OwnedInstances.Require(session.Pid).StartTimeUtcTicks });
    var probe = new Probe(session, log, watch, folder, runFolder, cancelled.Token);
    switch (command)
    {
        case "build-simple": await Matrix.BuildSimple(probe); break;
        case "build-26": await Fixture26.Run(probe, holdMinutes: 0); break;
        case "build-drawing": await Matrix.BuildDrawing(probe); break;
        case "matrix": await Matrix.Run(probe, variant, target, reuse ?? "", settle, preDelayMs); break;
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
        bool alive = !Process.GetProcessById(session.Pid).HasExited;
        log.Event("run.alive", new { alive });
        if (alive)
        {
            try { await session.Run(app => Probe.CloseAllOwn(app, log)).WaitAsync(TimeSpan.FromMinutes(2)); }
            catch (Exception ex) { log.Event("run.closeFailed", new { error = ex.Message }); }
        }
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
