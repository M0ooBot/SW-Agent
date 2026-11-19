using System.Text.Json.Nodes;
using SwAgent.Bridge.Knowledge;
using SwAgent.Tests.Shared;
using Xunit;

namespace SwAgent.Bridge.Tests.Knowledge;

/// <summary>Reading a schema-2 package (SPEC/03 §11) made by <see cref="TestPackageBuilder"/>.</summary>
public sealed class KnowledgePackageTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void The_standard_package_reads_whole()
    {
        var builder = TestPackageBuilder.Standard();
        var dir = Write(builder);

        var package = KnowledgePackage.Load(dir);

        Assert.Equal(Path.GetFullPath(dir), package.Root);
        Assert.Equal("2.0.0", package.Version);
        Assert.Equal("0.1.0", package.MinKit);
        Assert.Equal(builder.BuiltFrom, package.BuiltFrom);
        Assert.Equal(TestPackageBuilder.Sha256(File.ReadAllBytes(Path.Combine(dir, "package.json"))), package.PackageJsonSha256);
        var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/'))
            .Where(f => f != "package.json")
            .Order(StringComparer.Ordinal);
        Assert.Equal(files, package.Files.Select(f => f.Path));
        Assert.All(package.Files, f => Assert.Equal(new FileInfo(Path.Combine(dir, f.Path)).Length, f.Size));

        Assert.Equal(["reading-01-read-the-title", "files-01-convert-step", "features-01-fillet", "connect-01-attach"], package.Entries.Select(e => e.Id));
        var reading = package.Entries[0];
        Assert.Equal("entries/reading/01-read-the-title.md", reading.Path);
        Assert.Equal(["python"], reading.Language);
        Assert.Equal([34], reading.Majors);
        Assert.Equal("SolidWorks 2026 (34.0.0)", reading.VerifiedOn);
        Assert.Null(reading.SupersededBy);
        Assert.Equal(File.ReadAllText(Path.Combine(dir, "skills", "sw-macro-database", "entries", "reading", "01-read-the-title.md")), reading.Markdown);
        var recipe = reading.Recipe!;
        Assert.Equal("entries/reading/01-read-the-title.csx", recipe.Path);
        Assert.Equal("verified", recipe.Status);
        Assert.Equal([34], recipe.Majors);
        Assert.Equal("read-only", recipe.Effects);
        Assert.Equal([new RecipeParam("name", "string", false, "The document's name; default the active document.")], recipe.Params);
        Assert.Equal(builder.Entries[0].Recipe!.Code, recipe.Code);
        Assert.All(package.Entries.Skip(1), e => Assert.Null(e.Recipe));
        Assert.Same(reading, package.FindEntry("READING-01-read-the-title"));
        Assert.Null(package.FindEntry("nothing"));

        Assert.Equal([1, 2, 3, 4, 5, 10], package.Gotchas.Select(g => g.Number));
        var g4 = package.Gotchas[3];
        Assert.Equal("G4", g4.Id);
        Assert.False(g4.Always);
        Assert.Equal([new ApiName("IComponent2", "Name2"), new ApiName(null, "GetName")], g4.Members);
        Assert.Equal(["all"], g4.Languages);
        Assert.Equal("gotchas/004-a-component-s-name.md", g4.Path);
        Assert.Equal(builder.Gotchas[3].Body, g4.Body);
        Assert.Equal([true, true, false, false, false, false], package.Gotchas.Select(g => g.Always));

        Assert.Equal(9, package.Ledger.Count);
        var box = package.Ledger[5];
        Assert.Equal(("Geometry interrogation", (string?)null, "IFace2", "verified"), (box.Section, box.Interface, box.On, box.Status));
        Assert.Equal([new ApiName("IFace2", "GetBox")], box.Names);
        Assert.Equal("Verified", package.Ledger[1].Note);
        Assert.Equal("dev runs 2026-09-15", package.Ledger[0].Provenance);
        Assert.Equal(["ISldWorks"], package.Ledger[0].Interfaces);
        Assert.Equal(["IVertex", "IRefPoint"], package.Ledger[4].Interfaces);
        Assert.Equal(["IRefPlane"], package.Ledger[8].Interfaces);
        Assert.Empty(package.Ledger[6].Interfaces);

        Assert.Equal(["convert-step", "upgrade-file-version"], package.Scripts.Select(s => s.Id));
        var upgrade = package.Scripts[1];
        Assert.Equal(("modifies-models", true, "partly-verified", false), (upgrade.Effects, upgrade.Irreversible, upgrade.Status, upgrade.OpenTargets));
        Assert.Equal([32], upgrade.Majors);
        var scriptBytes = File.ReadAllBytes(Path.Combine(dir, "scripts", "upgrade-file-version", "script.json"))
            .Concat(File.ReadAllBytes(Path.Combine(dir, "scripts", "upgrade-file-version", "script.csx"))).ToArray();
        Assert.Equal(TestPackageBuilder.Sha256(scriptBytes), upgrade.Sha256);
        Assert.Equal("targets", (string?)upgrade.Params![0]!["role"]);

        Assert.StartsWith("CREATE VIRTUAL TABLE entries", package.Search.EntriesCreate, StringComparison.Ordinal);
    }

    [Fact]
    public void A_zip_holds_the_same_files_as_the_folder_and_two_zips_are_identical()
    {
        var builder = TestPackageBuilder.Standard();
        var first = Path.Combine(_temp.Path, "a.zip");
        var second = Path.Combine(_temp.Path, "b.zip");
        var hash = builder.WriteZip(first);

        Assert.Equal(hash, builder.WriteZip(second));
        Assert.Equal(File.ReadAllBytes(first), File.ReadAllBytes(second));

        var extracted = Path.Combine(_temp.Path, "extracted");
        System.IO.Compression.ZipFile.ExtractToDirectory(first, extracted);
        Assert.Equal(KnowledgePackage.Load(Write(builder)).PackageJsonSha256, KnowledgePackage.Load(extracted).PackageJsonSha256);
    }

    [Fact]
    public void A_schema_1_package_is_refused_by_name()
    {
        var dir = Write(TestPackageBuilder.Standard());
        File.WriteAllText(Path.Combine(dir, "package.json"), """{"schema": 1, "version": "0.0.0+ddb14e8"}""");

        var error = Assert.Throws<KnowledgePackageException>(() => KnowledgePackage.Load(dir));
        Assert.Equal("package.json: schema 1 is not supported; this bridge reads schema 2.", error.Message);
    }

    [Fact]
    public void A_missing_folder_or_file_is_reported()
    {
        Assert.Contains("does not exist", Assert.Throws<KnowledgePackageException>(() => KnowledgePackage.Load(Path.Combine(_temp.Path, "none"))).Message, StringComparison.Ordinal);

        var dir = Write(TestPackageBuilder.Standard());
        File.Delete(Path.Combine(dir, "skills", "sw-macro-database", "gotchas.json"));
        Assert.StartsWith("skills/sw-macro-database/gotchas.json: cannot be read", Assert.Throws<KnowledgePackageException>(() => KnowledgePackage.Load(dir)).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("package.json", "minKit", null, "package.json: 'minKit' is missing.")]
    [InlineData("package.json", "files", 3, "package.json: 'files' must be an array.")]
    [InlineData("skills/sw-macro-database/manifest.json", "schema", 1, "skills/sw-macro-database/manifest.json: schema 1 is not supported; this bridge reads schema 2.")]
    [InlineData("skills/sw-macro-database/gotchas.json", "schema", 2, "skills/sw-macro-database/gotchas.json: schema 2 is not supported; this bridge reads schema 1.")]
    [InlineData("skills/sw-macro-database/api-ledger.json", "rows", null, "skills/sw-macro-database/api-ledger.json: 'rows' must be an array.")]
    public void A_malformed_top_level_names_the_file_and_the_field(string file, string field, int? value, string message)
    {
        var dir = Write(TestPackageBuilder.Standard());
        EditJson(dir, file, json =>
        {
            if (value is null)
                json.Remove(field);
            else
                json[field] = value.Value;
        });

        Assert.Equal(message, Assert.Throws<KnowledgePackageException>(() => KnowledgePackage.Load(dir)).Message);
    }

    [Theory]
    [InlineData("superseded_by", null, "skills/sw-macro-database/manifest.json entry 2: 'superseded_by' is missing.")]
    [InlineData("majors", "[\"32\"]", "skills/sw-macro-database/manifest.json entry 2: 'majors' must hold integers.")]
    [InlineData("language", "\"python\"", "skills/sw-macro-database/manifest.json entry 2: 'language' must be an array.")]
    [InlineData("recipe", null, "skills/sw-macro-database/manifest.json entry 2: 'recipe' is missing (an object or null).")]
    [InlineData("recipe", "\"yes\"", "skills/sw-macro-database/manifest.json entry 2: 'recipe' must be an object or null.")]
    [InlineData("path", "\"../../package.json\"", "skills/sw-macro-database/manifest.json entry 2: 'path' '../../package.json' must be a relative path inside the skill folder.")]
    [InlineData("title", "\"\"", "skills/sw-macro-database/manifest.json entry 2: 'title' must be a non-empty string.")]
    public void A_malformed_entry_names_the_entry_and_the_field(string field, string? json, string message)
    {
        var dir = Write(TestPackageBuilder.Standard());
        EditJson(dir, "skills/sw-macro-database/manifest.json", manifest =>
        {
            var entry = manifest["entries"]![1]!.AsObject();
            if (json is null)
                entry.Remove(field);
            else
                entry[field] = JsonNode.Parse(json);
        });

        Assert.Equal(message, Assert.Throws<KnowledgePackageException>(() => KnowledgePackage.Load(dir)).Message);
    }

    [Fact]
    public void Repeated_ids_and_numbers_are_refused()
    {
        var dir = Write(TestPackageBuilder.Standard());
        EditJson(dir, "skills/sw-macro-database/manifest.json", m => m["entries"]![1]!["id"] = "Reading-01-read-the-title");
        Assert.Equal(
            "skills/sw-macro-database/manifest.json: entry id 'Reading-01-read-the-title' appears twice.",
            Assert.Throws<KnowledgePackageException>(() => KnowledgePackage.Load(dir)).Message);

        dir = Write(TestPackageBuilder.Standard(), "second");
        EditJson(dir, "skills/sw-macro-database/gotchas.json", g => g["gotchas"]![1]!["number"] = 1);
        Assert.Equal(
            "skills/sw-macro-database/gotchas.json: gotcha 1 appears twice.",
            Assert.Throws<KnowledgePackageException>(() => KnowledgePackage.Load(dir)).Message);
    }

    [Theory]
    [InlineData("always", "\"yes\"", "skills/sw-macro-database/gotchas.json gotcha 3: 'always' must be true or false.")]
    [InlineData("members", "null", "skills/sw-macro-database/gotchas.json gotcha 3: 'members' must be an array.")]
    [InlineData("number", "\"3\"", "skills/sw-macro-database/gotchas.json gotcha 3: 'number' must be an integer.")]
    public void A_malformed_gotcha_names_the_gotcha_and_the_field(string field, string json, string message)
    {
        var dir = Write(TestPackageBuilder.Standard());
        EditJson(dir, "skills/sw-macro-database/gotchas.json", g => g["gotchas"]![2]![field] = JsonNode.Parse(json));
        Assert.Equal(message, Assert.Throws<KnowledgePackageException>(() => KnowledgePackage.Load(dir)).Message);
    }

    [Theory]
    [InlineData("interface", null, "skills/sw-macro-database/api-ledger.json row 4: 'interface' is missing.")]
    [InlineData("members", "[3]", "skills/sw-macro-database/api-ledger.json row 4: 'members' must hold strings.")]
    [InlineData("purpose", "null", "skills/sw-macro-database/api-ledger.json row 4: 'purpose' must be a string.")]
    public void A_malformed_ledger_row_names_the_row_and_the_field(string field, string? json, string message)
    {
        var dir = Write(TestPackageBuilder.Standard());
        EditJson(dir, "skills/sw-macro-database/api-ledger.json", l =>
        {
            var row = l["rows"]![3]!.AsObject();
            if (json is null)
                row.Remove(field);
            else
                row[field] = JsonNode.Parse(json);
        });
        Assert.Equal(message, Assert.Throws<KnowledgePackageException>(() => KnowledgePackage.Load(dir)).Message);
    }

    [Fact]
    public void Scripts_must_agree_with_the_scripts_package_json_lists()
    {
        var dir = Write(TestPackageBuilder.Standard());
        EditJson(dir, "package.json", p => p["scripts"]!.AsArray().RemoveAt(0));
        Assert.Equal("package.json: 'scripts' does not list the script 'convert-step'.", Assert.Throws<KnowledgePackageException>(() => KnowledgePackage.Load(dir)).Message);

        dir = Write(TestPackageBuilder.Standard(), "second");
        Directory.Delete(Path.Combine(dir, "scripts", "convert-step"), recursive: true);
        Assert.Equal("package.json: 'scripts' lists convert-step, which has no scripts/<id>/script.json.", Assert.Throws<KnowledgePackageException>(() => KnowledgePackage.Load(dir)).Message);

        dir = Write(TestPackageBuilder.Standard(), "third");
        EditJson(dir, "scripts/convert-step/script.json", s => s["id"] = "convert-iges");
        Assert.Equal("scripts/convert-step/script.json: 'id' is 'convert-iges', not its folder's name 'convert-step'.", Assert.Throws<KnowledgePackageException>(() => KnowledgePackage.Load(dir)).Message);
    }

    [Theory]
    [InlineData("openTargets", null, "scripts/convert-step/script.json: 'openTargets' must be true or false.")]
    [InlineData("params", null, "scripts/convert-step/script.json: 'params' must be an array.")]
    [InlineData("params", "{}", "scripts/convert-step/script.json: 'params' must be an array.")]
    public void A_script_json_without_openTargets_or_params_is_refused(string field, string? json, string message)
    {
        var dir = Write(TestPackageBuilder.Standard());
        EditJson(dir, "scripts/convert-step/script.json", s =>
        {
            if (json is null)
                s.Remove(field);
            else
                s[field] = JsonNode.Parse(json);
        });
        Assert.Equal(message, Assert.Throws<KnowledgePackageException>(() => KnowledgePackage.Load(dir)).Message);
    }

    [Theory]
    [InlineData("skills/sw-macro-database/entries/files/01-convert-step.md")]
    [InlineData("skills/sw-macro-database/gotchas/002-the-api-is-in-metres-always.md")]
    [InlineData("skills/sw-macro-database/manifest.json")]
    [InlineData("skills/sw-macro-database/search.sql")]
    [InlineData("package.json")]
    public void A_file_with_a_byte_order_mark_is_refused(string file)
    {
        var dir = Write(TestPackageBuilder.Standard());
        var path = Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar));
        File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. File.ReadAllBytes(path)]);

        Assert.Equal(
            $"{file}: starts with a byte-order mark; package files are UTF-8 without one.",
            Assert.Throws<KnowledgePackageException>(() => KnowledgePackage.Load(dir)).Message);
    }

    [Theory]
    [InlineData("\"title\": \"Convert STEP files to parts\"", "\"title\": \"Convert STEP~ files to parts\"")]
    [InlineData("\"title\": \"Convert STEP files to parts\"", "\"ti~tle\": \"Convert STEP files to parts\"")]
    public void A_JSON_file_that_is_not_UTF_8_is_refused(string from, string to)
    {
        var dir = Write(TestPackageBuilder.Standard());
        var path = Path.Combine(dir, "skills", "sw-macro-database", "manifest.json");
        var text = File.ReadAllText(path);
        Assert.Contains(from, text, StringComparison.Ordinal);
        var bytes = System.Text.Encoding.UTF8.GetBytes(text.Replace(from, to, StringComparison.Ordinal));
        bytes[Array.IndexOf(bytes, (byte)'~')] = 0xE9; // a Latin-1 é: not UTF-8, in a string value or in a key
        File.WriteAllBytes(path, bytes);

        Assert.Equal(
            "skills/sw-macro-database/manifest.json: not valid UTF-8.",
            Assert.Throws<KnowledgePackageException>(() => KnowledgePackage.Load(dir)).Message);
    }

    [Fact]
    public void A_text_file_that_is_not_UTF_8_is_refused()
    {
        var dir = Write(TestPackageBuilder.Standard());
        var path = Path.Combine(dir, "skills", "sw-macro-database", "gotchas", "002-the-api-is-in-metres-always.md");
        File.WriteAllBytes(path, [.. File.ReadAllBytes(path), 0xE9, 0x0A]);

        Assert.StartsWith(
            "skills/sw-macro-database/gotchas/002-the-api-is-in-metres-always.md: not valid UTF-8",
            Assert.Throws<KnowledgePackageException>(() => KnowledgePackage.Load(dir)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void A_recipe_with_a_bad_header_is_refused_naming_the_sidecar()
    {
        var builder = TestPackageBuilder.Standard();
        builder.Entries[0] = builder.Entries[0] with { Recipe = builder.Entries[0].Recipe! with { Code = "// recipe-effects: deletes-everything\nreturn 1;\n" } };
        var dir = Write(builder);
        Assert.StartsWith(
            "skills/sw-macro-database/entries/reading/01-read-the-title.csx line 1: recipe-effects 'deletes-everything' is not one of",
            Assert.Throws<KnowledgePackageException>(() => KnowledgePackage.Load(dir)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void A_recipe_path_must_name_a_csx_file()
    {
        var dir = Write(TestPackageBuilder.Standard());
        EditJson(dir, "skills/sw-macro-database/manifest.json", m => m["entries"]![0]!["recipe"]!["path"] = "entries/reading/01-read-the-title.md");
        Assert.Equal(
            "skills/sw-macro-database/manifest.json entry 1 recipe: 'path' must name a .csx file (got 'entries/reading/01-read-the-title.md').",
            Assert.Throws<KnowledgePackageException>(() => KnowledgePackage.Load(dir)).Message);
    }

    [Fact]
    public void A_bad_search_sql_is_refused_naming_the_file()
    {
        var builder = TestPackageBuilder.Standard();
        builder.SearchSql = builder.SearchSql.Replace("-- @format 1", "-- @format 2", StringComparison.Ordinal);
        Assert.Equal(
            "skills/sw-macro-database/search.sql: format 2 is not supported; this bridge reads format 1.",
            Assert.Throws<KnowledgePackageException>(() => KnowledgePackage.Load(Write(builder))).Message);
    }

    [Fact]
    public void Gotcha_bodies_are_cut_after_the_front_matter_with_CRLF_normalised()
    {
        var dir = Write(TestPackageBuilder.Standard());
        var file = Path.Combine(dir, "skills", "sw-macro-database", "gotchas", "005-a-body-s-name.md");
        File.WriteAllText(file, "---\r\nnumber: 5\r\n---\r\nLine one\r\nline two\rline three");

        Assert.Equal("Line one\nline two\nline three", KnowledgePackage.Load(dir).Gotchas[4].Body);
    }

    private string Write(TestPackageBuilder builder, string name = "package") => builder.WriteFolder(Path.Combine(_temp.Path, name));

    private static void EditJson(string dir, string file, Action<JsonObject> change)
    {
        var path = Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar));
        var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        change(json);
        File.WriteAllText(path, json.ToJsonString());
    }
}

/// <summary>The blocks of <c>search.sql</c> (SPEC/03 §8.3).</summary>
public sealed class SearchSqlTests
{
    private const string Where = "search.sql";

    [Fact]
    public void The_four_blocks_are_read_whole()
    {
        var sql = SearchSql.Parse(TestPackageBuilder.StandardSearchSql, Where);
        Assert.Equal("CREATE VIRTUAL TABLE entries USING fts5(id UNINDEXED, title, answers, keywords, api, body, tokenize = 'unicode61');", sql.EntriesCreate);
        Assert.Equal("CREATE VIRTUAL TABLE gotchas USING fts5(number UNINDEXED, title, body, tokenize = 'unicode61');", sql.GotchasCreate);
        Assert.Equal("SELECT id FROM entries WHERE entries MATCH $q ORDER BY bm25(entries, 0, 8.0, 6.0, 4.0, 4.0, 1.0), id LIMIT $k;", sql.EntriesSearch);
        Assert.Equal("SELECT number FROM gotchas WHERE gotchas MATCH $q ORDER BY bm25(gotchas, 0, 8.0, 1.0), number LIMIT $k;", sql.GotchasSearch);
    }

    [Fact]
    public void CRLF_comments_in_a_block_and_statements_over_several_lines_are_fine()
    {
        var text = TestPackageBuilder.StandardSearchSql
            .Replace("-- @block gotchas.search\n", "-- @block gotchas.search\n-- best first\n", StringComparison.Ordinal)
            .Replace(" WHERE gotchas", "\nWHERE gotchas", StringComparison.Ordinal)
            .Replace("-- @format 1\n", "-- @format 1\n\n", StringComparison.Ordinal)
            .ReplaceLineEndings("\r\n");
        var sql = SearchSql.Parse(text, Where);
        Assert.Equal("-- best first\nSELECT number FROM gotchas\nWHERE gotchas MATCH $q ORDER BY bm25(gotchas, 0, 8.0, 1.0), number LIMIT $k;", sql.GotchasSearch);
    }

    [Theory]
    [InlineData("-- @block gotchas.search", "-- @block gotchas.find", "search.sql: unknown block 'gotchas.find'; the blocks are entries.create, gotchas.create, entries.search, gotchas.search.")]
    [InlineData("-- @block gotchas.create", "-- @block entries.create", "search.sql: block 'entries.create' appears twice.")]
    [InlineData("-- @format 1", "-- @format 2", "search.sql: format 2 is not supported; this bridge reads format 1.")]
    [InlineData("-- @format 1", "-- format 1", "search.sql: the first line must be '-- @format 1'.")]
    [InlineData("-- @format 1\n", "-- @format 1\nPRAGMA x;\n", "search.sql: line 2 is outside every block.")]
    [InlineData("-- @format 1\n", "-- @format 1\n\n-- The index of SPEC/03.\n", "search.sql: line 3 is outside every block.")]
    [InlineData("id LIMIT $k;", "id LIMIT $k; DROP TABLE x;", "search.sql: block 'entries.search' holds more than one statement.")]
    [InlineData("number LIMIT $k;", "number LIMIT $k;;", "search.sql: block 'gotchas.search' holds more than one statement.")]
    public void A_wrong_block_or_format_is_refused(string from, string to, string message) =>
        Assert.Equal(message, Assert.Throws<KnowledgePackageException>(() => SearchSql.Parse(TestPackageBuilder.StandardSearchSql.Replace(from, to, StringComparison.Ordinal), Where)).Message);

    [Theory]
    [InlineData("SELECT 1", true, true)]
    [InlineData("SELECT 1;", true, true)]
    [InlineData("-- why\nSELECT 1; -- done\n/* and */  ", true, true)]
    [InlineData("SELECT ';' AS a, \"b;\", [c;], `d;` FROM t WHERE x = 'it''s;';", true, true)]
    [InlineData("SELECT 1; SELECT 2", true, false)]
    [InlineData("SELECT 1;;", true, false)]
    [InlineData("SELECT 1 /* ; */ ; -- ;\n", true, true)]
    [InlineData("-- only a comment\n", false, true)]
    [InlineData("", false, true)]
    public void A_block_is_one_statement_when_nothing_but_comments_follows_its_semicolon(string sql, bool code, bool oneStatement)
    {
        Assert.Equal(code, SearchSql.HasCode(sql, out var one));
        Assert.Equal(oneStatement, one);
    }

    [Fact]
    public void A_missing_or_empty_block_is_refused()
    {
        var text = TestPackageBuilder.StandardSearchSql;
        var withoutSearch = text[..text.IndexOf("-- @block entries.search", StringComparison.Ordinal)] + text[text.IndexOf("-- @block gotchas.search", StringComparison.Ordinal)..];
        Assert.Equal("search.sql: block 'entries.search' is missing.", Assert.Throws<KnowledgePackageException>(() => SearchSql.Parse(withoutSearch, Where)).Message);

        var empty = text.Replace("-- @block gotchas.search\n", "-- @block gotchas.search\n\n-- @block extra\n", StringComparison.Ordinal);
        Assert.Equal("search.sql: block 'gotchas.search' is empty.", Assert.Throws<KnowledgePackageException>(() => SearchSql.Parse(empty, Where)).Message);
    }
}

/// <summary>The header of a C# recipe sidecar (SPEC/03 §4.2).</summary>
public sealed class RecipeHeaderTests
{
    private const string Where = "x.csx";

    [Fact]
    public void The_spec_example_reads()
    {
        var (effects, parameters) = RecipeHeader.Parse(
            "// recipe-effects: read-only\n// recipe-param: depth number required Extrusion depth in mm.\n// recipe-param: name string optional Feature name; default \"Boss\".\n\nvar x = 1;\n// recipe-effects: ignored after the code starts\n",
            Where);
        Assert.Equal("read-only", effects);
        Assert.Equal(
            [new RecipeParam("depth", "number", true, "Extrusion depth in mm."), new RecipeParam("name", "string", false, "Feature name; default \"Boss\".")],
            parameters);
    }

    [Theory]
    [InlineData("// recipe-effects: modifies-models\r\n// recipe-param: files files optional\r\nreturn;", "modifies-models", "")]
    [InlineData("// recipe-param: count int required  How many.\n// recipe-effects:  writes-new-files \n", "writes-new-files", "How many.")]
    public void Line_ends_spacing_and_an_empty_description_are_fine(string code, string effects, string description)
    {
        var (readEffects, parameters) = RecipeHeader.Parse(code, Where);
        Assert.Equal(effects, readEffects);
        Assert.Equal(description, Assert.Single(parameters).Description);
    }

    [Theory]
    [InlineData("var x = 1;\n// recipe-effects: read-only\n", "x.csx: the header has no recipe-effects line.")]
    [InlineData("// recipe-effects: read-only\n// recipe-effects: read-only\n", "x.csx line 2: recipe-effects appears twice.")]
    [InlineData("// recipe-effects: read-only\n// recipe-timeout: 5\n", "x.csx line 2: unknown header key 'recipe-timeout'; the keys are recipe-effects and recipe-param.")]
    [InlineData("// recipe-effects read-only\n", "x.csx line 1: a header line is '// recipe-<key>: <value>'.")]
    [InlineData("// recipe-effects: read-only\n// recipe-param: depth number\n", "x.csx line 2: recipe-param is '<name> <type> required|optional <description>'.")]
    [InlineData("// recipe-effects: read-only\n// recipe-param: Depth number required x\n", "x.csx line 2: recipe-param name 'Depth' is not camelCase.")]
    [InlineData("// recipe-effects: read-only\n// recipe-param: targets files required x\n", "x.csx line 2: recipe-param name 'targets' is a role the host synthesises.")]
    [InlineData("// recipe-effects: read-only\n// recipe-param: depth double required x\n", "x.csx line 2: recipe-param type 'double' is not one of string, bool, int, number, file, files, folder.")]
    [InlineData("// recipe-effects: read-only\n// recipe-param: depth number maybe x\n", "x.csx line 2: recipe-param 'depth' must be required or optional (got 'maybe').")]
    [InlineData("// recipe-effects: read-only\n// recipe-param: depth number required x\n// recipe-param: depth int optional y\n", "x.csx line 3: recipe-param 'depth' appears twice.")]
    public void A_malformed_header_is_refused_with_the_line(string code, string message) =>
        Assert.Equal(message, Assert.Throws<KnowledgePackageException>(() => RecipeHeader.Parse(code, Where)).Message);
}
