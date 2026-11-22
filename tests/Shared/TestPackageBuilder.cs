using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SwAgent.Tests.Shared;

/// <summary>An entry of a test package (SPEC/03 §4.4). Its file is <c>entries/&lt;Category&gt;/&lt;the id after the category&gt;.md</c>.</summary>
internal sealed record TestEntry(
    string Id,
    string Category,
    string Title,
    string Answers,
    string[] Keywords,
    string[] Api,
    string[] Language,
    string Status,
    string? VerifiedOn,
    int[] Majors,
    string Body)
{
    /// <summary>The C# recipe sidecar, or null.</summary>
    public TestRecipe? Recipe { get; init; }

    /// <summary>The entry that replaces this one, or null (the manifest status is then <c>superseded</c>).</summary>
    public string? SupersededBy { get; init; }

    /// <summary>The entry file's path in the skill folder.</summary>
    public string Path => $"entries/{Category}/{Id[(Category.Length + 1)..]}.md";

    /// <summary>The sidecar's path in the skill folder.</summary>
    public string RecipePath => System.IO.Path.ChangeExtension(Path, ".csx");
}

/// <summary>An entry's C# recipe: its status, majors and the whole <c>.csx</c> (header included, SPEC/03 §4.2).</summary>
internal sealed record TestRecipe(string Status, int[] Majors, string Code);

/// <summary>A gotcha of a test package (SPEC/03 §5). Its file is <c>gotchas/NNN-&lt;slug of the title&gt;.md</c>.</summary>
internal sealed record TestGotcha(int Number, string Title, bool Always, string[] Members, string[] Languages, string Body)
{
    /// <summary>The gotcha file's path in the skill folder.</summary>
    public string Path => $"gotchas/{Number:000}-{TestPackageBuilder.Slug(Title)}.md";
}

/// <summary>A row of a test package's <c>api-ledger.json</c> (SPEC/03 §6).</summary>
internal sealed record TestLedgerRow(
    string Section,
    string? Interface,
    string[] Members,
    string Form,
    string Purpose,
    string? On,
    string Status,
    string? Note,
    string? Provenance,
    int[] Majors);

/// <summary>A packaged script of a test package: its <c>script.json</c> fields, its majors (in <c>package.json</c>) and its <c>script.csx</c>.</summary>
internal sealed record TestScript(string Id, string Title, string Effects, bool Irreversible, string Status, string ParamsJson, int[] Majors, string Code)
{
    /// <summary>The script's <c>openTargets</c>.</summary>
    public bool OpenTargets { get; init; }
    public bool SupportsDryRun { get; init; } = true;
    public IReadOnlyList<JsonObject> Evidence { get; init; } = [];
}

/// <summary>One entry of a test package's zip, as it will be written.</summary>
/// <param name="Name">The entry name.</param>
/// <param name="Bytes">Its content.</param>
internal sealed record TestZipEntry(string Name, byte[] Bytes)
{
    /// <summary>The zip entry's external attributes (Unix mode in the high 16 bits); 0 by default.</summary>
    public int ExternalAttributes { get; init; }
}

/// <summary>
/// Makes schema-2 SW-Macro-Database packages in C# (SPEC/03 §8, §13.6, §18.1): a folder as it is
/// installed, or the release zip. <see cref="Standard"/> is a small, complete, valid package; tests
/// change its lists and properties before writing. Every file is UTF-8 without a BOM, with LF line
/// ends; <c>package.json</c> lists every other file with its SHA-256 and size, sorted by path, and
/// every script with the SHA-256 of its <c>script.json</c> and <c>script.csx</c> bytes. Zips are
/// deterministic (entries in path order, one fixed time stamp).
/// Deliberate faults live in another file of this partial class (the hooks below), so this file
/// stays the happy path.
/// </summary>
internal sealed partial class TestPackageBuilder
{
    /// <summary>The skill folder inside a package.</summary>
    public const string SkillFolder = "skills/sw-macro-database";

