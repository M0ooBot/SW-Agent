using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SwAgent.Bridge.Knowledge;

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
/// An extracted schema-2 SW-Macro-Database package (SPEC/03 §8, §11), read once into memory:
/// <c>package.json</c>; in <c>skills/sw-macro-database/</c> the <c>manifest.json</c> and the entry files
/// and recipe sidecars it names, <c>gotchas.json</c> and the gotcha files it names,
/// <c>api-ledger.json</c> and <c>search.sql</c>; <c>scripts/&lt;id&gt;/script.json</c>. Metadata comes from
/// JSON only (the bridge reads no front matter; bodies are cut as SPEC/03 §8.3 says). Files are not
/// re-hashed here: hashes are checked at install. Every file is UTF-8 without a byte-order mark,
/// decoded strictly (SPEC/03 §8.3), so both readers index the same text. Nothing is ever written
/// into the package folder.
/// </summary>
internal sealed class KnowledgePackage
{
    /// <summary>The skill folder inside the package.</summary>
    public const string SkillFolder = "skills/sw-macro-database";

    /// <summary>The package schema this bridge reads.</summary>
    public const int SupportedSchema = 2;

    /// <summary>The <c>manifest.json</c> schema this bridge reads.</summary>
    public const int SupportedManifestSchema = 2;

    /// <summary>The <c>gotchas.json</c> schema this bridge reads.</summary>
    public const int SupportedGotchasSchema = 1;

    /// <summary>UTF-8 that throws on invalid bytes; a byte-order mark is refused before decoding.</summary>
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly Dictionary<string, KnowledgeEntry> _entriesById;

