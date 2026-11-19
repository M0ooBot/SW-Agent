namespace SwAgent.Bridge.Knowledge;

/// <summary>
/// The package's <c>search.sql</c> (SPEC/03 §8.3): the index's table definitions and ranking
/// queries, in named blocks, so the bridge and the database's <c>lookup.py</c> run the same text.
/// The first line is <c>-- @format 1</c>; only blank lines may come before the first block (as
/// <c>lookup.py</c> reads it); each block runs from its <c>-- @block &lt;name&gt;</c> line to the next one
/// or the end and holds one statement; there are exactly the four blocks named here.
/// The queries take <c>$q</c> (the match text, <see cref="FtsQuery"/>) and <c>$k</c> (the limit).
/// </summary>
internal sealed class SearchSql
{
    /// <summary>The <c>search.sql</c> format this bridge reads.</summary>
    public const int SupportedFormat = 1;

    /// <summary>The block creating the <c>entries</c> table.</summary>
    public const string EntriesCreateBlock = "entries.create";

    /// <summary>The block creating the <c>gotchas</c> table.</summary>
    public const string GotchasCreateBlock = "gotchas.create";

    /// <summary>The block ranking entries: selects <c>id</c>.</summary>
    public const string EntriesSearchBlock = "entries.search";

    /// <summary>The block ranking gotchas: selects <c>number</c>.</summary>
    public const string GotchasSearchBlock = "gotchas.search";

    private const string FormatPrefix = "-- @format ";
    private const string BlockPrefix = "-- @block ";

    private static readonly string[] BlockNames = [EntriesCreateBlock, GotchasCreateBlock, EntriesSearchBlock, GotchasSearchBlock];

    private SearchSql(IReadOnlyDictionary<string, string> blocks)
    {
        EntriesCreate = blocks[EntriesCreateBlock];
        GotchasCreate = blocks[GotchasCreateBlock];
        EntriesSearch = blocks[EntriesSearchBlock];
        GotchasSearch = blocks[GotchasSearchBlock];
    }

    /// <summary>The <c>entries.create</c> statement.</summary>
    public string EntriesCreate { get; }

    /// <summary>The <c>gotchas.create</c> statement.</summary>
    public string GotchasCreate { get; }

    /// <summary>The <c>entries.search</c> statement.</summary>
    public string EntriesSearch { get; }

    /// <summary>The <c>gotchas.search</c> statement.</summary>
    public string GotchasSearch { get; }

    /// <summary>Splits a <c>search.sql</c> into its blocks.</summary>
    /// <param name="text">The file's text (LF or CRLF).</param>
    /// <param name="where">The file's name for messages.</param>
    /// <returns>The blocks.</returns>
    /// <exception cref="KnowledgePackageException">An unknown format, or a block missing, unknown, repeated or empty.</exception>
    public static SearchSql Parse(string text, string where)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = Markdown.Lines(text);
        if (!lines[0].StartsWith(FormatPrefix, StringComparison.Ordinal))
            throw new KnowledgePackageException($"{where}: the first line must be '{FormatPrefix}{SupportedFormat}'.");
        var format = lines[0][FormatPrefix.Length..].Trim();
        if (format != SupportedFormat.ToString(System.Globalization.CultureInfo.InvariantCulture))
            throw new KnowledgePackageException($"{where}: format {format} is not supported; this bridge reads format {SupportedFormat}.");

        var blocks = new Dictionary<string, string>(StringComparer.Ordinal);
        string? name = null;
        var body = new List<string>();

        void Close()
        {
            if (name is null)
                return;
            var statement = string.Join('\n', body).Trim();
            if (!HasCode(statement, out var oneStatement))
                throw new KnowledgePackageException($"{where}: block '{name}' is empty.");
            if (!oneStatement)
                throw new KnowledgePackageException($"{where}: block '{name}' holds more than one statement.");
            blocks[name] = statement;
        }

        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.StartsWith(BlockPrefix, StringComparison.Ordinal))
            {
                Close();
                name = line[BlockPrefix.Length..].Trim();
                if (!BlockNames.Contains(name, StringComparer.Ordinal))
                    throw new KnowledgePackageException($"{where}: unknown block '{name}'; the blocks are {string.Join(", ", BlockNames)}.");
                if (blocks.ContainsKey(name))
                    throw new KnowledgePackageException($"{where}: block '{name}' appears twice.");
                body.Clear();
            }
            else if (name is not null)
            {
                body.Add(line);
            }
            else if (line.Trim().Length > 0)
            {
                throw new KnowledgePackageException($"{where}: line {i + 1} is outside every block.");
            }
        }
        Close();

        var missing = BlockNames.Where(b => !blocks.ContainsKey(b)).ToList();
        if (missing.Count > 0)
            throw new KnowledgePackageException($"{where}: block {string.Join(", ", missing.Select(m => "'" + m + "'"))} is missing.");
        return new SearchSql(blocks);
    }

    /// <summary>
    /// Whether SQL text holds any code outside comments, and whether that code is one statement:
    /// nothing but whitespace and comments after the first <c>;</c> that is outside string literals,
    /// quoted names and comments (what Python's <c>sqlite3</c> requires of one <c>execute</c>).
    /// </summary>
    /// <param name="sql">The text of a block.</param>
    /// <param name="oneStatement">Whether the code is one statement.</param>
    /// <returns>Whether there is code at all.</returns>
    internal static bool HasCode(string sql, out bool oneStatement)
    {
        var code = false;
        var ended = false;
        oneStatement = true;
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                var end = sql.IndexOf('\n', i);
                i = end < 0 ? sql.Length : end + 1;
                continue;
            }
            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? sql.Length : end + 2;
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }
            if (ended)
                oneStatement = false;
            if (c == ';')
            {
                ended = code;
                i++;
                continue;
            }
            code = true;
            var close = c switch
            {
                '\'' => '\'',
                '"' => '"',
                '`' => '`',
                '[' => ']',
                _ => '\0',
            };
            if (close == '\0')
            {
                i++;
                continue;
            }
            // A quoted literal or name; a doubled closing quote stays inside it.
            i++;
            while (i < sql.Length)
            {
                if (sql[i] == close && !(close != ']' && i + 1 < sql.Length && sql[i + 1] == close))
                    break;
                i += sql[i] == close ? 2 : 1;
            }
            i++;
        }
        return code;
    }
}
