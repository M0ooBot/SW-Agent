using System.Text;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike01;

// Spike 1 — Kill mid-call (SPEC/00-phase0-spikes.md). See spikes/README.md for what appears on screen and for how long.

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
catch (Exception ex) when (ex is ArgumentException or FormatException)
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

string runId = SpikePaths.NewRunId("spike01");
string runDir = SpikePaths.RunFolder(runId);
using var log = new JsonLog("parent").To(Console.Out).ToFile(Path.Combine(runDir, "spike01.jsonl"));
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    if (cts.IsCancellationRequested)
    {
        // A second Ctrl+C ends the process at once, printing nothing more; the SolidWorks it started may be left
        // running (README: its PID is in the log and in state\owned).
        log.Event("run.abortedByUser");
        return;
    }
    e.Cancel = true; // let the finally blocks close SolidWorks
    log.Event("run.cancelRequested");
    Console.Error.WriteLine("Cancelling: closing the SolidWorks this run started (Ctrl+C again to abandon it).");
    cts.Cancel();
};

await Console.Error.WriteLineAsync($"Spike 1 (kill mid-call), run {runId}. Log: {runDir}");
using var sta = new Sta("parent-sta", log, TimeSpan.FromSeconds(10));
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
    await Console.Error.WriteLineAsync($"Spike 1 failed: {ex.Message}");
    return 1;
}
finally
{
    await Console.Error.WriteLineAsync(SessionReport.LeftRunning(runId, log));
}
