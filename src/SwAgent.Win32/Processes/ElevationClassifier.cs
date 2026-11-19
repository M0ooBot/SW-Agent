namespace SwAgent.Win32.Processes;

/// <summary>Why a running SolidWorks cannot be reached, and how sure that is (SPEC/02 §9.3).</summary>
/// <param name="Reason"><see cref="ElevationClassifier.ElevationMismatch"/> or <see cref="ElevationClassifier.NotRegistered"/>.</param>
/// <param name="Certain">Whether the elevation was read; false when it is inferred from a refused token.</param>
public sealed record Unreachable(string Reason, bool Certain);

/// <summary>
/// The elevation classifier (SPEC/02 §9.3, DESIGN.md §6.4), over recorded facts so it is tested without
/// an elevated SolidWorks. A process of the worker's session that has run for at least
/// <see cref="StartupGrace"/> and has no moniker in the Running Object Table the worker sees is
/// unreachable. Its token's elevation against the worker's own: different, either way round, is
/// <see cref="ElevationMismatch"/> (certain); a token the worker may not open while the worker is not
/// elevated is <see cref="ElevationMismatch"/> too, not certain (a same-session process whose token a
/// non-elevated user cannot open is, in practice, elevated); the same elevation is
/// <see cref="NotRegistered"/> (still starting past the grace, or a SolidWorks that never registered).
/// A token refused to an elevated worker, or not readable at all, is <see cref="NotRegistered"/>, not certain.
/// </summary>
public static class ElevationClassifier
{
    /// <summary>The reason for a SolidWorks at another elevation than SW-Agent.</summary>
    public const string ElevationMismatch = "elevation-mismatch";

    /// <summary>The reason for a SolidWorks at the same elevation that is not in the Running Object Table.</summary>
    public const string NotRegistered = "not-registered";

    /// <summary>How long a SolidWorks may run without a moniker before it counts as unreachable (it registers while it starts).</summary>
    public static readonly TimeSpan StartupGrace = TimeSpan.FromSeconds(30);

    /// <summary>Classifies one process.</summary>
    /// <param name="facts">The process's facts.</param>
    /// <param name="inRot">Whether its `SolidWorks_PID_&lt;pid&gt;` moniker is in the Running Object Table the worker sees.</param>
    /// <param name="selfElevated">Whether the worker runs elevated.</param>
    /// <param name="now">Now.</param>
    /// <returns>Why it is unreachable, or null when it is not (in the table, or still within <see cref="StartupGrace"/>).</returns>
    public static Unreachable? Classify(ProcessFacts facts, bool inRot, bool selfElevated, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (inRot)
            return null;
        // A start time that cannot be read says nothing about its age: it is judged as one past the grace.
        if (facts.Start is { } start && now - start < StartupGrace)
            return null;
        return facts.Elevation switch
        {
            TokenElevation.Elevated => selfElevated ? new(NotRegistered, true) : new(ElevationMismatch, true),
            TokenElevation.NotElevated => selfElevated ? new(ElevationMismatch, true) : new(NotRegistered, true),
            TokenElevation.AccessDenied when !selfElevated => new(ElevationMismatch, false),
            _ => new(NotRegistered, false),
        };
    }
}
