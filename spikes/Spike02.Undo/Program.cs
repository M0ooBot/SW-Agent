using System.Text;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike02;

// Spike 2 — Undo (SPEC/00-phase0-spikes.md). With --edits user or both (the default) it needs the user at the terminal
// and at the spike's SolidWorks; with --edits api it runs alone. See spikes/README.md for what appears on screen, for
// how long, and which steps are the user's.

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

if (options.UserInvolved && UserPrompt.NotInteractiveReason() is { } notInteractive)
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

string runId = SpikePaths.NewRunId("spike02");
string runDir = SpikePaths.RunFolder(runId);
using var log = new JsonLog("spike02").ToFile(Path.Combine(runDir, "spike02.jsonl"));
// With the user involved the JSON log goes to the file only: the terminal is for their instructions and answers.
if (!options.UserInvolved) log.To(Console.Out);
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    if (cts.IsCancellationRequested)
    {
        // A second Ctrl+C ends the process when this handler returns: a recording scenario that has settings changed
        // gets a moment to give them back, or the user is warned loudly. The SolidWorks may be left running (README).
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

await Console.Error.WriteLineAsync($"Spike 2 (undo), run {runId}. Log: {runDir}");
if (options.InteropOnly)
{
    // Offline: no SolidWorks, nothing on screen. The same search the full run logs as undoApi.interop / interop2026.
    var found = new { interop = UndoApi.Interop(), interop2026 = UndoApi.InteropAt(UndoApi.Redist2026) };
    log.Event("undoApi.offline", found);
    await File.WriteAllTextAsync(Path.Combine(runDir, "spike02-interop.json"), JsonLog.Serialize(found, indented: true));
    return 0;
}
using var sta = new Sta("spike02-sta", log, TimeSpan.FromSeconds(10));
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
    await Console.Error.WriteLineAsync($"Spike 2 failed: {ex.Message}");
    return 1;
}
finally
{
    await Console.Error.WriteLineAsync(SessionReport.LeftRunning(runId, log));
}
