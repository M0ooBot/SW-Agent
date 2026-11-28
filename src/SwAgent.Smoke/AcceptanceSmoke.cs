using SwAgent.Core;

namespace SwAgent.Smoke;

/// <summary>
/// <c>SwAgent.Smoke phase-b</c> and <c>SwAgent.Smoke --acceptance</c>: SPEC/02 §16's Smoke cases in SPEC/02 §17's
/// order, and after them, for <c>--acceptance</c>, Phase A's acceptance through the existing Smoke checks (SPEC/02 §17
/// item 13, the last item: SPEC/01 §14 items 2, 3, 4, 5 and 15 through <c>worker</c> and <c>query</c>), each suite
/// with its own SolidWorks, one pass/fail table at the end. What SPEC/02 §16 leaves to the user (elevation, the
/// <c>RegisterApplicationRestart</c> check) and to <c>claude -p</c> is not run here.
/// </summary>
internal static class AcceptanceSmoke
{
    private static string PhaseBIntro(string year) => $"""
          Starts SolidWorks {year} through WMI (up to two at a time), so it does not take the keyboard focus: their
          splash, main window and welcome screen do appear on screen, behind the window you are working in.
          Builds a part, an assembly and a heavy part in a new folder under %TEMP%\SwAgentSmoke, and runs the real
          bridge and shim against Smoke's own SolidWorks only (--sw-pid, or the Debug allow list), then closes them.
          It raises boxes in Smoke's own SolidWorks and answers them itself. The journal case toggles one user
          preference (Tools > Options "search while typing") for seconds and sets it back.
          It never attaches to, closes or changes any other SolidWorks.
          Please do not open SolidWorks files, or SolidWorks' Options, while it runs.
        """;

    /// <summary><c>phase-b</c>: the cases (all, or those named), one table.</summary>
    /// <param name="options">The command line.</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> RunPhaseBAsync(SmokeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (WorkerSmoke.Prepare(options, "SwAgent.Smoke phase-b\n" + PhaseBIntro(options.SolidWorksYear) + "\n  About 10 minutes.") is { } refused)
            return refused;
        if (WorkerSmoke.FindInstall(options) is not { } install)
            return 1;
        var named = options.Cases is { Count: > 0 };
        var cases = named ? [.. PhaseBSmoke.Cases.Where(c => options.Cases!.Contains(c.Name))] : PhaseBSmoke.Cases;
        var checks = new Checks();
        await PhaseBSmoke.RunAsync(cases, named, install, checks).ConfigureAwait(false);
        return Finish(checks);
    }

    /// <summary><c>--acceptance</c>: every Phase B case, then Phase A's suites (SPEC/02 §17's order: item 13 is last), one table.</summary>
    /// <param name="options">The command line.</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> RunAsync(SmokeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        string pinZip;
        try
        {
            pinZip = KnowledgeSmoke.FindPinnedZip(options.KnowledgeZip);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        if (WorkerSmoke.Prepare(options, """
            SwAgent.Smoke --acceptance
              Phase B's cases in SPEC/02 §17's order, then Phase A's acceptance (§17 item 13: the worker and query runs,
              each with a SolidWorks of its own), and Phase C's pinned knowledge lookups through the real shim.
            """ + "\n" + PhaseBIntro(options.SolidWorksYear) + "\n  About 15 minutes.") is { } refused)
            return refused;
        if (WorkerSmoke.WorkerExe(options) is not { } workerExe)
            return 2;
        if (WorkerSmoke.FindInstall(options) is not { } install)
            return 1;
        var checks = new Checks();
        await PhaseBSmoke.RunAsync(PhaseBSmoke.Cases, named: false, install, checks).ConfigureAwait(false);
        checks.Section("A§14 items 2, 4, 15 (Smoke worker)");
        await WorkerSmoke.RunSuiteAsync(WorkerSmoke.RunChecksAsync, workerExe, install, checks).ConfigureAwait(false);
        checks.Section("A§14 items 3, 15 (Smoke query)");
        await WorkerSmoke.RunSuiteAsync(async (sw, fixtures, worker, rows) =>
        {
            await QuerySmoke.RunChecksAsync(sw, fixtures, worker, rows).ConfigureAwait(false);
            rows.Section("C§18.3 pinned knowledge lookups");
            await KnowledgeSmoke.RunAsync(sw.Pid, pinZip, rows).ConfigureAwait(false);
        }, workerExe, install, checks).ConfigureAwait(false);
        checks.EndSection();
        return Finish(checks);
    }

    private static int Finish(Checks checks)
    {
        checks.Print();
        Console.WriteLine();
        Console.WriteLine("Not run here: SPEC/02 §17 items 7, 8 (end-to-end tests and claude -p), 10 (elevation, by hand), 12 (unit and end-to-end tests),");
        Console.WriteLine("and §16's RegisterApplicationRestart check (by hand). Logs: " + Path.GetDirectoryName(DataRoot.ForCurrentUser("smoke").Root) + "\\SwAgentData-smoke*\\logs");
        return !checks.AllPassed ? 1 : checks.AnyWaiting ? 4 : 0;
    }
}
