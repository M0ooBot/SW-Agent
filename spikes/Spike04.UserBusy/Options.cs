using System.Globalization;

namespace SwAgent.Spikes.Spike04;

/// <summary>Spike 4's command line.</summary>
internal sealed record Options
{
    /// <summary>Set only by --run-beside-existing-solidworks: the user's explicit confirmation (SPEC/00).</summary>
    public ForeignInstancePolicy Policy { get; init; } = ForeignInstancePolicy.Refuse;

    public SwVersion Version { get; init; } = SwVersion.Sw2026;

    /// <summary>The states polled, in this order (<see cref="States.All"/> names them).</summary>
    public IReadOnlyList<string> States { get; init; } = Spike04.States.All.Select(s => s.Name).ToList();

    /// <summary>The states in which part-b is opened hidden while the user is mid-command.</summary>
    public IReadOnlyList<string> Disturb { get; init; } = Spike04.States.Disturbed;

    /// <summary>Polls per state.</summary>
    public int Polls { get; init; } = 10;

    public int PollIntervalMs { get; init; } = 500;

    /// <summary>Whether to listen to SolidWorks' CommandOpenPreNotify / CommandCloseNotify events as one more route.</summary>
    public bool Events { get; init; } = true;

    /// <summary>The longest one SolidWorks call may take before the spike gives up on it.</summary>
    public int CallTimeoutMinutes { get; init; } = 5;

    public const string Usage = """
        Spike04.UserBusy [options]

          --states a,b,...                  States you put SolidWorks in, polled in this order (default all):
                                              idle, selection, sketch, sketchTool, extrude, measure, options
          --disturb a,b,...                 States in which the spike opens part-b hidden while you are in them
                                              (default sketchTool,extrude,measure; "none" for none)
          --polls N                         Polls per state (default 10).
          --poll-interval-ms MS             Time between polls (default 500).
          --no-events                       Do not listen to SolidWorks' command events.
          --call-timeout-minutes M          Give up on a SolidWorks call that takes longer (default 5).
          --run-beside-existing-solidworks  The user confirmed the spike may run while another SolidWorks is open.
          --version 2026|2025|2024          SolidWorks to start (default 2026, the test target).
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
                "--states" => o with { States = ParseStates(Next(), Spike04.States.All.Select(s => s.Name)) },
                "--disturb" => o with { Disturb = ParseDisturb(Next()) },
                "--polls" => o with { Polls = int.Parse(Next(), NumberStyles.None, CultureInfo.InvariantCulture) },
                "--poll-interval-ms" => o with { PollIntervalMs = int.Parse(Next(), NumberStyles.None, CultureInfo.InvariantCulture) },
                "--no-events" => o with { Events = false },
                "--call-timeout-minutes" => o with { CallTimeoutMinutes = int.Parse(Next(), NumberStyles.None, CultureInfo.InvariantCulture) },
                _ => throw new ArgumentException($"Unknown option {a}."),
            };
        }
        if (o.Polls is < 1 or > 100) throw new ArgumentException("--polls must be between 1 and 100.");
        if (o.PollIntervalMs is < 0 or > 10_000) throw new ArgumentException("--poll-interval-ms must be between 0 and 10000.");
        if (o.CallTimeoutMinutes < 1) throw new ArgumentException("--call-timeout-minutes must be at least 1.");
        return o;
    }

    private static List<string> ParseDisturb(string text) =>
        text.Trim() == "none" ? [] : ParseStates(text, Spike04.States.Disturbed);

    private static List<string> ParseStates(string text, IEnumerable<string> allowed)
    {
        var known = allowed.ToList();
        var names = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var unknown = names.Where(n => !known.Contains(n, StringComparer.Ordinal)).ToList();
        if (names.Count == 0 || unknown.Count > 0)
            throw new ArgumentException($"Unknown state(s) {string.Join(", ", unknown)}; allowed: {string.Join(", ", known)}.");
        return names.Distinct(StringComparer.Ordinal).ToList();
    }
}
