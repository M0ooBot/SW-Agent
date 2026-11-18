using System.Globalization;
using System.Text.RegularExpressions;

namespace SwAgent.Bridge.Knowledge;

/// <summary>One section of <c>GOTCHAS.md</c>.</summary>
internal sealed class Gotcha
{
    private readonly HashSet<string> _members;

    /// <summary>A gotcha.</summary>
    /// <param name="number">Its number (cited as GOTCHAS §N).</param>
    /// <param name="title">Its heading text after the number.</param>
    /// <param name="text">Its body: everything up to the next <c>##</c> heading, trimmed.</param>
    public Gotcha(int number, string title, string text)
    {
        Number = number;
        Title = title;
        Text = text;
        var all = title + "\n\n" + text;
        _members = new HashSet<string>(
            ApiIdentifiers.BacktickedIdentifiers(all).Select(ApiIdentifiers.MemberPart).Concat(ApiIdentifiers.QualifiedMembers(all)),
            ApiIdentifiers.MemberComparer);
    }

    /// <summary>Its number.</summary>
    public int Number { get; }

    /// <summary>Its title.</summary>
    public string Title { get; }

    /// <summary>Its body.</summary>
    public string Text { get; }

    /// <summary>
    /// Whether the gotcha names the member: as a whole backticked identifier (or the identifier a
    /// code span starts with, such as <c>`OpenDoc6(path, …)`</c>), or as <c>Interface.Member</c>.
    /// Not a substring match, so <c>Name</c> does not match every gotcha.
    /// </summary>
    /// <param name="member">A member name, without an interface prefix.</param>
    /// <returns>Whether it is named.</returns>
    public bool Mentions(string member) => _members.Contains(member);
}

/// <summary><c>GOTCHAS.md</c> split on its <c>## N. Title</c> headings (SPEC/01 §9).</summary>
internal static partial class GotchasFile
{
    [GeneratedRegex(@"^## (\d+)\.\s+(.+?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex Heading();

    /// <summary>Parses <c>GOTCHAS.md</c>.</summary>
    /// <param name="markdown">The file's text (CRLF or LF).</param>
    /// <returns>The gotchas, in file order.</returns>
    /// <exception cref="FormatException">A number appears twice.</exception>
    public static IReadOnlyList<Gotcha> Parse(string markdown)
    {
        var lines = Markdown.Lines(markdown);
        var outside = Markdown.OutsideFences(lines);
        var gotchas = new List<Gotcha>();
        var seen = new HashSet<int>();
        int? number = null;
        var title = "";
        var start = 0;

        void Close(int end)
        {
            if (number is not { } n)
                return;
            if (!seen.Add(n))
                throw new FormatException($"GOTCHAS.md: gotcha {n} appears twice.");
            gotchas.Add(new Gotcha(n, title, string.Join('\n', lines[start..end]).Trim()));
        }

        for (var i = 0; i < lines.Length; i++)
        {
            if (!outside[i] || !(lines[i].StartsWith("## ", StringComparison.Ordinal) || lines[i].StartsWith("# ", StringComparison.Ordinal)))
                continue;
            // Any level-1 or level-2 heading ends the gotcha before it; only numbered ones start a gotcha.
            Close(i);
            number = null;
            var match = Heading().Match(lines[i]);
            if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            {
                number = n;
                title = match.Groups[2].Value;
                start = i + 1;
            }
        }
        Close(lines.Length);
        return gotchas;
    }
}
