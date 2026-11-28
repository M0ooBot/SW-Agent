using System.Text.RegularExpressions;

namespace SwAgent.Bridge.Watchdog;

/// <summary>A SolidWorks dialog known to mean that SolidWorks, or the documents it has open, can no longer be used (issue #12).</summary>
/// <param name="Id">A stable name for the pattern, as <c>sw_status</c> shows it in <c>health.warnings[].pattern</c>.</param>
/// <param name="Phrases">The dialog matches when its title or text contains any of these, ignoring case and runs of white space.</param>
/// <param name="Meaning">What it means, one clause the agent and the user can act on.</param>
internal sealed record UnusableDialog(string Id, IReadOnlyList<string> Phrases, string Meaning);

/// <summary>
/// The maintained list of SolidWorks dialog texts that mean "SolidWorks is unusable" (issue #12). The watchdog sees every
/// dialog, but most are a question the user answers and carries on; these leave SolidWorks, or the open assembly, unusable
/// even after they close, so the bridge keeps them in its health history (<see cref="HealthHistory"/>) and <c>sw_status</c>
/// recommends a restart. Add a pattern only with the text as SolidWorks showed it and where it was seen.
/// </summary>
internal static partial class UnusableDialogs
{
    /// <summary>The known patterns.</summary>
    public static IReadOnlyList<UnusableDialog> Known { get; } =
    [
        // "One of the components of this assembly is in rollback state. The assembly is inaccessible now." SolidWorks 2024
        // SP5 (32.5.0), 2026-11-25 and 2026-11-26 (bridge logs, watchdog.dialogText; issue #12, SW-Macro-Database G118):
        // after raw COM edits to a part the open assembly references. The user could select nothing until SolidWorks was
        // restarted, losing unsaved work.
        new("assembly-rollback-lock", ["is in rollback state", "the assembly is inaccessible"],
            "a component of the open assembly is locked in rollback state; SolidWorks stays unusable until it is restarted"),
    ];

    /// <summary>The known pattern a dialog matches.</summary>
    /// <param name="title">Its title.</param>
    /// <param name="text">Its text, or null while the dialog reader works on it.</param>
    /// <returns>The first pattern it matches, or null.</returns>
    public static UnusableDialog? Match(string? title, string? text)
    {
        var seen = Normalize($"{title}\n{text}");
        return Known.FirstOrDefault(pattern => pattern.Phrases.Any(phrase => seen.Contains(Normalize(phrase), StringComparison.OrdinalIgnoreCase)));
    }

    private static string Normalize(string value) => Spaces().Replace(value, " ");

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
