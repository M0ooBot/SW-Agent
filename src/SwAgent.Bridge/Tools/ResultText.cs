using SwAgent.Bridge.Knowledge;
using SwAgent.Core;

namespace SwAgent.Bridge.Tools;

/// <summary>
/// The result cap of DESIGN.md §10.1 for results whose bulk is one text value rather than rows
/// (SPEC/01 §7.1): the text is cut at a markdown boundary so the whole result stays within the cap,
/// and the result says <c>truncated: true</c> with a <c>fullResultPath</c> to the whole text.
/// </summary>
internal static class ResultText
{
    /// <summary>The result cap in characters (DESIGN.md §10.1).</summary>
    public const int MaxResultChars = ResultJson.CapCharacters;

    /// <summary>
    /// Builds a result around a text value and, when the result is over the cap, cuts the text at
    /// the longest boundary (<see cref="CutAtBoundary"/>) that brings it within the cap.
    /// </summary>
    /// <param name="text">The whole text.</param>
    /// <param name="build">Builds the result from the text to show and whether it was cut.</param>
    /// <param name="maxResultChars">The cap on the result's JSON length.</param>
    /// <returns>The result, and whether the text was cut.</returns>
    public static (ToolResult Result, bool Truncated) Fit(string text, Func<string, bool, ToolResult> build, int maxResultChars = MaxResultChars)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(build);
        var whole = build(text, false);
        var originalCharacters = whole.ToJsonString().Length;
        var over = originalCharacters - maxResultChars;
        if (over <= 0)
            return (whole.WithTextFit(originalCharacters, Refit), false);

        // JSON escaping makes the text longer in the result than in memory, so shrink until it fits.
        var budget = text.Length - over;
        while (true)
        {
            var cut = CutAtBoundary(text, Math.Max(budget, 0));
            var result = build(cut, true);
            over = result.ToJsonString().Length - maxResultChars;
            if (over <= 0 || cut.Length == 0)
                return (result.WithTextFit(originalCharacters, Refit), true);
            budget = cut.Length - over;
        }

        ToolResult Refit(int cap) => Fit(text, build, cap).Result;
    }

    /// <summary>
    /// The longest start of a markdown text of at most <paramref name="maxLength"/> characters that
    /// ends at a boundary: before a heading, else at a paragraph break (both outside fenced code),
    /// else at a line end. A boundary counts only if it keeps at least half the allowance; without
    /// one the text is cut at the allowance, never splitting a surrogate pair.
    /// </summary>
    /// <param name="text">Markdown text (LF or CRLF).</param>
    /// <param name="maxLength">The most characters to keep.</param>
    /// <returns>The text itself when it fits, else its cut start.</returns>
    public static string CutAtBoundary(string text, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfNegative(maxLength);
        if (text.Length <= maxLength)
            return text;

        // Line starts, and each line without its line end.
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
                starts.Add(i + 1);
        }
        var lines = new string[starts.Count];
        for (var i = 0; i < starts.Count; i++)
        {
            var end = i + 1 < starts.Count ? starts[i + 1] - 1 : text.Length;
            lines[i] = text[starts[i]..end].TrimEnd('\r');
        }
        var outside = Markdown.OutsideFences(lines);

        int heading = 0, paragraph = 0, line = 0;
        for (var i = 1; i < starts.Count && starts[i] <= maxLength; i++)
        {
            line = starts[i];
            if (!outside[i])
                continue;
            if (Markdown.IsHeading(lines[i]))
                heading = starts[i];
            else if (lines[i].Trim().Length == 0)
                paragraph = starts[i];
        }

        var half = maxLength / 2;
        var cutAt = heading >= half && heading > 0 ? heading
            : paragraph >= half && paragraph > 0 ? paragraph
            : line >= half && line > 0 ? line
            : maxLength;
        if (cutAt == maxLength && cutAt > 0 && char.IsHighSurrogate(text[cutAt - 1]))
            cutAt--;
        return text[..cutAt];
    }
}
