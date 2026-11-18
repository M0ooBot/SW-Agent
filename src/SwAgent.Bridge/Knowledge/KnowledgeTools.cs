using System.Globalization;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Knowledge;

/// <summary>
/// The knowledge tools of SPEC/01 §7.2 over one loaded package and its index: <c>db_search</c>,
/// <c>db_entry</c>, <c>scripts_list</c>, <c>api_status</c> and <c>gotchas_for</c>. Each returns a
/// <see cref="ToolResult"/> in the DESIGN.md §10.1 shape; the MCP wiring is the bridge's. Thread-safe:
/// the package is immutable and every search opens its own connection.
/// </summary>
internal sealed class KnowledgeTools
{
    /// <summary>The note <c>db_entry</c> carries on a schema-1 package (DESIGN.md §10.3).</summary>
    public const string NoRecipeNote = "no C# recipe; translation needed";

    /// <summary>The <c>db_search</c> default for <c>k</c>.</summary>
    public const int DefaultK = 5;

    /// <summary>The largest <c>k</c> <c>db_search</c> accepts.</summary>
    public const int MaxK = 50;

    /// <summary>The longest <c>query</c> or <c>topic</c> accepted, in characters.</summary>
    public const int MaxQueryLength = 2000;

    /// <summary>How many gotchas a topic search returns.</summary>
    public const int TopicLimit = 5;

    /// <summary>The <c>gotchas_for(topic: "always")</c> answer until package v2 (SPEC/01 §9).</summary>
    public const string AlwaysListMessage = "the always-list arrives with package v2";

    private static readonly string[] SearchColumns = ["id", "title", "status", "verified_on", "answers"];
    private static readonly string[] ScriptColumns = ["id", "title", "params", "effects", "irreversible", "status"];
    private static readonly string[] GotchaColumns = ["number", "title", "text"];
    private static readonly string[] LedgerColumns = ["section", "member", "status", "purpose"];
    private static readonly string[] LedgerColumnsWithOn = ["section", "member", "status", "purpose", "on"];

    private readonly KnowledgePackage _package;
    private readonly KnowledgeIndex _index;
    private readonly IPathSystem? _drives;

    /// <summary>Tools over a package and its index.</summary>
    /// <param name="package">The package.</param>
    /// <param name="index">Its index.</param>
    /// <param name="drives">
    /// Mapped-drive answers for rendering paths for WSL callers (<see cref="PathTranslator.ToCaller"/>);
    /// null treats every drive as fixed.
    /// </param>
    public KnowledgeTools(KnowledgePackage package, KnowledgeIndex index, IPathSystem? drives = null)
    {
        _package = package ?? throw new ArgumentNullException(nameof(package));
        _index = index ?? throw new ArgumentNullException(nameof(index));
        _drives = drives;
    }

    /// <summary>The package version the tools answer from.</summary>
    public string PackageVersion => _package.Version;

    /// <summary><c>db_search(query, k = 5)</c>: the best-matching entries by BM25.</summary>
    /// <param name="query">Free text.</param>
    /// <param name="k">How many entries, 1 to <see cref="MaxK"/>.</param>
    /// <returns>Columns id, title, status, verified_on, answers; best first.</returns>
    public ToolResult DbSearch(string? query, int k = DefaultK)
    {
        if (CheckText(query, "query") is { } refused)
            return refused;
        if (k is < 1 or > MaxK)
            return Invalid($"k must be between 1 and {MaxK} (got {k}).");

        var match = FtsQuery.Build(query!);
        IReadOnlyList<string> ids = match is null ? [] : _index.SearchEntries(match, k);
        var rows = ids
            .Select(id => _package.FindEntry(id))
            .OfType<KnowledgeEntry>()
            .Select(e => new JsonNode?[] { e.Id, e.Title, e.Status, e.VerifiedOn, e.Answers })
            .ToList();
        var summary = rows.Count switch
        {
            0 when match is null => "The query has no words to search for; no entries.",
            0 => "No entries match.",
            1 => "1 entry matches, best first.",
            _ => $"{rows.Count} entries match, best first.",
        };
        return ToolResult.List(summary, SearchColumns, rows);
    }

