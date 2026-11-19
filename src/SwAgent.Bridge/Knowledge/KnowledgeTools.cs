using System.Globalization;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Knowledge;

/// <summary>
/// The knowledge tools of DESIGN.md §10.3 and SPEC/03 §12 over one loaded schema-2 package and its
/// index: <c>db_search</c>, <c>db_entry</c>, <c>scripts_list</c>, <c>api_status</c> and
/// <c>gotchas_for</c>. Each returns a <see cref="ToolResult"/> in the DESIGN.md §10.1 shape; the MCP
/// wiring is the bridge's. Thread-safe: the package is immutable and every search opens its own
/// connection.
/// </summary>
internal sealed class KnowledgeTools
{
    /// <summary>The note <c>db_entry(section: "recipe")</c> carries for an entry without a C# recipe (SPEC/03 §12.2).</summary>
    public const string NoRecipeNote = "no C# recipe; translation needed";

    /// <summary>The <c>db_search</c> default for <c>k</c>.</summary>
    public const int DefaultK = 5;

    /// <summary>The largest <c>k</c> <c>db_search</c> accepts.</summary>
    public const int MaxK = 50;

    /// <summary>The longest <c>query</c> or <c>topic</c> accepted, in characters.</summary>
    public const int MaxQueryLength = 2000;

    /// <summary>How many gotchas a topic search returns.</summary>
    public const int TopicLimit = 5;

    /// <summary><c>db_entry</c>'s sections: the C# recipe (the default), or the entry and its recipe.</summary>
    public const string RecipeSection = "recipe";

    /// <summary><c>db_entry</c>'s whole-entry section.</summary>
    public const string FullSection = "full";

    /// <summary><c>gotchas_for</c>'s default binding.</summary>
    public const string DefaultLanguage = "csharp";

    /// <summary><c>gotchas_for</c>'s bindings: a gotcha is kept when its languages hold the one given or <c>all</c>; <c>any</c> keeps every gotcha.</summary>
    public static readonly IReadOnlyList<string> Languages = ["csharp", "pywin32", "late-bound", "any"];

    private static readonly string[] SearchColumns = ["id", "title", "status", "majors", "language", "recipe", "answers"];
    private static readonly string[] ScriptColumns = ["id", "title", "params", "effects", "irreversible", "status", "majors", "openTargets"];
    private static readonly string[] GotchaColumns = ["number", "title", "always", "languages", "text"];
    private static readonly string[] LedgerColumns = ["section", "interface", "members", "form", "status", "note", "purpose", "on", "majors", "provenance"];

