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
internal sealed record SmokeOptions(string Command, bool Yes, bool RunBesideExisting, string? WorkerPath, string? Instance = null, string? LogsDir = null, int Slowest = 10);

/// <summary>
/// Tests and measurements against a SolidWorks 2026 that Smoke starts itself (SPEC/01 §2, §13),
/// and the timing report (§12). Every run that starts SolidWorks shows SolidWorks windows: run it
/// only with the user's consent.
/// </summary>
internal static class Program
{
    private const string Usage = """
        Usage: SwAgent.Smoke worker [--yes] [--run-beside-existing-solidworks] [--worker <SwAgent.Host.exe>]
               SwAgent.Smoke query  [--yes] [--run-beside-existing-solidworks] [--worker <SwAgent.Host.exe>]
               SwAgent.Smoke --timing-report [--instance <name> | --logs <folder>] [--slowest <n>]
          worker           the worker (build step 3) against a SolidWorks 2026 Smoke starts and closes itself
          query            sw_query (SPEC/01 §14 item 3) through the worker, and the deadline kill through the real bridge, against Smoke's own SolidWorks 2026
          --timing-report  per-tool medians and the slowest calls from the bridge's timing log (no SolidWorks)
        Exit codes: 0 all passed, 1 a check failed (or no timing log), 2 bad arguments, 3 refused (another SolidWorks is running), 130 not confirmed.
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
            if (Parse(args) is not { } options)
            {
                Console.Error.WriteLine(Usage);
                return 2;
            }
            return options.Command switch
            {
                "worker" => WorkerSmoke.RunAsync(options).GetAwaiter().GetResult(),
                "query" => QuerySmoke.RunAsync(options).GetAwaiter().GetResult(),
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
        if (args.Length == 0 || args[0] is not ("worker" or "query" or "--timing-report"))
            return null;
        var report = args[0] == "--timing-report";
        bool yes = false, beside = false;
        string? worker = null, instance = null, logs = null;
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
                case "--worker" when !report && i + 1 < args.Length:
                    worker = args[++i];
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
        return new SmokeOptions(args[0], yes, beside, worker, instance, logs, slowest);
    }
}
