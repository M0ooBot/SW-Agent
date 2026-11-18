namespace SwAgent.Smoke;

/// <summary>What Smoke was asked to do.</summary>
/// <param name="Command">The command (<c>worker</c>).</param>
/// <param name="Yes">Skip the "go on?" question (the user agreed beforehand).</param>
/// <param name="RunBesideExisting">Go on when another SolidWorks is running (it is never touched).</param>
/// <param name="WorkerPath">The worker executable, when not next to Smoke.</param>
internal sealed record SmokeOptions(string Command, bool Yes, bool RunBesideExisting, string? WorkerPath);

/// <summary>
/// Tests and measurements against a SolidWorks 2026 that Smoke starts itself (SPEC/01 §2, §13).
/// Every run shows SolidWorks windows: run it only with the user's consent.
/// </summary>
internal static class Program
{
    private const string Usage = """
        Usage: SwAgent.Smoke worker [--yes] [--run-beside-existing-solidworks] [--worker <SwAgent.Host.exe>]
          worker   the worker (build step 3) against a SolidWorks 2026 Smoke starts and closes itself
        Exit codes: 0 all passed, 1 a check failed, 2 bad arguments, 3 refused (another SolidWorks is running), 130 not confirmed.
        """;

    /// <summary>Runs Smoke.</summary>
    /// <param name="args">The command line.</param>
    /// <returns>The exit code.</returns>
    private static int Main(string[] args)
    {
        if (Parse(args) is not { } options)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }
        return options.Command switch
        {
            "worker" => WorkerSmoke.RunAsync(options).GetAwaiter().GetResult(),
            _ => 2,
        };
    }

    private static SmokeOptions? Parse(string[] args)
    {
        if (args.Length == 0 || args[0] != "worker")
            return null;
        bool yes = false, beside = false;
        string? worker = null;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--yes":
                    yes = true;
                    break;
                case "--run-beside-existing-solidworks":
                    beside = true;
                    break;
                case "--worker" when i + 1 < args.Length:
                    worker = args[++i];
                    break;
                default:
                    return null;
            }
        }
        return new SmokeOptions(args[0], yes, beside, worker);
    }
}
