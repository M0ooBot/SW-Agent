namespace SwAgent.Bridge.Knowledge;

/// <summary>The few markdown rules the package parsers share.</summary>
internal static class Markdown
{
    /// <summary>The lines of a text, with CRLF (and a lone CR) treated as LF.</summary>
    /// <param name="text">The text.</param>
    /// <returns>Its lines, without line ends.</returns>
    public static string[] Lines(string text) => NormaliseNewlines(text).Split('\n');

    /// <summary>The text with CRLF and lone CR turned into LF.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The normalised text.</returns>
    public static string NormaliseNewlines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    /// <summary>Whether a line is an ATX heading: up to three spaces, one to six <c>#</c>, then a space or the line end.</summary>
    /// <param name="line">One line, without its line end.</param>
    /// <returns>True for a heading line.</returns>
    public static bool IsHeading(string line)
    {
        var i = 0;
        while (i < line.Length && i < 4 && line[i] == ' ')
            i++;
        if (i > 3)
            return false;
        var hashes = 0;
        while (i < line.Length && line[i] == '#')
        {
            hashes++;
            i++;
        }
        return hashes is >= 1 and <= 6 && (i == line.Length || line[i] is ' ' or '\t');
    }

    /// <summary>
    /// The fence of a line that opens or closes a fenced code block (three or more backticks or
    /// tildes after at most three spaces), or null.
    /// </summary>
    /// <param name="line">One line.</param>
    /// <returns>The fence characters, such as <c>```</c>, or null.</returns>
    public static string? FenceMarker(string line)
    {
        var indent = 0;
        while (indent < line.Length && indent < 4 && line[indent] == ' ')
            indent++;
        if (indent > 3 || indent >= line.Length || line[indent] is not ('`' or '~'))
            return null;
        var c = line[indent];
        var end = indent;
        while (end < line.Length && line[end] == c)
            end++;
        return end - indent >= 3 ? line[indent..end] : null;
    }

    /// <summary>
    /// Which lines are outside fenced code blocks (the fence lines themselves count as inside), so
    /// headings and code spans inside code are not taken for markdown.
    /// </summary>
    /// <param name="lines">The lines.</param>
    /// <returns>For each line, whether it is outside every fenced block.</returns>
    public static bool[] OutsideFences(IReadOnlyList<string> lines)
    {
        var outside = new bool[lines.Count];
        string? fence = null;
        for (var i = 0; i < lines.Count; i++)
        {
            var marker = FenceMarker(lines[i]);
            if (fence is null)
            {
                if (marker is not null)
                    fence = marker;
                else
                    outside[i] = true;
            }
            else if (marker is not null && marker[0] == fence[0] && marker.Length >= fence.Length && lines[i].Trim().Length == marker.Length)
            {
                fence = null;
            }
        }
        return outside;
    }

    /// <summary>
    /// The body of an entry or gotcha file as the index takes it (SPEC/03 §8.3, the contract
    /// <c>lookup.py</c> follows too): CRLF and lone CR become LF; when the text starts with a
    /// <c>---</c> line, everything up to and including the next <c>---</c> line is removed (a closing
    /// <c>---</c> at the end of the file counts); the rest is kept as it is. Without a closing line,
    /// the whole text.
    /// </summary>
    /// <param name="markdown">An entry or gotcha file.</param>
    /// <returns>The body.</returns>
    public static string WithoutFrontMatter(string markdown)
    {
        var text = NormaliseNewlines(markdown);
        if (!text.StartsWith("---\n", StringComparison.Ordinal))
            return text;
        var end = text.IndexOf("\n---\n", 3, StringComparison.Ordinal);
        if (end >= 0)
            return text[(end + 5)..];
        return text.Length >= 7 && text.EndsWith("\n---", StringComparison.Ordinal) ? "" : text;
    }
}
