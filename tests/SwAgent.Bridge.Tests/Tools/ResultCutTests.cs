using System.Text.Json.Nodes;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Bridge.Tests.Tools;

/// <summary>The 20,000-character cap on every result (SPEC/01 §7.1).</summary>
public sealed class ResultCutTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    private string ResultsDir => Path.Combine(_temp.Path, "results");

    private ResultCut Cut(int cap = ResultText.MaxResultChars) => new(ResultsDir, null, cap);

    private static ToolResult Rows(int count, int width) =>
        ToolResult.List($"{count} rows.", ["name", "n"], Enumerable.Range(0, count).Select(i => new JsonNode?[] { new string('x', width), i }));

    [Fact]
    public void A_result_within_the_cap_is_left_alone()
    {
        var result = Rows(10, 10);
        Assert.Same(result, Cut().Apply(result, "j_1", CallerInfo.Windows));
        Assert.False(Directory.Exists(ResultsDir));
    }

    [Fact]
    public void Rows_are_cut_to_the_cap_and_the_whole_result_is_written_for_the_caller()
    {
        var result = Rows(2000, 40);
        var cut = Cut().Apply(result, "j_cut", CallerInfo.Wsl("Ubuntu"));
        var json = cut.ToJson();
        var text = cut.ToJsonString();

        Assert.True(text.Length <= ResultText.MaxResultChars, $"{text.Length} characters");
        Assert.True(text.Length > ResultText.MaxResultChars - 100, "the cut keeps as many rows as fit");
        Assert.True(json["truncated"]!.GetValue<bool>());
        var kept = json["rows"]!.AsArray().Count;
        Assert.InRange(kept, 1, 1999);
        Assert.Contains($"Cut to {kept} of 2000 rows", json["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(["name", "n"], json["columns"]!.AsArray().Select(c => c!.GetValue<string>()));

        var file = Path.Combine(ResultsDir, "j_cut.json");
        Assert.Equal(result.ToJsonString(), File.ReadAllText(file));
        Assert.Equal(PathTranslator.ToCaller(file, CallerInfo.Wsl("Ubuntu")), json["fullResultPath"]!.GetValue<string>());
    }

    [Fact]
    public void A_path_the_result_already_names_is_kept_and_nothing_is_written()
    {
        var result = ToolResult.Success("big", ("rows", new JsonArray([.. Enumerable.Range(0, 3000).Select(i => (JsonNode?)i)])), ("truncated", true), ("fullResultPath", "/mnt/c/whole.json"));
        var json = Cut(5_000).Apply(result, "j_kept", CallerInfo.Windows).ToJson();
        Assert.Equal("/mnt/c/whole.json", json["fullResultPath"]!.GetValue<string>());
        Assert.False(Directory.Exists(ResultsDir));
    }

    [Fact]
    public void A_query_value_list_is_cut_by_items()
    {
        var result = ToolResult.Success("The query returned a list.", ("value", new JsonArray([.. Enumerable.Range(0, 5000).Select(i => (JsonNode?)("item " + i))])));
        var json = Cut(2_000).Apply(result, "j_value", CallerInfo.Windows).ToJson();
        Assert.True(json.ToJsonString().Length <= 2_000);
        Assert.Contains("items", json["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.NotEmpty(json["value"]!.AsArray());
    }

    [Fact]
    public void A_result_with_nothing_to_cut_keeps_its_summary_and_the_path()
    {
        var result = ToolResult.Success("One huge object.", ("value", new JsonObject { ["text"] = new string('y', 30_000) }));
        var cut = Cut().Apply(result, "j_obj", CallerInfo.Windows);
        var json = cut.ToJson();
        Assert.Null(json["value"]);
        Assert.True(json["truncated"]!.GetValue<bool>());
        Assert.StartsWith("One huge object.", json["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(File.Exists(json["fullResultPath"]!.GetValue<string>()));
    }

    [Fact]
    public void An_oversized_summary_can_make_room_for_the_hint_without_losing_its_full_result()
    {
        var result = ToolResult.Success("Long summary. " + new string('x', 30_000));
        var cut = Cut().Apply(result, "j_summary", CallerInfo.Windows, 19_900);
        var json = cut.ToJson();
        Assert.True(cut.ToJsonString().Length <= 19_900);
        Assert.True(json["truncated"]!.GetValue<bool>());
        Assert.StartsWith("Long summary.", json["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(result.ToJsonString(), File.ReadAllText(json["fullResultPath"]!.GetValue<string>()));
    }

    [Fact]
    public void A_hint_can_make_room_without_advertising_a_full_result_that_could_not_be_saved()
    {
        File.WriteAllText(ResultsDir, "A file occupies the result directory path.");
        var result = ToolResult.Success("Long summary. " + new string('x', 20_000));
        var cut = Cut().Apply(result, "j_summary", CallerInfo.Windows, 19_900);
        var json = cut.ToJson();
        Assert.True(cut.ToJsonString().Length <= 19_900);
        Assert.Null(json["fullResultPath"]);
        Assert.Contains("the whole result could not be saved", json["summary"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void Cutting_a_large_query_object_preserves_its_document_observation()
    {
        var observation = new JsonObject { ["stateToken"] = "state:test", ["configuration"] = "Default" };
        var result = ToolResult.Success("One large object.", ("value", new JsonObject { ["text"] = new string('y', 30_000) }),
            ("observation", observation));
        var cut = Cut().Apply(result, "j_observed", CallerInfo.Windows).ToJson();
        Assert.True(cut["truncated"]!.GetValue<bool>());
        Assert.True(JsonNode.DeepEquals(observation, cut["observation"]));
    }

    [Fact]
    public void A_failure_error_is_never_cut()
    {
        var failure = ToolResult.Failure(ErrorCode.QueryFailed, new string('z', 30_000));
        Assert.Same(failure, Cut().Apply(failure, "j_f", CallerInfo.Windows));
        Assert.False(File.Exists(Path.Combine(ResultsDir, "j_f.json")));
    }

    [Fact]
    public void A_failure_within_the_cap_is_sent_whole()
    {
        var failure = ToolResult.Failure(ErrorCode.VerifyIncomplete, "Not verified.").WithField("observation", new JsonObject { ["a"] = 1 });
        Assert.Same(failure, Cut().Apply(failure, "j_small", CallerInfo.Windows));
    }

    // Issue #18: write reports carry whole worker evidence; a failure that embeds it is capped where the client receives it,
    // leaving out the bulk inside the embedded receipt so the receipt's own fields stay.
    [Fact]
    public void A_failure_over_the_cap_keeps_its_error_and_receipt_fields_and_leaves_out_only_bulk()
    {
        var diagnostic = new JsonObject { ["kind"] = "verification", ["nextStep"] = "Poll sw_change." };
        var failure = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker did not return verified evidence.")
            .WithField("observation", new JsonObject { ["planHash"] = "abc", ["result"] = new string('o', 30_000) })
            .WithField("interruption", new JsonObject { ["log"] = new string('i', 15_000) })
            .WithField("diagnostic", diagnostic)
            .WithField("changeId", "c_1");
        var cut = Cut().Apply(failure, "j_failure", CallerInfo.Windows);
        var json = cut.ToJson();
        var text = cut.ToJsonString();
        Assert.False(cut.Ok);
        Assert.True(text.Length <= ResultText.MaxResultChars, $"{text.Length} characters");
        Assert.True(JsonNode.DeepEquals(failure.ToJson()["error"], json["error"]));
        Assert.True(JsonNode.DeepEquals(diagnostic, json["diagnostic"]));
        Assert.Equal("c_1", json["changeId"]!.GetValue<string>());
        Assert.Equal("abc", json["observation"]!["planHash"]!.GetValue<string>());
        Assert.False(json["observation"]!.AsObject().ContainsKey("result"));
        Assert.True(json.ContainsKey("interruption"), "only what must go is left out");
        Assert.True(json["truncated"]!.GetValue<bool>());
        Assert.Contains("observation.result is left out", json["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(failure.ToJsonString().Length, cut.OriginalCharacters);
        Assert.Equal(failure.ToJsonString(), File.ReadAllText(json["fullResultPath"]!.GetValue<string>()));
    }

    [Fact]
    public void A_failure_whose_error_alone_is_over_the_cap_keeps_every_receipt_field_and_loses_only_its_bulk()
    {
        var failure = ToolResult.Failure(ErrorCode.QueryFailed, new string('z', 30_000))
            .WithField("changeId", "c_1").WithField("outcome", "partial").WithField("stage", "verifying")
            .WithField("actDispatched", true).WithField("retainedArtifacts", new JsonArray(new JsonObject { ["artifactRef"] = "artifact:1" }))
            .WithField("diagnostic", new JsonObject { ["kind"] = "verification" })
            .WithField("observation", new JsonObject { ["result"] = new string('o', 5_000) });
        var json = Cut().Apply(failure, "j_error", CallerInfo.Windows).ToJson();
        var expected = failure.ToJson();
        foreach (var field in new[] { "error", "changeId", "outcome", "stage", "actDispatched", "retainedArtifacts", "diagnostic" })
            Assert.True(JsonNode.DeepEquals(expected[field], json[field]), field);
        Assert.False(json["observation"]!.AsObject().ContainsKey("result"));
        Assert.True(json["truncated"]!.GetValue<bool>());
    }

    // An agent's change report keeps what names the change and its artifacts; a snippet's returned value is the bulk.
    [Fact]
    public void A_change_report_over_the_cap_keeps_its_receipt_and_leaves_out_the_returned_value()
    {
        var report = ToolResult.Success("Created and verified an isolated untitled part.", ("changeId", "c_1"), ("outcome", "success"),
            ("planHash", new string('a', 64)), ("route", "isolated-part-creation"), ("document", new JsonObject { ["title"] = "Part1" }),
            ("artifacts", new JsonArray(new JsonObject { ["artifactRef"] = "artifact:1" })), ("result", new string('r', 40_000)),
            ("manifest", @"C:\Work\run\capture.json"));
        var json = Cut().Apply(report, "c_1", CallerInfo.Wsl("Ubuntu")).ToJson();
        Assert.True(json.ToJsonString(ToolResult.WireOptions).Length <= ResultText.MaxResultChars);
        foreach (var field in new[] { "changeId", "outcome", "planHash", "route", "document", "artifacts", "manifest" })
            Assert.True(JsonNode.DeepEquals(report.ToJson()[field], json[field]), field);
        Assert.False(json.ContainsKey("result"));
        Assert.StartsWith("/mnt/", json["fullResultPath"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    // A kept report is bounded once and names its whole report by Windows path; each caller gets the path in its own form, and
    // reading it again writes nothing.
    [Fact]
    public void A_bounded_report_is_rendered_for_each_caller_without_rewriting_its_file()
    {
        var report = ToolResult.Success("Done.", ("changeId", "c_2"), ("result", new string('r', 40_000)));
        var kept = Cut().Bound(report, "c_2");
        var path = kept.ToJson()["fullResultPath"]!.GetValue<string>();
        Assert.Equal(Path.Combine(ResultsDir, "c_2.json"), path);
        var written = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, written);
        Assert.Same(kept, Cut().Apply(kept, "c_2", CallerInfo.Windows));
        Assert.Equal(PathTranslator.ToCaller(path, CallerInfo.Wsl("Ubuntu")),
            Cut().Apply(kept, "c_2", CallerInfo.Wsl("Ubuntu")).ToJson()["fullResultPath"]!.GetValue<string>());
        Assert.Equal(written, File.GetLastWriteTimeUtc(path));
    }

    // Review item A(1): receipt lists are kept fields, so 20 findings with 512-character paths and details are over the cap with
    // no bulk to leave out. An agent's answer keeps the first findings that fit and counts the rest; the kept copy keeps them all.
    [Fact]
    public void An_answer_whose_receipt_lists_alone_are_over_the_cap_keeps_their_first_elements_and_counts_the_rest()
    {
        var findings = new JsonArray([.. Enumerable.Range(0, 20).Select(i => (JsonNode)new JsonObject
        {
            ["kind"] = "artifactRetained", ["path"] = i + new string('p', 509), ["detail"] = new string('d', 512),
        })]);
        var report = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker did not verify the act.")
            .WithField("changeId", "c_3").WithField("outcome", "partial").WithField("findings", findings);
        Assert.True(report.ToJsonString().Length > ResultText.MaxResultChars, $"{report.ToJsonString().Length} characters");

        var kept = Cut().Bound(report, "c_3");
        Assert.Equal(20, kept.ToJson()["findings"]!.AsArray().Count);

        var json = Cut().Apply(report, "c_3", CallerInfo.Windows).ToJson();
        Assert.True(json.ToJsonString(ToolResult.WireOptions).Length <= ResultText.MaxResultChars);
        var shown = json["findings"]!.AsArray();
        Assert.InRange(shown.Count, 15, 19);
        Assert.Equal(20 - shown.Count, json["omittedElements"]!["findings"]!.GetValue<int>());
        Assert.True(JsonNode.DeepEquals(findings[0], shown[0]));
        Assert.Equal("c_3", json["changeId"]!.GetValue<string>());
        Assert.Contains($"findings is cut to {shown.Count} of 20", json["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(report.ToJsonString(), File.ReadAllText(json["fullResultPath"]!.GetValue<string>()));
    }

    // Review item E: evidence a kept report embeds names its own whole file by Windows path; a WSL caller gets every one in its form.
    [Fact]
    public void Every_full_result_path_in_an_answer_is_rendered_for_the_caller()
    {
        var interruption = Path.Combine(ResultsDir, "c_4-interruption.json");
        var report = ToolResult.Success("Done.", ("changeId", "c_4"),
            ("interruption", new JsonObject { ["truncated"] = true, ["fullResultPath"] = interruption }));
        var json = Cut().Apply(report, "c_4", CallerInfo.Wsl("Ubuntu")).ToJson();
        Assert.Equal(PathTranslator.ToCaller(interruption, CallerInfo.Wsl("Ubuntu")), json["interruption"]!["fullResultPath"]!.GetValue<string>());
        Assert.Same(report, Cut().Apply(report, "c_4", CallerInfo.Windows));
    }

    // Review item C: an sw_change poll and the bridge taking a job's result may write the same results file at once.
    [Fact]
    public async Task Concurrent_writers_of_one_results_file_all_name_the_whole_result()
    {
        var report = ToolResult.Success("Done.", ("changeId", "c_5"), ("result", new string('r', 200_000)));
        var cut = Cut();
        var paths = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ =>
            Task.Run(() => cut.Apply(report, "j_same", CallerInfo.Windows).ToJson()["fullResultPath"]?.GetValue<string>(),
                TestContext.Current.CancellationToken)));
        Assert.All(paths, path => Assert.Equal(Path.Combine(ResultsDir, "j_same.json"), path));
        Assert.Equal(report.ToJsonString(), File.ReadAllText(paths[0]!));
        Assert.Empty(Directory.GetFiles(ResultsDir, "*.tmp"));
    }

    // A fullResultPath a snippet returns is the caller's data: only a path to the bridge's own results file is rendered.
    [Fact]
    public void Only_the_bridges_own_full_result_paths_are_rendered_and_user_values_come_back_unchanged()
    {
        var evidence = Path.Combine(Path.GetFullPath(ResultsDir), "c_6-interruption.json");
        string[] user = [@"C:\a\..\..\b", @"\\wsl.localhost\Ubuntu\home\x", @"C:\Elsewhere\c_6.json",
            Path.Combine(ResultsDir, "sub", "c_6.json"), Path.Combine(ResultsDir, "..", "results", "c_6.json")];
        var report = ToolResult.Success("Done.", ("changeId", "c_6"),
            ("result", new JsonArray([.. user.Select(path => (JsonNode)new JsonObject { ["fullResultPath"] = path })])),
            ("interruption", new JsonObject { ["truncated"] = true, ["fullResultPath"] = evidence }));
        var json = Cut().Apply(report, "c_6", CallerInfo.Wsl("Ubuntu")).ToJson();
        Assert.Equal(PathTranslator.ToCaller(evidence, CallerInfo.Wsl("Ubuntu")), json["interruption"]!["fullResultPath"]!.GetValue<string>());
        Assert.StartsWith("/mnt/", json["interruption"]!["fullResultPath"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(user, json["result"]!.AsArray().Select(item => item!["fullResultPath"]!.GetValue<string>()));
        Assert.True(JsonNode.DeepEquals(report.ToJson()["result"], json["result"]));

        var userOnly = ToolResult.Success("Done.", ("value", new JsonObject { ["fullResultPath"] = user[0] }));
        Assert.Same(userOnly, Cut().Apply(userOnly, "j_7", CallerInfo.Wsl("Ubuntu")));
    }
}
