using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using SwAgent.Core.Ipc;

namespace SwAgent.Smoke;

/// <summary>Prompts for one hand action at a time, with all SolidWorks COM work in the pinned worker.</summary>
internal static class UndoProbe
{
    private const string OriginalFeature = "Boss-Extrude1";
    private const string RenamedFeature = "PhaseDUndoRename";
    private const double ToleranceMetres = 0.0000001;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public static async Task<int> RunAsync(string[] args)
    {
        int pid = 0;
        string? worker = null, fixtureRun = null;
        for (var i = 0; i + 1 < args.Length; i += 2)
        {
            switch (args[i])
            {
                case "--sw-pid" when pid == 0 && int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed):
                    pid = parsed;
                    break;
                case "--fixture-run" when fixtureRun is null:
                    fixtureRun = args[i + 1];
                    break;
                case "--worker" when worker is null:
                    worker = args[i + 1];
                    break;
                default:
                    return Usage();
            }
        }
        if (args.Length % 2 != 0 || pid <= 0 || string.IsNullOrWhiteSpace(fixtureRun))
            return Usage();
        if (WorkerSmoke.WorkerExe(new SmokeOptions("undo-probe", false, false, worker)) is not { } exe)
            return 2;

        try
        {
            using var process = Process.GetProcessById(pid);
            if (!string.Equals(process.ProcessName, "SLDWORKS", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"PID {pid} is not SolidWorks.");
            var start = new DateTimeOffset(process.StartTime);
            var runId = "undo-" + Guid.NewGuid().ToString("N")[..24];
            await using var driver = await WorkerDriver.StartAsync(exe, pid, runId).ConfigureAwait(false);
            var ready = await driver.ReadyAsync(Timeout).ConfigureAwait(false);
            if (ready.State != ConnectionState.Attached || driver.LastState is not { } state || state.SwPid != pid || state.SwStart != start)
                throw new InvalidOperationException($"Worker did not attach to SolidWorks PID {pid} started {start:O}.");
            Console.WriteLine(JsonSerializer.Serialize(new { runId, pid, start, state.Revision, fixtureRun }));

            await RunJobAsync(driver, "prepared", new { action = "prepare", fixtureRun, pid }).ConfigureAwait(false);
            var baseline = await SampleAsync(driver, "dimensionBaseline", "open", "dimension").ConfigureAwait(false);
            RequireBaseline(baseline);
            var stillBaseline = await SampleAsync(driver, "dimensionBaselineRepeat", "sample", "dimension").ConfigureAwait(false);
            if (baseline.GetRawText() != stillBaseline.GetRawText())
                throw new InvalidOperationException("The dimension baseline changed before the first hand action.");
            var original = Depth(baseline);
            var targetMm = Math.Round(original * 1000 + 5, 3);
            var target = targetMm / 1000;
            Prompt(FormattableString.Invariant($"In dimension.SLDPRT, show the Boss-Extrude1 dimensions, open the depth dimension's Modify box, enter {targetMm:0.###}mm, commit it and finish the rebuild. Then press Enter here."));
            var edited = await SampleAsync(driver, "dimensionModified", "sample", "dimension").ConfigureAwait(false);
            if (Math.Abs(Depth(edited) - target) > ToleranceMetres)
                throw new InvalidOperationException("The Modify-box action did not produce the requested depth.");

            Prompt("In dimension.SLDPRT, press Ctrl+S once and wait for the save to finish. Then press Enter here.");
            var saved = await SampleAsync(driver, "dimensionSaved", "sample", "dimension").ConfigureAwait(false);
            if (saved.GetProperty("saveFlag").GetBoolean() || Math.Abs(Depth(saved) - target) > ToleranceMetres ||
                SameFileStat(edited, saved))
                throw new InvalidOperationException("The dimension fixture did not show a clean saved state with the edited depth.");

            Prompt("In dimension.SLDPRT, press Ctrl+Z once and wait for SolidWorks. Then press Enter here.");
            var undone = await SampleAsync(driver, "dimensionUndoAfterSave", "sample", "dimension").ConfigureAwait(false);
            _ = Depth(undone);
            var reopened = await SampleAsync(driver, "dimensionReopenedFromDisk", "reopen", "dimension").ConfigureAwait(false);
            RequireBaseline(reopened);
            if (Math.Abs(Depth(reopened) - target) > ToleranceMetres || !SameFileStat(saved, reopened))
                throw new InvalidOperationException("The reopened dimension fixture did not match the saved depth and file metadata.");

            var rename = await SampleAsync(driver, "renameBaseline", "open", "rename").ConfigureAwait(false);
            RequireBaseline(rename);
            var stillRename = await SampleAsync(driver, "renameBaselineRepeat", "sample", "rename").ConfigureAwait(false);
            if (rename.GetRawText() != stillRename.GetRawText())
                throw new InvalidOperationException("The rename baseline changed before the first hand action.");
            Prompt($"In rename.SLDPRT's FeatureManager tree, select {OriginalFeature}, press F2, type {RenamedFeature} and press Enter to commit the name. Then press Enter here.");
            var renamed = await SampleAsync(driver, "renameModified", "sample", "rename").ConfigureAwait(false);
            if (renamed.GetProperty("featureName").GetString() != RenamedFeature || !SameFileStat(rename, renamed))
                throw new InvalidOperationException("The rename control requires the committed new name and unchanged file metadata before undo.");

            Prompt("In rename.SLDPRT, press Ctrl+Z once before saving and wait for SolidWorks. Then press Enter here.");
            var renameUndo = await SampleAsync(driver, "renameUndoBeforeSave", "sample", "rename").ConfigureAwait(false);
            if (renameUndo.GetProperty("featureName").GetString() is not (OriginalFeature or RenamedFeature) ||
                !SameFileStat(rename, renameUndo))
                throw new InvalidOperationException("The rename undo did not leave either expected name with unchanged file metadata.");
            await SampleAsync(driver, "renameClosed", "close", "rename").ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or TimeoutException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static int Usage()
    {
        Console.Error.WriteLine("Usage: SwAgent.Smoke undo-probe --sw-pid <pid> --fixture-run <spike02-run-id> [--worker <SwAgent.Host.exe>]");
        return 2;
    }

    private static void Prompt(string instruction)
    {
        Console.WriteLine(instruction);
        if (Console.ReadLine() is null)
            throw new IOException("Input closed before the hand action was confirmed.");
    }

    private static Task<JsonElement> SampleAsync(WorkerDriver driver, string step, string action, string fixture) =>
        RunJobAsync(driver, step, new { action, fixture });

    private static async Task<JsonElement> RunJobAsync(WorkerDriver driver, string step, object args)
    {
        var id = await driver.SendTestJobAsync("undoProbe", args).ConfigureAwait(false);
        var (result, _) = await driver.ResultAsync(id, Timeout).ConfigureAwait(false);
        if (result is not { Ok: true, Value: { } value })
            throw new InvalidOperationException($"{step} failed: {result.Error?.Message}");
        Console.WriteLine(JsonSerializer.Serialize(new { step, jobId = id.ToString(), observedUtc = DateTimeOffset.UtcNow, value }));
        return value;
    }

    private static double Depth(JsonElement sample) => sample.GetProperty("depthMetres").GetDouble();

    private static void RequireBaseline(JsonElement sample)
    {
        if (sample.GetProperty("saveFlag").GetBoolean() || sample.GetProperty("featureName").GetString() != OriginalFeature)
            throw new InvalidOperationException("The fresh copy must be clean and have the original feature name.");
        _ = Depth(sample);
    }

    private static bool SameFileStat(JsonElement left, JsonElement right) =>
        left.GetProperty("fileBytes").GetInt64() == right.GetProperty("fileBytes").GetInt64() &&
        left.GetProperty("lastWriteUtc").GetDateTime() == right.GetProperty("lastWriteUtc").GetDateTime();
}
