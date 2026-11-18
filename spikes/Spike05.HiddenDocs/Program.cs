using System.Text;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike05;

// Spike 5 — Hidden documents and the user (SPEC/00-phase0-spikes.md). Needs the user at the terminal and at the
// spike's SolidWorks. See spikes/README.md for what appears on screen, for how long, and which steps are the user's.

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

string runId = SpikePaths.NewRunId("spike05");
string runDir = SpikePaths.RunFolder(runId);
using var log = new JsonLog("spike05").ToFile(Path.Combine(runDir, "spike05.jsonl"));
// The JSON log goes to the file only: the terminal is for the user's instructions (stderr) and their answers.
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    if (cts.IsCancellationRequested)
    {
        // A second Ctrl+C ends the process when this handler returns: give document visibility back first (bounded),
        // so SolidWorks is never left opening documents hidden, and say so loudly if that failed. The SolidWorks itself
        // may be left running (README).
        log.Event("run.abortedByUser");
        if (VisibilityWindow.IsActive) Console.Error.WriteLine("Abandoning the run: giving document visibility back first (up to 30 s)...");
        if (!VisibilityWindow.RestoreActiveBlocking(TimeSpan.FromSeconds(30)))
        {
            VisibilityWindow.WarnNotRestored();
            Console.Error.WriteLine(SessionReport.LeftRunning(runId, log));
        }
        return;
    }
    e.Cancel = true; // let the finally blocks restore visibility and close SolidWorks
    log.Event("run.cancelRequested");
    Console.Error.WriteLine("Cancelling: restoring document visibility and closing the SolidWorks this run started (Ctrl+C again to abandon it).");
    cts.Cancel();
};
AppDomain.CurrentDomain.ProcessExit += (_, _) =>
{
    if (!VisibilityWindow.RestoreActiveBlocking(TimeSpan.FromSeconds(10))) VisibilityWindow.WarnNotRestored();
};

await Console.Error.WriteLineAsync($"Spike 5 (hidden documents and the user), run {runId}. Log: {runDir}");
using var sta = new Sta("spike05-sta", log, TimeSpan.FromSeconds(10));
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
    await Console.Error.WriteLineAsync($"Spike 5 failed: {ex.Message}");
    return 1;
}
finally
{
    await Console.Error.WriteLineAsync(SessionReport.LeftRunning(runId, log));
}