    /// <summary>
    /// <c>db_entry(id)</c>: the whole entry file (a schema-1 package has no C# recipes). Past the
    /// result cap the markdown is cut at a heading or paragraph boundary (<see cref="ResultText"/>),
    /// with <c>truncated: true</c> and <c>fullResultPath</c>, the entry's file in the package
    /// rendered for the caller (SPEC/01 §7.1).
    /// </summary>
    /// <param name="id">An entry id from <c>db_search</c>.</param>
    /// <param name="caller">Who asks, for rendering <c>fullResultPath</c>.</param>
    /// <returns>The entry's id, title, status, verified_on, path, the note, its markdown, and the cut fields when cut.</returns>
    public ToolResult DbEntry(string? id, CallerInfo caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (string.IsNullOrWhiteSpace(id))
            return Invalid("id is required: an entry id from db_search.");
        if (_package.FindEntry(id.Trim()) is not { } entry)
            return ToolResult.Failure(ErrorCode.NotFound, $"No entry has the id '{id.Trim()}'. db_search finds entry ids.");

        var fullPath = PathTranslator.ToCaller(_package.EntryFilePath(entry), caller, _drives);
        return ResultText.Fit(entry.Markdown, (markdown, truncated) =>
        {
            var summary = $"Entry {OneLine(entry.Id)}: {OneLine(entry.Title)} ({OneLine(entry.Status)}); {NoRecipeNote}.";
            List<(string, JsonNode?)> fields =
            [
                ("id", entry.Id),
                ("title", entry.Title),
                ("status", entry.Status),
                ("verified_on", entry.VerifiedOn),
                ("path", entry.Path),
                ("note", NoRecipeNote),
                ("markdown", markdown),
            ];
            if (truncated)
            {
                summary += string.Create(CultureInfo.InvariantCulture, $" Cut to {markdown.Length} of {entry.Markdown.Length} characters; the whole entry is at fullResultPath.");
                fields.Add(("truncated", true));
                fields.Add(("fullResultPath", fullPath));
            }
            return ToolResult.Success(summary, fields);
        }).Result;
    }

    /// <summary><c>scripts_list()</c>: the packaged scripts.</summary>
    /// <returns>Columns id, title, params, effects, irreversible, status.</returns>
    public ToolResult ScriptsList()
    {
        var rows = _package.Scripts
            .Select(s => new JsonNode?[] { s.Id, s.Title, s.Params?.DeepClone(), s.Effects, s.Irreversible, s.Status })
            .ToList();
        var summary = rows.Count == 1 ? "1 packaged script." : $"{rows.Count} packaged scripts.";
        return ToolResult.List(summary, ScriptColumns, rows);
    }

    /// <summary><c>api_status(member)</c>: the API ledger rows for one member.</summary>
    /// <param name="member"><c>Member</c> or <c>Interface.Member</c>; matched on the member part, whole and case-insensitively.</param>
    /// <returns>Columns section, member (the call form), status, purpose, and on when a row has it.</returns>
    public ToolResult ApiStatus(string? member)
    {
        if (!ApiIdentifiers.TryParseMemberQuery(member, out var name))
            return Invalid($"member must be a member name or Interface.Member, such as GetTitle or IModelDoc2.GetTitle (got '{member}').");

        var rows = _package.Ledger.Find(name);
        if (rows.Count == 0)
            return ToolResult.Failure(ErrorCode.NotFound, $"API-LEDGER.md has no row for '{name}'. The ledger lists only members used in the database; db_search may still find entries about it.");

        var withOn = rows.Any(r => r.On is not null);
        var columns = withOn ? LedgerColumnsWithOn : LedgerColumns;
        var table = rows.Select(r => withOn
            ? new JsonNode?[] { r.Section, r.Member, r.Status, r.Purpose, r.On }
            : new JsonNode?[] { r.Section, r.Member, r.Status, r.Purpose });
        var summary = rows.Count == 1 ? $"1 ledger row for {name}." : $"{rows.Count} ledger rows for {name}.";
        return ToolResult.List(summary, columns, table, ("member", name));
    }

