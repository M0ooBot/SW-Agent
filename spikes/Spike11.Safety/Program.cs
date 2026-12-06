using System.Diagnostics;
using Microsoft.Win32;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike11;

// SPEC/11 S0: the safety-mode spikes. One disposable SolidWorks per run, started and stopped here, beside any other
// SolidWorks (the user's, other builders'), which it never touches. Fixtures and logs go under SWAGENT_SPIKES_ROOT
// (C:\SwAgentSpikes\spec11 for these runs).
//   Spike11.Safety <2024|2026> s0a [--hold-minutes N]   the #26 fixture, opened and held for a test-instance bridge
//   Spike11.Safety <2024|2026> probes | s0b,s0c,s0d     the save-veto, hidden-export and lightweight probes
if (args.Length < 2 || args.Contains("--help", StringComparer.Ordinal))
{
    Console.WriteLine("Spike11.Safety <2024|2026> <s0a | probes | s0b,s0c,s0d (any of them, comma-separated)> [--hold-minutes N]");
    return 2;
}
var version = SwInstalls.Parse(args[0]);
string command = args[1];
string[] steps = command == "probes" ? ["s0c", "s0d", "s0b"] : command.Split(',');
if (steps.Any(s => s is not ("s0a" or "s0b" or "s0c" or "s0d")) || (steps.Contains("s0a") && steps.Length > 1))
    throw new ArgumentException($"Unknown command {command}.");
int holdMinutes = 120;
if (args is [_, _, "--hold-minutes", var minutes])
    holdMinutes = int.Parse(minutes, System.Globalization.CultureInfo.InvariantCulture);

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
    log.Event("session.ready", new { session.Pid, session.Revision, startTicks = OwnedInstances.Require(session.Pid).StartTimeUtcTicks });
    var probe = new Probe(session, log, watch, folder, runFolder, cancelled.Token);
    foreach (string step in steps)
    {
        switch (step)
        {
            case "s0a": await Fixture26.Run(probe, holdMinutes); break;
            case "s0b": await SaveVeto.Run(probe); break;
            case "s0c": await HiddenExport.Run(probe); break;
            case "s0d": await Lightweight.Run(probe); break;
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
