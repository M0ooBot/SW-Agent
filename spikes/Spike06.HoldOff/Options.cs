using System.Globalization;

namespace SwAgent.Spikes.Spike06;

/// <summary>Spike 6's command line.</summary>
internal sealed record Options
{
    public static readonly IReadOnlyList<string> AllMechanisms = ["window", "window-unowned", "hook", "hook-process"];

    /// <summary>Set only by --run-beside-existing-solidworks: the user's explicit confirmation (SPEC/00).</summary>
    public ForeignInstancePolicy Policy { get; init; } = ForeignInstancePolicy.Refuse;

    public SwVersion Version { get; init; } = SwVersion.Sw2026;

    /// <summary>Parts to run: A (each mechanism on while you try SolidWorks, another app and a box), B (the worker
    /// killed with each mechanism on), C (CommandInProgress alone, then a worker killed with it set), D (the re-run P6-7:
    /// the product's mechanism and its way out, Esc Esc; not in the default set), E (Esc on a SolidWorks dialog during the
    /// product's hold-off, the mouse wheel, Esc pairs 1 s and 0.5 s apart; not in the default set).</summary>
    public IReadOnlySet<char> Parts { get; init; } = new HashSet<char> { 'A', 'B', 'C' };

    public IReadOnlyList<string> Mechanisms { get; init; } = ["window", "hook"];

    /// <summary>How long each hold-off of part A stays on (SPEC/00: 30 s; the worker never holds more than 60).</summary>
    public int Seconds { get; init; } = 30;

    /// <summary>When, into a part A hold-off, the spike's SendMsgToUser2 box appears.</summary>
    public int BoxAfterSeconds { get; init; } = 10;

    /// <summary>When, into a part B hold-off, the worker is killed.</summary>
    public int KillAfterSeconds { get; init; } = 5;

    public int CallTimeoutMinutes { get; init; } = 5;

    public const string Usage = """
        Spike06.HoldOff [options]

          --parts A,B,C,D,E                 Parts to run (default A,B,C):
                                              A  each mechanism on for --seconds while you try SolidWorks, another app,
                                                 and the spike's message box; Ctrl+Alt+Break ends it early
                                              B  each mechanism on, then the worker holding it is killed
                                              C  CommandInProgress = true alone; then a worker sets it and is killed
                                              D  the re-run (P6-7): the product's hold-off (window + keyboard-only hook,
                                                 60 s) and its way out: click SolidWorks, then Esc twice quickly; an
                                                 undocked FeatureManager during it; clicks in another app under the hook
                                                 (--mechanisms does not apply to D)
                                              E  two product hold-offs (60 s each): E1 the mouse wheel over the model,
                                                 then Esc pairs about 1 s and 0.5 s apart; E2 the spike's SolidWorks box
                                                 up: one Esc on the box (does it close it? is it counted toward Esc
                                                 Esc?), then Esc Esc
                                                 (--mechanisms does not apply to E)
          --mechanisms a,b                  window, window-unowned, hook, hook-process (default window,hook):
                                              window          transparent window over the frame, owned by it
                                              window-unowned  the same, not owned (kept above the frame every 100 ms)
                                              hook            low-level hooks, SolidWorks' main window only
                                              hook-process    low-level hooks, every window of that SolidWorks
          --seconds S                       How long each part A hold-off stays on (default 30, at most 60).
          --box-after-seconds S             When the message box appears in part A (default 10).
          --kill-after-seconds S            When the worker is killed in part B (default 5).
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
            int Int() => int.Parse(Next(), NumberStyles.None, CultureInfo.InvariantCulture);
            o = a switch
            {
                "--run-beside-existing-solidworks" => o with { Policy = ForeignInstancePolicy.RunBesideConfirmedByUser },
                "--version" => o with { Version = SwInstalls.Parse(Next()) },
                "--parts" => o with { Parts = ParseParts(Next()) },
                "--mechanisms" => o with { Mechanisms = ParseMechanisms(Next()) },
                "--seconds" => o with { Seconds = Int() },
                "--box-after-seconds" => o with { BoxAfterSeconds = Int() },
                "--kill-after-seconds" => o with { KillAfterSeconds = Int() },
                "--call-timeout-minutes" => o with { CallTimeoutMinutes = Int() },
                _ => throw new ArgumentException($"Unknown option {a}."),
            };
        }
        if (o.Seconds is < 10 or > 60) throw new ArgumentException("--seconds must be between 10 and 60.");
        if (o.BoxAfterSeconds < 1 || o.BoxAfterSeconds >= o.Seconds) throw new ArgumentException("--box-after-seconds must be at least 1 and less than --seconds.");
        if (o.KillAfterSeconds is < 1 or > 20) throw new ArgumentException("--kill-after-seconds must be between 1 and 20.");
        if (o.CallTimeoutMinutes < 1) throw new ArgumentException("--call-timeout-minutes must be at least 1.");
        return o;
    }

    private static HashSet<char> ParseParts(string text)
    {
        var parts = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Length == 1 ? char.ToUpperInvariant(p[0]) : '?')
            .ToHashSet();
        if (parts.Count == 0 || parts.Any(p => p is not ('A' or 'B' or 'C' or 'D' or 'E'))) throw new ArgumentException($"--parts takes A, B, C, D and/or E, not '{text}'.");
        return parts;
    }

    private static List<string> ParseMechanisms(string text)
    {
        var names = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToList();
        if (names.Count == 0 || names.Any(n => !AllMechanisms.Contains(n, StringComparer.Ordinal)))
            throw new ArgumentException($"--mechanisms takes {string.Join(", ", AllMechanisms)}, not '{text}'.");
        return names;
    }
}
