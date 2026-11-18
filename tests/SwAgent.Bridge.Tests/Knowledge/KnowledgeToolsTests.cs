using System.Text.Json.Nodes;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Tools;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Bridge.Tests.Knowledge;

/// <summary>The knowledge tools (SPEC/01 §7.2, §9) through <see cref="KnowledgeService"/>, over the fixture package.</summary>
public sealed class KnowledgeToolsTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly DataRoot _dataRoot;
    private readonly KnowledgeService _service;

    public KnowledgeToolsTests()
    {
        _dataRoot = new DataRoot(_temp.Path);
        TempFolder.Copy(TestPaths.FixturePackage, _dataRoot.SkillsVersionDir(TestPaths.FixtureVersion));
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
        Assert.True(File.Exists(_dataRoot.IndexPath(TestPaths.FixtureVersion)));
    }

    [Fact]
    public void Db_search_returns_the_spec_columns_best_first()
    {
        var result = Ok(_service.DbSearch("How do I get the title of an open document?"));

        Assert.Equal(["id", "title", "status", "verified_on", "answers"], Strings(result["columns"]));
        var first = Rows(result)[0];
        Assert.Equal(
            ["reading-01-read-the-title", "Read an open document's title", "verified", "SolidWorks 2026 (34.0.0)", "How do I get the title of an open document?"],
            Strings(first));
        Assert.Equal(["ok", "summary", "columns", "rows"], result.Select(p => p.Key));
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

    [Fact]
    public void Db_entry_returns_the_whole_entry_file_marked_as_having_no_csharp_recipe()
    {
        var result = Ok(_service.DbEntry("files-01-convert-step", CallerInfo.Windows));
        var file = File.ReadAllText(Path.Combine(_dataRoot.SkillsVersionDir(TestPaths.FixtureVersion), "skills", "sw-macro-database", "entries", "files", "01-convert-step.md"));

        Assert.Equal(file, (string?)result["markdown"]);
        Assert.Equal(KnowledgeTools.NoRecipeNote, (string?)result["note"]);
        Assert.Equal("no C# recipe; translation needed", KnowledgeTools.NoRecipeNote);
        Assert.Equal("entries/files/01-convert-step.md", (string?)result["path"]);
        Assert.Equal("unverified", (string?)result["status"]);
        Assert.True(result.ContainsKey("verified_on"));
        Assert.Null(result["verified_on"]);
        Assert.Contains(KnowledgeTools.NoRecipeNote, (string?)result["summary"], StringComparison.Ordinal);
        Assert.False(result.ContainsKey("truncated"));
        Assert.False(result.ContainsKey("fullResultPath"));
    }

    [Fact]
    public void Db_entry_past_the_cap_is_cut_at_a_heading_and_points_at_the_whole_file()
    {
        using var temp = new TempFolder();
        var root = new DataRoot(temp.Path);
        var dir = root.SkillsVersionDir(TestPaths.FixtureVersion);
        TempFolder.Copy(TestPaths.FixturePackage, dir);
        var file = Path.Combine(dir, "skills", "sw-macro-database", "entries", "features", "01-fillet.md");
        var sections = Enumerable.Range(1, 40).Select(i => $"## Section {i}\n\n" + string.Concat(Enumerable.Repeat("A \"quoted\" line of text.\n", 30)) + "\n");
        File.AppendAllText(file, string.Concat(sections));
        var whole = File.ReadAllText(file);
        Assert.True(whole.Length > ResultText.MaxResultChars);
        using var service = new KnowledgeService(root, TestPaths.FixtureVersion, drives: null);

        var wsl = service.DbEntry("features-01-fillet", CallerInfo.Wsl("Ubuntu"));
        var json = Ok(wsl);

        Assert.True(wsl.ToJsonString().Length <= ResultText.MaxResultChars);
        var markdown = (string)json["markdown"]!;
        Assert.StartsWith(markdown, whole, StringComparison.Ordinal);
        Assert.StartsWith("## Section ", whole[markdown.Length..], StringComparison.Ordinal);
        Assert.True((bool)json["truncated"]!);
        Assert.Equal(PathTranslator.ToCaller(file, CallerInfo.Wsl("Ubuntu")), (string?)json["fullResultPath"]);
        Assert.StartsWith("/mnt/", (string?)json["fullResultPath"], StringComparison.Ordinal);
        Assert.Contains("fullResultPath", (string?)json["summary"], StringComparison.Ordinal);

        Assert.Equal(file, (string?)Ok(service.DbEntry("features-01-fillet", CallerInfo.Windows))["fullResultPath"]);
    }

    [Fact]
    public void Line_breaks_in_package_text_become_spaces_in_a_summary()
    {
        Assert.Equal("a b c d", KnowledgeTools.OneLine("a\r\nb\rc\nd"));

        using var temp = new TempFolder();
        var root = new DataRoot(temp.Path);
        var dir = root.SkillsVersionDir(TestPaths.FixtureVersion);
        TempFolder.Copy(TestPaths.FixturePackage, dir);
        var manifestPath = Path.Combine(dir, "skills", "sw-macro-database", "manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!;
        manifest["entries"]![2]!["title"] = "Fillet\nthe edges";
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        using var service = new KnowledgeService(root, TestPaths.FixtureVersion, drives: null);

        var result = Ok(service.DbEntry("features-01-fillet", CallerInfo.Windows));

        Assert.StartsWith("Entry features-01-fillet: Fillet the edges (", (string?)result["summary"], StringComparison.Ordinal);
        Assert.Equal("Fillet\nthe edges", (string?)result["title"]);
    }

    [Fact]
    public void A_package_of_another_version_is_reported()
    {
        using var temp = new TempFolder();
        var root = new DataRoot(temp.Path);
        var dir = root.SkillsVersionDir(TestPaths.FixtureVersion);
        TempFolder.Copy(TestPaths.FixturePackage, dir);
        File.WriteAllText(Path.Combine(dir, "package.json"), "{\"schema\": 1, \"version\": \"0.0.0+other\"}");
        using var service = new KnowledgeService(root, TestPaths.FixtureVersion, drives: null);

        var error = Error(service.DbSearch("title"), ErrorCode.NotFound);
        Assert.Contains("is version 0.0.0+other", (string?)error["message"], StringComparison.Ordinal);
        Assert.Contains("not " + TestPaths.FixtureVersion, (string?)error["message"], StringComparison.Ordinal);
        Assert.Contains("dev-install.ps1 -ForceKnowledge,", (string?)error["message"], StringComparison.Ordinal);
        Assert.Contains(" -Force;", (string?)error["message"], StringComparison.Ordinal);
    }

    [Fact]
    public void Db_entry_ids_ignore_case_and_surrounding_space() =>
        Assert.Equal("reading-01-read-the-title", (string?)Ok(_service.DbEntry(" READING-01-read-the-title ", CallerInfo.Windows))["id"]);

    [Fact]
    public void Db_entry_of_an_unknown_id_is_not_found()
    {
        Error(_service.DbEntry("no-such-entry", CallerInfo.Windows), ErrorCode.NotFound);
        Error(_service.DbEntry(" ", CallerInfo.Windows), ErrorCode.InvalidArgument);
    }

    [Fact]
    public void Scripts_list_reads_every_script_json()
    {
        var result = Ok(_service.ScriptsList());
        Assert.Equal(["id", "title", "params", "effects", "irreversible", "status"], Strings(result["columns"]));
        var rows = Rows(result);
        Assert.Equal(["convert-step", "upgrade-file-version"], rows.Select(r => (string?)r[0]));
        Assert.Equal("sourceFolder", (string?)rows[0][2]![0]!["name"]);
        Assert.Equal("writes-new-files", (string?)rows[0][3]);
        Assert.False((bool)rows[0][4]!);
        Assert.True((bool)rows[1][4]!);
        Assert.Equal("unverified", (string?)rows[1][5]);
    }

    [Theory]
    [InlineData("GetBox")]
    [InlineData("IFace2.GetBox")]
    [InlineData("iface2.getbox")]
    public void Api_status_matches_with_or_without_the_interface_and_shows_On(string member)
    {
        var result = Ok(_service.ApiStatus(member));
        Assert.Equal(["section", "member", "status", "purpose", "on"], Strings(result["columns"]));
        Assert.Equal(
            ["Geometry interrogation", "`IFace2.GetBox`", "Verified, SW 2024 SP5 (32.5.0)", "The face's box, metres", "IFace2"],
            Strings(Assert.Single(Rows(result))));
    }

    [Fact]
    public void Api_status_leaves_out_On_when_no_row_has_it()
    {
        var result = Ok(_service.ApiStatus("ISldWorks.VersionHistory"));
        Assert.Equal(["section", "member", "status", "purpose"], Strings(result["columns"]));
        Assert.Equal("Saved versions of a closed file, `11000[2018/134] | 14000[2021/85]`", (string?)Assert.Single(Rows(result))[3]);
    }

    [Fact]
    public void Api_status_of_an_unlisted_member_is_not_found_and_of_a_malformed_one_invalid()
    {
        Error(_service.ApiStatus("Title"), ErrorCode.NotFound);
        Error(_service.ApiStatus("a.b.c"), ErrorCode.InvalidArgument);
        Error(_service.ApiStatus(null), ErrorCode.InvalidArgument);
    }

    [Fact]
    public void Gotchas_for_members_returns_number_title_and_text_by_number()
    {
        var result = Ok(_service.GotchasFor(["Select4", "IBody2.Name"], null));
        Assert.Equal(["number", "title", "text"], Strings(result["columns"]));
        var rows = Rows(result);
        Assert.Equal([5, 10], rows.Select(r => (int)r[0]!));
        Assert.Equal("A body's name", (string?)rows[0][1]);
        Assert.StartsWith("`IBody2.Name` is the body's own name", (string?)rows[0][2], StringComparison.Ordinal);
    }

    [Fact]
    public void Gotchas_for_a_member_nobody_names_is_an_empty_list() =>
        Assert.Empty(Rows(Ok(_service.GotchasFor(["OpenDoc6"], null))));

    [Fact]
    public void Gotchas_for_a_topic_searches_the_gotchas_table()
    {
        var rows = Rows(Ok(_service.GotchasFor(null, "metres or radians?")));
        Assert.Equal(2, (int)rows[0][0]!);
        Assert.Empty(Rows(Ok(_service.GotchasFor(null, "?!"))));
    }

    [Theory]
    [InlineData("always")]
    [InlineData(" Always ")]
    public void Gotchas_for_topic_always_is_not_found_until_package_v2(string topic)
    {
        var error = Error(_service.GotchasFor(null, topic), ErrorCode.NotFound);
        Assert.Equal("the always-list arrives with package v2", (string?)error["message"]);
    }

    [Fact]
    public void Gotchas_for_takes_exactly_one_of_members_and_topic()
    {
        Error(_service.GotchasFor(null, null), ErrorCode.InvalidArgument);
        Error(_service.GotchasFor(["Name"], "names"), ErrorCode.InvalidArgument);
        Error(_service.GotchasFor([], null), ErrorCode.InvalidArgument);
        Error(_service.GotchasFor(["Name", "not a member"], null), ErrorCode.InvalidArgument);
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
        Assert.Contains($"-Clone \"{Path.Combine(root.CacheDir, "SW-Macro-Database")}\" -SkillsDir \"{root.SkillsDir}\";", problem, StringComparison.Ordinal);

        // A folder without package.json is in the way: the scripts replace it only when forced.
        Directory.CreateDirectory(root.SkillsVersionDir(TestPaths.FixtureVersion));
        Assert.False(service.TryLoad(out problem));
        Assert.Contains("dev-install.ps1 -ForceKnowledge,", problem, StringComparison.Ordinal);
        Assert.Contains("\" -Force;", problem, StringComparison.Ordinal);
        Directory.Delete(root.SkillsVersionDir(TestPaths.FixtureVersion));

        TempFolder.Copy(TestPaths.FixturePackage, root.SkillsVersionDir(TestPaths.FixtureVersion));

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
    public void A_malformed_package_is_reported()
    {
        using var temp = new TempFolder();
        var root = new DataRoot(temp.Path);
        var dir = root.SkillsVersionDir(TestPaths.FixtureVersion);
        TempFolder.Copy(TestPaths.FixturePackage, dir);
        File.WriteAllText(Path.Combine(dir, "skills", "sw-macro-database", "manifest.json"), "{\"entries\": [{\"id\": 3}]}");
        using var service = new KnowledgeService(root, TestPaths.FixtureVersion, drives: null);

        var error = Error(service.ApiStatus("GetTitle"), ErrorCode.NotFound);
        Assert.Contains("manifest.json entry 1: 'id' must be a string", (string?)error["message"], StringComparison.Ordinal);
        Assert.Contains("dev-install.ps1 -ForceKnowledge,", (string?)error["message"], StringComparison.Ordinal);
        Assert.Contains(" -Force;", (string?)error["message"], StringComparison.Ordinal);
    }

    private static JsonObject Ok(ToolResult result)
    {
        var json = result.ToJson();
        Assert.True(result.Ok, json.ToJsonString());
        Assert.True((bool)json["ok"]!);
        Assert.False(string.IsNullOrWhiteSpace((string?)json["summary"]));
        return json;
    }

    private static JsonObject Error(ToolResult result, ErrorCode code)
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

    private static List<JsonArray> Rows(JsonObject result) => [.. result["rows"]!.AsArray().Select(r => r!.AsArray())];

    private static string?[] Strings(JsonNode? array) => [.. array!.AsArray().Select(n => (string?)n)];
}
