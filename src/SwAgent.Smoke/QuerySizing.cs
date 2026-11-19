namespace SwAgent.Smoke;

/// <summary>
/// The arithmetic that sizes Phase B Smoke's pin-case query (PhaseBSmoke.CallsForAsync), apart from SolidWorks so it is
/// unit-tested (linked into SwAgent.Host.Tests).
/// </summary>
internal static class QuerySizing
{
    /// <summary>The smallest time per call the estimate takes (a faster reading is noise).</summary>
    public const double MinPerCallSeconds = 0.002;

    /// <summary>The fewest calls the job makes, whatever the cap.</summary>
    public const int MinCalls = 100;

    /// <summary>
    /// How many calls make the query run for about <paramref name="target"/>, from a 20-call and a 100-call query's times:
    /// their difference per call (at least <see cref="MinPerCallSeconds"/>), capped so that even at the 100-call query's whole
    /// time per call the job stays within half of <paramref name="jobTimeout"/>; at least <see cref="MinCalls"/>, which wins
    /// over the cap.
    /// </summary>
    public static int CallsFor(TimeSpan target, TimeSpan jobTimeout, TimeSpan small, TimeSpan large)
    {
        var perCall = Math.Max((large - small).TotalSeconds / 80, MinPerCallSeconds);
        var worstPerCall = Math.Max(large.TotalSeconds / 100, MinPerCallSeconds);
        var cap = jobTimeout.TotalSeconds / 2 / worstPerCall;
        return (int)Math.Max(MinCalls, Math.Min(target.TotalSeconds / perCall, cap));
    }
}
