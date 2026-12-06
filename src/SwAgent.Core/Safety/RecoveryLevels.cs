namespace SwAgent.Core.Safety;

/// <summary>
/// The recovery a change keeps when a backup rule is waived (SPEC/11 §6.5), from the strongest to none, and the verification it
/// keeps. A plan without a declared level has its route's usual recovery: a verified checkpoint for the live routes.
/// </summary>
public static class RecoveryLevels
{
    /// <summary>Today's checked live copy and disk backup.</summary>
    public const string VerifiedCheckpoint = "verified-checkpoint";

    /// <summary>The saved file is backed up; the unsaved live state is not.</summary>
    public const string DiskBackup = "disk-backup";

    /// <summary>A live copy was saved but could not be compared, for example a spline the comparison does not cover.</summary>
    public const string UnverifiedCopy = "unverified-copy";

    /// <summary>Only new files were written; recovery deletes them.</summary>
    public const string DeleteOutputs = "delete-outputs";

    /// <summary>Nothing could be captured. Only reachable for an untitled document with no disk file.</summary>
    public const string None = "none";

    /// <summary>Every comparison the route has ran.</summary>
    public const string VerificationFull = "full";

    /// <summary>A waived backup rule left out comparisons that come from the same content reader; the plan names them.</summary>
    public const string VerificationReduced = "reduced";

    /// <summary>Every level, strongest first.</summary>
    public static IReadOnlyList<string> All { get; } = Array.AsReadOnly(new[] { VerifiedCheckpoint, DiskBackup, UnverifiedCopy, DeleteOutputs, None });

    /// <summary>Whether a text is a recovery level.</summary>
    /// <param name="level">The text.</param>
    /// <returns>Whether it is one of <see cref="All"/>.</returns>
    public static bool IsLevel(string? level) => level is not null && All.Contains(level, StringComparer.Ordinal);

    /// <summary>
    /// The recovery level of a bound plan that declared none: its <c>recoveryGuarantee</c> when that already names a level, the
    /// cleanup guarantees of an unverified copy or none, and otherwise the route's verified checkpoint or backup. Null when the plan
    /// has no guarantee (the unrestricted snippet records its level when it finishes).
    /// </summary>
    /// <param name="guarantee">The plan's recovery guarantee, or null.</param>
    /// <returns>The level, or null.</returns>
    public static string? FromGuarantee(string? guarantee) => guarantee switch
    {
        null => null,
        _ when IsLevel(guarantee) => guarantee,
        "manual-recovery-from-unverified-copy" => UnverifiedCopy,
        "no-recovery" => None,
        _ => VerifiedCheckpoint,
    };

    /// <summary>The weaker of two levels, in the order of <see cref="All"/>.</summary>
    /// <param name="first">One level.</param>
    /// <param name="second">The other level.</param>
    /// <returns>The weaker one.</returns>
    public static string Weaker(string first, string second)
    {
        var a = Rank(first);
        var b = Rank(second);
        return a >= b ? first : second;
    }

    private static int Rank(string level)
    {
        for (var index = 0; index < All.Count; index++)
            if (All[index] == level)
                return index;
        throw new ArgumentOutOfRangeException(nameof(level), level, "Not a recovery level.");
    }
}