    private readonly KnowledgePackage _package;
    private readonly KnowledgeIndex _index;
    private readonly IPathSystem? _drives;
    private readonly Dictionary<int, Gotcha> _gotchasByNumber;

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
        _gotchasByNumber = package.Gotchas.ToDictionary(g => g.Number);
    }

    /// <summary>The package version the tools answer from.</summary>
    public string PackageVersion => _package.Version;

    /// <summary><c>db_search(query, k = 5)</c>: the best-matching entries, ranked by the package's <c>entries.search</c>.</summary>
    /// <param name="query">Free text.</param>
    /// <param name="k">How many entries, 1 to <see cref="MaxK"/>.</param>
    /// <returns>Columns id, title, status, majors, language, recipe (the C# recipe's status, or null), answers; best first.</returns>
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
            .Select(e => new JsonNode?[] { e.Id, e.Title, e.Status, Ints(e.Majors), Strings(e.Language), e.Recipe?.Status, e.Answers })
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
    /// <c>db_entry(id, section = "recipe" | "full")</c> (SPEC/03 §12.2). <c>recipe</c>: the entry's C#
    /// recipe (its <c>.csx</c> sidecar, header parsed), or, without one, the whole entry marked
    /// <see cref="NoRecipeNote"/>. <c>full</c>: the whole entry, plus the recipe's code when there is
    /// one, and <c>recipePath</c>, the sidecar's path. Past the result cap the long text (the recipe's
    /// code, or the entry's markdown) is cut at a boundary (<see cref="ResultText"/>), with
    /// <c>truncated: true</c> and <c>fullResultPath</c>, its file in the installed package rendered for
    /// the caller (SPEC/01 §7.1); in <c>full</c>, a recipe that would not fit beside the markdown is left
    /// out, and the summary says <c>db_entry(section: "recipe")</c> returns it.
    /// </summary>
    /// <param name="id">An entry id from <c>db_search</c>.</param>
    /// <param name="section"><c>recipe</c> (also when null) or <c>full</c>.</param>
    /// <param name="caller">Who asks, for rendering <c>fullResultPath</c>.</param>
    /// <returns>The entry or recipe fields, and the cut fields when cut.</returns>
    public ToolResult DbEntry(string? id, string? section, CallerInfo caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        section ??= RecipeSection;
        if (section is not (RecipeSection or FullSection))
            return Invalid($"section must be \"{RecipeSection}\" or \"{FullSection}\" (got '{section}').");
        if (string.IsNullOrWhiteSpace(id))
            return Invalid("id is required: an entry id from db_search.");
        if (_package.FindEntry(id.Trim()) is not { } entry)
            return ToolResult.Failure(ErrorCode.NotFound, $"No entry has the id '{id.Trim()}'. db_search finds entry ids.");

        if (section == RecipeSection && entry.Recipe is { } recipe)
            return Recipe(entry, recipe, caller);
        return Entry(entry, section == FullSection, caller);
    }

    private ToolResult Recipe(KnowledgeEntry entry, EntryRecipe recipe, CallerInfo caller)
    {
        var fullPath = PathTranslator.ToCaller(_package.SkillFilePath(recipe.Path), caller, _drives);
        return ResultText.Fit(recipe.Code, (code, truncated) =>
        {
            var summary = $"C# recipe for {OneLine(entry.Id)} ({OneLine(recipe.Status)}).";
            List<(string, JsonNode?)> fields =
            [
                ("id", entry.Id),
                ("title", entry.Title),
                ("recipe_status", recipe.Status),
                ("recipe_majors", Ints(recipe.Majors)),
                ("effects", recipe.Effects),
                ("params", new JsonArray([.. recipe.Params.Select(p => (JsonNode?)new JsonObject
                {
                    ["name"] = p.Name,
                    ["type"] = p.Type,
                    ["required"] = p.Required,
                    ["description"] = p.Description,
                })])),
                ("code", code),
                ("path", recipe.Path),
                ("entryPath", entry.Path),
            ];
            if (truncated)
                summary += Cut(fields, code.Length, recipe.Code.Length, "recipe", fullPath);
            return ToolResult.Success(summary, fields);
        }).Result;
    }

    private ToolResult Entry(KnowledgeEntry entry, bool full, CallerInfo caller)
    {
        var fullPath = PathTranslator.ToCaller(_package.SkillFilePath(entry.Path), caller, _drives);
        var recipe = full ? entry.Recipe : null;
        // A recipe that does not fit beside the whole entry is left out (its own section returns it); then the markdown is fitted.
        var withRecipeCode = recipe is not null;
        withRecipeCode = withRecipeCode && Build(entry.Markdown, false).ToJsonString().Length <= ResultText.MaxResultChars;
        return ResultText.Fit(entry.Markdown, Build).Result;

        ToolResult Build(string markdown, bool truncated)
        {
            var summary = $"Entry {OneLine(entry.Id)}: {OneLine(entry.Title)} ({OneLine(entry.Status)}"
                + (entry.SupersededBy is { } by ? $" by {OneLine(by)}" : "")
                + (full
                    ? recipe is null
                        ? "); no C# recipe."
                        : withRecipeCode
                            ? $"); with its C# recipe ({OneLine(recipe.Status)})."
                            : $"); its C# recipe ({OneLine(recipe.Status)}) is too long to show beside the entry: it is at recipePath, and db_entry(section: \"recipe\") returns it."
                    : $"); {NoRecipeNote}.");
            List<(string, JsonNode?)> fields =
            [
                ("id", entry.Id),
                ("title", entry.Title),
                ("status", entry.Status),
                ("verified_on", entry.VerifiedOn),
                ("majors", Ints(entry.Majors)),
                ("language", Strings(entry.Language)),
                ("path", entry.Path),
            ];
            if (!full)
                fields.Add(("note", NoRecipeNote));
            fields.Add(("markdown", markdown));
            if (recipe is not null)
            {
                fields.Add(("recipePath", recipe.Path));
                if (withRecipeCode)
                    fields.Add(("recipe", recipe.Code));
            }
            if (truncated)
                summary += Cut(fields, markdown.Length, entry.Markdown.Length, "entry", fullPath);
            return ToolResult.Success(summary, fields);
        }
    }

    /// <summary>Adds the cut fields and returns the summary's sentence about the cut.</summary>
    private static string Cut(List<(string, JsonNode?)> fields, int shown, int whole, string what, string fullPath)
    {
        fields.Add(("truncated", true));
        fields.Add(("fullResultPath", fullPath));
        return string.Create(CultureInfo.InvariantCulture, $" Cut to {shown} of {whole} characters; the whole {what} is at fullResultPath.");
    }

    /// <summary><c>scripts_list()</c>: the packaged scripts.</summary>
    /// <returns>Columns id, title, params, effects, irreversible, status, majors (from <c>package.json</c>), openTargets.</returns>
    public ToolResult ScriptsList()
    {
        var rows = _package.Scripts
            .Select(s => new JsonNode?[] { s.Id, s.Title, s.Params?.DeepClone(), s.Effects, s.Irreversible, s.Status, Ints(s.Majors), s.OpenTargets })
            .ToList();
        var summary = rows.Count == 1 ? "1 packaged script." : $"{rows.Count} packaged scripts.";
        return ToolResult.List(summary, ScriptColumns, rows);
    }

    /// <summary>
    /// <c>api_status(member)</c>: the API ledger rows for one member (SPEC/03 §12.3): rows whose
    /// members have the query's member part; a named interface narrows them to the rows carrying it
    /// when there are any, else all are returned with a note.
    /// </summary>
    /// <param name="member"><c>Member</c> or <c>Interface.Member</c>; names compare case-insensitively.</param>
    /// <returns>Columns section, interface, members, form, status, note, purpose, on, majors, provenance; in ledger order.</returns>
    public ToolResult ApiStatus(string? member)
    {
        if (!ApiIdentifiers.TryParseMemberQuery(member, out var query))
            return Invalid($"member must be a member name or Interface.Member, such as GetTitle or IModelDoc2.GetTitle (got '{member}').");

        var match = ApiIdentifiers.Match(_package.Ledger, query, r => r.Names, r => r.Interfaces);
        if (match.Rows.Count == 0)
            return ToolResult.Failure(ErrorCode.NotFound, $"The API ledger has no row for '{query.Member}'. The ledger lists only members used in the database; db_search may still find entries about it.");

        var table = match.Rows.Select(r => new JsonNode?[]
        {
            r.Section, r.Interface, Strings(r.Members), r.Form, r.Status, r.Note, r.Purpose, r.On, Ints(r.Majors), r.Provenance,
        });
        var count = match.Rows.Count == 1 ? "1 ledger row" : $"{match.Rows.Count} ledger rows";
        List<(string, JsonNode?)> extra = [("member", query.ToString())];
        string summary;
        if (match.InterfaceUnmatched)
        {
            var note = ApiIdentifiers.InterfaceUnmatchedNote(query);
            extra.Add(("note", note));
            summary = $"{count} for {query.Member}; {note}.";
        }
        else
        {
            summary = $"{count} for {query}.";
        }
        return ToolResult.List(summary, LedgerColumns, table, [.. extra]);
    }

    /// <summary>
    /// <c>gotchas_for(members | topic, language = "csharp")</c> (SPEC/03 §12.4): the gotchas tagged
    /// with any of the members (by <c>api_status</c>'s rule; in number order), the best 5 for a topic,
    /// or, for <c>topic: "always"</c>, the always-list in number order. <paramref name="language"/>
    /// keeps the gotchas whose languages hold it or <c>all</c> (<c>any</c> keeps every one); the
    /// always-list ignores it, being one list, the same as the skill's.
    /// </summary>
    /// <param name="members">Member names (<c>Member</c> or <c>Interface.Member</c>); exactly one of this and <paramref name="topic"/>.</param>
    /// <param name="topic">Free text, or <c>always</c>.</param>
    /// <param name="language"><c>csharp</c> (also when null), <c>pywin32</c>, <c>late-bound</c> or <c>any</c>.</param>
    /// <returns>Columns number, title, always, languages, text.</returns>
    public ToolResult GotchasFor(IReadOnlyList<string>? members, string? topic, string? language)
    {
        if ((members is null) == (topic is null))
            return Invalid("Give exactly one of members (an array of member names) or topic (text).");
        language ??= DefaultLanguage;
        if (!Languages.Contains(language, StringComparer.Ordinal))
            return Invalid($"language must be one of {string.Join(", ", Languages)} (got '{language}').");
        return members is not null ? GotchasForMembers(members, language) : GotchasForTopic(topic!, language);
    }

    private ToolResult GotchasForMembers(IReadOnlyList<string> members, string language)
    {
        if (members.Count == 0)
            return Invalid("members is empty: name at least one member, such as OpenDoc6 or IModelDoc2.GetTitle.");
        var queries = new List<ApiName>(members.Count);
        foreach (var member in members)
        {
            if (!ApiIdentifiers.TryParseMemberQuery(member, out var query))
                return Invalid($"members: '{member}' is not a member name or Interface.Member, such as GetTitle or IModelDoc2.GetTitle.");
            queries.Add(query);
        }

        // The language filter first, so a named interface narrows among the gotchas that apply.
        var applicable = _package.Gotchas.Where(g => Applies(g, language)).ToList();
        var found = new HashSet<int>();
        var notes = new List<string>();
        foreach (var query in queries)
        {
            var match = ApiIdentifiers.Match(applicable, query, g => g.Members, _ => []);
            found.UnionWith(match.Rows.Select(g => g.Number));
            if (match.InterfaceUnmatched)
                notes.Add(ApiIdentifiers.InterfaceUnmatchedNote(query, LanguageWords(language) + "gotcha"));
        }
        var rows = applicable.Where(g => found.Contains(g.Number)).ToList();

        var names = string.Join(", ", queries);
        var summary = rows.Count switch
        {
            0 => $"No {LanguageWords(language)}gotcha is tagged with {names}.",
            1 => $"1 {LanguageWords(language)}gotcha is tagged with {names}.",
            _ => $"{rows.Count} {LanguageWords(language)}gotchas are tagged with {names}.",
        };
        if (notes.Count == 0)
            return ToolResult.List(summary, GotchaColumns, rows.Select(GotchaRow));
        var note = string.Join("; ", notes);
        return ToolResult.List($"{summary} Note: {note}.", GotchaColumns, rows.Select(GotchaRow), ("note", note));
    }

    private ToolResult GotchasForTopic(string topic, string language)
    {
        if (CheckText(topic, "topic") is { } refused)
            return refused;
        if (string.Equals(topic.Trim(), "always", StringComparison.OrdinalIgnoreCase))
        {
            var always = _package.Gotchas.Where(g => g.Always).ToList();
            var count = always.Count == 1 ? "1 gotcha" : $"{always.Count} gotchas";
            return ToolResult.List($"The always-list: {count} to keep in mind in all SolidWorks API code.", GotchaColumns, always.Select(GotchaRow));
        }

        // The whole ranking, filtered, then the best few: the language filter never leaves fewer
        // than TopicLimit while more gotchas match.
        var match = FtsQuery.Build(topic);
        IReadOnlyList<int> numbers = match is null || _package.Gotchas.Count == 0 ? [] : _index.SearchGotchas(match, _package.Gotchas.Count);
        var matches = numbers
            .Select(n => _gotchasByNumber.GetValueOrDefault(n))
            .OfType<Gotcha>()
            .Where(g => Applies(g, language))
            .Take(TopicLimit)
            .ToList();
        var summary = matches.Count switch
        {
            0 when match is null => "The topic has no words to search for; no gotchas.",
            0 => $"No {LanguageWords(language)}gotchas match the topic.",
            1 => $"1 {LanguageWords(language)}gotcha matches the topic.",
            _ => $"{matches.Count} {LanguageWords(language)}gotchas match the topic, best first.",
        };
        return ToolResult.List(summary, GotchaColumns, matches.Select(GotchaRow));
    }

    private static bool Applies(Gotcha gotcha, string language) =>
        language == "any" || gotcha.Languages.Any(l => l == "all" || l == language);

    private static string LanguageWords(string language) => language == "any" ? "" : language + " ";

    private static JsonNode?[] GotchaRow(Gotcha g) => [g.Number, g.Title, g.Always, Strings(g.Languages), g.Body.Trim()];

    private static JsonArray Ints(IReadOnlyList<int> values) => new([.. values.Select(v => (JsonNode?)v)]);

    private static JsonArray Strings(IReadOnlyList<string> values) => new([.. values.Select(v => (JsonNode?)v)]);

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
