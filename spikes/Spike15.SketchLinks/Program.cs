using System.Reflection;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike11;
using SwAgent.Spikes.Spike15;

// Sketch relations whose entities are not all in the sketch (Convert Entities, Offset Entities, Intersection Curve).
// One disposable SolidWorks, generated files only. The caller holds the measuring lock.
// A case is shape:where, or shape:where:noise for the states that leave the part alone.
//   Spike15.SketchLinks <2024|2026> --host <label>=<SwAgent.Host.dll> [--host ...] [--cases a,b] [--no-tamper] [--run-beside-existing-solidworks]
var version = SwInstalls.Parse(args[0]);
var policy = ForeignInstancePolicy.Refuse;
var hosts = new List<(string Label, string Dll)>();
var cases = Matrix.Names;
var tamper = true;
for (var i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--host" when args[++i].Split('=', 2) is [var label, var dll]: hosts.Add((label, dll)); break;
        case "--cases": cases = args[++i].Split(','); break;
        case "--no-tamper": tamper = false; break;
                case "--run-beside-existing-solidworks": policy = ForeignInstancePolicy.RunBesideConfirmedByUser; break;
        default: Console.Error.WriteLine($"Unknown option {args[i]}."); return 2;
    }
}
var runId = SpikePaths.NewRunId($"spike15-{(int)version}");
var folder = SpikePaths.FixturesFolder(runId);
var runFolder = SpikePaths.RunFolder(runId);
Directory.CreateDirectory(folder);
Directory.CreateDirectory(runFolder);
using var log = new JsonLog("spike15").ToFile(Path.Combine(runFolder, "spike15.jsonl"));
using var cancelled = new CancellationTokenSource(TimeSpan.FromMinutes(22));
using var watch = new DialogWatch(log);
using var sta = new Sta("spike15-sta", log, TimeSpan.FromSeconds(10));
Console.WriteLine($"run {runFolder}");
var readers = hosts.Select(h => new ContentReader(h.Label, h.Dll)).ToList();
SwSession? session = null;
try
{
    session = await SwSession.Start(sta, log, policy, runId, version, ct: cancelled.Token);
    watch.Pin(session.Pid);
    OwnDocuments.ClaimFolder(Path.Combine(Path.GetTempPath(), $"swx{session.Pid}"));
    Console.WriteLine($"SolidWorks {session.Revision} pid {session.Pid}");
    var probe = new Probe(session, log, watch, folder, runFolder, cancelled.Token);
    var matrix = new Matrix(probe, readers, tamper);
    foreach (var name in cases)
    {
        cancelled.Token.ThrowIfCancellationRequested();
        watch.CloseUnexpected = TimeSpan.FromSeconds(20);
        try
        {
            await probe.Run(name, app =>
            {
                if (name.StartsWith("cost:", StringComparison.Ordinal)) matrix.Cost(app, name[5..]);
                else matrix.Run(app, name);
            }, 8);
        }
        catch (Exception error) when (error is not (TimeoutException or OperationCanceledException))
        {
            matrix.Say(name, "case-failed", error.ToString());
        }
        await session.Run(app => Probe.CloseAllOwn(app, log)).WaitAsync(TimeSpan.FromMinutes(2), cancelled.Token);
    }
    return 0;
}
finally
{
    if (session is not null) await session.Stop();
    Console.WriteLine(SessionReport.LeftRunning(runId, log));
}
