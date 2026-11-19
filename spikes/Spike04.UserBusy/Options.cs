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

    /// <summary>For a timed state: the seconds between Enter and the first poll, for the user to get into the state.</summary>
    public int LeadSeconds { get; init; } = 8;

    /// <summary>For the hidden-open test: when above 0, the open waits this many seconds after Enter, so the user can bring
    /// SolidWorks to the front and watch it (P4-7 a); 0 opens at once, as in the first run.</summary>
    public int WatchSeconds { get; init; }

    /// <summary>Whether to listen to SolidWorks' CommandOpenPreNotify / CommandCloseNotify events as one more route.</summary>
    public bool Events { get; init; } = true;

    /// <summary>The longest one SolidWorks call may take before the spike gives up on it.</summary>
    public int CallTimeoutMinutes { get; init; } = 5;

    public const string Usage = """
        Spike04.UserBusy [options]

          --preset p47                      The re-run P4-7: the states extrudeClosed, massProps, modify, rename,
                                              contextMenu, floatPm, floatTaskPane, floatToolbar, floatCommandManager,
                                              undockFm, lineWatch; then the hidden open during sketchTool, extrude,
                                              measure and measure again, with --watch-seconds 5. Options after it
                                              override it.
          --preset p47d                     The re-run P4-7 (d), in the test assembly and drawing (the spike opens each,
                                              visible, announced): asmIdle, asmEditPart, asmMate, drwIdle, drwSketch*,
                                              drwDimension; no hidden open. Options after it override it.
          --states a,b,...                  States you put SolidWorks in, polled in this order (default the first
                                              run's: idle, selection, sketch, sketchTool, extrude, measure, options).
                                              Also: extrudeClosed, massProps, modify*, rename*, contextMenu*, floatPm,
                                              floatTaskPane, floatToolbar, floatCommandManager, undockFm, lineWatch*,
                                              asmIdle, asmEditPart, asmMate, drwIdle, drwSketch*, drwDimension (the last
                                              six in the test assembly or drawing, opened by the spike)
                                              (* timed: you press Enter first, then get into the state in SolidWorks;
                                              the polls run between two beeps)
          --disturb a,b,...                 States in which the spike opens part-b hidden while you are in them
                                              (default sketchTool,extrude,measure; "none" for none)
          --watch-seconds S                 The hidden open waits S s after Enter while you bring SolidWorks to the
                                              front and watch it (default 0: at once).
          --lead-seconds S                  Timed states: seconds from Enter to the first poll (default 8).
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
                "--preset" => Next() switch
                {
                    "p47" => o with { States = Spike04.States.PresetP47States, Disturb = Spike04.States.PresetP47Disturb, WatchSeconds = 5 },
                    "p47d" => o with { States = Spike04.States.PresetP47dStates, Disturb = [] },
                    _ => throw new ArgumentException("--preset takes p47 or p47d."),
                },
                "--states" => o with { States = ParseStates(Next(), Spike04.States.Known.Select(s => s.Name)) },
                "--watch-seconds" => o with { WatchSeconds = int.Parse(Next(), NumberStyles.None, CultureInfo.InvariantCulture) },
                "--lead-seconds" => o with { LeadSeconds = int.Parse(Next(), NumberStyles.None, CultureInfo.InvariantCulture) },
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
        if (o.WatchSeconds > 30) throw new ArgumentException("--watch-seconds must be between 0 and 30.");
        if (o.LeadSeconds is < 3 or > 30) throw new ArgumentException("--lead-seconds must be between 3 and 30.");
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
