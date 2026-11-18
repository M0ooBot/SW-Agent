using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace SwAgent.Bridge.Knowledge;

/// <summary>
/// API member names in the package's markdown (SPEC/01 §9): the identifier that starts each code
/// span (<c>`GetTitle`</c>, <c>`IModelDoc2.GetTitle`</c>, <c>`SaveAs(path, 0, 1)`</c>,
/// <c>`UseSheetScale = True`</c>), and <c>Interface.Member</c> written in plain text. Matching is
/// on the member part (the last identifier), case-insensitively and whole, so <c>Name</c> matches
/// <c>`Name`</c> and <c>`IBody2.Name`</c> but not <c>`GetName`</c> or the word "name".
/// </summary>
internal static partial class ApiIdentifiers
{
    /// <summary>How member names compare: COM names are case-insensitive.</summary>
    public static StringComparer MemberComparer => StringComparer.OrdinalIgnoreCase;

    /// <summary>An identifier path at the start of a code span: <c>Name</c>, <c>Interface.Name</c>, <c>a.b.c</c>.</summary>
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingPath();

    /// <summary>
    /// <c>Interface.Member</c> in plain text: an interface name (<c>I</c> then a capital, as every
    /// SolidWorks interface is named) followed by a dot and a member, not part of a longer dotted name.
    /// </summary>
    [GeneratedRegex(@"(?<![A-Za-z0-9_.])I[A-Z][A-Za-z0-9_]*\.([A-Za-z_][A-Za-z0-9_]*)(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
    private static partial Regex QualifiedMember();

    /// <summary>A member query: <c>Member</c> or <c>Interface.Member</c>.</summary>
    [GeneratedRegex(@"^(?:(?<interface>[A-Za-z_][A-Za-z0-9_]*)\.)?(?<member>[A-Za-z_][A-Za-z0-9_]*)$", RegexOptions.CultureInvariant)]
    private static partial Regex MemberQuery();

    /// <summary>Parses what an agent passes as a member: <c>Member</c> or <c>Interface.Member</c>, optionally in backticks.</summary>
    /// <param name="text">The argument.</param>
    /// <param name="member">The member part.</param>
    /// <returns>Whether the text has that form.</returns>
    public static bool TryParseMemberQuery(string? text, [NotNullWhen(true)] out string? member)
    {
        member = null;
        if (text is null)
            return false;
        var trimmed = text.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '`' && trimmed[^1] == '`')
            trimmed = trimmed[1..^1].Trim();
        var match = MemberQuery().Match(trimmed);
        if (!match.Success)
            return false;
        member = match.Groups["member"].Value;
        return true;
    }

    /// <summary>The member part of an identifier path: <c>IModelDoc2.GetTitle</c> gives <c>GetTitle</c>.</summary>
    /// <param name="path">An identifier path.</param>
    /// <returns>Its last identifier.</returns>
    public static string MemberPart(string path) => path[(path.LastIndexOf('.') + 1)..];

    /// <summary>The identifier path that starts each code span in the text, outside fenced code blocks.</summary>
    /// <param name="markdown">Markdown text.</param>
    /// <returns>The identifier paths, in order; spans that do not start with an identifier give none.</returns>
    public static IEnumerable<string> BacktickedIdentifiers(string markdown)
    {
        foreach (var span in CodeSpans(markdown))
        {
            var match = LeadingPath().Match(span);
            if (match.Success)
                yield return match.Value;
        }
    }

    /// <summary>The member part of every <c>Interface.Member</c> written in the text (backticked or not).</summary>
    /// <param name="text">Markdown text.</param>
    /// <returns>The member names, in order.</returns>
    public static IEnumerable<string> QualifiedMembers(string text)
    {
        foreach (Match match in QualifiedMember().Matches(text))
            yield return match.Groups[1].Value;
    }

    /// <summary>
    /// The contents of the inline code spans in the text (CommonMark: a run of N backticks up to the
    /// next run of exactly N), trimmed. Fenced code blocks are skipped: their backticks open no spans.
    /// </summary>
    /// <param name="markdown">Markdown text.</param>
    /// <returns>The span contents, in order.</returns>
    public static IEnumerable<string> CodeSpans(string markdown)
    {
        var text = WithoutFencedBlocks(markdown);
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] != '`')
            {
                i++;
                continue;
            }
            var open = RunLength(text, i);
            var contentStart = i + open;
            var close = FindClosingRun(text, contentStart, open);
            if (close < 0)
            {
                // An unmatched run is literal text.
                i = contentStart;
                continue;
            }
            yield return text[contentStart..close].Trim();
            i = close + open;
        }
    }

    private static int RunLength(string text, int start)
    {
        var end = start;
        while (end < text.Length && text[end] == '`')
            end++;
        return end - start;
    }

    private static int FindClosingRun(string text, int from, int length)
    {
        var i = from;
        while (i < text.Length)
        {
            if (text[i] != '`')
            {
                i++;
                continue;
            }
            var run = RunLength(text, i);
            if (run == length)
                return i;
            i += run;
        }
        return -1;
    }

    /// <summary>The text with every line inside a fenced code block (``` or ~~~) blanked.</summary>
    private static string WithoutFencedBlocks(string markdown)
    {
        var lines = Markdown.Lines(markdown);
        var outside = Markdown.OutsideFences(lines);
        for (var i = 0; i < lines.Length; i++)
        {
            if (!outside[i])
                lines[i] = "";
        }
        return string.Join('\n', lines);
    }
}
