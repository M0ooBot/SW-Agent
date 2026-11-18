using System.Globalization;

namespace SwAgent.Host.Query;

/// <summary>
/// One thing wrong with a query: a compile error, a construct a query may not use, or a member
/// outside the allowlist. <see cref="Line"/> and <see cref="Column"/> are 1-based and count in the
/// agent's code, not in the generated wrapper; null when the problem has no place in that code.
/// </summary>
/// <param name="Name">
/// What the problem is about, for matching: the diagnostic id (<c>CS0103</c>), the construct
/// (<c>typeof</c>, <c>extern</c>, …) or the rejected member (<c>System.Object.GetType()</c>).
/// </param>
/// <param name="Description">The sentence shown to the agent.</param>
/// <param name="Line">The 1-based line in the agent's code, or null.</param>
/// <param name="Column">The 1-based column in the agent's code, or null.</param>
internal sealed record QueryProblem(string Name, string Description, int? Line, int? Column)
{
    /// <summary>The problem as one line: <c>line 2, column 5: …</c>.</summary>
    /// <returns>The line.</returns>
    public override string ToString() => Line is { } line
        ? string.Create(CultureInfo.InvariantCulture, $"line {line}, column {Column}: {Description}")
        : Description;
}
