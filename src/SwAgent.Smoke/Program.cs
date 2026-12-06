using SwAgent.Core;

namespace SwAgent.Smoke;

/// <summary>What Smoke was asked to do.</summary>
/// <param name="Command">The command (<c>worker</c>, <c>query</c> or <c>--timing-report</c>).</param>
/// <param name="Yes">Skip the "go on?" question (the user agreed beforehand).</param>
/// <param name="RunBesideExisting">Go on when another SolidWorks is running (it is never touched).</param>
/// <param name="WorkerPath">The worker executable, when not next to Smoke.</param>
/// <param name="Instance">For <c>--timing-report</c>: the bridge's test instance whose log to read.</param>
/// <param name="LogsDir">For <c>--timing-report</c>: a logs folder to read instead.</param>
/// <param name="Slowest">For <c>--timing-report</c>: how many of the slowest calls to list.</param>
/// <param name="Cases">For <c>phase-b</c>: the cases asked for by name (<c>--case</c>), or empty for all.</param>
/// <param name="KnowledgeZip">For acceptance, the downloaded ZIP of the pinned knowledge release.</param>
/// <param name="SolidWorksYear">The release of SolidWorks Smoke starts for its own fixtures.</param>
internal sealed record SmokeOptions(string Command, bool Yes, bool RunBesideExisting, string? WorkerPath, string? Instance = null, string? LogsDir = null, int Slowest = 10, IReadOnlyList<string>? Cases = null, string? KnowledgeZip = null, string SolidWorksYear = SolidWorksInstall.DefaultYear);

/// <summary>
/// Tests and measurements against a SolidWorks that Smoke starts itself (SPEC/01 §2, §13),
/// and the timing report (§12). Every run that starts SolidWorks shows SolidWorks windows: run it
/// only with the user's consent.
/// </summary>
internal static class Program
{
    private static readonly string Usage = """
        Usage: SwAgent.Smoke worker [--sw-year <2024|2026>] [--yes] [--run-beside-existing-solidworks] [--worker <SwAgent.Host.exe>]
               SwAgent.Smoke query  [--sw-year <2024|2026>] [--yes] [--run-beside-existing-solidworks] [--worker <SwAgent.Host.exe>]
               SwAgent.Smoke phase-b [--sw-year <2024|2026>] [--yes] [--run-beside-existing-solidworks] [--case <name>]...
               SwAgent.Smoke --acceptance [--sw-year <2024|2026>] [--yes] [--run-beside-existing-solidworks] [--worker <SwAgent.Host.exe>] [--knowledge-zip <path>]
               SwAgent.Smoke --timing-report [--instance <name> | --logs <folder>] [--slowest <n>]
               SwAgent.Smoke undo-probe --sw-pid <pid> --fixture-run <spike02-run-id> [--worker <SwAgent.Host.exe>]
               SwAgent.Smoke recipe-evidence <pid> <start-iso-O> <material-library> <distro> <db-checkout>
                       <candidate-zip> <package-version> <zip-sha256> <new-evidence-directory>
               SwAgent.Smoke write-recipe-evidence <pid> <start-iso-O> <spike02-run-id> <db-checkout>
                       <candidate-zip> <package-version> <zip-sha256> <new-evidence-directory>
               SwAgent.Smoke assembly-timing <pid> <start-iso-O> <new-timing-log> [--reads-only] [--idle-pairs]
               SwAgent.Smoke start-solidworks [--sw-year <2024|2026>]
                       starts a disposable SolidWorks, answers its known informational startup messages, prints its pid and start ticks, leaves it running
          --sw-year        SolidWorks release Smoke starts for its own fixtures (default 2026)
          worker           the worker (build step 3) against a SolidWorks Smoke starts and closes itself
          query            sw_query (SPEC/01 §14 item 3) through the worker, and the deadline kill through the real bridge, against Smoke's own SolidWorks
          phase-b          SPEC/02 §16's cases through the real bridge and shim, in §17's order, against SolidWorks instances Smoke starts;
                           --case runs only those named (also one that needs batch B4 when the bridge lacks it): CASES
          --acceptance     Phase B, Phase A's worker and query checks, and Phase C's pinned knowledge lookups in one report
          --timing-report  per-tool medians and the slowest calls from the bridge's timing log (no SolidWorks)
        Exit codes: 0 all passed, 1 a check failed (or no timing log), 2 bad arguments, 3 refused (another SolidWorks is running),
                    4 every check passed but cases waited (they need batch B4), 130 not confirmed.
        """;

