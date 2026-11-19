using System.Globalization;

namespace SwAgent.Spikes.Spike03;

/// <summary>Spike 3's command line.</summary>
internal sealed record Options
{
    /// <summary>Set only by --run-beside-existing-solidworks: the user's explicit confirmation (SPEC/00).</summary>
    public ForeignInstancePolicy Policy { get; init; } = ForeignInstancePolicy.Refuse;

    public SwVersion Version { get; init; } = SwVersion.Sw2026;

    /// <summary>Steps to run: A (SaveAs copies of dirty documents), B (overwrite and delete an open document's file),
    /// C (close, replace, reopen), D (ReloadOrReplace with a read-only toggle), and the follow-up re-run's (DESIGN.md
    /// §19, P3-3): E (a drawing dirtied by a real edit, SaveAs-copied), F (a parent's unsaved edits that depend on the
    /// reloaded component), G (a component whose own window is open and dirty, under ReloadOrReplace).</summary>
    public IReadOnlySet<char> Steps { get; init; } = new HashSet<char> { 'A', 'B', 'C', 'D', 'E', 'F', 'G' };

    /// <summary>The longest one SolidWorks call may take before the spike gives up on it.</summary>
    public int CallTimeoutMinutes { get; init; } = 5;

    public const string Usage = """
        Spike03.SaveAsCopy [options]

          --steps A,B,C,D,E,F,G             Steps to run (default all, in this order):
                                              A  SaveAs3 copies of a dirty part, assembly, drawing and untitled part
                                              B  overwrite and delete the file of an open document (four ways open)
                                              C  close -> replace the part's file with an earlier copy -> reopen
                                              D  ReloadOrReplace on a component, with a read-only toggle first
                                              E  which API edit sets a drawing's save flag; a SaveAs copy of the
                                                 drawing dirtied by it
                                              F  the assembly's own unsaved edits (a mate on the part's face, a
                                                 property) through a reload of the part
                                              G  the part open in its own window and dirty, then ReloadOrReplace
                                                 (discard; keep; SetReadOnlyState)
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
                "--steps" => o with { Steps = ParseSteps(Next()) },
                "--call-timeout-minutes" => o with { CallTimeoutMinutes = int.Parse(Next(), NumberStyles.None, CultureInfo.InvariantCulture) },
                _ => throw new ArgumentException($"Unknown option {a}."),
            };
        }
        if (o.CallTimeoutMinutes < 1) throw new ArgumentException("--call-timeout-minutes must be at least 1.");
        return o;
    }

    private static HashSet<char> ParseSteps(string text)
    {
        var steps = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Length == 1 ? char.ToUpperInvariant(p[0]) : '?')
            .ToHashSet();
        if (steps.Count == 0 || steps.Any(p => p is < 'A' or > 'G'))
            throw new ArgumentException($"--steps takes letters A to G, not '{text}'.");
        return steps;
    }
}