    private KnowledgePackage(string root)
    {
        Root = root;
        _entriesById = new Dictionary<string, KnowledgeEntry>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The package folder.</summary>
    public string Root { get; }

    /// <summary>The SHA-256 of <c>package.json</c>'s bytes, 64 lower-case hex digits: the package's identity (the index records it).</summary>
    public string PackageJsonSha256 { get; private init; } = "";

    /// <summary><c>package.json</c>'s <c>version</c>, such as <c>2.0.0</c>.</summary>
    public string Version { get; private init; } = "";

    /// <summary><c>package.json</c>'s <c>builtFrom</c>: the database commit.</summary>
    public string BuiltFrom { get; private init; } = "";

    /// <summary><c>package.json</c>'s <c>minKit</c>: the oldest <c>Kit</c> the package's recipes need.</summary>
    public string MinKit { get; private init; } = "";

    /// <summary><c>package.json</c>'s <c>files</c>: every file in the package but <c>package.json</c>.</summary>
    public IReadOnlyList<PackageFile> Files { get; private init; } = [];

    /// <summary>The manifest's entries, in manifest order.</summary>
    public IReadOnlyList<KnowledgeEntry> Entries { get; private init; } = [];

    /// <summary>The gotchas, in number order.</summary>
    public IReadOnlyList<Gotcha> Gotchas { get; private init; } = [];

    /// <summary>The API ledger's rows, in file order.</summary>
    public IReadOnlyList<LedgerRow> Ledger { get; private init; } = [];

    /// <summary>The packaged scripts, by id.</summary>
    public IReadOnlyList<PackagedScript> Scripts { get; private init; } = [];

    /// <summary>The index's definitions and queries.</summary>
    public SearchSql Search { get; private init; } = null!;

    /// <summary>An entry by id (case-insensitive), or null.</summary>
    /// <param name="id">The entry id.</param>
    /// <returns>The entry, or null.</returns>
    public KnowledgeEntry? FindEntry(string id) => _entriesById.GetValueOrDefault(id);

    /// <summary>The full path of a file in the skill folder.</summary>
    /// <param name="skillPath">A path inside the skill folder, such as an entry's <see cref="KnowledgeEntry.Path"/>.</param>
    /// <returns>The file path.</returns>
    public string SkillFilePath(string skillPath) => FullPath(Root, SkillFolder + "/" + skillPath);

    /// <summary>Reads a package folder.</summary>
    /// <param name="root">The extracted package (the folder holding <c>package.json</c>).</param>
    /// <returns>The package.</returns>
    /// <exception cref="KnowledgePackageException">A file is missing or malformed.</exception>
    public static KnowledgePackage Load(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        root = Path.GetFullPath(root);
        if (!Directory.Exists(root))
            throw new KnowledgePackageException($"The knowledge package folder '{root}' does not exist.");

        const string packagePath = "package.json";
        var packageBytes = ReadBytes(root, packagePath);
        var package = ParseObject(packageBytes, packagePath);
        var schema = Int(package, "schema", packagePath);
        if (schema != SupportedSchema)
            throw new KnowledgePackageException($"{packagePath}: schema {schema} is not supported; this bridge reads schema {SupportedSchema}.");

        var scriptMeta = ScriptMetadata(package, packagePath);
        var entries = LoadEntries(root);
        var result = new KnowledgePackage(root)
        {
            PackageJsonSha256 = Convert.ToHexStringLower(SHA256.HashData(packageBytes)),
            Version = Text(package, "version", packagePath),
            BuiltFrom = Text(package, "builtFrom", packagePath),
            MinKit = Text(package, "minKit", packagePath),
            Files = LoadFiles(package, packagePath),
            Entries = entries,
            Gotchas = LoadGotchas(root),
            Ledger = LoadLedger(root),
            Scripts = LoadScripts(root, scriptMeta),
            Search = SearchSql.Parse(ReadText(root, SkillFolder + "/search.sql"), SkillFolder + "/search.sql"),
        };
        foreach (var entry in entries)
            result._entriesById.Add(entry.Id, entry);
        return result;
    }

    private static List<PackageFile> LoadFiles(JsonObject package, string where)
    {
        var files = new List<PackageFile>();
        foreach (var (item, at) in Objects(package, "files", "file", where))
            files.Add(new PackageFile(Text(item, "path", at), Text(item, "sha256", at), Long(item, "size", at)));
        return files;
    }

    private static Dictionary<string, (string Sha256, IReadOnlyList<int> Majors)> ScriptMetadata(JsonObject package, string where)
    {
        var scripts = new Dictionary<string, (string, IReadOnlyList<int>)>(StringComparer.Ordinal);
        foreach (var (item, at) in Objects(package, "scripts", "script", where))
        {
            var id = Text(item, "id", at);
            if (!scripts.TryAdd(id, (Text(item, "sha256", at), IntList(item, "majors", at))))
                throw new KnowledgePackageException($"{where}: script '{id}' appears twice in 'scripts'.");
        }
        return scripts;
    }

    private static List<KnowledgeEntry> LoadEntries(string root)
    {
        const string manifestPath = SkillFolder + "/manifest.json";
        var manifest = ReadJson(root, manifestPath);
        var schema = Int(manifest, "schema", manifestPath);
        if (schema != SupportedManifestSchema)
            throw new KnowledgePackageException($"{manifestPath}: schema {schema} is not supported; this bridge reads schema {SupportedManifestSchema}.");

        var entries = new List<KnowledgeEntry>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (e, where) in Objects(manifest, "entries", "entry", manifestPath))
        {
            var id = Text(e, "id", where);
            if (!ids.Add(id))
                throw new KnowledgePackageException($"{manifestPath}: entry id '{id}' appears twice.");
            var path = SkillPath(Text(e, "path", where), where, "path");
            entries.Add(new KnowledgeEntry(
                id,
                Text(e, "title", where),
                path,
                Text(e, "answers", where),
                TextList(e, "keywords", where),
                TextList(e, "api", where),
                TextList(e, "language", where),
                Text(e, "status", where),
                NullableText(e, "verified_on", where),
                IntList(e, "majors", where),
                LoadRecipe(root, e, where),
                NullableText(e, "superseded_by", where),
                ReadText(root, SkillFolder + "/" + path)));
        }
        return entries;
    }

    private static EntryRecipe? LoadRecipe(string root, JsonObject entry, string where)
    {
        if (!entry.ContainsKey("recipe"))
            throw new KnowledgePackageException($"{where}: 'recipe' is missing (an object or null).");
        if (entry["recipe"] is null)
            return null;
        if (entry["recipe"] is not JsonObject recipe)
            throw new KnowledgePackageException($"{where}: 'recipe' must be an object or null.");
        var at = where + " recipe";
        var path = SkillPath(Text(recipe, "path", at), at, "path");
        if (!path.EndsWith(".csx", StringComparison.Ordinal))
            throw new KnowledgePackageException($"{at}: 'path' must name a .csx file (got '{path}').");
        var code = ReadText(root, SkillFolder + "/" + path);
        var (effects, parameters) = RecipeHeader.Parse(code, SkillFolder + "/" + path);
        return new EntryRecipe(path, Text(recipe, "status", at), IntList(recipe, "majors", at), effects, parameters, code);
    }