    /// <summary>Runs Smoke.</summary>
    /// <param name="args">The command line.</param>
    /// <returns>The exit code.</returns>
    private static int Main(string[] args)
    {
        // The report quotes the spec (§, …); the console's legacy code page would print them as '?' or '.'.
        // The code page belongs to the console, which outlives Smoke: it is set back afterwards.
        var previous = Console.OutputEncoding;
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        try
        {
            if (args.Length > 0 && args[0] == "ui-ownership-probe")
                return UiOwnershipProbe.RunAsync(args[1..]).GetAwaiter().GetResult();
            if (args.Length > 0 && args[0] == "undo-probe")
                return UndoProbe.RunAsync(args[1..]).GetAwaiter().GetResult();
            if (args.Length > 0 && args[0] == "recipe-evidence")
                return RecipeEvidenceSmoke.RunAsync(args[1..]).GetAwaiter().GetResult();
            if (args.Length > 0 && args[0] == "write-recipe-evidence")
                return WriteRecipeSmoke.RunAsync(args[1..]).GetAwaiter().GetResult();
            if (args.Length > 0 && args[0] == "extension-modal-fixture")
                return ExtensionModalFixture.RunAsync(args[1..]).GetAwaiter().GetResult();
            if (args.Length > 0 && args[0] == "assembly-timing")
                return AssemblyTimingSmoke.RunAsync(args[1..]).GetAwaiter().GetResult();
            if (args.Length > 0 && args[0] == "start-solidworks")
                return StartSolidWorksCommand.RunAsync(args[1..]).GetAwaiter().GetResult();
            if (Parse(args) is not { } options)
            {
                Console.Error.WriteLine(Usage.Replace("CASES", string.Join(", ", PhaseBSmoke.Cases.Select(c => c.Name)), StringComparison.Ordinal));
                return 2;
            }
            return options.Command switch
            {
                "worker" => WorkerSmoke.RunAsync(options).GetAwaiter().GetResult(),
                "query" => QuerySmoke.RunAsync(options).GetAwaiter().GetResult(),
                "phase-b" => AcceptanceSmoke.RunPhaseBAsync(options).GetAwaiter().GetResult(),
                "--acceptance" => AcceptanceSmoke.RunAsync(options).GetAwaiter().GetResult(),
                "--timing-report" => TimingReport.Run(options.LogsDir ?? DataRoot.ForCurrentUser(options.Instance).LogsDir, options.Slowest),
                _ => 2,
            };
        }
        finally
        {
            Console.OutputEncoding = previous;
        }
    }

    private static SmokeOptions? Parse(string[] args)
    {
        if (args.Length == 0 || args[0] is not ("worker" or "query" or "phase-b" or "--acceptance" or "--timing-report"))
            return null;
        var report = args[0] == "--timing-report";
        var cases = new List<string>();
        bool yes = false, beside = false;
        string? worker = null, instance = null, logs = null, knowledgeZip = null, swYear = null;
        var slowest = 10;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--yes" when !report:
                    yes = true;
                    break;
                case "--run-beside-existing-solidworks" when !report:
                    beside = true;
                    break;
                case "--case" when args[0] == "phase-b" && i + 1 < args.Length && PhaseBSmoke.Cases.Any(c => c.Name == args[i + 1]) && !cases.Contains(args[i + 1]):
                    cases.Add(args[++i]);
                    break;
                case "--worker" when !report && i + 1 < args.Length:
                    worker = args[++i];
                    break;
                case "--sw-year" when !report && swYear is null && i + 1 < args.Length && args[i + 1] is "2024" or "2026":
                    swYear = args[++i];
                    break;
                case "--knowledge-zip" when args[0] == "--acceptance" && i + 1 < args.Length && knowledgeZip is null:
                    knowledgeZip = args[++i];
                    break;
                case "--instance" when report && i + 1 < args.Length && logs is null && InstanceName.IsValid(args[i + 1]):
                    instance = args[++i];
                    break;
                case "--logs" when report && i + 1 < args.Length && instance is null:
                    logs = args[++i];
                    break;
                case "--slowest" when report && i + 1 < args.Length && int.TryParse(args[i + 1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n):
                    slowest = n;
                    i++;
                    break;
                default:
                    return null;
            }
        }
        return new SmokeOptions(args[0], yes, beside, worker, instance, logs, slowest, cases, knowledgeZip, swYear ?? SolidWorksInstall.DefaultYear);
    }
}
