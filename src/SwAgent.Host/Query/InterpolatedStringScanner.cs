namespace SwAgent.Host.Query;

/// <summary>
/// Finds the bracket depth inside an interpolated string's token text, which the lexer hands
/// over whole (its holes are only parsed later, and the parser's cost grows faster than the
/// text with nesting). Each hole is one level, and each bracket inside a hole one more; closing
/// brackets close their level; string, verbatim, raw and character literals and comments in a
/// hole are skipped, so neither their brackets nor their quotes count; interpolated strings in a
/// hole are followed. Linear in the text, without recursion on the text's nesting beyond the
/// interpolated strings themselves (whose count the caller limits).
/// </summary>
internal static class InterpolatedStringScanner
{
    /// <summary>The deepest nesting inside an interpolated string, relative to the string itself.</summary>
    /// <param name="text">The token text, starting with <c>$</c> or <c>@</c>.</param>
    /// <returns>The depth; 0 for a string without holes.</returns>
    internal static int Depth(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var i = 0;
        var deepest = 0;
        ScanString(text, ref i, 0, ref deepest);
        return deepest;
    }

    /// <summary>Scans one interpolated string from its prefix to past its closing quotes.</summary>
    private static void ScanString(string t, ref int i, int depth, ref int deepest)
    {
        var verbatim = false;
        var dollars = 0;
        for (; i < t.Length && t[i] is '$' or '@'; i++)
        {
            if (t[i] == '$')
                dollars++;
            else
                verbatim = true;
        }
        var quotes = Run(t, i, '"');
        i += quotes;
        if (quotes == 2)
            return; // $"" : an empty string, opened and closed
        var raw = quotes >= 3;
        while (i < t.Length)
        {
            var c = t[i];
            if (raw)
            {
                if (c == '"' && Run(t, i, '"') >= quotes)
                {
                    i += quotes;
                    return;
                }
                if (c == '{')
                {
                    // A run of more braces than '$'s opens a hole after the extra (literal) ones.
                    var braces = Run(t, i, '{');
                    i += braces;
                    if (braces >= dollars)
                        ScanHole(t, ref i, depth + 1, ref deepest, dollars);
                    continue;
                }
                i++;
                continue;
            }
            switch (c)
            {
                case '"' when verbatim && At(t, i + 1, '"'):
                    i += 2; // "" in a verbatim string
                    break;
                case '"':
                    i++;
                    return;
                case '\\' when !verbatim:
                    i += 2;
                    break;
                case '{' when At(t, i + 1, '{'):
                    i += 2; // {{ is a literal brace
                    break;
                case '{':
                    i++;
                    ScanHole(t, ref i, depth + 1, ref deepest, 1);
                    break;
                default:
                    i++;
                    break;
            }
        }
    }

    /// <summary>Scans a hole's expression, up to past the braces that close it.</summary>
    private static void ScanHole(string t, ref int i, int depth, ref int deepest, int closingBraces)
    {
        deepest = Math.Max(deepest, depth);
        var level = depth;
        while (i < t.Length)
        {
            var c = t[i];
            switch (c)
            {
                case '$':
                case '@' when At(t, i + 1, '$'):
                    ScanString(t, ref i, level, ref deepest);
                    break;
                case '@' when At(t, i + 1, '"'):
                    i += 2;
                    SkipVerbatim(t, ref i);
                    break;
                case '"':
                    SkipString(t, ref i);
                    break;
                case '\'':
                    SkipCharacter(t, ref i);
                    break;
                case '/' when At(t, i + 1, '/'):
                    while (i < t.Length && t[i] != '\n')
                        i++;
                    break;
                case '/' when At(t, i + 1, '*'):
                    var end = t.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = end < 0 ? t.Length : end + 2;
                    break;
                case '(' or '[' or '{':
                    deepest = Math.Max(deepest, ++level);
                    i++;
                    break;
                case ')' or ']':
                    level = Math.Max(depth, level - 1);
                    i++;
                    break;
                case '}' when level > depth:
                    level--;
                    i++;
                    break;
                case '}':
                    i += Math.Min(closingBraces, Run(t, i, '}'));
                    return;
                case ':' when At(t, i + 1, ':'):
                    i += 2; // global::
                    break;
                case ':' when level == depth:
                    // The format specifier: literal text up to the closing brace.
                    while (i < t.Length && t[i] != '}')
                        i++;
                    break;
                default:
                    i++;
                    break;
            }
        }
    }

    /// <summary>Skips a regular or raw string literal, from its opening quote.</summary>
    private static void SkipString(string t, ref int i)
    {
        var quotes = Run(t, i, '"');
        if (quotes >= 3)
        {
            i += quotes;
            while (i < t.Length && !(t[i] == '"' && Run(t, i, '"') >= quotes))
                i++;
            i = Math.Min(t.Length, i + quotes);
            return;
        }
        if (quotes == 2)
        {
            i += 2; // ""
            return;
        }
        for (i++; i < t.Length; i++)
        {
            if (t[i] == '\\')
            {
                i++;
            }
            else if (t[i] == '"')
            {
                i++;
                return;
            }
        }
    }

    /// <summary>Skips the rest of a verbatim string literal, after its opening <c>@"</c>.</summary>
    private static void SkipVerbatim(string t, ref int i)
    {
        for (; i < t.Length; i++)
        {
            if (t[i] != '"')
                continue;
            if (At(t, i + 1, '"'))
            {
                i++;
                continue;
            }
            i++;
            return;
        }
    }

    /// <summary>Skips a character literal, from its opening quote.</summary>
    private static void SkipCharacter(string t, ref int i)
    {
        i++;
        if (At(t, i, '\\'))
            i++;
        i++;
        while (i < t.Length && t[i] != '\'')
            i++;
        i++;
    }

    private static bool At(string t, int index, char c) => index < t.Length && t[index] == c;

    private static int Run(string t, int index, char c)
    {
        var n = 0;
        while (index + n < t.Length && t[index + n] == c)
            n++;
        return n;
    }
}
