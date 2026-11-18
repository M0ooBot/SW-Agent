using System.Globalization;
using SwAgent.Core;

namespace SwAgent.Bridge;

/// <summary>
/// The bridge's command line (SPEC/01 §2, §11). Release builds take only <c>--dump-tools &lt;file&gt;</c>
/// (write the tools/list result and exit, before the mutex, the tray or the worker). Debug builds
/// also take the test switches, which Release builds refuse: <c>--instance &lt;name&gt;</c> (suffixes the
/// mutex, the agent pipe and the data root), <c>--test-headless</c> (no tray icon and no message box; the bridge quits,
/// shutting its worker down, when its standard input closes), and, forwarded to the worker,
/// <c>--sw-pid &lt;pid&gt;</c>, <c>--test-crash-at-start</c>, <c>--test-delay-open &lt;s&gt;</c> and
/// <c>--test-sleep-job</c>.
/// </summary>
/// <param name="DumpToolsPath">Where <c>--dump-tools</c> writes the tool list; null to run the bridge.</param>
/// <param name="Instance">The test instance name.</param>
/// <param name="SwPid">The only SolidWorks process the worker may attach to.</param>
/// <param name="TestCrashAtStart">The worker exits at once (restart cap test).</param>
/// <param name="TestDelayOpen">The worker holds each hidden open this long.</param>
/// <param name="TestSleepJob">The worker offers <c>test_sleep</c>, and the bridge lists it.</param>
/// <param name="TestHeadless">No tray icon and no message box (a failure is logged and the exit code is 1); the bridge quits (shutting its worker down) when its standard input closes. For tests that start the real bridge, so a run leaves no stale icon and never waits on a dialog.</param>
internal sealed record BridgeOptions(
    string? DumpToolsPath = null,
    string? Instance = null,
    int? SwPid = null,
    bool TestCrashAtStart = false,
    TimeSpan TestDelayOpen = default,
    bool TestSleepJob = false,
    bool TestHeadless = false)
{
    /// <summary>The usage text.</summary>
    public const string Usage =
        "Usage: SwAgent.Bridge [--dump-tools <file>]\n" +
        "Debug builds only: [--instance <name>] [--sw-pid <pid>] [--test-crash-at-start] [--test-delay-open <seconds>] [--test-sleep-job] [--test-headless]";

    /// <summary>Whether this build takes the test switches: Debug builds only (SPEC/01 §2).</summary>
#if DEBUG
    public const bool TestSwitchesAllowed = true;
#else
    public const bool TestSwitchesAllowed = false;
#endif

    /// <summary>The arguments the worker gets besides <c>--pipe</c>: the test switches it takes, forwarded.</summary>
    public IReadOnlyList<string> WorkerArguments()
    {
        var args = new List<string>();
        if (Instance is not null)
            args.AddRange(["--instance", Instance]);
        if (SwPid is { } pid)
            args.AddRange(["--sw-pid", pid.ToString(CultureInfo.InvariantCulture)]);
        if (TestCrashAtStart)
            args.Add("--test-crash-at-start");
        if (TestDelayOpen > TimeSpan.Zero)
            args.AddRange(["--test-delay-open", TestDelayOpen.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)]);
        if (TestSleepJob)
            args.Add("--test-sleep-job");
        return args;
    }

    /// <summary>Reads the command line.</summary>
    /// <param name="args">The arguments.</param>
    /// <param name="testSwitchesAllowed">Whether the test switches are accepted (<see cref="TestSwitchesAllowed"/>).</param>
    /// <returns>The options.</returns>
    /// <exception cref="ArgumentException">An argument is unknown, repeated, missing its value, invalid, or a test switch in a build that refuses them.</exception>
    public static BridgeOptions Parse(IReadOnlyList<string> args, bool testSwitchesAllowed)
    {
        ArgumentNullException.ThrowIfNull(args);
        var options = new BridgeOptions();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (!seen.Add(name))
                throw new ArgumentException($"{name} is given twice.");
            if (name != "--dump-tools" && !testSwitchesAllowed)
                throw new ArgumentException($"{name} is not accepted by a Release build (test switches exist in Debug builds only).");
            switch (name)
            {
                case "--dump-tools":
                    options = options with { DumpToolsPath = Value(args, ref i, name) };
                    break;
                case "--instance":
                    var instance = Value(args, ref i, name);
                    if (!InstanceName.IsValid(instance))
                        throw new ArgumentException($"--instance '{instance}' is not a valid instance name (1-32 lower-case letters, digits or '-').");
                    options = options with { Instance = instance };
                    break;
                case "--sw-pid":
                    var pidText = Value(args, ref i, name);
                    if (!int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0)
                        throw new ArgumentException($"--sw-pid must be a process id (got '{pidText}').");
                    options = options with { SwPid = pid };
                    break;
                case "--test-crash-at-start":
                    options = options with { TestCrashAtStart = true };
                    break;
                case "--test-delay-open":
                    var secondsText = Value(args, ref i, name);
                    if (!double.TryParse(secondsText, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) || seconds is <= 0 or > 3600)
                        throw new ArgumentException($"--test-delay-open must be more than 0 and at most 3600 seconds (got '{secondsText}').");
                    options = options with { TestDelayOpen = TimeSpan.FromSeconds(seconds) };
                    break;
                case "--test-sleep-job":
                    options = options with { TestSleepJob = true };
                    break;
                case "--test-headless":
                    options = options with { TestHeadless = true };
                    break;
                default:
                    throw new ArgumentException($"Unknown argument '{name}'.");
            }
        }
        return options;
    }

    private static string Value(IReadOnlyList<string> args, ref int i, string name)
    {
        if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException($"{name} needs a value.");
        return args[++i];
    }
}
