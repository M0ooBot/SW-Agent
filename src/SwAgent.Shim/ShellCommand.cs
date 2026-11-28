using System.Text;

namespace SwAgent.Shim;

/// <summary>The shell language a hook's command is written in.</summary>
internal enum ShellDialect
{
    /// <summary>POSIX sh and bash (WSL, Git Bash).</summary>
    Posix,

    /// <summary>Windows PowerShell and PowerShell 7.</summary>
    PowerShell,
}

/// <summary>One simple command of a shell command line, as far as the hooks need it.</summary>
internal sealed class ShellSegment
{
    /// <summary>The words, quotes removed, without redirections and their targets.</summary>
    public List<string> Words { get; } = [];

    /// <summary>The targets of the segment's redirections (<c>&gt; file</c>, <c>&lt; file</c>).</summary>
    public List<string> RedirectTargets { get; } = [];

    /// <summary>The targets the segment writes (<c>&gt; file</c>, <c>&gt;&gt; file</c>, <c>&amp;&gt; file</c>), a subset of <see cref="RedirectTargets"/>.</summary>
    public List<string> OutputTargets { get; } = [];

    /// <summary>
    /// Whether the segment holds code or data the hooks do not read word by word: a command or
    /// process substitution, a group, a script block, a heredoc or a here-string.
    /// </summary>
    public bool Compound { get; set; }

    /// <summary>The pipeline the segment belongs to (segments joined by <c>|</c> share it).</summary>
    public int Pipeline { get; init; }

    /// <summary>Where the segment's raw text starts in the command line.</summary>
    public int Start { get; init; }

    /// <summary>Where the segment's raw text ends (exclusive), heredoc bodies included.</summary>
    public int End { get; set; }
}

