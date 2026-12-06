using System.Globalization;
#if DEBUG
using System.IO;
#endif
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge;

/// <summary>
/// The bridge's command line (SPEC/01 §2, §11; SPEC/02 §11). Every build takes <c>--dump-tools &lt;file&gt;</c>
/// (write the tools/list result and exit, before the mutex, the tray or the worker), <c>--write-tools-json
/// &lt;file&gt;</c> (write <c>tools.json</c> and exit, as early), <c>--install-pinned-knowledge</c> (install the pinned knowledge
/// package and exit, as early, SPEC/03 §13.5) and <c>--started-by-task</c> (the scheduled task's argument: a failed start
/// shows no message box). Debug builds also take the test switches, which Release
/// builds refuse: <c>--instance &lt;name&gt;</c> (suffixes the mutex, the agent pipe, the quit event and the data root),
/// <c>--test-headless</c> (no tray icon and no message box; the bridge quits, shutting its worker down, on its
/// quit event, or when the standard input it was started with closes), <c>--test-crash-after &lt;s&gt;</c> (fails fast
/// after that long, for the <c>RegisterApplicationRestart</c> check), <c>--test-commands</c> (the Debug pipe
/// commands), <c>--test-jobs</c> (the <c>test_job</c> tool, SPEC/02 §7.3), <c>--test-allow &lt;pid&gt;@&lt;start&gt;</c>
/// (repeatable) or <c>--test-allow-none</c> (the only SolidWorks every slot's worker may see, SPEC/02 §2),
/// <c>--test-slots &lt;n&gt;</c> and <c>--test-slot-sw-pid &lt;slot&gt;=&lt;pid&gt;</c> (repeatable; test slots beside
/// <c>user</c>, SPEC/02 §3.4), and, forwarded to the worker, <c>--sw-pid &lt;pid&gt;</c>, <c>--test-crash-at-start</c>,
/// <c>--test-delay-open &lt;s&gt;</c> and <c>--test-sleep-job</c>; and for knowledge (SPEC/03 §13.5, §13.6, §18.2)
/// <c>--install-knowledge-zip &lt;zip&gt;</c> (install a local package and exit), <c>--test-knowledge-feed http://localhost:&lt;port&gt;</c>
/// (the fake feed replaces GitHub), <c>--test-knowledge-pin "&lt;tag&gt; &lt;digest&gt;"</c> (its pin) and <c>--test-kit-version
/// &lt;version&gt;</c> (the Kit version a package's <c>minKit</c> is checked against). A bridge a test drives (<c>--test-commands</c>,
/// <c>--test-jobs</c>, <c>--test-slots</c>) must have <c>--sw-pid</c>, <c>--test-allow</c> or <c>--test-allow-none</c>, so its
/// workers can reach no SolidWorks the test did not choose (SPEC/02 §2).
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
/// <param name="TestJobs">List the <c>test_job</c> tool (<c>--test-jobs</c>, SPEC/02 §7.3).</param>
/// <param name="TestAllow">The Debug allow list (<c>--test-allow</c>, repeatable), or null.</param>
/// <param name="TestAllowNone">The empty Debug allow list (<c>--test-allow-none</c>): no SolidWorks at all.</param>
/// <param name="TestSlots">How many test slots run beside <c>user</c> (<c>--test-slots</c>).</param>
/// <param name="TestSlotSwPids">Each test slot's <c>--sw-pid</c> (<c>--test-slot-sw-pid</c>), by slot.</param>
/// <param name="InstallPinnedKnowledge">Install the pinned knowledge package and exit (<c>--install-pinned-knowledge</c>).</param>
/// <param name="InstallKnowledgeZipPath">Install this local package zip and exit (<c>--install-knowledge-zip</c>), or null.</param>
/// <param name="TestKnowledgeFeed">The fake feed's URL (<c>--test-knowledge-feed</c>), or null.</param>
/// <param name="TestKnowledgePin">The pin with the fake feed (<c>--test-knowledge-pin</c>), or null for the compiled one.</param>
/// <param name="TestKitVersion">The Kit version to check packages against (<c>--test-kit-version</c>), or null for the built one.</param>
/// <param name="TestDialogNoActivate">Show a review opened by a Debug test without taking focus.</param>
/// <param name="GeneratePlugin">Generate the configured local marketplaces and exit before starting the bridge.</param>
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
    bool TestCommands = false,
    bool TestJobs = false,
    IReadOnlyList<InstanceRef>? TestAllow = null,
    bool TestAllowNone = false,
    int TestSlots = 0,
    IReadOnlyDictionary<SlotId, int>? TestSlotSwPids = null,
    bool InstallPinnedKnowledge = false,
    string? InstallKnowledgeZipPath = null,
    string? TestKnowledgeFeed = null,
    string? TestKnowledgePin = null,
    string? TestKitVersion = null,
    bool TestDialogNoActivate = false,
    bool GeneratePlugin = false)
{
    /// <summary>Open Agent setup at the end of the interactive first install.</summary>
    public bool FirstRunAgentSetup { get; init; }

    /// <summary>The Debug acceptance delay before hidden model work, after releasing the visibility mutex.</summary>
    public TimeSpan TestDelayWork { get; init; }
#if DEBUG
    public bool TestApproveWrites { get; init; }

    public string? TestStudyExecutable { get; init; }
#endif

    /// <summary>The most test slots a bridge takes.</summary>
    public const int MaxTestSlots = 8;

    /// <summary>The switches a command line may repeat.</summary>
    private static readonly HashSet<string> RepeatableSwitches = new(StringComparer.Ordinal) { "--test-allow", "--test-slot-sw-pid" };

    /// <summary>The Debug allow list every slot's worker starts with (SPEC/02 §2): null for no limit, empty for none.</summary>
    public IReadOnlyList<InstanceRef>? AllowedOnly => TestAllowNone ? [] : TestAllow;

    /// <summary>The slots this bridge runs: <c>user</c>, then <c>test-1…</c>.</summary>
    public IReadOnlyList<SlotId> Slots => [SlotId.User, .. Enumerable.Range(1, TestSlots).Select(SlotId.Test)];

    /// <summary>The <c>--sw-pid</c> a slot's worker gets, or null.</summary>
    /// <param name="slot">The slot.</param>
    /// <returns>The process id.</returns>
    public int? SwPidOf(SlotId slot) => slot == SlotId.User ? SwPid : TestSlotSwPids?.GetValueOrDefault(slot) is { } pid and > 0 ? pid : null;

    /// <summary>The usage text.</summary>
    public const string Usage =
        "Usage: SwAgent.Bridge [--dump-tools <file> | --write-tools-json <file> | --install-pinned-knowledge | --generate-plugin] [--started-by-task | --first-run-agent-setup]\n" +
        "Debug builds only: [--instance <name>] [--sw-pid <pid>] [--test-crash-at-start] [--test-delay-open <seconds>] [--test-delay-work <seconds>] [--test-sleep-job] [--test-headless] [--test-crash-after <seconds>] [--test-commands] [--test-jobs]\n" +
        "  [--test-allow <pid>@<start>]... | [--test-allow-none]  [--test-slots <n>] [--test-slot-sw-pid test-<n>=<pid>]...\n" +
        "  (a --test-slot-sw-pid SolidWorks must be a disposable one the test started: SW-Agent treats it as its own, SPEC/11 section 14)\n" +
        "  [--install-knowledge-zip <zip>] [--test-knowledge-feed http://localhost:<port>] [--test-knowledge-pin \"<tag> <digest>\"] [--test-kit-version <version>] [--test-dialog-no-activate] [--test-study-executable <path>]";

    /// <summary>The switches every build takes; the rest are Debug-only test switches.</summary>
    private static readonly HashSet<string> ReleaseSwitches = new(StringComparer.Ordinal) { "--dump-tools", "--write-tools-json", "--started-by-task", "--install-pinned-knowledge", "--generate-plugin", "--first-run-agent-setup" };

    /// <summary>
    /// The arguments Windows restarts the bridge with after a crash (<c>RegisterApplicationRestart</c>, SPEC/02 §11.5):
    /// the bridge's own except for the first-run prompt, quoted for a Windows command line.
    /// </summary>
    /// <param name="args">The arguments the bridge was started with.</param>
    /// <returns>The command line without the executable.</returns>
    public static string RestartCommandLine(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return ProcessCommandLine(args.Where(arg => arg != "--first-run-agent-setup"));
    }

    internal static string ProcessCommandLine(IEnumerable<string> args) => string.Join(' ', args.Select(Quote));

    /// <summary>Whether the bridge registers for a restart after a crash: always in the product; a test instance only with <c>--test-crash-after</c>, so Windows never restarts a test bridge after its test cleaned up.</summary>
    public bool RegistersRestart => Instance is null || TestCrashAfter is not null;

    /// <summary>Whether this build takes the test switches: Debug builds only (SPEC/01 §2).</summary>
#if DEBUG
    public const bool TestSwitchesAllowed = true;
#else
    public const bool TestSwitchesAllowed = false;
#endif

    /// <summary>The arguments a slot's worker gets besides <c>--pipe</c>, <c>--slot</c> and <c>--selection</c>: the test switches it takes, forwarded.</summary>
    /// <param name="slot">The slot (its own <c>--sw-pid</c>); <c>user</c> when not given.</param>
    /// <returns>The arguments.</returns>
    public IReadOnlyList<string> WorkerArguments(SlotId slot = default)
    {
        var args = new List<string>();
        if (Instance is not null)
            args.AddRange(["--instance", Instance]);
        if (SwPidOf(slot.Value is null ? SlotId.User : slot) is { } pid)
            args.AddRange(["--sw-pid", pid.ToString(CultureInfo.InvariantCulture)]);
        if (TestCrashAtStart)
            args.Add("--test-crash-at-start");
        if (TestDelayOpen > TimeSpan.Zero)
            args.AddRange(["--test-delay-open", TestDelayOpen.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)]);
        if (TestDelayWork > TimeSpan.Zero)
            args.AddRange(["--test-delay-work", TestDelayWork.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)]);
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
            if (!seen.Add(name) && !RepeatableSwitches.Contains(name))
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
                case "--test-delay-work":
                    var secondsText = Value(args, ref i, name);
                    if (!double.TryParse(secondsText, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) || seconds is <= 0 or > 3600)
                        throw new ArgumentException($"{name} must be more than 0 and at most 3600 seconds (got '{secondsText}').");
                    var hold = TimeSpan.FromSeconds(seconds);
                    options = name == "--test-delay-open" ? options with { TestDelayOpen = hold } : options with { TestDelayWork = hold };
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
                case "--first-run-agent-setup":
                    options = options with { FirstRunAgentSetup = true };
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
#if DEBUG
                case "--test-study-executable":
                    var studyExecutable = Value(args, ref i, name);
                    if (!Path.IsPathFullyQualified(studyExecutable) ||
                        !string.Equals(Path.GetFileName(studyExecutable), "SLDWORKS.exe", StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("--test-study-executable needs the full installed SLDWORKS.exe path.");
                    options = options with { TestStudyExecutable = studyExecutable };
                    break;
                case "--test-approve-writes":
                    options = options with { TestApproveWrites = true };
                    break;
#endif
                case "--test-jobs":
                    options = options with { TestJobs = true };
                    break;
                case "--test-allow":
                    var allowText = Value(args, ref i, name);
                    if (!Endpoints.TryParseInstance(allowText, out var allowed))
                        throw new ArgumentException($"--test-allow takes <pid>@<start>, as Endpoints.FormatInstance writes it (got '{allowText}').");
                    options = options with { TestAllow = [.. options.TestAllow ?? [], new InstanceRef(allowed.Pid, allowed.Start)] };
                    break;
                case "--test-allow-none":
                    options = options with { TestAllowNone = true };
                    break;
                case "--test-slots":
                    var slotsText = Value(args, ref i, name);
                    if (!int.TryParse(slotsText, NumberStyles.None, CultureInfo.InvariantCulture, out var slots) || slots is < 1 or > MaxTestSlots)
                        throw new ArgumentException($"--test-slots must be 1 to {MaxTestSlots} (got '{slotsText}').");
                    options = options with { TestSlots = slots };
                    break;
                case "--test-slot-sw-pid":
                    var slotPidText = Value(args, ref i, name);
                    var parts = slotPidText.Split('=', 2);
                    if (parts.Length != 2 || !SlotId.TryParse(parts[0], out var testSlot) || !testSlot.IsTest
                        || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var slotPid) || slotPid <= 0)
                        throw new ArgumentException($"--test-slot-sw-pid takes test-<n>=<pid> (got '{slotPidText}').");
                    var pids = new Dictionary<SlotId, int>(options.TestSlotSwPids ?? new Dictionary<SlotId, int>());
                    if (!pids.TryAdd(testSlot, slotPid))
                        throw new ArgumentException($"--test-slot-sw-pid gives {testSlot} twice.");
                    options = options with { TestSlotSwPids = pids };
                    break;
                case "--install-pinned-knowledge":
                    options = options with { InstallPinnedKnowledge = true };
                    break;
                case "--install-knowledge-zip":
                    options = options with { InstallKnowledgeZipPath = Value(args, ref i, name) };
                    break;
                case "--test-knowledge-feed":
                    var feedText = Value(args, ref i, name);
                    if (!Uri.TryCreate(feedText, UriKind.Absolute, out var feed) || !Knowledge.KnowledgeSource.IsFeedUrl(feed))
                        throw new ArgumentException($"--test-knowledge-feed takes http://localhost:<port> (got '{feedText}').");
                    options = options with { TestKnowledgeFeed = feedText };
                    break;
                case "--test-knowledge-pin":
                    var pinText = Value(args, ref i, name);
                    try
                    {
                        _ = Knowledge.KnowledgePin.Parse(pinText);
                    }
                    catch (FormatException ex)
                    {
                        throw new ArgumentException($"--test-knowledge-pin: {ex.Message}", ex);
                    }
                    options = options with { TestKnowledgePin = pinText };
                    break;
                case "--generate-plugin":
                    options = options with { GeneratePlugin = true };
                    break;
                case "--test-dialog-no-activate":
                    options = options with { TestDialogNoActivate = true };
                    break;
                case "--test-kit-version":
                    var kitText = Value(args, ref i, name);
                    if (!SemanticVersion.TryParse(kitText, out _))
                        throw new ArgumentException($"--test-kit-version takes a SemVer version (got '{kitText}').");
                    options = options with { TestKitVersion = kitText };
                    break;
                default:
                    throw new ArgumentException($"Unknown argument '{name}'.");
            }
        }

        var runs = new[] { (options.DumpToolsPath is not null, "--dump-tools"), (options.WriteToolsJsonPath is not null, "--write-tools-json"),
            (options.InstallPinnedKnowledge, "--install-pinned-knowledge"), (options.InstallKnowledgeZipPath is not null, "--install-knowledge-zip"), (options.GeneratePlugin, "--generate-plugin") }.Where(r => r.Item1).Select(r => r.Item2).ToList();
        if (runs.Count > 1)
            throw new ArgumentException($"{string.Join(" and ", runs)} are separate runs; give one.");
        if (options.FirstRunAgentSetup && (runs.Count > 0 || options.TestHeadless || options.StartedByTask))
            throw new ArgumentException("--first-run-agent-setup needs an interactive bridge.");
        if (options.TestKnowledgePin is not null && options.TestKnowledgeFeed is null)
            throw new ArgumentException("--test-knowledge-pin is the pin of the fake feed; it needs --test-knowledge-feed.");
        // SPEC/03 §2: a test instance's package comes from the fake feed or a local zip, never from GitHub.
        if (options.InstallPinnedKnowledge && options.Instance is not null && options.TestKnowledgeFeed is null)
            throw new ArgumentException("--install-pinned-knowledge for a test instance needs --test-knowledge-feed (a test instance never downloads from GitHub; use --install-knowledge-zip).");
        if (options.TestAllow is not null && options.TestAllowNone)
            throw new ArgumentException("--test-allow and --test-allow-none are one allow list; give one.");
        // A bridge a test drives must not be able to reach any SolidWorks the test did not choose (SPEC/02 §2).
        var limited = options.SwPid is not null || options.AllowedOnly is not null;