    private static List<Gotcha> LoadGotchas(string root)
    {
        const string gotchasPath = SkillFolder + "/gotchas.json";
        var json = ReadJson(root, gotchasPath);
        var schema = Int(json, "schema", gotchasPath);
        if (schema != SupportedGotchasSchema)
            throw new KnowledgePackageException($"{gotchasPath}: schema {schema} is not supported; this bridge reads schema {SupportedGotchasSchema}.");

        var gotchas = new List<Gotcha>();
        var numbers = new HashSet<int>();
        foreach (var (g, where) in Objects(json, "gotchas", "gotcha", gotchasPath))
        {
            var number = Int(g, "number", where);
            if (!numbers.Add(number))
                throw new KnowledgePackageException($"{gotchasPath}: gotcha {number} appears twice.");
            var path = SkillPath(Text(g, "path", where), where, "path");
            gotchas.Add(new Gotcha(
                number,
                Text(g, "id", where),
                Text(g, "title", where),
                Bool(g, "always", where),
                [.. TextList(g, "members", where).Select(ApiName.FromTag)],
                TextList(g, "languages", where),
                path,
                Markdown.WithoutFrontMatter(ReadText(root, SkillFolder + "/" + path))));
        }
        return [.. gotchas.OrderBy(g => g.Number)];
    }

    private static List<LedgerRow> LoadLedger(string root)
    {
        const string ledgerPath = SkillFolder + "/api-ledger.json";
        var json = ReadJson(root, ledgerPath);
        var rows = new List<LedgerRow>();
        foreach (var (r, where) in Objects(json, "rows", "row", ledgerPath))
        {
            rows.Add(new LedgerRow(
                Text(r, "section", where),
                NullableText(r, "interface", where),
                TextList(r, "members", where),
                Text(r, "form", where),
                PlainText(r, "purpose", where),
                NullableText(r, "on", where),
                Text(r, "status", where),
                NullableText(r, "note", where),
                NullableText(r, "provenance", where),
                IntList(r, "majors", where)));
        }
        return rows;
    }

    private static List<PackagedScript> LoadScripts(string root, Dictionary<string, (string Sha256, IReadOnlyList<int> Majors)> listed)
    {
        var scripts = new List<PackagedScript>();
        var folder = Path.Combine(root, "scripts");
        if (Directory.Exists(folder))
        {
            foreach (var dir in Directory.GetDirectories(folder).Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileName(dir);
                var rel = $"scripts/{name}/script.json";
                var json = ReadJson(root, rel);
                var id = Text(json, "id", rel);
                if (id != name)
                    throw new KnowledgePackageException($"{rel}: 'id' is '{id}', not its folder's name '{name}'.");
                if (!listed.TryGetValue(id, out var meta))
                    throw new KnowledgePackageException($"package.json: 'scripts' does not list the script '{id}'.");
                if (json["params"] is not JsonArray parameters)
                    throw new KnowledgePackageException($"{rel}: 'params' must be an array.");
                scripts.Add(new PackagedScript(
                    id,
                    Text(json, "title", rel),
                    parameters.DeepClone(),
                    Text(json, "effects", rel),
                    Bool(json, "irreversible", rel),
                    Text(json, "status", rel),
                    Bool(json, "openTargets", rel),
                    meta.Majors,
                    meta.Sha256));
            }
        }
        var unknown = listed.Keys.Where(id => scripts.All(s => s.Id != id)).Order(StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
            throw new KnowledgePackageException($"package.json: 'scripts' lists {string.Join(", ", unknown)}, which has no scripts/<id>/script.json.");
        return scripts;
    }

    /// <summary>A manifest or gotchas.json path must stay inside the skill folder.</summary>
    private static string SkillPath(string path, string where, string name)
    {
        var segments = path.Split('/');
        if (Path.IsPathRooted(path) || path.Contains('\\', StringComparison.Ordinal) || path.Contains(':', StringComparison.Ordinal)
            || segments.Any(s => s is "" or "." or ".."))
            throw new KnowledgePackageException($"{where}: '{name}' '{path}' must be a relative path inside the skill folder.");
        return path;
    }

    private static string FullPath(string root, string relative) =>
        Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>
    /// A package file's bytes; one that starts with a UTF-8 byte-order mark is refused (SPEC/03 §8.3). A file that is not
    /// there is the package's fault; one that cannot be read (locked, denied, a disk error) is not a verdict on the
    /// content (SPEC/03 §13.4, C2 review R2): that <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>
    /// reaches the caller as it is.
    /// </summary>
    private static byte[] ReadBytes(string root, string relative)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(FullPath(root, relative));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new KnowledgePackageException($"{relative}: is missing.", ex);
        }
        if (bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            throw new KnowledgePackageException($"{relative}: starts with a byte-order mark; package files are UTF-8 without one.");
        return bytes;
    }

