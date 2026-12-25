using System.Globalization;
using Microsoft.Win32;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike11;
using SwAgent.Spikes.Spike13;

// docs/spikes/checked-write-refusals.md section 6: the live facts behind the three refusals of checked writes. One disposable
// SolidWorks, started and stopped here, and generated files only. A failing experiment does not stop the others.
//   Spike13.Refusals <2024|2026> [--only 3a,3b,...] [--hand] [--run-beside-existing-solidworks]
if (args.Length < 1 || args.Contains("--help", StringComparer.Ordinal))
{
    Console.WriteLine("Spike13.Refusals <2024|2026> [--only " + string.Join(",", Experiments.Names) +
        "] [--hand] [--run-beside-existing-solidworks]");
    return 2;
}
var version = SwInstalls.Parse(args[0]);
var policy = ForeignInstancePolicy.Refuse;
string[] only = Experiments.Names;
bool hand = false;
string? held = null;
for (int i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--only" when i + 1 < args.Length: only = args[++i].Split(','); break;
        case "--hand": hand = true; break;
        case "--under-lock" when i + 1 < args.Length: held = args[++i]; break;
        case "--run-beside-existing-solidworks": policy = ForeignInstancePolicy.RunBesideConfirmedByUser; break;
        default: Console.Error.WriteLine($"Unknown option {args[i]}."); return 2;
    }
}
if (only.Any(name => !Experiments.Names.Contains(name, StringComparer.Ordinal)))
{
    Console.Error.WriteLine("Unknown experiment. Known: " + string.Join(",", Experiments.Names));
    return 2;
}
if (hand && UserPrompt.NotInteractiveReason() is { } reason)
{
    Console.Error.WriteLine(reason);
    return 2;
}

using var measuring = MeasuringLock.TryTake(held);
if (measuring is null)
{
    Console.Error.WriteLine($"{MeasuringLock.Path} exists: someone is measuring. The spike did not start.");
    return 3;
}

string runId = SpikePaths.NewRunId($"spike13-{(int)version}");
string folder = SpikePaths.FixturesFolder(runId);
string runFolder = SpikePaths.RunFolder(runId);
Directory.CreateDirectory(folder);
Directory.CreateDirectory(runFolder);
using var log = new JsonLog("spike13").To(Console.Out).ToFile(System.IO.Path.Combine(runFolder, "spike13.jsonl"));
using var cancelled = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    if (cancelled.IsCancellationRequested) return;
    e.Cancel = true;
    cancelled.Cancel();
};
log.Event("run.begin", new { runId, version = (int)version, only, hand, folder, runFolder });
using var watch = new DialogWatch(log);
using var sta = new Sta("spike13-sta", log, TimeSpan.FromSeconds(10));
SwSession? session = null;
var verdicts = new Verdicts(log);
try
{
    session = await SwSession.Start(sta, log, policy, runId, version, timeout: TimeSpan.FromMinutes(5),
        registeredExecutable: RegisteredExecutable(version), ct: cancelled.Token);
    watch.Pin(session.Pid);
    OwnDocuments.ClaimFolder(System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"swx{session.Pid}"));
    log.Event("session.ready", new { session.Pid, session.Revision });
    var probe = new Probe(session, log, watch, folder, runFolder, cancelled.Token);
    var experiments = new Experiments(probe, verdicts);
    foreach (string name in only)
    {
        cancelled.Token.ThrowIfCancellationRequested();
        watch.CloseUnexpected = TimeSpan.FromSeconds(20);
        log.Event("experiment.begin", new { name });
        try
        {
            await experiments.Run(name, hand);
            log.Event("experiment.done", new { name });
        }
        catch (Exception ex) when (ex is not (TimeoutException or OperationCanceledException or RestoreFailedException))
        {
            verdicts.Add(name, "Did the experiment run to its end?", "no", new { error = ex.ToString() });
        }
        await session.Run(app => Probe.CloseAllOwn(app, log)).WaitAsync(TimeSpan.FromMinutes(2), cancelled.Token);
        if (await session.ReadForeignDocuments(TimeSpan.FromSeconds(30)) is not { Count: 0 })
            throw new InvalidOperationException("Documents the spike did not make may be open; the run stops.");
        if (await session.Run(app => Probe.Docs(app).Count) != 0)
            throw new InvalidOperationException($"Documents stayed open after experiment {name}; the next one could not be trusted.");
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
    verdicts.Write(System.IO.Path.Combine(runFolder, "spike13-summary.json"));
    if (session is not null) await session.Stop();
    Console.Error.WriteLine(SessionReport.LeftRunning(runId, log));
}

static string RegisteredExecutable(SwVersion version)
{
    string key = $@"SOFTWARE\SolidWorks\SOLIDWORKS {(int)version}\Setup";
    using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
    using var setup = machine.OpenSubKey(key);
    if (setup?.GetValue("SolidWorks Folder") is not string folder || !System.IO.Path.IsPathFullyQualified(folder))
        throw new InvalidOperationException($@"No absolute SolidWorks Folder in HKLM\{key}.");
    string executable = System.IO.Path.Combine(folder, "SLDWORKS.exe");
    var file = System.Diagnostics.FileVersionInfo.GetVersionInfo(executable);
    if (file.FileMajorPart != SwInstalls.Major(version))
        throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
            $"Unexpected registered SolidWorks executable version {file.FileVersion}."));
    return executable;
}
