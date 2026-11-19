using System.Globalization;

namespace SwAgent.Spikes.Spike05;

/// <summary>Spike 5's command line.</summary>
internal sealed record Options
{
    /// <summary>Set only by --run-beside-existing-solidworks: the user's explicit confirmation (SPEC/00).</summary>
    public ForeignInstancePolicy Policy { get; init; } = ForeignInstancePolicy.Refuse;

    public SwVersion Version { get; init; } = SwVersion.Sw2026;

    /// <summary>Parts to run: A (hidden part, then the user opens it and the assembly), B (references dragged in by a
    /// hidden assembly), C (the DocumentVisible(false) window: File > Open, then an Explorer double-click), D (the
    /// follow-up of P5-6: D1 to D5; only when named).</summary>
    public IReadOnlySet<char> Parts { get; init; } = new HashSet<char> { 'A', 'B', 'C' };

    /// <summary>How long DocumentVisible(false) is held in part C (SPEC/00: 30 s).</summary>
    public int RaceSeconds { get; init; } = 30;

    /// <summary>Part D3: how long the hidden open of the heavy part keeps SolidWorks busy (the open, then rebuilds of the
    /// opened part while still hidden).</summary>
    public int BusySeconds { get; init; } = 10;

    /// <summary>The longest one SolidWorks call may take before the spike gives up on it.</summary>
    public int CallTimeoutMinutes { get; init; } = 5;

    public const string Usage = """
        Spike05.HiddenDocs [options]

          --parts A,B,C,D                   Parts to run (default A,B,C; D only when named):
                                              A  the part opened hidden and read-only; you open it, then the assembly
                                              B  the assembly opened hidden; you open one of the parts it dragged in
                                              C  new documents hidden for 30 s; you open a part with File > Open,
                                                 then another by double-clicking it in Explorer
                                              D  the follow-up (P5-6), in a fresh SolidWorks: D2 hidden opens checked
                                                 against their dependencies (no you); D1 a document opened hidden made
                                                 visible; D3 your File > Open during a real hidden open; D4 your
                                                 read-only window made writable; D5 QuitDoc of a part your assembly holds
          --race-seconds S                  How long part C hides new documents (default 30).
          --busy-seconds S                  How long part D3's hidden open keeps SolidWorks busy (default 10).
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
                "--parts" => o with { Parts = ParseParts(Next()) },
                "--busy-seconds" => o with { BusySeconds = int.Parse(Next(), NumberStyles.None, CultureInfo.InvariantCulture) },
                "--race-seconds" => o with { RaceSeconds = int.Parse(Next(), NumberStyles.None, CultureInfo.InvariantCulture) },
                "--call-timeout-minutes" => o with { CallTimeoutMinutes = int.Parse(Next(), NumberStyles.None, CultureInfo.InvariantCulture) },
                _ => throw new ArgumentException($"Unknown option {a}."),
            };
        }
        if (o.RaceSeconds is < 5 or > 300) throw new ArgumentException("--race-seconds must be between 5 and 300.");
        if (o.BusySeconds is < 3 or > 60) throw new ArgumentException("--busy-seconds must be between 3 and 60.");
        if (o.CallTimeoutMinutes < 1) throw new ArgumentException("--call-timeout-minutes must be at least 1.");
        return o;
    }

    private static HashSet<char> ParseParts(string text)
    {
        var parts = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Length == 1 ? char.ToUpperInvariant(p[0]) : '?')
            .ToHashSet();
        if (parts.Count == 0 || parts.Any(p => p is not ('A' or 'B' or 'C' or 'D'))) throw new ArgumentException($"--parts takes A, B, C and/or D, not '{text}'.");
        return parts;
    }
}
