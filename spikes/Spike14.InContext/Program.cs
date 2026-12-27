using System.Reflection;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike11;
using SwAgent.Spikes.Spike14;

// Sketch relations whose entities are not all in the sketch (Convert Entities, Offset Entities, Intersection Curve).
// One disposable SolidWorks, generated files only. The caller holds the measuring lock.
//   Spike14.InContext <2024|2026> --host <SwAgent.Host.dll> [--cases a,b] [--no-tamper] [--run-beside-existing-solidworks]
var version = SwInstalls.Parse(args[0]);
var policy = ForeignInstancePolicy.Refuse;
string? host = null;
var cases = Matrix.Names;
var tamper = true;
var noise = false;
for (var i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--host": host = args[++i]; break;
        case "--cases": cases = args[++i].Split(','); break;
        case "--no-tamper": tamper = false; break;
        case "--noise": noise = true; break;
        case "--run-beside-existing-solidworks": policy = ForeignInstancePolicy.RunBesideConfirmedByUser; break;
        default: Console.Error.WriteLine($"Unknown option {args[i]}."); return 2;
    }
}
var runId = SpikePaths.NewRunId($"spike14-{(int)version}");
var folder = SpikePaths.FixturesFolder(runId);
var runFolder = SpikePaths.RunFolder(runId);
Directory.CreateDirectory(folder);
Directory.CreateDirectory(runFolder);
using var log = new JsonLog("spike14").ToFile(Path.Combine(runFolder, "spike14.jsonl"));
using var cancelled = new CancellationTokenSource(TimeSpan.FromMinutes(22));
using var watch = new DialogWatch(log);
using var sta = new Sta("spike14-sta", log, TimeSpan.FromSeconds(10));
Console.WriteLine($"run {runFolder}");
var reader = new ContentReader(host!);
SwSession? session = null;
try
{
    session = await SwSession.Start(sta, log, policy, runId, version, ct: cancelled.Token);
    watch.Pin(session.Pid);
    OwnDocuments.ClaimFolder(Path.Combine(Path.GetTempPath(), $"swx{session.Pid}"));
    Console.WriteLine($"SolidWorks {session.Revision} pid {session.Pid}");
    var probe = new Probe(session, log, watch, folder, runFolder, cancelled.Token);
    var matrix = new Matrix(probe, reader, tamper);
    foreach (var name in cases)
    {
        cancelled.Token.ThrowIfCancellationRequested();
        watch.CloseUnexpected = TimeSpan.FromSeconds(20);
        try
        {
            await probe.Run(name, app =>
            {
                if (name.StartsWith("cost:", StringComparison.Ordinal)) matrix.Cost(app, name[5..]);
                else matrix.Run(app, name, noise);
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
