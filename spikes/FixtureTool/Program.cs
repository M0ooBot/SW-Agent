using System.Globalization;
using SwAgent.Spikes;

// FixtureTool create     [--version 2026] [--out <folder>] [--heavy-target-seconds 3] [--run-beside-existing-solidworks]
// FixtureTool older-part [--out <folder>] [--run-beside-existing-solidworks]
//
// Starts SolidWorks (2026 by default; 2024 for older-part), builds the fixtures through the API, and closes that
// SolidWorks again. Spike 1 makes its own fixtures; this tool is for the other spikes (spike 8 points --out at a
// folder under \\wsl.localhost\...) and for the older-version part, which SPEC/00 makes in a separate, announced
// SolidWorks 2024 session.

const string Usage = "usage: FixtureTool create|older-part [--version 2026] [--out <folder>] [--heavy-target-seconds S] [--run-beside-existing-solidworks]";
if (args.Length == 0 || args[0] is not ("create" or "older-part"))
{
    await Console.Error.WriteLineAsync(Usage);
    return 2;
}

string mode = args[0];
var policy = ForeignInstancePolicy.Refuse;
var version = mode == "older-part" ? SwVersion.Sw2024 : SwVersion.Sw2026;
string? output = null;
double heavySeconds = new FixtureOptions().HeavyTargetSeconds;
for (int i = 1; i < args.Length; i++)
{
    string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
    switch (args[i])
    {
        case "--run-beside-existing-solidworks": policy = ForeignInstancePolicy.RunBesideConfirmedByUser; break;
        case "--version": version = SwInstalls.Parse(Next()); break;
        case "--out": output = Next(); break;
        case "--heavy-target-seconds": heavySeconds = double.Parse(Next(), CultureInfo.InvariantCulture); break;
        default:
            await Console.Error.WriteLineAsync($"unknown option {args[i]}\n{Usage}");
            return 2;
    }
}
if (mode == "older-part" && version != SwVersion.Sw2024)
{
    await Console.Error.WriteLineAsync("older-part is made by SolidWorks 2024 only.");
    return 2;
}

try { _ = SpikePaths.Root; }
catch (InvalidOperationException ex)
{
    await Console.Error.WriteLineAsync(ex.Message);
    return 2;
}

string runId = SpikePaths.NewRunId(mode == "create" ? "fixtures" : "older-part");
output ??= SpikePaths.FixturesFolder(runId);
using var log = new JsonLog("fixture-tool").To(Console.Out).ToFile(Path.Combine(SpikePaths.RunFolder(runId), "fixtures.jsonl"));
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    if (cts.IsCancellationRequested)
    {
        log.Event("run.abortedByUser"); // a second Ctrl+C ends the process at once
        return;
    }
    e.Cancel = true; // let the finally block close SolidWorks
    log.Event("run.cancelRequested");
    Console.Error.WriteLine("Cancelling: closing the SolidWorks this run started (Ctrl+C again to abandon it).");
    cts.Cancel();
};

using var sta = new Sta("fixture-tool-sta", log, TimeSpan.FromSeconds(10));
SwSession? sw = null;
try
{
    sw = await SwSession.Start(sta, log, policy, runId, version, ct: cts.Token);
    if (mode == "create")
        await Fixtures.Create(sw, output, log, new FixtureOptions { HeavyTargetSeconds = heavySeconds }, cts.Token);
    else
        await Fixtures.CreateOlderVersionPart(sw, output, log);
    await Console.Error.WriteLineAsync($"Fixtures in {output}");
    return 0;
}
catch (OperationCanceledException)
{
    log.Event("run.cancelled");
    await Console.Error.WriteLineAsync("Cancelled.");
    return 130;
}
catch (SolidWorksAlreadyRunningException ex)
{
    log.Event("run.refused", new { reason = ex.Message });
    await Console.Error.WriteLineAsync(ex.Message);
    return 3;
}
catch (Exception ex)
{
    log.Event("run.failed", new { error = ex.Message, type = ex.GetType().FullName, stack = ex.ToString() });
    await Console.Error.WriteLineAsync($"FixtureTool failed: {ex.Message}");
    return 1;
}
finally
{
    if (sw is not null)
    {
        try { await sw.Stop(); }
        catch (Exception ex) { log.Event("sw.stopFailed", new { pid = sw.Pid, error = ex.Message }); }
    }
    await Console.Error.WriteLineAsync(SessionReport.LeftRunning(runId, log));
}
