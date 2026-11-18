using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SwAgent.Bridge.Knowledge;

/// <summary>One entry of the package manifest, with its file's text.</summary>
/// <param name="Id">The entry id, such as <c>reading-01-walk-the-feature-tree</c>.</param>
/// <param name="Title">Its title.</param>
/// <param name="Path">Its path inside the skill folder, such as <c>entries/reading/01-….md</c>.</param>
/// <param name="Status">The entry-level status (schema 1: one per entry).</param>
/// <param name="VerifiedOn">Free text naming what it was verified on, or null.</param>
/// <param name="Answers">The question it answers.</param>
/// <param name="Keywords">Its keywords.</param>
/// <param name="Api">The API members it uses.</param>
/// <param name="Markdown">The entry file, as it is in the package.</param>
internal sealed record KnowledgeEntry(
    string Id,
    string Title,
    string Path,
    string Status,
    string? VerifiedOn,
    string Answers,
    IReadOnlyList<string> Keywords,
    IReadOnlyList<string> Api,
    string Markdown);

/// <summary>One packaged script, from its <c>script.json</c>.</summary>
/// <param name="Id">The script id.</param>
/// <param name="Title">Its title.</param>
/// <param name="Params">Its <c>params</c> array as written, or null.</param>
/// <param name="Effects">Its declared effects, such as <c>writes-new-files</c>.</param>
/// <param name="Irreversible">Whether it is irreversible.</param>
/// <param name="Status">Its status.</param>
internal sealed record PackagedScript(string Id, string? Title, JsonNode? Params, string? Effects, bool? Irreversible, string? Status);

/// <summary>The package cannot be read; the message says which file and why.</summary>
internal sealed class KnowledgePackageException : Exception
{
    public KnowledgePackageException(string message)
        : base(message)
    {
    }

    public KnowledgePackageException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>
/// An extracted schema-1 SW-Macro-Database package (SPEC/01 §9), read once into memory. Layout:
/// <c>package.json</c>; <c>skills/sw-macro-database/</c> with <c>manifest.json</c>,
/// <c>API-LEDGER.md</c>, <c>GOTCHAS.md</c> and <c>entries/</c>; <c>scripts/&lt;id&gt;/script.json</c>.
/// Nothing is ever written into the package folder.
/// </summary>
internal sealed class KnowledgePackage
{
    /// <summary>The skill folder inside the package.</summary>
    public const string SkillFolder = "skills/sw-macro-database";

    /// <summary>The package schema this bridge reads.</summary>
    public const int SupportedSchema = 1;

    private readonly Dictionary<string, KnowledgeEntry> _entriesById;

