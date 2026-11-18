using System.Text.RegularExpressions;

namespace SwAgent.Host.Query;

/// <summary>Process-wide settings queries rely on; the worker applies them at start.</summary>
internal static class QueryEnvironment
{
    /// <summary>The default <see cref="Regex"/> match timeout (SPEC/01 §8.2).</summary>
    internal static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Sets the <c>REGEX_DEFAULT_MATCH_TIMEOUT</c> AppContext value to 2 s, so a query's
    /// backtracking <see cref="Regex"/> fails with <see cref="RegexMatchTimeoutException"/>
    /// instead of running to the deadline (the allowlist has no overload that takes a timeout).
    /// Call it first thing in the worker: <see cref="Regex"/> reads the value once, when it is
    /// first used.
    /// </summary>
    /// <exception cref="InvalidOperationException"><see cref="Regex"/> was used before, with another default.</exception>
    internal static void Configure()
    {
        AppContext.SetData("REGEX_DEFAULT_MATCH_TIMEOUT", RegexMatchTimeout);
        var actual = new Regex("x").MatchTimeout;
        if (actual != RegexMatchTimeout)
        {
            throw new InvalidOperationException(
                $"Regex's default match timeout is {actual}, not {RegexMatchTimeout}: Regex was used before QueryEnvironment.Configure ran.");
        }
    }
}
