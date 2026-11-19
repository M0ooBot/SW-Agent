using System.Globalization;

namespace SwAgent.Spikes.Spike02;

/// <summary>Who makes the "user edits" of part U: the API as a stand-in, the user, or both (API first).</summary>
internal enum EditsBy
{
    Api,
    User,
    Both,
}

/// <summary>Spike 2's command line.</summary>
internal sealed record Options
{
    /// <summary>Set only by --run-beside-existing-solidworks: the user's explicit confirmation (SPEC/00).</summary>
    public ForeignInstancePolicy Policy { get; init; } = ForeignInstancePolicy.Refuse;

    public SwVersion Version { get; init; } = SwVersion.Sw2026;

    /// <summary>Parts to run: R (recordings and EditUndo2), U (which edits move stamp, count and save flag),
    /// T (recordings on two documents at once), S (save, rebuild and configuration switch after a recorded step).</summary>
    public IReadOnlySet<char> Parts { get; init; } = new HashSet<char> { 'R', 'U', 'T', 'S' };

    public EditsBy Edits { get; init; } = EditsBy.Both;

    /// <summary>Only these of part U's user edits (by name), or all when null: a re-run of single edits. "undoAfterSave"
    /// runs only when named here (you save a copy of the test part).</summary>
    public IReadOnlySet<string>? UserEdits { get; init; }

    /// <summary>The names --user-edits takes, in the order part U asks for them.</summary>
    public static readonly IReadOnlyList<string> UserEditNames =
    [
        "nothing", "rotateView", "select", "rename", "customProperty", "suppress", "unsuppress",
        "dimensionWithoutRebuild", "dimensionWithRebuild", "addSketch", "rebuild", UndoAfterSave,
    ];

    /// <summary>The user edit that runs only when named: rename, Ctrl+S, Ctrl+Z on a copy of the test part (P2-4).</summary>
    public const string UndoAfterSave = "undoAfterSave";

    /// <summary>Only the offline undo-list search (both interops by reflection); no SolidWorks is started.</summary>
    public bool InteropOnly { get; init; }

    /// <summary>The longest one SolidWorks call may take before the spike gives up on it.</summary>
    public int CallTimeoutMinutes { get; init; } = 5;

    /// <summary>Whether any step needs the person at the terminal and at SolidWorks.</summary>
    public bool UserInvolved => !InteropOnly && Edits != EditsBy.Api && (Parts.Contains('R') || Parts.Contains('U'));

    public const string Usage = """
        Spike02.Undo [options]

          --parts R,U,T,S                   Parts to run (default all; they run in this order):
                                              R  a named undo recording around a rename, a dimension change, a sketch
                                                 and boss, a custom property, and all at once; plain, with updates off,
                                                 with CommandInProgress, with both, and unrecorded; then EditUndo2
                                              U  update stamp, feature count and save flag before and after each edit
                                              T  recordings open on two documents at once
                                              S  save, rebuild and a configuration switch after a recorded step
          --edits api|user|both             Who makes part U's edits, and whether you look at SolidWorks' undo list in
                                            part R (default both; api runs without you).
          --user-edits a,b,...              Only these of part U's edits by you (a re-run of single edits); alone it
                                            means --parts U --edits user. Names: nothing, rotateView, select,
                                            rename, customProperty, suppress, unsuppress, dimensionWithoutRebuild,
                                            dimensionWithRebuild, addSketch, rebuild, and undoAfterSave (only when
                                            named: you rename a feature, press Ctrl+S, then Ctrl+Z, on a copy of
                                            the test part).
          --interop-only                    Only search the 2024 and 2026 interops for undo-list members, by
                                            reflection; starts no SolidWorks (seconds).
          --call-timeout-minutes M          Give up on a SolidWorks call that takes longer (default 5).
          --run-beside-existing-solidworks  The user confirmed the spike may run while another SolidWorks is open.
          --version 2026|2025|2024          SolidWorks to start (default 2026, the test target).
        """;

    public static Options Parse(string[] args)
    {
        var o = new Options();
        bool partsGiven = false, editsGiven = false;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            partsGiven |= a == "--parts";
            editsGiven |= a == "--edits";
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{a} needs a value.");
            o = a switch
            {
                "--run-beside-existing-solidworks" => o with { Policy = ForeignInstancePolicy.RunBesideConfirmedByUser },
                "--version" => o with { Version = SwInstalls.Parse(Next()) },
                "--parts" => o with { Parts = ParseParts(Next()) },
                "--edits" => o with { Edits = ParseEdits(Next()) },
                "--user-edits" => o with { UserEdits = ParseUserEdits(Next()) },
                "--interop-only" => o with { InteropOnly = true },
                "--call-timeout-minutes" => o with { CallTimeoutMinutes = int.Parse(Next(), NumberStyles.None, CultureInfo.InvariantCulture) },
                _ => throw new ArgumentException($"Unknown option {a}."),
            };
        }
        if (o.CallTimeoutMinutes < 1) throw new ArgumentException("--call-timeout-minutes must be at least 1.");
        if (o.UserEdits is not null)
        {
            if (!partsGiven) o = o with { Parts = new HashSet<char> { 'U' } };
            if (!editsGiven) o = o with { Edits = EditsBy.User };
            if (o.Edits == EditsBy.Api) throw new ArgumentException("--user-edits needs you: not with --edits api.");
            if (!o.Parts.Contains('U')) throw new ArgumentException("--user-edits is part U's: --parts must include U.");
        }
        return o;
    }

    private static HashSet<char> ParseParts(string text)
    {
        var parts = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Length == 1 ? char.ToUpperInvariant(p[0]) : '?')
            .ToHashSet();
        if (parts.Count == 0 || parts.Any(p => p is not ('R' or 'U' or 'T' or 'S')))
            throw new ArgumentException($"--parts takes R, U, T and/or S, not '{text}'.");
        return parts;
    }

    private static HashSet<string> ParseUserEdits(string text)
    {
        var names = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(n => UserEditNames.FirstOrDefault(k => string.Equals(k, n, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException(
                $"--user-edits: unknown edit '{n}'. Names: {string.Join(", ", UserEditNames)}."))
            .ToHashSet(StringComparer.Ordinal);
        return names.Count > 0 ? names : throw new ArgumentException("--user-edits needs at least one name.");
    }

    private static EditsBy ParseEdits(string text) => text.Trim().ToUpperInvariant() switch
    {
        "API" => EditsBy.Api,
        "USER" => EditsBy.User,
        "BOTH" => EditsBy.Both,
        _ => throw new ArgumentException($"--edits takes api, user or both, not '{text}'."),
    };
}
