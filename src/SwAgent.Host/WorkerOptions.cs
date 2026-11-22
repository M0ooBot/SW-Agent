using System.Globalization;
using SwAgent.Core;
using SwAgent.Core.Ipc;

namespace SwAgent.Host;

/// <summary>
/// The worker's command line (SPEC/01 §2, §5.1, §5.4; SPEC/02 §4.1): <c>--pipe &lt;name&gt;</c>, the private pipe the
/// bridge created; <c>--slot &lt;id&gt;</c>, required, the instance slot it serves (its journal file);
/// <c>--selection &lt;json&gt;</c>, the slot's instance choice at start (a pin, other slots' instances,
/// and in Debug builds an allow list); and <c>--recovering</c> when the bridge starts it after its predecessor was
/// killed or crashed while running a job or a replay. Debug builds also take the test switches the
/// bridge forwards, which Release builds refuse: <c>--instance &lt;name&gt;</c>, <c>--sw-pid &lt;pid&gt;</c>, <c>--test-crash-at-start</c>,
/// <c>--test-delay-open &lt;s&gt;</c>, <c>--test-sleep-job</c>.
/// </summary>
/// <param name="PipeName">The private pipe, <c>SwAgent-worker-&lt;guid&gt;</c> (without <c>\\.\pipe\</c>).</param>
/// <param name="Instance">The test instance name: its data root is <c>SwAgentData-&lt;name&gt;</c>.</param>
/// <param name="SwPid">The only SolidWorks process to attach to, overriding the ranking (tests start their own).</param>
/// <param name="TestCrashAtStart">Exit at once with <see cref="ExitCodes.TestCrash"/>, before connecting.</param>
/// <param name="TestDelayOpen">Hold each hidden open this long once visibility and the immediate ownership inventory are recorded, to exercise worker recovery.</param>
/// <param name="TestSleepJob">Offer the <c>test_sleep</c> tool.</param>
/// <param name="Recovering">
/// The predecessor was killed or crashed while running a job or a replay (SPEC/01 §5.4): the worker
/// reports <c>recovery {stage: waiting}</c> before it binds SolidWorks' moniker, then replays.
/// </param>
/// <param name="RecoveringInstance">With <paramref name="Recovering"/>: the SolidWorks the predecessor was attached to, which the worker waits for.</param>
internal sealed record WorkerOptions(
    string PipeName,
    string? Instance = null,
    int? SwPid = null,
    bool TestCrashAtStart = false,
    TimeSpan TestDelayOpen = default,
    bool TestSleepJob = false,
    bool Recovering = false,
    (int Pid, DateTimeOffset Start)? RecoveringInstance = null)
{
    /// <summary>The Debug acceptance delay before hidden model work, after releasing the visibility mutex.</summary>
    public TimeSpan TestDelayWork { get; init; }

    /// <summary>The instance slot the worker serves (<c>--slot</c>, required).</summary>
    public SlotId Slot { get; init; } = SlotId.User;

    /// <summary>The slot's instance choice at start (<c>--selection</c>); <see cref="SelectionMessage.None"/> when absent.</summary>
    public SelectionMessage Selection { get; init; } = SelectionMessage.None;

    /// <summary>The usage text.</summary>
    public const string Usage =
        "Usage: SwAgent.Host --pipe SwAgent-worker-<guid> --slot <user|test-n> [--selection <json>] [--recovering [--recovering-instance <pid>@<start ticks>]]\n" +
        "Debug builds only: [--instance <name>] [--sw-pid <pid>] [--test-crash-at-start] [--test-delay-open <seconds>] [--test-delay-work <seconds>] [--test-sleep-job]\n" +
        "The worker is started by SwAgent.Bridge; it is not meant to be run by hand.";

    /// <summary>Whether this build takes the test switches: Debug builds only (SPEC/01 §2).</summary>
#if DEBUG
    public const bool TestSwitchesAllowed = true;
#else
    public const bool TestSwitchesAllowed = false;
#endif

    /// <summary>Reads the command line.</summary>
    /// <param name="args">The arguments.</param>
    /// <param name="testSwitchesAllowed">Whether the test switches are accepted (<see cref="TestSwitchesAllowed"/>).</param>
    /// <returns>The options.</returns>
    /// <exception cref="ArgumentException">An argument is unknown, repeated, missing its value, invalid, or a test switch in a build that refuses them.</exception>
    public static WorkerOptions Parse(IReadOnlyList<string> args, bool testSwitchesAllowed)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? pipe = null;
        string? instance = null;
        int? swPid = null;
        var crash = false;
        TimeSpan delay = default;
        TimeSpan workDelay = default;
        var sleep = false;
        var recovering = false;
        (int Pid, DateTimeOffset Start)? recoveringInstance = null;
        SlotId? slot = null;
        SelectionMessage? selection = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (!seen.Add(name))
                throw new ArgumentException($"{name} is given twice.");
            if (name is not ("--pipe" or WorkerSwitches.Slot or WorkerSwitches.Selection or Endpoints.WorkerRecoveringSwitch or Endpoints.WorkerRecoveringInstanceSwitch) && !testSwitchesAllowed)
                throw new ArgumentException($"{name} is not accepted by a Release build (test switches exist in Debug builds only).");
            switch (name)
            {
                case "--pipe":
                    pipe = Value(args, ref i, name);
                    if (!pipe.StartsWith(Endpoints.WorkerPipePrefix, StringComparison.Ordinal)
                        || pipe.Length == Endpoints.WorkerPipePrefix.Length
                        || !pipe[Endpoints.WorkerPipePrefix.Length..].All(char.IsAsciiHexDigit))
                        throw new ArgumentException($"--pipe must be {Endpoints.WorkerPipePrefix}<hex guid> (got '{pipe}').");
                    break;
                case WorkerSwitches.Slot:
                    var slotText = Value(args, ref i, name);
                    slot = SlotId.TryParse(slotText, out var parsedSlot) ? parsedSlot : throw new ArgumentException($"{name} must be user, study or test-<n> (got '{slotText}').");
                    if (parsedSlot.IsTest && !testSwitchesAllowed)
                        throw new ArgumentException($"{name} {slotText}: test slots exist in Debug builds only.");
                    break;
                case WorkerSwitches.Selection:
                    var selectionText = ValueAllowingDashes(args, ref i, name);
                    try
                    {
                        selection = SelectionMessage.FromCommandLine(selectionText);
                    }
                    catch (IpcProtocolException ex)
                    {
                        throw new ArgumentException($"{name}: {ex.Message}", ex);
                    }
                    break;
                case "--instance":
                    instance = Value(args, ref i, name);
                    if (!InstanceName.IsValid(instance))
                        throw new ArgumentException($"--instance '{instance}' is not a valid instance name (1-32 lower-case letters, digits or '-').");
                    break;
                case "--sw-pid":
                    var pidText = Value(args, ref i, name);
                    if (!int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0)
                        throw new ArgumentException($"--sw-pid must be a process id (got '{pidText}').");
                    swPid = pid;
                    break;
                case "--test-crash-at-start":
                    crash = true;
                    break;
                case "--test-delay-open":
                case "--test-delay-work":
                    var secondsText = Value(args, ref i, name);
                    if (!double.TryParse(secondsText, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) || seconds is <= 0 or > 3600)
                        throw new ArgumentException($"{name} must be more than 0 and at most 3600 seconds (got '{secondsText}').");
                    if (name == "--test-delay-open")
                        delay = TimeSpan.FromSeconds(seconds);
                    else
                        workDelay = TimeSpan.FromSeconds(seconds);
                    break;
                case "--test-sleep-job":
                    sleep = true;
                    break;
                case Endpoints.WorkerRecoveringSwitch:
                    recovering = true;
                    break;
                case Endpoints.WorkerRecoveringInstanceSwitch:
                    var instanceText = Value(args, ref i, name);
                    if (!Endpoints.TryParseInstance(instanceText, out var parsed))
                        throw new ArgumentException($"{name} must be <pid>@<start ticks> (got '{instanceText}').");
                    recoveringInstance = parsed;
                    break;
                default:
                    throw new ArgumentException($"Unknown argument '{name}'.");
            }
        }

        if (pipe is null)
            throw new ArgumentException("--pipe is required.");
        if (slot is null)
            throw new ArgumentException($"{WorkerSwitches.Slot} is required.");
        if (recoveringInstance is not null && !recovering)
            throw new ArgumentException($"{Endpoints.WorkerRecoveringInstanceSwitch} is given only with {Endpoints.WorkerRecoveringSwitch}.");
        if (slot == SlotId.Study && selection?.AllowedOnly is not { Count: 1 })
            throw new ArgumentException("The study worker requires exactly one owned process generation.");
        if (slot != SlotId.Study && selection?.AllowedOnly is not null && !testSwitchesAllowed)
            throw new ArgumentException($"{WorkerSwitches.Selection}: allowedOnly is accepted by Debug builds only (SPEC/02 §2).");

        return new WorkerOptions(pipe, instance, swPid, crash, delay, sleep, recovering, recoveringInstance)
        {
            Slot = slot.Value,
            TestDelayWork = workDelay,
            Selection = selection ?? SelectionMessage.None,
        };
    }

    // A JSON value may begin with anything but "--" in practice; it is taken as it is.
    private static string ValueAllowingDashes(IReadOnlyList<string> args, ref int i, string name)
    {
        if (i + 1 >= args.Count)
            throw new ArgumentException($"{name} needs a value.");
        return args[++i];
    }

    private static string Value(IReadOnlyList<string> args, ref int i, string name)
    {
        if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException($"{name} needs a value.");
        return args[++i];
    }
}

/// <summary>The worker's exit codes.</summary>
internal static class ExitCodes
{
    /// <summary>Shut down as asked, or the bridge closed the pipe.</summary>
    public const int Ok = 0;

    /// <summary>An unexpected failure (logged).</summary>
    public const int Failure = 1;

    /// <summary>A bad command line.</summary>
    public const int Usage = 2;

    /// <summary>The private pipe could not be opened.</summary>
    public const int PipeUnavailable = 3;

    /// <summary>The bridge broke the protocol.</summary>
    public const int ProtocolError = 4;

    /// <summary><c>--test-crash-at-start</c> (Debug builds).</summary>
    public const int TestCrash = 70;
}