/// <summary>
/// A small, conservative reader of shell command lines for the PreToolUse hooks: it splits a command
/// into simple commands (segments) and pipelines, and unquotes their words. It is a heuristic for an
/// advisory hook and a guard for a cooperative agent (DESIGN.md §2), not a shell: anything it cannot
/// read with confidence makes <see cref="Parse"/> return null, and callers then treat the whole
/// command text as code.
/// </summary>
internal static class ShellCommand
{
    // Words that start a compound command or modify the next one; the program follows them.
    // PowerShell's call operator '&' and dot-sourcing '.' run the next word.
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "if", "then", "elif", "else", "do", "while", "until", "!", "&", ".",
    };

    /// <summary>Splits a command line into segments, or returns null when it cannot (an unterminated quote or group).</summary>
    public static IReadOnlyList<ShellSegment>? Parse(string command, ShellDialect dialect)
    {
        ArgumentNullException.ThrowIfNull(command);
        // PowerShell also takes typographic quotes (U+2018 to U+201E) as quotes; the reader does not follow them.
        if (dialect == ShellDialect.PowerShell && command.AsSpan().IndexOfAnyInRange((char)0x2018, (char)0x201E) >= 0)
            return null;
        return new Reader(command, dialect).Read();
    }

    /// <summary>A word's program name: its last path component, lower case, without <c>.exe</c>.</summary>
    public static string ProgramName(string word)
    {
        ArgumentNullException.ThrowIfNull(word);
        var name = word[(word.AsSpan().LastIndexOfAny('/', '\\') + 1)..].ToLowerInvariant();
        return name.EndsWith(".exe", StringComparison.Ordinal) ? name[..^4] : name;
    }

    /// <summary>
    /// The index of the program word of a segment: after variable assignments, shell keywords and
    /// wrappers that run the rest of the line (<c>env</c>, <c>time</c>, <c>uv run</c>, …); -1 when there is none.
    /// </summary>
    public static int ProgramIndex(IReadOnlyList<string> words)
    {
        ArgumentNullException.ThrowIfNull(words);
        var i = 0;
        while (i < words.Count)
        {
            var word = words[i];
            var name = ProgramName(word);
            if (IsAssignment(word) || Keywords.Contains(word))
            {
                i++;
            }
            else if (name is "env" or "command" or "exec" or "nohup" or "time")
            {
                var wrapper = i++;
                while (i < words.Count && (words[i].StartsWith('-') || IsAssignment(words[i])))
                {
                    // env -S / --split-string runs a command line of its own: the wrapper is the program then.
                    if (name == "env" && (words[i].StartsWith("-S", StringComparison.Ordinal) || words[i].StartsWith("--split-string", StringComparison.Ordinal)))
                        return wrapper;
                    i++;
                }
            }
            else if (name is "nice" or "timeout")
            {
                // nice -n N …; timeout [options] DURATION …
                i++;
                while (i < words.Count && words[i].StartsWith('-'))
                    i += words[i] is "-n" or "-s" or "-k" or "--signal" or "--kill-after" ? 2 : 1;
                if (name == "timeout")
                    i++;
            }
            else if (name is "uv" or "poetry" or "pipenv" && i + 1 < words.Count && words[i + 1] == "run")
            {
                i += 2;
                while (i < words.Count && words[i].StartsWith('-'))
                    i++;
            }
            else
            {
                return i;
            }
        }
        return -1;
    }

    private static bool IsAssignment(string word)
    {
        var equals = word.IndexOf('=', StringComparison.Ordinal);
        if (equals <= 0 || !(char.IsAsciiLetter(word[0]) || word[0] == '_'))
            return false;
        for (var i = 1; i < equals; i++)
        {
            if (!(char.IsAsciiLetterOrDigit(word[i]) || word[i] == '_'))
                return false;
        }
        return true;
    }

    private sealed class Reader(string text, ShellDialect dialect)
    {
        private const char Backtick = '`';
        private readonly List<ShellSegment> _segments = [];
        private readonly StringBuilder _word = new();
        private readonly List<(string Delimiter, bool StripTabs)> _heredocs = [];
        private ShellSegment _segment = new() { Start = 0, Pipeline = 0 };
        private bool _inWord;
        private bool _wordQuoted;
        private bool _redirectNext;
        private bool _redirectOutput;
        private bool _heredocNext;
        private bool _heredocStripTabs;
        private int _pipeline;

        private bool Posix => dialect == ShellDialect.Posix;

        // bash escapes with a backslash, PowerShell with a backtick (a backslash is a path separator there).
        private char EscapeChar => Posix ? '\\' : Backtick;

        public List<ShellSegment>? Read()
        {
            var i = 0;
            while (i < text.Length)
            {
                i = Step(i);
                if (i < 0)
                    return null;
            }
            if (_heredocs.Count > 0)
                _segment.Compound = true;
            EndSegment(text.Length, samePipeline: false);
            return _segments;
        }

        // Reads from i and returns the next index, or -1 when the command cannot be read.
        private int Step(int i)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';

            // PowerShell also ends a statement at a carriage return on its own.
            if (c == '\n' || (c == '\r' && !Posix && next != '\n'))
                return NewLine(i);
            if (c is ' ' or '\t' or '\r')
            {
                EndWord();
                return i + 1;
            }
            if (c == '#' && !_inWord)
                return SkipComment(i);
            if (c == '<' && next == '#' && !Posix && !_inWord)
            {
                var close = text.IndexOf("#>", i + 2, StringComparison.Ordinal);
                return close < 0 ? -1 : close + 2;
            }
            if (c == EscapeChar)
            {
                if (next == '\n')
                    return i + 2;
                if (next == '\r' && i + 2 < text.Length && text[i + 2] == '\n')
                    return i + 3;
                if (i + 1 >= text.Length)
                    return i + 1;
                Append(next);
                return i + 2;
            }
            if (c == '\'')
                return SingleQuoted(i);
            if (c == '"')
                return DoubleQuoted(i);
            if (c == Backtick && Posix)
                return Substitution(i, Close(i, Backtick));
            if (c == '$' && next == '(')
                return Substitution(i, Close(i + 1, ')'));
            if (c == '$' && next == '{')
                return Variable(i);
            if (c == '@' && !Posix && !_inWord && next is '\'' or '"')
                return HereString(i, next);
            if (c == '@' && !Posix && next is '(' or '{')
                return Substitution(i, Close(i + 1, next == '(' ? ')' : '}'));
            if (c == '(' && (!Posix || !_inWord))
                return Substitution(i, Close(i, ')'));
            if (c == '{' && (!Posix || (!_inWord && next is ' ' or '\t' or '\n')))
                return Substitution(i, Close(i, '}'));
            if (c is ';' or ')' || (c == '}' && !Posix))
            {
                EndSegment(i, samePipeline: false);
                return i + 1;
            }
            if (c == '|')
                return Pipe(i, next);
            if (c == '&')
                return Ampersand(i, next);
            if (c is '<' or '>')
            {
                // 2>, 1>>, *>: a file descriptor (or PowerShell stream) written right before the operator.
                if (_inWord && !_wordQuoted && (IsDigits(_word) || (!Posix && _word.ToString() == "*")))
                {
                    _word.Clear();
                    _inWord = false;
                }
                else
                {
                    EndWord();
                }
                return Redirect(i);
            }

            Append(c);
            return i + 1;
        }

        private int Pipe(int i, char next)
        {
            if (next == '|')
            {
                EndSegment(i, samePipeline: false, nextStart: i + 2);
                return i + 2;
            }
            var end = next == '&' && Posix ? i + 2 : i + 1;
            EndSegment(i, samePipeline: true, nextStart: end);
            return end;
        }

        private int Ampersand(int i, char next)
        {
            if (next == '&')
            {
                EndSegment(i, samePipeline: false, nextStart: i + 2);
                return i + 2;
            }
            if (next == '>' && Posix)
            {
                EndWord();
                return Redirect(i + 1);
            }
            if (Posix)
            {
                EndSegment(i, samePipeline: false);
                return i + 1;
            }
            // PowerShell's call operator at the start of a segment; anywhere else PowerShell 7 reads it as
            // a background job, which ends the statement.
            EndWord();
            if (_segment.Words.Count == 0 && _segment.RedirectTargets.Count == 0)
            {
                _segment.Words.Add("&");
                return i + 1;
            }
            EndSegment(i, samePipeline: false);
            return i + 1;
        }

        private int NewLine(int i)
        {
            EndWord();
            if (_heredocs.Count == 0)
            {
                EndSegment(i, samePipeline: false);
                return i + 1;
            }
            _segment.Compound = true;
            var end = i + 1;
            foreach (var (delimiter, stripTabs) in _heredocs)
            {
                end = SkipHeredoc(end, delimiter, stripTabs);
                if (end < 0)
                {
                    // An unterminated heredoc runs to the end of the command, as bash reads it.
                    end = text.Length;
                    break;
                }
            }
            _heredocs.Clear();
            EndSegment(end, samePipeline: false, nextStart: end);
            return end;
        }

        // Returns the index after the heredoc's delimiter line, or -1 when there is none.
        private int SkipHeredoc(int start, string delimiter, bool stripTabs)
        {
            var line = start;
            while (line < text.Length)
            {
                var stop = text.IndexOf('\n', line);
                var end = stop < 0 ? text.Length : stop;
                var content = text.AsSpan(line, end - line).TrimEnd('\r');
                if (stripTabs)
                    content = content.TrimStart('\t');
                if (content.SequenceEqual(delimiter))
                    return stop < 0 ? text.Length : stop + 1;
                if (stop < 0)
                    break;
                line = stop + 1;
            }
            return -1;
        }

        private int SkipComment(int i)
        {
            var stop = text.IndexOf('\n', i);
            return stop < 0 ? text.Length : stop;
        }

        private int SingleQuoted(int i)
        {
            var j = i + 1;
            while (true)
            {
                var close = text.IndexOf('\'', j);
                if (close < 0)
                    return -1;
                _word.Append(text, j, close - j);
                // PowerShell writes a quote inside single quotes as ''.
                if (!Posix && close + 1 < text.Length && text[close + 1] == '\'')
                {
                    _word.Append('\'');
                    j = close + 2;
                    continue;
                }
                _inWord = true;
                _wordQuoted = true;
                return close + 1;
            }
        }

        private int DoubleQuoted(int i)
        {
            var j = i + 1;
            while (j < text.Length)
            {
                var c = text[j];
                var next = j + 1 < text.Length ? text[j + 1] : '\0';
                if (c == '"')
                {
                    if (!Posix && next == '"')
                    {
                        _word.Append('"');
                        j += 2;
                        continue;
                    }
                    _inWord = true;
                    _wordQuoted = true;
                    return j + 1;
                }
                if (c == EscapeChar && j + 1 < text.Length)
                {
                    // bash keeps a backslash before anything but a dollar, a backtick, a quote, a backslash and a newline.
                    if (Posix && next is not ('$' or Backtick or '"' or '\\' or '\n'))
                        _word.Append(c);
                    if (next != '\n')
                        _word.Append(next);
                    j += 2;
                    continue;
                }
                // PowerShell expands ${drive:path} inside double quotes too, reading the file.
                if (c == '$' && next == '{' && !Posix)
                    _segment.Compound = true;
                if ((c == '$' && next == '(') || (c == Backtick && Posix))
                {
                    var close = c == '$' ? Close(j + 1, ')') : Close(j, Backtick);
                    if (close < 0)
                        return -1;
                    _segment.Compound = true;
                    _word.Append(text, j, close - j);
                    j = close;
                    continue;
                }
                _word.Append(c);
                j++;
            }
            return -1;
        }

        private int HereString(int i, char quote)
        {
            // @' or @" ends its line; the string runs to a line that starts with '@ or "@.
            var lineEnd = text.IndexOf('\n', i + 2);
            if (lineEnd < 0 || !text.AsSpan(i + 2, lineEnd - i - 2).Trim().IsEmpty)
            {
                Append('@');
                return i + 1;
            }
            // An empty here-string closes on the very next line, so the search starts at the newline itself.
            var close = text.IndexOf("\n" + quote + "@", lineEnd, StringComparison.Ordinal);
            if (close < 0)
                return -1;
            _segment.Compound = true;
            if (close > lineEnd)
                _word.Append(text, lineEnd + 1, close - lineEnd - 1);
            _inWord = true;
            _wordQuoted = true;
            return close + 3;
        }

        private int Variable(int i)
        {
            var close = Close(i + 1, '}');
            if (close < 0)
                return -1;
            // PowerShell's ${drive:path} reads a file's content, so the hooks never take it as a plain word.
            if (!Posix)
                _segment.Compound = true;
            _word.Append(text, i, close - i);
            _inWord = true;
            return close;
        }

        private int Substitution(int i, int close)
        {
            if (close < 0)
                return -1;
            _segment.Compound = true;
            _word.Append(text, i, close - i);
            _inWord = true;
            return close;
        }

        private int Redirect(int i)
        {
            var c = text[i];
            var j = i + 1;
            var following = j < text.Length ? text[j] : '\0';
            if (Posix && following == '(')
                return Substitution(i, Close(j, ')'));
            if (Posix && c == '<' && following == '<')
            {
                j++;
                if (j < text.Length && text[j] == '<')
                {
                    _redirectNext = true;
                    _redirectOutput = false;
                    return j + 1;
                }
                _heredocStripTabs = j < text.Length && text[j] == '-';
                if (_heredocStripTabs)
                    j++;
                _heredocNext = true;
                _segment.Compound = true;
                return j;
            }
            // <> opens its file for writing too.
            _redirectOutput = c == '>' || following == '>';
            while (j < text.Length && text[j] is '>' or '|')
                j++;
            if (j < text.Length && text[j] == '&')
            {
                // >&2, 2>&1, >&-: a descriptor copy, with no file, when the digits or '-' end the word.
                // Anything else (>&name, >&0/../x) is bash's >& file: both streams to that file.
                var k = j + 1;
                while (k < text.Length && (char.IsAsciiDigit(text[k]) || text[k] == '-'))
                    k++;
                if (k > j + 1 && (k == text.Length || text[k] is ' ' or '\t' or '\r' or '\n' or ';' or '|' or '&' or ')' or '<' or '>'))
                    return k;
                _redirectNext = true;
                _redirectOutput = true;
                return j + 1;
            }
            _redirectNext = true;
            return j;
        }

        // The index after the closer that matches the opener at 'open' (nested pairs and quotes skipped); -1 if none.
        private int Close(int open, char closer)
        {
            var opener = text[open];
            var depth = 0;
            var j = open;
            while (j < text.Length)
            {
                var c = text[j];
                if (closer == Backtick)
                {
                    if (j > open && c == '\\' && j + 1 < text.Length)
                        j += 2;
                    else if (j > open && c == Backtick)
                        return j + 1;
                    else
                        j++;
                    continue;
                }
                if (c == EscapeChar && j + 1 < text.Length)
                {
                    j += 2;
                    continue;
                }
                if (c is '\'' or '"')
                {
                    var end = QuoteEnd(j);
                    if (end < 0)
                        return -1;
                    j = end;
                    continue;
                }
                if (c == opener)
                    depth++;
                else if (c == closer && --depth == 0)
                    return j + 1;
                j++;
            }
            return -1;
        }

        // The index after the quoted string that starts at 'open'; -1 if it does not end.
        private int QuoteEnd(int open)
        {
            var quote = text[open];
            var k = open + 1;
            while (k < text.Length && text[k] != quote)
                k += quote == '"' && text[k] == EscapeChar ? 2 : 1;
            return k >= text.Length ? -1 : k + 1;
        }

        private void Append(char c)
        {
            _word.Append(c);
            _inWord = true;
        }

        private void EndWord()
        {
            if (!_inWord)
                return;
            var word = _word.ToString();
            _word.Clear();
            _inWord = false;
            _wordQuoted = false;
            if (_heredocNext)
            {
                _heredocs.Add((word, _heredocStripTabs));
                _heredocNext = false;
            }
            else if (_redirectNext)
            {
                _segment.RedirectTargets.Add(word);
                if (_redirectOutput)
                    _segment.OutputTargets.Add(word);
                _redirectNext = false;
            }
            else
            {
                _segment.Words.Add(word);
            }
        }

        private void EndSegment(int end, bool samePipeline, int? nextStart = null)
        {
            EndWord();
            _redirectNext = false;
            _segment.End = Math.Max(end, _segment.Start);
            if (_segment.Words.Count > 0 || _segment.RedirectTargets.Count > 0 || _segment.Compound)
                _segments.Add(_segment);
            if (!samePipeline)
                _pipeline++;
            _segment = new ShellSegment { Start = Math.Min(nextStart ?? end + 1, text.Length), Pipeline = _pipeline };
        }

        private static bool IsDigits(StringBuilder word)
        {
            if (word.Length == 0)
                return false;
            for (var i = 0; i < word.Length; i++)
            {
                if (!char.IsAsciiDigit(word[i]))
                    return false;
            }
            return true;
        }
    }
}