    private KnowledgePackage(
        string root,
        string version,
        IReadOnlyList<KnowledgeEntry> entries,
        ApiLedger ledger,
        IReadOnlyList<Gotcha> gotchas,
        IReadOnlyList<PackagedScript> scripts)
    {
        Root = root;
        Version = version;
        Entries = entries;
        Ledger = ledger;
        Gotchas = gotchas;
        Scripts = scripts;
        _entriesById = entries.ToDictionary(e => e.Id, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The package folder.</summary>
    public string Root { get; }

    /// <summary>The version from <c>package.json</c>, such as <c>0.0.0+ddb14e8</c>.</summary>
    public string Version { get; }

    /// <summary>The manifest's entries, in manifest order.</summary>
    public IReadOnlyList<KnowledgeEntry> Entries { get; }

    /// <summary>The parsed <c>API-LEDGER.md</c>.</summary>
    public ApiLedger Ledger { get; }

    /// <summary>The parsed <c>GOTCHAS.md</c>, in file order.</summary>
    public IReadOnlyList<Gotcha> Gotchas { get; }

    /// <summary>The packaged scripts, by id.</summary>
    public IReadOnlyList<PackagedScript> Scripts { get; }

    /// <summary>An entry by id (case-insensitive), or null.</summary>
    /// <param name="id">The entry id.</param>
    /// <returns>The entry, or null.</returns>
    public KnowledgeEntry? FindEntry(string id) => _entriesById.GetValueOrDefault(id);

    /// <summary>The full path of an entry's file in the package.</summary>
    /// <param name="entry">One of <see cref="Entries"/>.</param>
    /// <returns>The file path.</returns>
    public string EntryFilePath(KnowledgeEntry entry) =>
        System.IO.Path.Combine(Root, SkillFolder.Replace('/', System.IO.Path.DirectorySeparatorChar), entry.Path.Replace('/', System.IO.Path.DirectorySeparatorChar));

    /// <summary>Reads a package folder.</summary>
    /// <param name="root">The extracted package (the folder holding <c>package.json</c>).</param>
    /// <returns>The package.</returns>
    /// <exception cref="KnowledgePackageException">A file is missing or malformed.</exception>
    public static KnowledgePackage Load(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        root = System.IO.Path.GetFullPath(root);
        if (!Directory.Exists(root))
            throw new KnowledgePackageException($"The knowledge package folder '{root}' does not exist.");

        var package = ReadJson(root, "package.json");
        var schema = Int(package, "schema", "package.json");
        if (schema != SupportedSchema)
            throw new KnowledgePackageException($"package.json: schema {schema} is not supported (this bridge reads schema {SupportedSchema}).");
        var version = Text(package, "version", "package.json");

        var manifestPath = SkillFolder + "/manifest.json";
        var manifest = ReadJson(root, manifestPath);
        if (manifest["entries"] is not JsonArray entryArray)
            throw new KnowledgePackageException($"{manifestPath}: 'entries' must be an array.");
        var entries = new List<KnowledgeEntry>(entryArray.Count);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in entryArray)
        {
            var where = $"{manifestPath} entry {entries.Count + 1}";
            if (node is not JsonObject e)
                throw new KnowledgePackageException($"{where}: not an object.");
            var id = Text(e, "id", where);
            if (!ids.Add(id))
                throw new KnowledgePackageException($"{manifestPath}: entry id '{id}' appears twice.");
            var path = Text(e, "path", where);
            entries.Add(new KnowledgeEntry(
                id,
                Text(e, "title", where),
                path,
                Text(e, "status", where),
                OptionalText(e, "verified_on", where),
                Text(e, "answers", where),
                TextList(e, "keywords", where),
                TextList(e, "api", where),
                ReadText(root, SkillFolder + "/" + CheckRelative(path, where))));
        }

        ApiLedger ledger;
        IReadOnlyList<Gotcha> gotchas;
        try
        {
            ledger = ApiLedger.Parse(ReadText(root, SkillFolder + "/API-LEDGER.md"));
            gotchas = GotchasFile.Parse(ReadText(root, SkillFolder + "/GOTCHAS.md"));
        }
        catch (FormatException ex)
        {
            throw new KnowledgePackageException(ex.Message, ex);
        }

        return new KnowledgePackage(root, version, entries, ledger, gotchas, LoadScripts(root));
    }

    private static List<PackagedScript> LoadScripts(string root)
    {
        var scripts = new List<PackagedScript>();
        var folder = System.IO.Path.Combine(root, "scripts");
        if (!Directory.Exists(folder))
            return scripts;
        foreach (var dir in Directory.GetDirectories(folder).Order(StringComparer.Ordinal))
        {
            var rel = $"scripts/{System.IO.Path.GetFileName(dir)}/script.json";
            var json = ReadJson(root, rel);
            scripts.Add(new PackagedScript(
                OptionalText(json, "id", rel) ?? System.IO.Path.GetFileName(dir),
                OptionalText(json, "title", rel),
                json["params"]?.DeepClone(),
                OptionalText(json, "effects", rel),
                json["irreversible"] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null,
                OptionalText(json, "status", rel)));
        }
        return scripts;
    }

    /// <summary>A manifest path must stay inside the skill folder.</summary>
    private static string CheckRelative(string path, string where)
    {
        var segments = path.Split('/');
        if (path.Length == 0 || System.IO.Path.IsPathRooted(path) || path.Contains('\\', StringComparison.Ordinal) || path.Contains(':', StringComparison.Ordinal)
            || segments.Any(s => s is "" or "." or ".."))
            throw new KnowledgePackageException($"{where}: path '{path}' must be a relative path inside the package.");
        return path;
    }

    private static string ReadText(string root, string relative)
    {
        var full = System.IO.Path.Combine(root, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));
        try
        {
            return File.ReadAllText(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new KnowledgePackageException($"{relative}: cannot be read ({ex.Message}).", ex);
        }
    }

    private static JsonObject ReadJson(string root, string relative)
    {
        var text = ReadText(root, relative);
        try
        {
            return JsonNode.Parse(text) as JsonObject
                ?? throw new KnowledgePackageException($"{relative}: must be a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new KnowledgePackageException($"{relative}: not valid JSON ({ex.Message}).", ex);
        }
    }

    private static string Text(JsonObject obj, string name, string where) =>
        OptionalText(obj, name, where) is { Length: > 0 } value
            ? value
            : throw new KnowledgePackageException($"{where}: '{name}' must be a non-empty string.");

    private static string? OptionalText(JsonObject obj, string name, string where) => obj[name] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => throw new KnowledgePackageException($"{where}: '{name}' must be a string."),
    };

    private static int Int(JsonObject obj, string name, string where) =>
        obj[name] is JsonValue v && v.TryGetValue<int>(out var i)
            ? i
            : throw new KnowledgePackageException($"{where}: '{name}' must be an integer.");

    private static string[] TextList(JsonObject obj, string name, string where)
    {
        if (obj[name] is not JsonArray array)
            throw new KnowledgePackageException($"{where}: '{name}' must be an array.");
        return [.. array.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s)
            ? s
            : throw new KnowledgePackageException($"{where}: '{name}' must hold strings."))];
    }
}
