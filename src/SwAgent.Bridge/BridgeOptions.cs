using System.Globalization;
using SwAgent.Core;

namespace SwAgent.Bridge;

/// <summary>
/// The bridge's command line (SPEC/01 §2, §11; SPEC/02 §11). Every build takes <c>--dump-tools &lt;file&gt;</c>
/// (write the tools/list result and exit, before the mutex, the tray or the worker), <c>--write-tools-json
/// &lt;file&gt;</c> (write <c>tools.json</c> and exit, as early) and <c>--started-by-task</c> (the scheduled task's
/// argument: a failed start shows no message box). Debug builds also take the test switches, which Release
/// builds refuse: <c>--instance &lt;name&gt;</c> (suffixes the mutex, the agent pipe, the quit event and the data root),
/// <c>--test-headless</c> (no tray icon and no message box; the bridge quits, shutting its worker down, on its
/// quit event, or when the standard input it was started with closes), <c>--test-crash-after &lt;s&gt;</c> (fails fast
/// after that long, for the <c>RegisterApplicationRestart</c> check), <c>--test-commands</c> (the Debug pipe
/// commands; needs <c>--sw-pid</c>, SPEC/02 §2), and, forwarded to the worker, <c>--sw-pid &lt;pid&gt;</c>,
/// <c>--test-crash-at-start</c>, <c>--test-delay-open &lt;s&gt;</c> and <c>--test-sleep-job</c>.
/// </summary>
/// <param name="DumpToolsPath">Where <c>--dump-tools</c> writes the tool list; null to run the bridge.</param>
/// <param name="Instance">The test instance name.</param>
/// <param name="SwPid">The only SolidWorks process the worker may attach to.</param>
/// <param name="TestCrashAtStart">The worker exits at once (restart cap test).</param>
/// <param name="TestDelayOpen">The worker holds each hidden open this long.</param>
/// <param name="TestSleepJob">The worker offers <c>test_sleep</c>, and the bridge lists it.</param>
/// <param name="TestHeadless">No tray icon and no message box (a failure is logged and the exit code is 1); the bridge quits (shutting its worker down) on its quit event, or when the standard input it was started with closes. For tests that start the real bridge, so a run leaves no stale icon and never waits on a dialog.</param>
/// <param name="WriteToolsJsonPath">Where <c>--write-tools-json</c> writes <c>tools.json</c>; null to run the bridge.</param>
/// <param name="StartedByTask">Started by the scheduled task (<c>--started-by-task</c>): a failed start is logged and written to <c>start-failed.json</c>, with no message box.</param>
/// <param name="TestCrashAfter">Fail fast this long after the start (<c>--test-crash-after</c>); a test instance registers <c>RegisterApplicationRestart</c> only with it.</param>
/// <param name="TestCommands">Serve the Debug pipe commands (<c>--test-commands</c>, the <c>test</c> role).</param>
internal sealed record BridgeOptions(
    string? DumpToolsPath = null,
    string? Instance = null,
    int? SwPid = null,
    bool TestCrashAtStart = false,
    TimeSpan TestDelayOpen = default,
    bool TestSleepJob = false,
    bool TestHeadless = false,
    string? WriteToolsJsonPath = null,
    bool StartedByTask = false,
    TimeSpan? TestCrashAfter = null,
    bool TestCommands = false)
{
    /// <summary>The usage text.</summary>
    public const string Usage =
        "Usage: SwAgent.Bridge [--dump-tools <file> | --write-tools-json <file>] [--started-by-task]\n" +
        "Debug builds only: [--instance <name>] [--sw-pid <pid>] [--test-crash-at-start] [--test-delay-open <seconds>] [--test-sleep-job] [--test-headless] [--test-crash-after <seconds>] [--test-commands]";

    /// <summary>The switches every build takes; the rest are Debug-only test switches.</summary>
    private static readonly HashSet<string> ReleaseSwitches = new(StringComparer.Ordinal) { "--dump-tools", "--write-tools-json", "--started-by-task" };

    /// <summary>
    /// The arguments Windows restarts the bridge with after a crash (<c>RegisterApplicationRestart</c>, SPEC/02 §11.5):
    /// the bridge's own, as given, quoted for a Windows command line.
    /// </summary>
    /// <param name="args">The arguments the bridge was started with.</param>
    /// <returns>The command line without the executable.</returns>
    public static string RestartCommandLine(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return string.Join(' ', args.Select(Quote));
    }

    /// <summary>Whether the bridge registers for a restart after a crash: always in the product; a test instance only with <c>--test-crash-after</c>, so Windows never restarts a test bridge after its test cleaned up.</summary>
    public bool RegistersRestart => Instance is null || TestCrashAfter is not null;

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
            if (!ReleaseSwitches.Contains(name) && !testSwitchesAllowed)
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
                case "--write-tools-json":
                    options = options with { WriteToolsJsonPath = Value(args, ref i, name) };
                    break;
                case "--started-by-task":
                    options = options with { StartedByTask = true };
                    break;
                case "--test-crash-after":
                    var crashText = Value(args, ref i, name);
                    if (!double.TryParse(crashText, NumberStyles.Float, CultureInfo.InvariantCulture, out var crash) || crash is <= 0 or > 86400)
                        throw new ArgumentException($"--test-crash-after must be more than 0 and at most 86400 seconds (got '{crashText}').");
                    options = options with { TestCrashAfter = TimeSpan.FromSeconds(crash) };
                    break;
                case "--test-commands":
                    options = options with { TestCommands = true };
                    break;
                default:
                    throw new ArgumentException($"Unknown argument '{name}'.");
            }
        }

        if (options.DumpToolsPath is not null && options.WriteToolsJsonPath is not null)
            throw new ArgumentException("--dump-tools and --write-tools-json are separate runs; give one.");
        // A bridge a test drives must not be able to reach any SolidWorks (SPEC/02 §2).
        if (options.TestCommands && options.SwPid is null)
            throw new ArgumentException("--test-commands needs --sw-pid, so the worker of a bridge a test drives attaches to nothing else (SPEC/02 §2).");
        return options;
    }

    private static string Quote(string argument)
    {
        if (argument.Length > 0 && argument.AsSpan().IndexOfAny(' ', '\t', '"') < 0)
            return argument;
        var quoted = new System.Text.StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            quoted.Append('\\', c == '"' ? (backslashes * 2) + 1 : backslashes);
            backslashes = 0;
            quoted.Append(c);
        }
        quoted.Append('\\', backslashes * 2).Append('"');
        return quoted.ToString();
    }

    private static string Value(IReadOnlyList<string> args, ref int i, string name)
    {
        if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException($"{name} needs a value.");
        return args[++i];
    }
}