    /// <summary>The <c>search.sql</c> of SPEC/03 §8.3.</summary>
    public static readonly string StandardSearchSql = """
        -- @format 1
        -- @block entries.create
        CREATE VIRTUAL TABLE entries USING fts5(id UNINDEXED, title, answers, keywords, api, body, tokenize = 'unicode61');
        -- @block gotchas.create
        CREATE VIRTUAL TABLE gotchas USING fts5(number UNINDEXED, title, body, tokenize = 'unicode61');
        -- @block entries.search
        SELECT id FROM entries WHERE entries MATCH $q ORDER BY bm25(entries, 0, 8.0, 6.0, 4.0, 4.0, 1.0), id LIMIT $k;
        -- @block gotchas.search
        SELECT number FROM gotchas WHERE gotchas MATCH $q ORDER BY bm25(gotchas, 0, 8.0, 1.0), number LIMIT $k;

        """.ReplaceLineEndings("\n");

    private static readonly DateTimeOffset ZipTime = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, IndentSize = 2 };

    /// <summary>The package version.</summary>
    public string Version { get; set; } = "2.0.0";

    /// <summary><c>package.json</c>'s <c>minKit</c>.</summary>
    public string MinKit { get; set; } = "0.1.0";

    /// <summary><c>package.json</c>'s <c>builtFrom</c>.</summary>
    public string BuiltFrom { get; set; } = "0123456789abcdef0123456789abcdef01234567";

    /// <summary>The manifest's entries, in manifest order.</summary>
    public List<TestEntry> Entries { get; } = [];

    /// <summary>The gotchas (written to gotchas.json in number order).</summary>
    public List<TestGotcha> Gotchas { get; } = [];

    /// <summary>The API ledger's rows.</summary>
    public List<TestLedgerRow> LedgerRows { get; } = [];

    /// <summary>The packaged scripts.</summary>
    public List<TestScript> Scripts { get; } = [];

    /// <summary>The package's <c>search.sql</c>.</summary>
    public string SearchSql { get; set; } = StandardSearchSql;

    /// <summary>The package's <c>search-tests.json</c>: SPEC/03 §8.5's <c>match</c> vectors and <c>questions</c>.</summary>
    public JsonObject SearchTests { get; set; } = new()
    {
        ["format"] = 1,
        ["match"] = new JsonArray(
            Vector("get the title", "\"get\"* OR \"the\"* OR \"title\"*"),
            Vector("Title title TITLE", "\"Title\"*"),
            Vector("IModelDoc2.GetTitle — \"saved\"", "\"IModelDoc2\"* OR \"GetTitle\"* OR \"saved\"*"),
            Vector("", null)),
        ["questions"] = new JsonArray(
            Question("How do I get the title of an open document?", "reading-01-read-the-title"),
            Question("round the edges of a solid", "features-01-fillet"),
            Question("import a folder of STEP files", "files-01-convert-step"),
            Question("connect to SolidWorks that is already running", "connect-01-attach")),
    };

    /// <summary>
    /// The standard test package: four entries (one with a C# recipe), six gotchas (two on the
    /// always-list), ledger rows covering the interface rule of SPEC/03 §12.3 (a section interface, a
    /// two-interface section, members qualified with another interface, interfaces in the On cell),
    /// and two scripts.
    /// </summary>
    /// <param name="version">The package version.</param>
    /// <returns>A builder holding that package.</returns>
    public static TestPackageBuilder Standard(string version = "2.0.0")
    {
        var builder = new TestPackageBuilder { Version = version };
        builder.Entries.AddRange(
        [
            new TestEntry(
                "reading-01-read-the-title", "reading", "Read an open document's title", "How do I get the title of an open document?",
                ["title", "GetTitle", "document name"], ["IModelDoc2.GetTitle"], ["python"], "verified", "SolidWorks 2026 (34.0.0)", [34],
                "\n# Read an open document's title\n\nCall `GetTitle` on the `IModelDoc2`.\n")
            {
                Recipe = new TestRecipe("verified", [34], """
                    // recipe-effects: read-only
                    // recipe-param: name string optional The document's name; default the active document.

                    var doc = ctx.Docs.Active;
                    return doc.GetTitle();

                    """.ReplaceLineEndings("\n")),
            },
            new TestEntry(
                "files-01-convert-step", "files", "Convert STEP files to parts", "How do I import a folder of STEP files and save each as a part?",
                ["STEP", "import", "LoadFile4"], ["ISldWorks.LoadFile4"], ["csharp-standalone"], "unverified", null, [],
                "\n# Convert STEP files to parts\n\n`LoadFile4` imports a STEP file. The title of the new document is the file name.\n"),
            new TestEntry(
                "features-01-fillet", "features", "Fillet the edges of a body", "How do I round the edges of a solid from code?",
                ["fillet", "round", "edges"], ["IFeatureManager.FeatureFillet3"], ["vba"], "partly-verified", "SolidWorks 2024 SP5 (32.5.0)", [32],
                "\n# Fillet the edges of a body\n\nSelect the edges, then call `FeatureFillet3`.\n"),
            new TestEntry(
                "connect-01-attach", "connect", "Attach to a running SolidWorks", "How do I connect to SolidWorks without launching another copy?",
                ["attach", "connect", "running object table"], ["ISldWorks.RevisionNumber"], ["python", "vba"], "verified", "SolidWorks 2026 (34.0.0)", [34],
                "\n# Attach to a running SolidWorks\n\nWalk the running object table. NEAR AND OR NOT are plain words here.\n"),
        ]);
        builder.Gotchas.AddRange(
        [
            new TestGotcha(1, "The unversioned ProgID can point at the wrong SolidWorks", true, ["ISldWorks.RevisionNumber"], ["late-bound"],
                "\n`GetObject(, \"SldWorks.Application\")` failed with error 429. Ask `ISldWorks.RevisionNumber` which\nversion answered.\n"),
            new TestGotcha(2, "The API is in metres, always", true, ["IModelDoc2.InsertCurveFilePoint"], ["all"],
                "\nRecording the import dialog proved it: `InsertCurveFilePoint(0, 0, -0.05)`.\n\nRadians for angles.\n"),
            new TestGotcha(3, "InsertCurveFile is on the document, not the feature manager", false, ["IModelDoc2.InsertCurveFile"], ["pywin32", "late-bound"],
                "\nCalling it on `IFeatureManager` raises error 438. It is on IModelDoc2.InsertCurveFile.\n"),
            new TestGotcha(4, "A component's name", false, ["IComponent2.Name2", "GetName"], ["all"],
                "\nEvery component has a name; read it with `GetName` or `Name2`, never by parsing the title.\n"),
            new TestGotcha(5, "A body's name", false, ["IBody2.Name"], ["all"],
                "\n`IBody2.Name` is the body's own name, which a knit selects by.\n"),
            new TestGotcha(10, "Selecting an edge", false, ["IEntity.Select4", "SelectByID2"], ["csharp"],
                "\nUse IEntity.Select4 with a selection data object; an edge has no name for `SelectByID2`.\n"),
        ]);
        builder.LedgerRows.AddRange(
        [
            new TestLedgerRow("ISldWorks", "ISldWorks", ["RevisionNumber"], "`RevisionNumber`", "Version string, e.g. `\"34.0.0\"`", null, "verified", null, "dev runs 2026-09-15", [32, 33, 34]),
            new TestLedgerRow("ISldWorks", "ISldWorks", ["CloseDoc", "QuitDoc"], "`CloseDoc(title)` / `QuitDoc(title)`", "Close one document without a prompt", null, "verified", "Verified", null, []),
            new TestLedgerRow("IModelDoc2", "IModelDoc2", ["GetTitle"], "`GetTitle`", "The document's title", null, "verified", null, null, [34]),
            new TestLedgerRow("Documents in general", null, ["GetTitle"], "`GetTitle()` on any document", "The title, with the extension when shown", null, "partly-verified", "Verified for parts", null, [32]),
            new TestLedgerRow("Geometry interrogation", null, ["GetPoint"], "`GetPoint`", "A point's coordinates, in metres", "IVertex, IRefPoint", "verified", null, null, []),
            new TestLedgerRow("Geometry interrogation", null, ["IFace2.GetBox"], "`IFace2.GetBox`", "The face's box, metres", "IFace2", "verified", null, null, [32]),
            new TestLedgerRow("IDimension / IDisplayDimension", null, ["GetValue3", "IDisplayDimension.GetText"], "`GetValue3` / `IDisplayDimension.GetText`", "The value, and the text shown", null, "unverified", null, null, []),
            new TestLedgerRow("IView (a drawing view)", "IView", ["INote.GetNext", "GetNextView"], "`INote.GetNext` / `GetNextView`", "Walk a view's notes, then the next view", null, "verified", null, null, [34]),
            new TestLedgerRow("Geometry interrogation", null, ["Transform"], "`Transform` → `ArrayData`", "Sixteen doubles", "IRefPlane feature (from IFeature.GetSpecificFeature2)", "verified", null, null, []),
        ]);
        builder.Scripts.AddRange(
        [
            new TestScript("convert-step", "Convert a folder of STEP files", "writes-new-files", false, "unverified",
                """[{"name": "sourceFolder", "type": "folder", "required": true, "description": "Folder holding the STEP files."}]""", [],
                "// Converts STEP files.\nreturn 0;\n"),
            new TestScript("upgrade-file-version", "Re-save files in the current file format", "modifies-models", true, "partly-verified",
                """[{"name": "targets", "type": "files", "role": "targets", "required": true, "description": "Files to re-save."}]""", [32],
                "// Re-saves files.\nreturn 0;\n"),
        ]);
        return builder;
    }

    /// <summary>A lower-case slug: ASCII letters and digits, runs of anything else as one <c>-</c>.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The slug.</returns>
    public static string Slug(string text)
    {
        var slug = new StringBuilder();
        foreach (var c in text.ToLowerInvariant())
        {
            if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
                slug.Append(c);
            else if (slug.Length > 0 && slug[^1] != '-')
                slug.Append('-');
        }
        return slug.ToString().TrimEnd('-');
    }

    /// <summary>Every file of the package by path (with <c>/</c>), <c>package.json</c> included.</summary>
    /// <returns>The files, sorted by path (ordinal).</returns>
    public SortedDictionary<string, byte[]> BuildFiles()
    {
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        void Add(string path, string text) => files.Add(path, Encoding.UTF8.GetBytes(text));
        void AddSkill(string path, string text) => Add(SkillFolder + "/" + path, text);

        AddSkill("SKILL.md", $"---\nname: sw-macro-database\ndescription: SolidWorks API knowledge (test package {Version}).\n---\n\n# SW-Macro-Database {Version}\n");
        AddSkill("search.sql", SearchSql);
        AddSkill("search-tests.json", SearchTests.ToJsonString(Indented) + "\n");
        AddSkill("manifest.json", Manifest().ToJsonString(Indented) + "\n");
        foreach (var entry in Entries)
        {
            AddSkill(entry.Path, FrontMatter(("schema", "2"), ("id", entry.Id), ("title", entry.Title), ("status", entry.Status)) + entry.Body);
            if (entry.Recipe is { } recipe)
                AddSkill(entry.RecipePath, recipe.Code);
        }
        AddSkill("gotchas.json", GotchasJson().ToJsonString(Indented) + "\n");
        foreach (var gotcha in Gotchas)
            AddSkill(gotcha.Path, FrontMatter(("number", gotcha.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("title", gotcha.Title)) + gotcha.Body);
        AddSkill("api-ledger.json", LedgerJson().ToJsonString(Indented) + "\n");
        Add("skills/sw-macro-contribute/SKILL.md", "---\nname: sw-macro-contribute\ndescription: Contribute to SW-Macro-Database.\n---\n\n# Contributing\n");
        foreach (var script in Scripts)
        {
            Add($"scripts/{script.Id}/script.json", ScriptJson(script).ToJsonString(Indented) + "\n");
            Add($"scripts/{script.Id}/script.csx", script.Code);
            foreach (var evidence in script.Evidence)
                AddSkill($"evidence/{evidence["id"]!.GetValue<string>()}.json", evidence.ToJsonString(Indented) + "\n");
        }

        AdjustFiles(files);
        var packageJson = PackageJson(files);
        AdjustPackageJson(packageJson, files);
        files["package.json"] = Encoding.UTF8.GetBytes(packageJson.ToJsonString(Indented) + "\n");
        return files;
    }

    /// <summary>Writes the package as an installed folder.</summary>
    /// <param name="folder">The package folder (created; it must not hold another package).</param>
    /// <returns>The folder.</returns>
    public string WriteFolder(string folder)
    {
        foreach (var (path, bytes) in BuildFiles())
        {
            var full = System.IO.Path.Combine(folder, path.Replace('/', System.IO.Path.DirectorySeparatorChar));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
        }
        return folder;
    }

    /// <summary>Writes the package as its release zip.</summary>
    /// <param name="path">The zip file (replaced).</param>
    /// <returns>The zip's SHA-256, 64 lower-case hex digits.</returns>
    public string WriteZip(string path)
    {
        var entries = BuildFiles().Select(f => new TestZipEntry(f.Key, f.Value)).ToList();
        AdjustZipEntries(entries);
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            foreach (var item in entries)
            {
                var entry = zip.CreateEntry(item.Name, CompressionLevel.Optimal);
                entry.LastWriteTime = ZipTime;
                entry.ExternalAttributes = item.ExternalAttributes;
                using var content = entry.Open();
                content.Write(item.Bytes);
            }
        }
        return Sha256(File.ReadAllBytes(path));
    }

    /// <summary>A SHA-256 as 64 lower-case hex digits.</summary>
    /// <param name="bytes">The bytes.</param>
    /// <returns>The hash.</returns>
    public static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>Called with the content files before <c>package.json</c> lists them (a fault may change them).</summary>
    partial void AdjustFiles(SortedDictionary<string, byte[]> files);

    /// <summary>Called with <c>package.json</c> before it is written, and the files it lists (a fault may change either).</summary>
    partial void AdjustPackageJson(JsonObject packageJson, SortedDictionary<string, byte[]> files);

    /// <summary>Called with the zip's entries before they are written (a fault may rename, add, drop or mark them).</summary>
    partial void AdjustZipEntries(List<TestZipEntry> entries);

    private JsonObject PackageJson(SortedDictionary<string, byte[]> files) => new()
    {
        ["schema"] = 2,
        ["version"] = Version,
        ["builtFrom"] = BuiltFrom,
        ["minKit"] = MinKit,
        ["files"] = new JsonArray([.. files.Where(f => f.Key != "package.json").Select(f => (JsonNode?)new JsonObject
        {
            ["path"] = f.Key,
            ["sha256"] = Sha256(f.Value),
            ["size"] = f.Value.LongLength,
        })]),
        ["scripts"] = new JsonArray([.. Scripts.OrderBy(s => s.Id, StringComparer.Ordinal).Select(s => (JsonNode?)new JsonObject
        {
            ["id"] = s.Id,
            ["sha256"] = Sha256([.. files[$"scripts/{s.Id}/script.json"], .. files[$"scripts/{s.Id}/script.csx"]]),
            ["effects"] = s.Effects,
            ["irreversible"] = s.Irreversible,
            ["status"] = s.Status,
            ["majors"] = Ints(s.Majors),
        })]),
    };

    private JsonObject Manifest()
    {
        var entries = Entries.Select(e => (JsonNode?)new JsonObject
        {
            ["id"] = e.Id,
            ["title"] = e.Title,
            ["path"] = e.Path,
            ["category"] = e.Category,
            ["answers"] = e.Answers,
            ["keywords"] = Strings(e.Keywords),
            ["api"] = Strings(e.Api),
            ["language"] = Strings(e.Language),
            ["status"] = e.SupersededBy is null ? e.Status : "superseded",
            ["verified_on"] = e.VerifiedOn,
            ["majors"] = Ints(e.Majors),
            ["evidence"] = new JsonArray(),
            ["recipe"] = e.Recipe is { } r
                ? new JsonObject { ["path"] = e.RecipePath, ["status"] = r.Status, ["majors"] = Ints(r.Majors), ["evidence"] = new JsonArray() }
                : null,
            ["superseded_by"] = e.SupersededBy,
        });
        var byStatus = new JsonObject();
        foreach (var group in Entries.GroupBy(e => e.SupersededBy is null ? e.Status : "superseded").OrderBy(g => g.Key, StringComparer.Ordinal))
            byStatus[group.Key] = group.Count();
        return new JsonObject
        {
            ["schema"] = 2,
            ["description"] = "Test package made by TestPackageBuilder.",
            ["count"] = Entries.Count,
            ["by_status"] = byStatus,
            ["entries"] = new JsonArray([.. entries]),
        };
    }

    private JsonObject GotchasJson() => new()
    {
        ["schema"] = 1,
        ["gotchas"] = new JsonArray([.. Gotchas.OrderBy(g => g.Number).Select(g => (JsonNode?)new JsonObject
        {
            ["number"] = g.Number,
            ["id"] = $"G{g.Number}",
            ["title"] = g.Title,
            ["always"] = g.Always,
            ["members"] = Strings(g.Members),
            ["languages"] = Strings(g.Languages),
            ["path"] = g.Path,
        })]),
    };

    private JsonObject LedgerJson() => new()
    {
        ["preamble"] = "# API ledger\n\nTest ledger.\n",
        ["sections"] = new JsonArray([.. LedgerRows.Select(r => r.Section).Distinct().Select(s => (JsonNode?)new JsonObject { ["title"] = s, ["note"] = null })]),
        ["rows"] = new JsonArray([.. LedgerRows.Select(r => (JsonNode?)new JsonObject
        {
            ["section"] = r.Section,
            ["interface"] = r.Interface,
            ["members"] = Strings(r.Members),
            ["form"] = r.Form,
            ["purpose"] = r.Purpose,
            ["on"] = r.On,
            ["status"] = r.Status,
            ["note"] = r.Note,
            ["provenance"] = r.Provenance,
            ["languages"] = new JsonArray(),
            ["majors"] = Ints(r.Majors),
            ["evidence"] = new JsonArray(),
        })]),
    };

    private static JsonObject ScriptJson(TestScript s) => new()
    {
        ["id"] = s.Id,
        ["title"] = s.Title,
        ["status"] = s.Status,
        ["evidence"] = Strings(s.Evidence.Select(evidence => evidence["id"]!.GetValue<string>())),
        ["effects"] = s.Effects,
        ["irreversible"] = s.Irreversible,
        ["supportsDryRun"] = s.SupportsDryRun,
        ["timeoutMinutes"] = 120,
        ["openTargets"] = s.OpenTargets,
        ["params"] = JsonNode.Parse(s.ParamsJson),
    };

    private static string FrontMatter(params (string Key, string Value)[] keys) =>
        "---\n" + string.Concat(keys.Select(k => $"{k.Key}: {k.Value}\n")) + "---\n";

    private static JsonObject Vector(string query, string? text) => new() { ["query"] = query, ["text"] = text };

    private static JsonObject Question(string question, string expect) => new() { ["question"] = question, ["expect"] = expect };

    private static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode?)v)]);

    private static JsonArray Ints(IEnumerable<int> values) => new([.. values.Select(v => (JsonNode?)v)]);
}
