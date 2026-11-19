using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Tools;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Paths;
using SwAgent.Tests.Shared;
using Xunit;

namespace SwAgent.Bridge.Tests.Knowledge;

/// <summary>The knowledge tools (SPEC/03 §12) through <see cref="KnowledgeService"/>, over the standard test package.</summary>
public sealed class KnowledgeToolsTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly DataRoot _dataRoot;
    private readonly KnowledgeService _service;

    public KnowledgeToolsTests()
    {
        _dataRoot = new DataRoot(_temp.Path);
        TestPackages.Install(_dataRoot);
        _service = new KnowledgeService(_dataRoot, TestPaths.FixtureVersion, drives: null);
    }

    public void Dispose()
    {
        _service.Dispose();
        _temp.Dispose();
    }

    [Fact]
    public void Loading_builds_the_index_under_the_data_root()
    {
        Assert.False(_service.IsLoaded);
        Assert.True(_service.TryLoad(out var problem), problem);
        Assert.Null(problem);
        Assert.True(_service.IsLoaded);
        var package = KnowledgePackage.Load(_dataRoot.SkillsVersionDir(TestPaths.FixtureVersion));
        var index = KnowledgeIndex.PathFor(_dataRoot, package);
        Assert.Equal($"{TestPaths.FixtureVersion}-{package.PackageJsonSha256[..8]}.db", Path.GetFileName(index));
        Assert.Equal([index], Directory.GetFiles(_dataRoot.IndexDir));
    }

    [Fact]
    public void Db_search_returns_the_spec_columns_best_first()
    {
        var result = Ok(_service.DbSearch("How do I get the title of an open document?"));

        Assert.Equal(["id", "title", "status", "majors", "language", "recipe", "answers"], Strings(result["columns"]));
        var first = Rows(result)[0];
        Assert.Equal(
            """["reading-01-read-the-title","Read an open document's title","verified",[34],["python"],"verified","How do I get the title of an open document?"]""",
            Json(first));
        Assert.Equal(["ok", "summary", "columns", "rows"], result.Select(p => p.Key));
    }

    [Fact]
    public void Db_search_shows_an_entry_without_a_recipe_as_null()
    {
        var row = Assert.Single(Rows(Ok(_service.DbSearch("fillet"))));
        Assert.Equal(
            """["features-01-fillet","Fillet the edges of a body","partly-verified",[32],["vba"],null,"How do I round the edges of a solid from code?"]""",
            Json(row));
    }

    [Fact]
    public void Db_search_weighs_the_title_above_the_body()
    {
        // "title" is in reading-01's title and keywords, and only in files-01's body.
        var ids = Rows(Ok(_service.DbSearch("title"))).Select(r => (string?)r[0]).ToList();
        Assert.Equal(["reading-01-read-the-title", "files-01-convert-step"], ids);
    }

    [Fact]
    public void Db_search_takes_operators_as_words_and_matches_prefixes()
    {
        Assert.Equal("connect-01-attach", (string?)Rows(Ok(_service.DbSearch("NEAR AND OR NOT")))[0][0]);
        Assert.Equal("features-01-fillet", (string?)Rows(Ok(_service.DbSearch("fill")))[0][0]);
        Assert.Equal("connect-01-attach", (string?)Rows(Ok(_service.DbSearch("running_object.table")))[0][0]);
    }

    [Fact]
    public void Db_search_does_not_index_the_front_matter()
    {
        // Every entry file's front matter says "schema: 2" and its status; neither is searchable.
        Assert.Empty(Rows(Ok(_service.DbSearch("schema"))));
        Assert.Empty(Rows(Ok(_service.DbSearch("unverified"))));
    }

    [Fact]
    public void Db_search_honours_k()
    {
        Assert.Single(Rows(Ok(_service.DbSearch("title document step fillet attach", 1))));
        Assert.Equal(4, Rows(Ok(_service.DbSearch("title document step fillet attach", 50))).Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("?!. _ -")]
    public void Db_search_without_words_returns_an_empty_list(string query)
    {
        var result = Ok(_service.DbSearch(query));
        Assert.Empty(Rows(result));
        Assert.Contains("no words", (string?)result["summary"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, 5)]
    [InlineData("title", 0)]
    [InlineData("title", 51)]
    public void Db_search_refuses_bad_arguments(string? query, int k) =>
        Error(_service.DbSearch(query, k), ErrorCode.InvalidArgument);

    [Fact]
    public void Db_search_refuses_an_overlong_query() =>
        Error(_service.DbSearch(new string('a', KnowledgeTools.MaxQueryLength + 1)), ErrorCode.InvalidArgument);

    [Theory]
    [InlineData(null)]
    [InlineData("recipe")]
    public void Db_entry_recipe_returns_the_sidecar_with_its_header(string? section)
    {
        var result = Ok(_service.DbEntry("reading-01-read-the-title", section, CallerInfo.Windows));
        var file = File.ReadAllText(SkillFile("entries", "reading", "01-read-the-title.csx"));

        Assert.Equal(["ok", "summary", "id", "title", "recipe_status", "recipe_majors", "effects", "params", "code", "path", "entryPath"], result.Select(p => p.Key));
        Assert.Equal("C# recipe for reading-01-read-the-title (verified).", (string?)result["summary"]);
        Assert.Equal("Read an open document's title", (string?)result["title"]);
        Assert.Equal("verified", (string?)result["recipe_status"]);
        Assert.Equal("[34]", result["recipe_majors"]!.ToJsonString());
        Assert.Equal("read-only", (string?)result["effects"]);
        Assert.Equal(
            """[{"name":"name","type":"string","required":false,"description":"The document's name; default the active document."}]""",
            Json(result["params"]));
        Assert.Equal(file, (string?)result["code"]);
        Assert.Equal("entries/reading/01-read-the-title.csx", (string?)result["path"]);
        Assert.Equal("entries/reading/01-read-the-title.md", (string?)result["entryPath"]);
    }

    [Fact]
    public void Db_entry_recipe_without_a_sidecar_returns_the_whole_entry_with_the_note()
    {
        var result = Ok(_service.DbEntry("files-01-convert-step", "recipe", CallerInfo.Windows));
        var file = File.ReadAllText(SkillFile("entries", "files", "01-convert-step.md"));

        Assert.Equal(["ok", "summary", "id", "title", "status", "verified_on", "majors", "language", "path", "note", "markdown"], result.Select(p => p.Key));
        Assert.Equal(file, (string?)result["markdown"]);
        Assert.Equal("no C# recipe; translation needed", KnowledgeTools.NoRecipeNote);
        Assert.Equal(KnowledgeTools.NoRecipeNote, (string?)result["note"]);
        Assert.Equal("entries/files/01-convert-step.md", (string?)result["path"]);
        Assert.Equal("unverified", (string?)result["status"]);
        Assert.Null(result["verified_on"]);
        Assert.Equal("[]", result["majors"]!.ToJsonString());
        Assert.Equal("""["csharp-standalone"]""", result["language"]!.ToJsonString());
        Assert.Equal("Entry files-01-convert-step: Convert STEP files to parts (unverified); no C# recipe; translation needed.", (string?)result["summary"]);
    }

    [Fact]
    public void Db_entry_full_returns_the_entry_and_its_recipe()
    {
        var result = Ok(_service.DbEntry("reading-01-read-the-title", "full", CallerInfo.Windows));

        Assert.Equal(["ok", "summary", "id", "title", "status", "verified_on", "majors", "language", "path", "markdown", "recipePath", "recipe"], result.Select(p => p.Key));
        Assert.Equal(File.ReadAllText(SkillFile("entries", "reading", "01-read-the-title.md")), (string?)result["markdown"]);
        Assert.Equal("entries/reading/01-read-the-title.csx", (string?)result["recipePath"]);
        Assert.Equal(File.ReadAllText(SkillFile("entries", "reading", "01-read-the-title.csx")), (string?)result["recipe"]);
        Assert.Equal("SolidWorks 2026 (34.0.0)", (string?)result["verified_on"]);
        Assert.Equal("Entry reading-01-read-the-title: Read an open document's title (verified); with its C# recipe (verified).", (string?)result["summary"]);
    }

    [Fact]
    public void Db_entry_full_without_a_recipe_has_no_recipe_and_no_note()
    {
        var result = Ok(_service.DbEntry("features-01-fillet", "full", CallerInfo.Windows));
        Assert.False(result.ContainsKey("recipe"));
        Assert.False(result.ContainsKey("recipePath"));
        Assert.False(result.ContainsKey("note"));
        Assert.Equal("""["vba"]""", result["language"]!.ToJsonString());
        Assert.EndsWith("(partly-verified); no C# recipe.", (string?)result["summary"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Recipe")]
    [InlineData("markdown")]
    [InlineData("")]
    public void Db_entry_refuses_another_section(string section) =>
        Error(_service.DbEntry("reading-01-read-the-title", section, CallerInfo.Windows), ErrorCode.InvalidArgument);

    [Fact]
    public void Db_entry_of_a_superseded_entry_says_by_which()
    {
        using var temp = new TempFolder();
        var root = new DataRoot(temp.Path);
        var builder = TestPackageBuilder.Standard(TestPaths.FixtureVersion);
        builder.Entries[2] = builder.Entries[2] with { SupersededBy = "connect-01-attach" };
        TestPackages.Install(root, builder);
        using var service = new KnowledgeService(root, TestPaths.FixtureVersion, drives: null);

        var result = Ok(service.DbEntry("features-01-fillet", null, CallerInfo.Windows));

        Assert.Equal("superseded", (string?)result["status"]);
        Assert.StartsWith("Entry features-01-fillet: Fillet the edges of a body (superseded by connect-01-attach); ", (string?)result["summary"], StringComparison.Ordinal);
        Assert.Equal("superseded", (string?)Assert.Single(Rows(Ok(service.DbSearch("fillet"))))[2]);
    }

    [Fact]
    public void Db_entry_past_the_cap_is_cut_at_a_heading_and_points_at_the_whole_file()
    {
        using var temp = new TempFolder();
        var root = new DataRoot(temp.Path);
        var builder = TestPackageBuilder.Standard(TestPaths.FixtureVersion);
        var sections = Enumerable.Range(1, 40).Select(i => $"## Section {i}\n\n" + string.Concat(Enumerable.Repeat("A \"quoted\" line of text.\n", 30)) + "\n");
        builder.Entries[2] = builder.Entries[2] with { Body = builder.Entries[2].Body + string.Concat(sections) };
        var dir = TestPackages.Install(root, builder);
        var file = Path.Combine(dir, "skills", "sw-macro-database", "entries", "features", "01-fillet.md");
        var whole = File.ReadAllText(file);
        Assert.True(whole.Length > ResultText.MaxResultChars);
        using var service = new KnowledgeService(root, TestPaths.FixtureVersion, drives: null);

        var wsl = service.DbEntry("features-01-fillet", null, CallerInfo.Wsl("Ubuntu"));
        var json = Ok(wsl);

        Assert.True(wsl.ToJsonString().Length <= ResultText.MaxResultChars);
        var markdown = (string)json["markdown"]!;
        Assert.StartsWith(markdown, whole, StringComparison.Ordinal);
        Assert.StartsWith("## Section ", whole[markdown.Length..], StringComparison.Ordinal);
        Assert.True((bool)json["truncated"]!);
        Assert.Equal(PathTranslator.ToCaller(file, CallerInfo.Wsl("Ubuntu")), (string?)json["fullResultPath"]);
        Assert.StartsWith("/mnt/", (string?)json["fullResultPath"], StringComparison.Ordinal);
        Assert.Contains("fullResultPath", (string?)json["summary"], StringComparison.Ordinal);

        Assert.Equal(file, (string?)Ok(service.DbEntry("features-01-fillet", "full", CallerInfo.Windows))["fullResultPath"]);
    }

    [Fact]
    public void A_recipe_past_the_cap_is_cut_and_points_at_the_sidecar()
    {
        using var temp = new TempFolder();
        var root = new DataRoot(temp.Path);
        var builder = TestPackageBuilder.Standard(TestPaths.FixtureVersion);
        var recipe = builder.Entries[0].Recipe!;
        var code = recipe.Code + string.Concat(Enumerable.Range(1, 800).Select(i => $"var x{i} = \"a line of code\";\n\n"));
        builder.Entries[0] = builder.Entries[0] with { Recipe = recipe with { Code = code } };
        var dir = TestPackages.Install(root, builder);
        using var service = new KnowledgeService(root, TestPaths.FixtureVersion, drives: null);

        var result = service.DbEntry("reading-01-read-the-title", "recipe", CallerInfo.Windows);
        var json = Ok(result);

        Assert.True(result.ToJsonString().Length <= ResultText.MaxResultChars);
        Assert.True((bool)json["truncated"]!);
        Assert.StartsWith((string)json["code"]!, code, StringComparison.Ordinal);
        Assert.Equal(Path.Combine(dir, "skills", "sw-macro-database", "entries", "reading", "01-read-the-title.csx"), (string?)json["fullResultPath"]);
        Assert.Contains("the whole recipe is at fullResultPath", (string?)json["summary"], StringComparison.Ordinal);
    }

    [Fact]
    public void Db_entry_full_leaves_out_a_recipe_too_long_to_fit_and_says_where_it_is()
    {
        using var temp = new TempFolder();
        var root = new DataRoot(temp.Path);
        var builder = TestPackageBuilder.Standard(TestPaths.FixtureVersion);
        var recipe = builder.Entries[0].Recipe!;
        var code = recipe.Code + string.Concat(Enumerable.Range(1, 1300).Select(i => $"var x{i:0000} = \"a line\";\n"));
        Assert.True(code.Length > 25_000);
        builder.Entries[0] = builder.Entries[0] with { Recipe = recipe with { Code = code } };
        TestPackages.Install(root, builder);
        using var service = new KnowledgeService(root, TestPaths.FixtureVersion, drives: null);

        var result = service.DbEntry("reading-01-read-the-title", "full", CallerInfo.Windows);
        var json = Ok(result);

        Assert.True(result.ToJsonString().Length <= ResultText.MaxResultChars);
        Assert.False(json.ContainsKey("recipe"));
        Assert.False(json.ContainsKey("truncated"));
        Assert.Equal("entries/reading/01-read-the-title.csx", (string?)json["recipePath"]);
        Assert.EndsWith("Call `GetTitle` on the `IModelDoc2`.\n", (string?)json["markdown"], StringComparison.Ordinal);
        Assert.Contains("(verified) does not fit beside the entry: it is at recipePath, and db_entry(section: \"recipe\") returns it.", (string?)json["summary"], StringComparison.Ordinal);

        // The recipe section still returns it, cut at the cap and pointing at the sidecar.
        var alone = Ok(service.DbEntry("reading-01-read-the-title", "recipe", CallerInfo.Windows));
        Assert.True((bool)alone["truncated"]!);
    }

    [Fact]
    public void Db_entry_full_of_an_entry_too_long_on_its_own_leaves_out_its_short_recipe_and_cuts_the_markdown()
    {
        using var temp = new TempFolder();
        var root = new DataRoot(temp.Path);
        var builder = TestPackageBuilder.Standard(TestPaths.FixtureVersion);
        var sections = Enumerable.Range(1, 40).Select(i => $"## Section {i}\n\n" + string.Concat(Enumerable.Repeat("A line of text.\n", 40)) + "\n");
        builder.Entries[0] = builder.Entries[0] with { Body = builder.Entries[0].Body + string.Concat(sections) };
        TestPackages.Install(root, builder);
        using var service = new KnowledgeService(root, TestPaths.FixtureVersion, drives: null);

        var result = service.DbEntry("reading-01-read-the-title", "full", CallerInfo.Windows);
        var json = Ok(result);

        Assert.True(result.ToJsonString().Length <= ResultText.MaxResultChars);
        Assert.False(json.ContainsKey("recipe"));
        Assert.Equal("entries/reading/01-read-the-title.csx", (string?)json["recipePath"]);
        Assert.True((bool)json["truncated"]!);
        Assert.StartsWith(
            "Entry reading-01-read-the-title: Read an open document's title (verified); its C# recipe (verified) does not fit beside the entry: it is at recipePath, and db_entry(section: \"recipe\") returns it. Cut to ",
            (string?)json["summary"],
            StringComparison.Ordinal);
    }

    [Fact]
    public void Line_breaks_in_package_text_become_spaces_in_a_summary()
    {
        Assert.Equal("a b c d", KnowledgeTools.OneLine("a\r\nb\rc\nd"));

        using var temp = new TempFolder();
        var root = new DataRoot(temp.Path);
        var builder = TestPackageBuilder.Standard(TestPaths.FixtureVersion);
        builder.Entries[2] = builder.Entries[2] with { Title = "Fillet\nthe edges" };
        TestPackages.Install(root, builder);
        using var service = new KnowledgeService(root, TestPaths.FixtureVersion, drives: null);

        var result = Ok(service.DbEntry("features-01-fillet", null, CallerInfo.Windows));

        Assert.StartsWith("Entry features-01-fillet: Fillet the edges (", (string?)result["summary"], StringComparison.Ordinal);
        Assert.Equal("Fillet\nthe edges", (string?)result["title"]);
    }

    [Fact]
    public void A_package_of_another_version_is_reported()
    {
        using var temp = new TempFolder();
        var root = new DataRoot(temp.Path);
        var builder = TestPackageBuilder.Standard("2.0.0");
        builder.WriteFolder(root.SkillsVersionDir(TestPaths.FixtureVersion));
        using var service = new KnowledgeService(root, TestPaths.FixtureVersion, drives: null);

        var error = Error(service.DbSearch("title"), ErrorCode.NotFound);
        Assert.Contains("is version 2.0.0", (string?)error["message"], StringComparison.Ordinal);
        Assert.Contains("not " + TestPaths.FixtureVersion, (string?)error["message"], StringComparison.Ordinal);
    }

    [Fact]
    public void A_schema_1_package_is_refused()
    {
        using var temp = new TempFolder();
        var root = new DataRoot(temp.Path);
        var dir = TestPackages.Install(root);
        File.WriteAllText(Path.Combine(dir, "package.json"), $$"""{"schema": 1, "version": "{{TestPaths.FixtureVersion}}"}""");
        using var service = new KnowledgeService(root, TestPaths.FixtureVersion, drives: null);

        var error = Error(service.ApiStatus("GetTitle"), ErrorCode.NotFound);
        Assert.Contains("package.json: schema 1 is not supported; this bridge reads schema 2", (string?)error["message"], StringComparison.Ordinal);
    }

    [Fact]
    public void Db_entry_ids_ignore_case_and_surrounding_space() =>
        Assert.Equal("reading-01-read-the-title", (string?)Ok(_service.DbEntry(" READING-01-read-the-title ", "full", CallerInfo.Windows))["id"]);

    [Fact]
    public void Db_entry_of_an_unknown_id_is_not_found()
    {
        Error(_service.DbEntry("no-such-entry", null, CallerInfo.Windows), ErrorCode.NotFound);
        Error(_service.DbEntry(" ", null, CallerInfo.Windows), ErrorCode.InvalidArgument);
    }

    [Fact]
    public void Scripts_list_reads_every_script_json_and_the_majors_of_package_json()
    {
        var result = Ok(_service.ScriptsList());
        Assert.Equal(["id", "title", "params", "effects", "irreversible", "status", "majors", "openTargets"], Strings(result["columns"]));
        var rows = Rows(result);
        Assert.Equal(["convert-step", "upgrade-file-version"], rows.Select(r => (string?)r[0]));
        Assert.Equal("sourceFolder", (string?)rows[0][2]![0]!["name"]);
        Assert.Equal("writes-new-files", (string?)rows[0][3]);
        Assert.False((bool)rows[0][4]!);
        Assert.Equal("[]", rows[0][6]!.ToJsonString());
        Assert.False((bool)rows[0][7]!);
        Assert.True((bool)rows[1][4]!);
        Assert.Equal("partly-verified", (string?)rows[1][5]);
        Assert.Equal("[32]", rows[1][6]!.ToJsonString());
    }

    [Fact]
    public void Api_status_returns_the_spec_columns()
    {
        var result = Ok(_service.ApiStatus("IFace2.GetBox"));
        Assert.Equal(["section", "interface", "members", "form", "status", "note", "purpose", "on", "majors", "provenance"], Strings(result["columns"]));
        Assert.Equal(
            """["Geometry interrogation",null,["IFace2.GetBox"],"`IFace2.GetBox`","verified",null,"The face's box, metres","IFace2",[32],null]""",
            Json(Assert.Single(Rows(result))));
        Assert.False(result.ContainsKey("note"));
        Assert.Equal("IFace2.GetBox", (string?)result["member"]);
    }

    [Theory]
    [InlineData("GetTitle", new[] { "IModelDoc2", "Documents in general" })]
    [InlineData("gettitle", new[] { "IModelDoc2", "Documents in general" })]
    [InlineData("IModelDoc2.GetTitle", new[] { "IModelDoc2" })]
    [InlineData("`imodeldoc2.GETTITLE`", new[] { "IModelDoc2" })]
    [InlineData("GetBox", new[] { "Geometry interrogation" })]
    [InlineData("IFace2.GetBox", new[] { "Geometry interrogation" })]
    [InlineData("ISldWorks.QuitDoc", new[] { "ISldWorks" })]
    [InlineData("IDisplayDimension.GetText", new[] { "IDimension / IDisplayDimension" })]
    [InlineData("INote.GetNext", new[] { "IView (a drawing view)" })]
    [InlineData("IView.GetNextView", new[] { "IView (a drawing view)" })]
    [InlineData("IVertex.GetPoint", new[] { "Geometry interrogation" })]
    [InlineData("irefpoint.getpoint", new[] { "Geometry interrogation" })]
    [InlineData("IRefPlane.Transform", new[] { "Geometry interrogation" })]
    public void Api_status_narrows_to_the_rows_carrying_a_named_interface(string member, string[] sections)
    {
        var result = Ok(_service.ApiStatus(member));
        Assert.Equal(sections, Rows(result).Select(r => (string?)r[0]));
        Assert.False(result.ContainsKey("note"));
    }

    [Theory]
    [InlineData("IBody2.GetBox", "IBody2", "GetBox", new[] { "Geometry interrogation" })]
    [InlineData("ISldWorks.GetTitle", "ISldWorks", "GetTitle", new[] { "IModelDoc2", "Documents in general" })]
    [InlineData("IDimension.GetValue3", "IDimension", "GetValue3", new[] { "IDimension / IDisplayDimension" })]
    [InlineData("IView.GetNext", "IView", "GetNext", new[] { "IView (a drawing view)" })]
    [InlineData("IFace2.GetPoint", "IFace2", "GetPoint", new[] { "Geometry interrogation" })]
    [InlineData("IFeature.Transform", "IFeature", "Transform", new[] { "Geometry interrogation" })]
    public void Api_status_returns_every_member_match_with_a_note_when_no_row_names_the_interface(string member, string iface, string name, string[] sections)
    {
        var result = Ok(_service.ApiStatus(member));
        Assert.Equal(sections, Rows(result).Select(r => (string?)r[0]));
        Assert.Equal($"no row names {iface}; rows for {name} on other or unnamed interfaces", (string?)result["note"]);
        Assert.Contains((string)result["note"]!, (string?)result["summary"], StringComparison.Ordinal);
    }

    [Fact]
    public void Api_status_of_an_unlisted_member_is_not_found_and_of_a_malformed_one_invalid()
    {
        Error(_service.ApiStatus("Title"), ErrorCode.NotFound);
        Error(_service.ApiStatus("IModelDoc2.Title"), ErrorCode.NotFound);
        Error(_service.ApiStatus("a.b.c"), ErrorCode.InvalidArgument);
        Error(_service.ApiStatus(null), ErrorCode.InvalidArgument);
    }

    [Fact]
    public void Gotchas_for_members_returns_the_spec_columns_by_number()
    {
        var result = Ok(_service.GotchasFor(["Select4", "IBody2.Name"], null, null));
        Assert.Equal(["number", "title", "always", "languages", "text"], Strings(result["columns"]));
        var rows = Rows(result);
        Assert.Equal([5, 10], rows.Select(r => (int)r[0]!));
        Assert.Equal(
            """[5,"A body's name",false,["all"],"`IBody2.Name` is the body's own name, which a knit selects by."]""",
            Json(rows[0]));
        Assert.False(result.ContainsKey("note"));
    }

    [Theory]
    [InlineData(null, new[] { 5, 10 })]
    [InlineData("csharp", new[] { 5, 10 })]
    [InlineData("pywin32", new[] { 5 })]
    [InlineData("late-bound", new[] { 5 })]
    [InlineData("any", new[] { 5, 10 })]
    public void Gotchas_for_members_keeps_the_gotchas_of_the_language_or_all(string? language, int[] numbers) =>
        Assert.Equal(numbers, Rows(Ok(_service.GotchasFor(["Select4", "Name"], null, language))).Select(r => (int)r[0]!));

    [Theory]
    [InlineData(null, new int[0])]
    [InlineData("pywin32", new[] { 3 })]
    [InlineData("late-bound", new[] { 3 })]
    [InlineData("any", new[] { 3 })]
    public void A_gotcha_for_other_bindings_is_left_out_of_csharp(string? language, int[] numbers) =>
        Assert.Equal(numbers, Rows(Ok(_service.GotchasFor(["IModelDoc2.InsertCurveFile"], null, language))).Select(r => (int)r[0]!));

    [Fact]
    public void Gotchas_for_members_follows_the_interface_rule()
    {
        Assert.Equal([4], Rows(Ok(_service.GotchasFor(["IComponent2.Name2"], null, null))).Select(r => (int)r[0]!));
        Assert.Equal([4], Rows(Ok(_service.GotchasFor(["getname"], null, null))).Select(r => (int)r[0]!));

        var other = Ok(_service.GotchasFor(["IFeature.Name2", "IBody2.Name"], null, null));
        Assert.Equal([4, 5], Rows(other).Select(r => (int)r[0]!));
        Assert.Equal("no csharp gotcha names IFeature; csharp gotchas for Name2 on other or unnamed interfaces", (string?)other["note"]);
        Assert.Equal(
            "no gotcha names IFeature; gotchas for Name2 on other or unnamed interfaces",
            (string?)Ok(_service.GotchasFor(["IFeature.Name2"], null, "any"))["note"]);
    }

    [Fact]
    public void Gotchas_for_a_member_nobody_tags_is_an_empty_list() =>
        Assert.Empty(Rows(Ok(_service.GotchasFor(["OpenDoc6"], null, "any"))));

    [Fact]
    public void Gotchas_for_a_topic_searches_the_gotchas_table()
    {
        var result = Ok(_service.GotchasFor(null, "metres or radians?", null));
        Assert.Equal(2, (int)Rows(result)[0][0]!);
        Assert.Empty(Rows(Ok(_service.GotchasFor(null, "?!", null))));
    }

    [Fact]
    public void Gotchas_for_a_topic_filters_by_language_before_taking_the_best()
    {
        Assert.Empty(Rows(Ok(_service.GotchasFor(null, "ProgID", null))));
        Assert.Equal([1], Rows(Ok(_service.GotchasFor(null, "ProgID", "late-bound"))).Select(r => (int)r[0]!));
        Assert.Equal([1], Rows(Ok(_service.GotchasFor(null, "ProgID", "any"))).Select(r => (int)r[0]!));
    }

    [Fact]
    public void Gotchas_for_a_topic_returns_at_most_five()
    {
        using var temp = new TempFolder();
        var root = new DataRoot(temp.Path);
        var builder = TestPackageBuilder.Standard(TestPaths.FixtureVersion);
        builder.Gotchas.AddRange(Enumerable.Range(20, 8).Select(n => new TestGotcha(n, $"Rebuild trap {n}", false, [], [n % 2 == 0 ? "all" : "pywin32"], "\nA rebuild trap.\n")));
        TestPackages.Install(root, builder);
        using var service = new KnowledgeService(root, TestPaths.FixtureVersion, drives: null);

        Assert.Equal([20, 22, 24, 26], Rows(Ok(service.GotchasFor(null, "rebuild", null))).Select(r => (int)r[0]!).Order());
        Assert.Equal(KnowledgeTools.TopicLimit, Rows(Ok(service.GotchasFor(null, "rebuild", "any"))).Count);
    }

    [Theory]
    [InlineData("always", null)]
    [InlineData(" Always ", null)]
    [InlineData("ALWAYS", "pywin32")]
    [InlineData("always", "any")]
    public void Gotchas_for_topic_always_is_the_always_list_whatever_the_language(string topic, string? language)
    {
        var result = Ok(_service.GotchasFor(null, topic, language));
        var rows = Rows(result);
        Assert.Equal([1, 2], rows.Select(r => (int)r[0]!));
        Assert.All(rows, r => Assert.True((bool)r[2]!));
        Assert.Contains("always-list", (string?)result["summary"], StringComparison.Ordinal);
    }

    [Fact]
    public void Gotchas_for_takes_exactly_one_of_members_and_topic_and_a_known_language()
    {
        Error(_service.GotchasFor(null, null, null), ErrorCode.InvalidArgument);
        Error(_service.GotchasFor(["Name"], "names", null), ErrorCode.InvalidArgument);
        Error(_service.GotchasFor([], null, null), ErrorCode.InvalidArgument);
        Error(_service.GotchasFor(["Name", "not a member"], null, null), ErrorCode.InvalidArgument);
        Error(_service.GotchasFor(["Name"], null, "vba"), ErrorCode.InvalidArgument);
        Error(_service.GotchasFor(null, "names", "all"), ErrorCode.InvalidArgument);
    }

    [Fact]
    public void A_missing_package_is_reported_and_picked_up_once_installed()
    {
        using var temp = new TempFolder();
        var root = new DataRoot(temp.Path);
        using var service = new KnowledgeService(root, TestPaths.FixtureVersion, drives: null);

        var error = Error(service.DbSearch("title"), ErrorCode.NotFound);
        Assert.Contains(root.SkillsVersionDir(TestPaths.FixtureVersion), (string?)error["message"], StringComparison.Ordinal);
        Assert.False(service.TryLoad(out var problem));
        Assert.Contains("not installed", problem, StringComparison.Ordinal);
        Assert.Contains("tools\\dev-install.ps1,", problem, StringComparison.Ordinal);

        // A folder without package.json is in the way: the scripts replace it only when forced.
        Directory.CreateDirectory(root.SkillsVersionDir(TestPaths.FixtureVersion));
        Assert.False(service.TryLoad(out problem));
        Assert.Contains("dev-install.ps1 -ForceKnowledge,", problem, StringComparison.Ordinal);
        Directory.Delete(root.SkillsVersionDir(TestPaths.FixtureVersion));

        TestPackages.Install(root);

        Assert.Equal("reading-01-read-the-title", (string?)Rows(Ok(service.DbSearch("title")))[0][0]);
    }

    [Fact]
    public void A_test_instance_is_told_to_install_that_instance()
    {
        using var temp = new TempFolder();
        var root = new DataRoot(temp.Path, "smoke1");
        using var service = new KnowledgeService(root, TestPaths.FixtureVersion, drives: null);

        Assert.False(service.TryLoad(out var problem));
        Assert.Contains("tools\\dev-install.ps1 -Instance smoke1,", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_broken_search_statement_is_reported_at_load_not_at_the_first_lookup()
    {
        using var temp = new TempFolder();
        var root = new DataRoot(temp.Path);
        var builder = TestPackageBuilder.Standard(TestPaths.FixtureVersion);
        builder.SearchSql = builder.SearchSql.Replace("SELECT id FROM entries", "SELECT nothing FROM entries", StringComparison.Ordinal);
        TestPackages.Install(root, builder);
        using var service = new KnowledgeService(root, TestPaths.FixtureVersion, drives: null);

        var error = Error(service.ApiStatus("GetTitle"), ErrorCode.NotFound);
        Assert.Contains("search.sql: entries.search fails (", (string?)error["message"], StringComparison.Ordinal);
        Assert.False(service.TryLoad(out _));
    }

    [Fact]
    public void A_malformed_package_is_reported()
    {
        using var temp = new TempFolder();
        var root = new DataRoot(temp.Path);
        var dir = TestPackages.Install(root);
        File.WriteAllText(Path.Combine(dir, "skills", "sw-macro-database", "manifest.json"), """{"schema": 2, "entries": [{"id": 3}]}""");
        using var service = new KnowledgeService(root, TestPaths.FixtureVersion, drives: null);

        var error = Error(service.ApiStatus("GetTitle"), ErrorCode.NotFound);
        Assert.Contains("manifest.json entry 1: 'id' must be a string", (string?)error["message"], StringComparison.Ordinal);
    }

    private string SkillFile(params string[] parts) =>
        Path.Combine([_dataRoot.SkillsVersionDir(TestPaths.FixtureVersion), "skills", "sw-macro-database", .. parts]);

    internal static JsonObject Ok(ToolResult result)
    {
        var json = result.ToJson();
        Assert.True(result.Ok, json.ToJsonString());
        Assert.True((bool)json["ok"]!);
        Assert.False(string.IsNullOrWhiteSpace((string?)json["summary"]));
        return json;
    }

    internal static JsonObject Error(ToolResult result, ErrorCode code)
    {
        var json = result.ToJson();
        Assert.False(result.Ok, json.ToJsonString());
        Assert.Equal(code, result.Error);
        Assert.False((bool)json["ok"]!);
        Assert.StartsWith(code.ToWire() + ": ", (string?)json["summary"], StringComparison.Ordinal);
        var error = json["error"]!.AsObject();
        Assert.Equal(code.ToWire(), (string?)error["code"]);
        Assert.False(string.IsNullOrWhiteSpace((string?)error["message"]));
        return error;
    }

    /// <summary>JSON as the wire shows it (no escaping of quotes and backticks inside strings).</summary>
    internal static string Json(JsonNode? node) => node!.ToJsonString(Relaxed);

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static List<JsonArray> Rows(JsonObject result) => [.. result["rows"]!.AsArray().Select(r => r!.AsArray())];

    private static string?[] Strings(JsonNode? array) => [.. array!.AsArray().Select(n => (string?)n)];
}
