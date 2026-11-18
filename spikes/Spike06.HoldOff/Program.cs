using System.Text;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike06;

// Spike 6 — Input hold-off (SPEC/00-phase0-spikes.md). Needs the user at the terminal, at the spike's SolidWorks and at
// another app. See spikes/README.md for what appears on screen, for how long, and which steps are the user's. The
// hold-off itself lives in the worker (Spike06.Worker), which dies with this process (kill-on-close job).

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

if (UserPrompt.NotInteractiveReason() is { } notInteractive)
{
    await Console.Error.WriteLineAsync(notInteractive);
    return 2;
}

try { _ = SpikePaths.Root; }
catch (InvalidOperationException ex)
{
    await Console.Error.WriteLineAsync(ex.Message);
    return 2;
}

string runId = SpikePaths.NewRunId("spike06");
string runDir = SpikePaths.RunFolder(runId);
using var log = new JsonLog("spike06").ToFile(Path.Combine(runDir, "spike06.jsonl"));
// The JSON log goes to the file only: the terminal is for the user's instructions (stderr) and their answers.
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    if (cts.IsCancellationRequested)
    {
        // A second Ctrl+C ends the process when this handler returns: CommandInProgress, if the spike set it, is set
        // back first (bounded), or the user is warned loudly. The worker, and with it any hold-off, dies with this
        // process (kill-on-close job). The SolidWorks it started may be left running (README).
        log.Event("run.abortedByUser");
        CommandInProgressGuard.ClearBlocking(TimeSpan.FromSeconds(30));
        PendingRestore.WaitOrWarn(TimeSpan.Zero);
        return;
    }
    e.Cancel = true; // let the finally blocks close SolidWorks
    log.Event("run.cancelRequested");
    Console.Error.WriteLine("Cancelling: closing the SolidWorks this run started (Ctrl+C again to abandon it).");
    cts.Cancel();
};

AppDomain.CurrentDomain.ProcessExit += (_, _) =>
{
    CommandInProgressGuard.ClearBlocking(TimeSpan.FromSeconds(10));
    PendingRestore.WaitOrWarn(TimeSpan.Zero);
};

await Console.Error.WriteLineAsync($"Spike 6 (input hold-off), run {runId}. Log: {runDir}");
using var sta = new Sta("spike06-sta", log, TimeSpan.FromSeconds(10));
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
    await Console.Error.WriteLineAsync($"Spike 6 failed: {ex.Message}");
    return 1;
}
finally
{
    await Console.Error.WriteLineAsync(SessionReport.LeftRunning(runId, log));
}