    /// <summary>A package text file, decoded as strict UTF-8 (SPEC/03 §8.3).</summary>
    private static string ReadText(string root, string relative)
    {
        var bytes = ReadBytes(root, relative);
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new KnowledgePackageException($"{relative}: not valid UTF-8 ({ex.Message}).", ex);
        }
    }

    private static JsonObject ReadJson(string root, string relative) => ParseObject(ReadBytes(root, relative), relative);

    /// <summary>
    /// Parses a JSON file's bytes after checking they are strict UTF-8: System.Text.Json accepts invalid
    /// UTF-8 inside a string and throws <see cref="InvalidOperationException"/> only when the string is
    /// read (or, in a key, while parsing), so the bytes are checked first (SPEC/03 §8.3).
    /// </summary>

    private static JsonObject ParseObject(byte[] bytes, string where)
    {
        if (!System.Text.Unicode.Utf8.IsValid(bytes))
            throw new KnowledgePackageException($"{where}: not valid UTF-8.");
        try
        {
            return JsonNode.Parse(bytes) as JsonObject
                ?? throw new KnowledgePackageException($"{where}: must be a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new KnowledgePackageException($"{where}: not valid JSON ({ex.Message}).", ex);
        }
    }

    /// <summary>The objects of an array, each with its place for messages (<c>manifest.json entry 3</c>).</summary>
    private static IEnumerable<(JsonObject Item, string Where)> Objects(JsonObject obj, string name, string singular, string where)
    {
        if (obj[name] is not JsonArray array)
            throw new KnowledgePackageException($"{where}: '{name}' must be an array.");
        for (var i = 0; i < array.Count; i++)
        {
            var at = $"{where} {singular} {i + 1}";
            yield return (array[i] as JsonObject ?? throw new KnowledgePackageException($"{at}: not an object."), at);
        }
    }

    /// <summary>A required, non-empty string.</summary>
    private static string Text(JsonObject obj, string name, string where) =>
        NullableText(obj, name, where) is { Length: > 0 } value
            ? value
            : throw new KnowledgePackageException($"{where}: '{name}' must be a non-empty string.");

    /// <summary>A required string, which may be empty.</summary>
    private static string PlainText(JsonObject obj, string name, string where) =>
        NullableText(obj, name, where) ?? throw new KnowledgePackageException($"{where}: '{name}' must be a string.");

    /// <summary>A key that must be present, holding a string or null.</summary>
    private static string? NullableText(JsonObject obj, string name, string where)
    {
        if (!obj.TryGetPropertyValue(name, out var node))
            throw new KnowledgePackageException($"{where}: '{name}' is missing.");
        return node switch
        {
            null => null,
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            _ => throw new KnowledgePackageException($"{where}: '{name}' must be a string."),
        };
    }

    private static int Int(JsonObject obj, string name, string where) =>
        obj[name] is JsonValue v && v.TryGetValue<int>(out var i)
            ? i
            : throw new KnowledgePackageException($"{where}: '{name}' must be an integer.");

    private static long Long(JsonObject obj, string name, string where) =>
        obj[name] is JsonValue v && v.TryGetValue<long>(out var i) && i >= 0
            ? i
            : throw new KnowledgePackageException($"{where}: '{name}' must be a non-negative integer.");

    private static bool Bool(JsonObject obj, string name, string where) =>
        obj[name] is JsonValue v && v.TryGetValue<bool>(out var b)
            ? b
            : throw new KnowledgePackageException($"{where}: '{name}' must be true or false.");

    private static string[] TextList(JsonObject obj, string name, string where)
    {
        if (obj[name] is not JsonArray array)
            throw new KnowledgePackageException($"{where}: '{name}' must be an array.");
        return [.. array.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s)
            ? s
            : throw new KnowledgePackageException($"{where}: '{name}' must hold strings."))];
    }

    private static int[] IntList(JsonObject obj, string name, string where)
    {
        if (obj[name] is not JsonArray array)
            throw new KnowledgePackageException($"{where}: '{name}' must be an array.");
        return [.. array.Select(n => n is JsonValue v && v.TryGetValue<int>(out var i)
            ? i
            : throw new KnowledgePackageException($"{where}: '{name}' must hold integers."))];
    }
}