    /// <summary><c>gotchas_for(members?, topic?)</c>: the gotchas naming any of the members, or matching a topic.</summary>
    /// <param name="members">Member names (<c>Member</c> or <c>Interface.Member</c>); exactly one of this and <paramref name="topic"/>.</param>
    /// <param name="topic">Free text; <c>always</c> is reserved for the always-list of package v2.</param>
    /// <returns>Columns number, title, text: by number for members, best first for a topic.</returns>
    public ToolResult GotchasFor(IReadOnlyList<string>? members, string? topic)
    {
        if ((members is null) == (topic is null))
            return Invalid("Give exactly one of members (an array of member names) or topic (text).");
        return members is not null ? GotchasForMembers(members) : GotchasForTopic(topic!);
    }

    private ToolResult GotchasForMembers(IReadOnlyList<string> members)
    {
        if (members.Count == 0)
            return Invalid("members is empty: name at least one member, such as OpenDoc6 or IModelDoc2.GetTitle.");
        var names = new List<string>(members.Count);
        foreach (var member in members)
        {
            if (!ApiIdentifiers.TryParseMemberQuery(member, out var name))
                return Invalid($"members: '{member}' is not a member name or Interface.Member, such as GetTitle or IModelDoc2.GetTitle.");
            names.Add(name);
        }

        var matches = _package.Gotchas.Where(g => names.Any(g.Mentions)).ToList();
        var summary = matches.Count switch
        {
            0 => $"No gotcha names {string.Join(", ", names)}.",
            1 => $"1 gotcha names {string.Join(", ", names)}.",
            _ => $"{matches.Count} gotchas name {string.Join(", ", names)}.",
        };
        return ToolResult.List(summary, GotchaColumns, matches.Select(GotchaRow));
    }

    private ToolResult GotchasForTopic(string topic)
    {
        if (CheckText(topic, "topic") is { } refused)
            return refused;
        if (string.Equals(topic.Trim(), "always", StringComparison.OrdinalIgnoreCase))
            return ToolResult.Failure(ErrorCode.NotFound, AlwaysListMessage);

        var match = FtsQuery.Build(topic);
        IReadOnlyList<int> numbers = match is null ? [] : _index.SearchGotchas(match, TopicLimit);
        var byNumber = _package.Gotchas.ToDictionary(g => g.Number);
        var matches = numbers.Select(n => byNumber.GetValueOrDefault(n)).OfType<Gotcha>().ToList();
        var summary = matches.Count switch
        {
            0 when match is null => "The topic has no words to search for; no gotchas.",
            0 => "No gotchas match the topic.",
            1 => "1 gotcha matches the topic.",
            _ => $"{matches.Count} gotchas match the topic, best first.",
        };
        return ToolResult.List(summary, GotchaColumns, matches.Select(GotchaRow));
    }

    private static JsonNode?[] GotchaRow(Gotcha g) => [g.Number, g.Title, g.Text];

    /// <summary>Package text made fit for a one-line summary: each line break becomes a space.</summary>
    internal static string OneLine(string text) =>
        text.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ');

    private static ToolResult? CheckText(string? text, string name)
    {
        if (text is null)
            return Invalid($"{name} is required.");
        if (text.Length > MaxQueryLength)
            return Invalid(string.Create(CultureInfo.InvariantCulture, $"{name} is {text.Length} characters long; at most {MaxQueryLength} are accepted."));
        return null;
    }

    private static ToolResult Invalid(string message) => ToolResult.Failure(ErrorCode.InvalidArgument, message);
}
