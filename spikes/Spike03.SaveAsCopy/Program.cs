using System.Text;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike03;

// Spike 3 — SaveAs copy and replace (SPEC/00-phase0-spikes.md). No step needs the user. See spikes/README.md for what
// appears on screen and for how long.

if (args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine(Options.Usage);
    return 0;
}

Options options;
try
{
    options = Options.Parse(args);
}
catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
{
    await Console.Error.WriteLineAsync(ex.Message);
    await Console.Error.WriteLineAsync(Options.Usage);
    return 2;
}

try { Console.OutputEncoding = new UTF8Encoding(false); }
catch (IOException) { /* no console: output is redirected and already a byte stream */ }

try { _ = SpikePaths.Root; }
catch (InvalidOperationException ex)
{
    await Console.Error.WriteLineAsync(ex.Message);
    return 2;
}

string runId = SpikePaths.NewRunId("spike03");
string runDir = SpikePaths.RunFolder(runId);
using var log = new JsonLog("spike03").To(Console.Out).ToFile(Path.Combine(runDir, "spike03.jsonl"));
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    if (cts.IsCancellationRequested)
    {
        // A second Ctrl+C ends the process when this handler returns: a hidden open in progress gets a moment to give
        // document visibility back, or the user is warned loudly. The SolidWorks it started may be left running (README).
        log.Event("run.abortedByUser");
        PendingRestore.WaitOrWarn(TimeSpan.FromSeconds(30));
        return;
    }
    e.Cancel = true; // let the finally blocks close SolidWorks
    log.Event("run.cancelRequested");
    Console.Error.WriteLine("Cancelling: closing the SolidWorks this run started (Ctrl+C again to abandon it).");
    cts.Cancel();
};

AppDomain.CurrentDomain.ProcessExit += (_, _) => PendingRestore.WaitOrWarn(TimeSpan.FromSeconds(10));

await Console.Error.WriteLineAsync($"Spike 3 (SaveAs copy and replace), run {runId}. Log: {runDir}");
using var sta = new Sta("spike03-sta", log, TimeSpan.FromSeconds(10));
var runner = new Runner(options, log, sta, runId, runDir, cts.Token);
try
{
    int code = await runner.Run();
    await Console.Error.WriteLineAsync($"Done. Summary: {Path.Combine(runDir, Runner.SummaryFile)}");
    return code;
}
catch (SolidWorksAlreadyRunningException ex)
{
    log.Event("run.refused", new { reason = ex.Message, ex.Running });
    await Console.Error.WriteLineAsync(ex.Message);
    return 3;
}
catch (OperationCanceledException)
{
    log.Event("run.cancelled");
    await Console.Error.WriteLineAsync("Cancelled.");
    return 130;
}
catch (Exception ex)
{
    log.Event("run.failed", new { error = ex.Message, type = ex.GetType().FullName, stack = ex.ToString() });
    await Console.Error.WriteLineAsync($"Spike 3 failed: {ex.Message}");
    return 1;
}
finally
{
    await Console.Error.WriteLineAsync(SessionReport.LeftRunning(runId, log));
}