#if DEBUG
        if (options.TestApproveWrites && (options.Instance is null || !options.TestCommands || options.TestHeadless ||
            options.SwPid is not { } approvalPid || options.TestAllow is not [var approvalTarget] || approvalTarget.Pid != approvalPid))
            throw new ArgumentException("--test-approve-writes requires a visible isolated Debug bridge with --test-commands, --sw-pid and one matching --test-allow generation.");
#endif
        foreach (var (driven, what) in new[] { (options.TestCommands, "--test-commands"), (options.TestJobs, "--test-jobs"), (options.TestSlots > 0, "--test-slots") })
        {
            if (driven && !limited)
                throw new ArgumentException($"{what} needs --sw-pid, --test-allow or --test-allow-none, so the worker of a bridge a test drives attaches to nothing else (SPEC/02 §2).");
        }
        foreach (var slot in options.TestSlotSwPids?.Keys ?? [])
        {
            if (!options.Slots.Contains(slot))
                throw new ArgumentException($"--test-slot-sw-pid names {slot}, but --test-slots {options.TestSlots} has no such slot.");
        }
        if (options.TestSlotSwPids is { } testPids && options.AllowedOnly is { } allowedGenerations)
        {
            foreach (var pinned in testPids.Values.GroupBy(pid => pid))
            {
                var matches = allowedGenerations.Count(instance => instance.Pid == pinned.Key);
                if (matches > 1)
                    throw new ArgumentException($"The exact test slot PID {pinned.Key} needs a single --test-allow generation.");
                if (matches == 1 && pinned.Count() > 1)
                    throw new ArgumentException($"The exact test slot PID {pinned.Key} can be reserved by only one slot.");
            }
        }
        foreach (var slot in options.Slots.Where(s => s.IsTest))
        {
            if (options.SwPidOf(slot) is null && options.AllowedOnly is null)
                throw new ArgumentException($"{slot} has no --test-slot-sw-pid and there is no allow list (--test-allow or --test-allow-none): its worker could attach to any SolidWorks (SPEC/02 §2).");
        }
#if DEBUG
        if (options.TestStudyExecutable is not null && (options.Instance is null || options.AllowedOnly is null))
            throw new ArgumentException("--test-study-executable requires a separate --instance and an exact allow list for the interactive worker.");
#endif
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
