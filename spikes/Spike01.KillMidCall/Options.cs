using System.Globalization;

namespace SwAgent.Spikes.Spike01;

/// <summary>Spike 1's command line. Every default follows SPEC/00 spike 1.</summary>
internal sealed record Options
{
    /// <summary>Set only by --run-beside-existing-solidworks: the user's explicit confirmation (SPEC/00).</summary>
    public ForeignInstancePolicy Policy { get; init; } = ForeignInstancePolicy.Refuse;

    public SwVersion Version { get; init; } = SwVersion.Sw2026;

    public IReadOnlySet<int> Steps { get; init; } = new HashSet<int> { 1, 2, 3, 4, 5 };

    /// <summary>Step 1: samples per call; the median is T.</summary>
    public int CalibrationRuns { get; init; } = 10;

    /// <summary>The heavy fixture's target rebuild time.</summary>
    public double HeavyTargetSeconds { get; init; } = new FixtureOptions().HeavyTargetSeconds;

    /// <summary>Step 2: the calls killed, and at which fractions of their T.</summary>
    public IReadOnlyList<string> Calls { get; init; } = ["open-hidden", "open-visible", "rebuild"];

    public IReadOnlyList<double> Fractions { get; init; } = [0.1, 0.5, 0.9];

    /// <summary>Step 2: how many more times a kill point is tried when the call returned before the kill.</summary>
    public int UncountedRetries { get; init; } = 3;

    /// <summary>Step 2: how long the new client probes before the trial counts as "no answer" and SolidWorks is
    /// restarted.</summary>
    public int ProbeLimitMinutes { get; init; } = 10;

    /// <summary>Step 3: how long the new client keeps trying to close the held documents.</summary>
    public int HoldMinutes { get; init; } = 15;

    /// <summary>Step 4: how long the call stays behind the dialog.</summary>
    public int DialogSeconds { get; init; } = 60;

    /// <summary>Step 4: heartbeat variants run, in order ("window", "thread", "none").</summary>
    public IReadOnlyList<HeartbeatTarget> HeartbeatRuns { get; init; } = [HeartbeatTarget.Window, HeartbeatTarget.Thread, HeartbeatTarget.None];

    /// <summary>Step 5: when the child is killed, in seconds after its call entered (the box is up by then).</summary>
    public int Step5KillAfterSeconds { get; init; } = 10;

    /// <summary>Step 5: the box is dismissed at the latest this many seconds after the call entered; everything
    /// before the dismissal (the kill, the checks, the new client's probe) fits inside it, and the box says so.</summary>
    public int Step5BoxSeconds { get; init; } = 40;

    public const string Usage = """
        Spike01.KillMidCall [options]

          --run-beside-existing-solidworks  The user confirmed the spike may run while another SolidWorks is open.
                                            Without it the spike stops if any SolidWorks is running. Either way it
                                            only ever touches the instance it starts, by PID.
          --version 2026|2025|2024          SolidWorks to start (default 2026, the test target).
          --steps 1,2,3,4,5                 Steps to run (default all; 2 needs 1's T; 1-3 build fresh fixtures first).
          --calibration-runs N              Step 1 samples per call (default 10).
          --heavy-target-seconds S          Heavy part: open and rebuild should each take about S s or more (default 3).
          --uncounted-retries N             Step 2: retries of a kill point whose call returned first (default 3).
          --calls open-hidden,open-visible,rebuild   Step 2 calls (default all three).
          --fractions 0.1,0.5,0.9           Step 2 kill points as fractions of T.
          --probe-limit-minutes M           Step 2 new-client probe limit (default 10).
          --hold-minutes M                  Step 3 close retries (default 15).
          --dialog-seconds S                Step 4 time behind the dialog (default 60).
          --heartbeats window,thread,none   Step 4 runs, in order (default all three).
        """;

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{a} needs a value.");
            o = a switch
            {
                "--run-beside-existing-solidworks" => o with { Policy = ForeignInstancePolicy.RunBesideConfirmedByUser },
                "--version" => o with { Version = SwInstalls.Parse(Next()) },
                "--steps" => o with { Steps = Ints(Next()).ToHashSet() },
                "--calibration-runs" => o with { CalibrationRuns = Ints(Next())[0] },
                "--heavy-target-seconds" => o with { HeavyTargetSeconds = Doubles(Next())[0] },
                "--uncounted-retries" => o with { UncountedRetries = Ints(Next())[0] },
                "--calls" => o with { Calls = Words(Next()) },
                "--fractions" => o with { Fractions = Doubles(Next()) },
                "--probe-limit-minutes" => o with { ProbeLimitMinutes = Ints(Next())[0] },
                "--hold-minutes" => o with { HoldMinutes = Ints(Next())[0] },
                "--dialog-seconds" => o with { DialogSeconds = Ints(Next())[0] },
                "--heartbeats" => o with { HeartbeatRuns = Words(Next()).Select(w => Enum.Parse<HeartbeatTarget>(w, ignoreCase: true)).ToList() },
                _ => throw new ArgumentException($"Unknown option {a}."),
            };
        }
        foreach (var call in o.Calls)
        {
            if (call is not ("open-hidden" or "open-visible" or "rebuild")) throw new ArgumentException($"Unknown call '{call}'.");
        }
        return o;
    }

    private static List<string> Words(string s) => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static List<int> Ints(string s) => Words(s).Select(w => int.Parse(w, CultureInfo.InvariantCulture)).ToList();

    private static List<double> Doubles(string s) => Words(s).Select(w => double.Parse(w, CultureInfo.InvariantCulture)).ToList();
}
