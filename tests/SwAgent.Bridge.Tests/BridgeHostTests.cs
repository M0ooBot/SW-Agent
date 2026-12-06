using System.Diagnostics;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Tests.Shared;
using Xunit;

namespace SwAgent.Bridge.Tests;

/// <summary>The whole bridge through its agent pipe, with fake shims and a fake worker (SPEC/01 §5, §7, §11).</summary>
public sealed class BridgeHostTests
{
    [Fact]
    public async Task A_session_lists_the_served_tools_and_gets_its_status()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(workerArgs: ["--fake-attached", "4242"]);
        await using var client = await bridge.ConnectAsync();

        var tools = await client.Mcp.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ToolCatalog.ForBridge(includeTestSleep: true).List.Tools.Select(t => t.Name), tools.Select(t => t.Name));
        Assert.Equal(ToolCatalog.Instructions, client.Mcp.ServerInstructions);
        var snippet = Assert.Single(tools, tool => tool.Name == "sw_run_snippet");
        Assert.Contains("guarded closed-part STEP export", snippet.Description, StringComparison.Ordinal);
        Assert.False(snippet.ProtocolTool.Annotations?.ReadOnlyHint);
        Assert.True(snippet.ProtocolTool.Annotations?.DestructiveHint);

        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot().Status is not null, TimeSpan.FromSeconds(10), "the status");
        var (status, isError) = await client.CallAsync("sw_status");
        Assert.False(isError);
        Assert.Equal("ready", status["state"]!.GetValue<string>());
        Assert.Equal("attached", status["connection"]!.GetValue<string>()); // SPEC/02 §5.1's wire name
        Assert.Equal(4242, status["solidWorks"]!["pid"]!.GetValue<int>());
        Assert.Equal("/mnt/c/Work/part.SLDPRT", status["activeDocument"]!["path"]!.GetValue<string>());
        Assert.Equal("wsl", status["caller"]!["kind"]!.GetValue<string>());
        Assert.Equal("Ubuntu", status["caller"]!["distro"]!.GetValue<string>());
        Assert.Equal("0.1.0", status["versions"]!["kit"]!.GetValue<string>());
        Assert.Equal(HelloLine.ProtocolVersion, status["versions"]!["protocol"]!.GetValue<int>());
        Assert.Contains("SolidWorks 34.0.0 (PID 4242) attached", status["summary"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_long_job_answers_pending_within_the_client_timeout_and_completes_through_sw_change()
    {
        // SPEC/01 §14 item 7, scaled: a job much longer than the client's per-call timeout.
        await using var bridge = await BridgeUnderTest.StartAsync(inlineWindow: TimeSpan.FromMilliseconds(500));
        await using var client = await bridge.ConnectAsync();
        var initialClientTimeout = TimeSpan.FromSeconds(3);

        var clock = Stopwatch.StartNew();
        var (pending, _) = await client.CallAsync("test_sleep", new { seconds = 5 }, initialClientTimeout);
        Assert.True(pending["pending"]!.GetValue<bool>());
        Assert.Equal("running", pending["stage"]!.GetValue<string>());
        var id = pending["id"]!.GetValue<string>();

        // Subsequent polls check completion and retention, not the initial client timeout.
        var finishBy = clock.Elapsed + TimeSpan.FromSeconds(15);
        JsonObject final;
        do
        {
            var remaining = finishBy - clock.Elapsed;
            Assert.True(remaining > TimeSpan.Zero, "The job never reached a final result through sw_change.");
            (final, _) = await client.CallAsync("sw_change", new { id, waitSeconds = 1 }, remaining);
        }
        while (final["pending"] is not null);
        Assert.True(final["ok"]!.GetValue<bool>(), final.ToJsonString());
        Assert.Equal("slept 5 s", final["summary"]!.GetValue<string>());
        Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(5));

        var (again, _) = await client.CallAsync("sw_change", new { id });
        Assert.Equal("slept 5 s", again["summary"]!.GetValue<string>()); // kept after it finished
    }

    [Fact]
    public async Task A_second_session_is_unaffected_by_a_long_call()
    {
        // The queue wait is shorter than the inline window, as in the product (5 s and 20 s).
        await using var bridge = await BridgeUnderTest.StartAsync(inlineWindow: TimeSpan.FromSeconds(1.5), queueWait: TimeSpan.FromMilliseconds(500));
        const string firstSession = "first-session-0123456789";
        await using var first = await bridge.ConnectAsync(firstSession);
        await using var second = await bridge.ConnectAsync();

        var (pending, submitError) = await first.CallAsync("sw_query", new { code = "holdoff" });
        Assert.False(submitError, pending.ToJsonString());
        Assert.True(pending["pending"]!.GetValue<bool>());
        Assert.True(JobId.TryParse(pending["id"]?.GetValue<string>(), out var job));
        string? generation = null;
        await FakeWorkers.Until(() =>
        {
            var running = bridge.Host.Supervisor.Snapshot();
            if (running.RunningJob != job || running.HoldOffDeadline is null)
                return false;
            generation = running.WorkerGeneration;
            return generation is not null;
        }, TimeSpan.FromSeconds(10), "the first worker entering its input hold");

        bool released;
        try
        {
            var clock = Stopwatch.StartNew();
            var (search, searchError) = await second.CallAsync("db_search", new { query = "fillet" });
            Assert.False(searchError, search.ToJsonString());
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"db_search took {clock.Elapsed}");

            var (busy, busyError) = await second.CallAsync("sw_feature_tree", new { file = "C:\\a.sldprt" });
            Assert.True(busyError, busy.ToJsonString());
            Assert.Equal("sw_busy", busy["error"]!["code"]!.GetValue<string>());
            Assert.Contains("sw_query", busy["error"]!["what"]!.GetValue<string>(), StringComparison.Ordinal);
            // Issue #2: the refusal names what it waited behind, and sw_status shows the slot's holder.
            var blockedBy = busy["queueReceipt"]!["blockedBy"]!;
            Assert.Equal("job", blockedBy["kind"]!.GetValue<string>());
            Assert.Equal(job.Value, blockedBy["jobId"]!.GetValue<string>());
            Assert.Equal("sw_query", blockedBy["tool"]!.GetValue<string>());
            Assert.Equal("wsl", blockedBy["caller"]!.GetValue<string>());
            // Session ids authenticate sessions: other clients see a label and whether the holder is theirs.
            Assert.Equal(AgentSession.SessionRef(firstSession), blockedBy["session"]!.GetValue<string>());
            Assert.False(blockedBy["yours"]!.GetValue<bool>());
            Assert.DoesNotContain(firstSession, busy.ToJsonString(), StringComparison.Ordinal);
            Assert.False(string.IsNullOrEmpty(blockedBy["agent"]?.GetValue<string>()));
            Assert.DoesNotContain(firstSession, blockedBy["agent"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.True(blockedBy["elapsedMs"]!.GetValue<long>() >= 0);
            var (status, statusError) = await second.CallAsync("sw_status");
            Assert.False(statusError, status.ToJsonString());
            var queue = Assert.Single(status["queue"]!.AsArray())!;
            Assert.Equal("user", queue["slot"]!.GetValue<string>());
            Assert.Equal(job.Value, queue["running"]!["jobId"]!.GetValue<string>());
            Assert.Equal(blockedBy["session"]!.GetValue<string>(), queue["running"]!["session"]!.GetValue<string>());
            Assert.False(queue["running"]!["yours"]!.GetValue<bool>());
            Assert.Empty(queue["waiting"]!.AsArray());
            Assert.Equal(0, queue["waitingCount"]!.GetValue<int>());
            var (ownStatus, _) = await first.CallAsync("sw_status");
            Assert.True(ownStatus["queue"]![0]!["running"]!["yours"]!.GetValue<bool>());
        }
        finally
        {
            released = await bridge.Host.Supervisor.ReleaseInputAsync(job, generation!);
        }
        Assert.True(released);

        var (done, doneError) = await first.CallAsync("sw_change", new { id = job.Value, waitSeconds = 20 });
        Assert.False(doneError, done.ToJsonString());
        Assert.Equal("job continued after release", done["value"]!.GetValue<string>());
        var (tree, treeError) = await second.CallAsync("sw_feature_tree", new { file = "C:\\a.sldprt" });
        Assert.False(treeError, tree.ToJsonString());
        Assert.Equal(3, tree["rows"]!.AsArray().Count);
    }

    [Fact]
    public async Task Only_the_owning_session_cancels_a_call()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(inlineWindow: TimeSpan.FromMilliseconds(300));
        await using var owner = await bridge.ConnectAsync();
        await using var other = await bridge.ConnectAsync();
        var (pending, _) = await owner.CallAsync("test_sleep", new { seconds = 30 });
        var id = pending["id"]!.GetValue<string>();

        var (refused, refusedError) = await other.CallAsync("sw_cancel", new { id });
        Assert.True(refusedError);
        Assert.Equal("not_owner", refused["error"]!["code"]!.GetValue<string>());

        var (cancel, cancelError) = await owner.CallAsync("sw_cancel", new { id });
        Assert.False(cancelError, cancel.ToJsonString());
        // A long poll also answers when the job changes stage (the cancellation reaching the worker), so it can still say pending:
        // poll until the job ends. On a loaded machine the stop takes longer than one 10 s poll, too.
        var (final, finalError) = await owner.CallAsync("sw_change", new { id, waitSeconds = 10 });
        for (var poll = 0; poll < 6 && !finalError && final["pending"] is not null; poll++)
            (final, finalError) = await owner.CallAsync("sw_change", new { id, waitSeconds = 10 });
        Assert.True(finalError, final.ToJsonString());
        Assert.Equal("cancelled", final["error"]!["code"]!.GetValue<string>());

        var (unknown, _) = await owner.CallAsync("sw_change", new { id = "j_01JD0000000000000000000000" });
        Assert.Equal("not_found", unknown["error"]!["code"]!.GetValue<string>());
        var (malformed, _) = await owner.CallAsync("sw_cancel", new { id = "nope" });
        Assert.Equal("invalid_argument", malformed["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Bad_arguments_and_unknown_tools_are_errors_that_say_why()
    {
        await using var bridge = await BridgeUnderTest.StartAsync();
        await using var client = await bridge.ConnectAsync();

        var (bad, isError) = await client.CallAsync("sw_feature_tree", new { file = "a", depth = 2 });
        Assert.True(isError);
        Assert.Equal("invalid_argument", bad["error"]!["code"]!.GetValue<string>());
        Assert.Contains("depth", bad["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.False(bad["ok"]!.GetValue<bool>());
        Assert.False(string.IsNullOrWhiteSpace(bad["summary"]!.GetValue<string>()));

        var (unknown, _) = await client.CallAsync("sw_explode");
        Assert.Equal("not_found", unknown["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_result_over_the_cap_is_cut_and_its_whole_is_in_the_results_folder()
    {
        await using var bridge = await BridgeUnderTest.StartAsync();
        await using var client = await bridge.ConnectAsync();
        var (cut, isError) = await client.CallAsync("sw_feature_tree", new { file = "C:\\big.sldprt" });
        Assert.False(isError);
        Assert.True(cut.ToJsonString().Length <= 20_000);
        Assert.True(cut["truncated"]!.GetValue<bool>());
        var path = cut["fullResultPath"]!.GetValue<string>();
        Assert.StartsWith("/mnt/", path, StringComparison.Ordinal); // rendered for the WSL caller
        var windowsPath = Core.Paths.PathTranslator.ToWindows(path, Core.Paths.CallerInfo.Wsl("Ubuntu"));
        Assert.StartsWith(bridge.DataRoot.ResultsDir, windowsPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2000, JsonNode.Parse(File.ReadAllText(windowsPath))!["rows"]!.AsArray().Count);
    }

    [Fact]
    public async Task Knowledge_and_kit_help_answer_in_the_bridge_and_every_call_is_in_the_timing_log()
    {
        const string KitXml = """
            <?xml version="1.0"?>
            <doc><assembly><name>SwAgent.Kit</name></assembly><members>
            <member name="T:SwAgent.Kit.Read"><summary>Read-only access to SolidWorks.</summary></member>
            <member name="M:SwAgent.Kit.Read.FeatureTree(SwAgent.SwPath,System.String)"><summary>The feature tree of a document. Every feature.</summary><param name="path">The document.</param><param name="filter">Name or type text.</param><returns>The features, in tree order.</returns></member>
            <member name="T:SwAgent.FeatureInfo"><summary>One feature.</summary></member>
            <member name="P:SwAgent.FeatureInfo.Name"><summary>The feature's name, as in <see cref="T:SwAgent.FeatureInfo"/>.</summary></member>
            <member name="T:SwAgent.Internal.KitReader"><summary>Internal.</summary></member>
            </members></doc>
            """;
        await using var bridge = await BridgeUnderTest.StartAsync(kitXml: KitXml);
        await using var client = await bridge.ConnectAsync();

        var (index, _) = await client.CallAsync("kit_help");
        var text = index["text"]!.GetValue<string>();
        Assert.Contains("FeatureTree(SwPath path, string filter)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("KitReader", text, StringComparison.Ordinal);

        var (member, _) = await client.CallAsync("kit_help", new { name = "Kit.Read.FeatureTree" });
        Assert.Contains("returns: The features, in tree order.", member["text"]!.GetValue<string>(), StringComparison.Ordinal);
        var (missing, _) = await client.CallAsync("kit_help", new { name = "Explode" });
        Assert.Equal("not_found", missing["error"]!["code"]!.GetValue<string>());

        var (scripts, scriptsError) = await client.CallAsync("scripts_list");
        Assert.False(scriptsError, scripts.ToJsonString());

        var logFile = Directory.GetFiles(bridge.DataRoot.LogsDir, "timing-*.jsonl").Single();
        var lines = File.ReadAllLines(logFile).Select(l => JsonNode.Parse(l)!).ToList();
        Assert.Equal(["kit_help", "kit_help", "kit_help", "scripts_list"], lines.Select(l => l["tool"]!.GetValue<string>()));
        Assert.Equal("not_found", lines[2]["outcome"]!.GetValue<string>());
        Assert.All(lines, l => Assert.True(l["resultChars"]!.GetValue<int>() > 0));
    }

    [Fact]
    public async Task Kit_help_reads_current_recipe_status_and_reports_an_unknown_id_after_rollback()
    {
        const string Id = "connect-07-find-open-document";
        const string KitXml = """
            <doc><members>
            <member name="T:SwAgent.Kit.Docs"><summary>Document lookups.</summary></member>
            <member name="M:SwAgent.Kit.Docs.FindOpenDocument(System.String)"><summary>Finds an open document.</summary><entry id="connect-07-find-open-document" /></member>
            </members></doc>
            """;
        await using var bridge = await BridgeUnderTest.StartAsync(kitXml: KitXml);
        var current = TestPackageBuilder.Standard("2.1.0");
        current.Entries.Add(current.Entries[0] with
        {
            Id = Id, Category = "connect", Status = "verified", Language = ["vbscript", "python"],
            Recipe = current.Entries[0].Recipe! with { Status = "unverified", Majors = [] },
        });
        var rolledBack = TestPackageBuilder.Standard();
        await using var client = await bridge.ConnectAsync();

        bridge.Knowledge.Switch(KnowledgePackage.Load(current.WriteFolder(Path.Combine(bridge.DataRoot.Root, "next"))));
        var (help, _) = await client.CallAsync("kit_help", new { name = "Kit.Docs.FindOpenDocument" });
        var text = help["text"]!.GetValue<string>();
        Assert.Contains("Available in full-API calls.", text, StringComparison.Ordinal);
        Assert.Contains("vbscript, python: verified (SolidWorks revision majors 34)", text, StringComparison.Ordinal);
        Assert.Contains("C# recipe: unverified", text, StringComparison.Ordinal);

        bridge.Knowledge.Switch(KnowledgePackage.Load(rolledBack.WriteFolder(Path.Combine(bridge.DataRoot.Root, "previous"))));
        var (after, _) = await client.CallAsync("kit_help");
        Assert.Contains($"Database entry `{Id}` (status unknown).", after["text"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Kit_help_covers_the_snippet_context_and_its_members()
    {
        const string KitXml = """
            <doc><members>
            <member name="T:SwAgent.ScriptContext"><summary>The snippet receives this as <c>ctx</c>.</summary></member>
            <member name="P:SwAgent.ScriptContext.Sw"><summary>The attached SolidWorks instance.</summary></member>
            <member name="P:SwAgent.ScriptContext.Document"><summary>The document supplied by the route.</summary></member>
            <member name="P:SwAgent.ScriptContext.Params"><summary>The snippet parameters.</summary></member>
            <member name="M:SwAgent.ScriptContext.SetResult(System.Object)"><summary>Sets a plain-data result once.</summary><param name="value">The result value.</param></member>
            </members></doc>
            """;
        await using var bridge = await BridgeUnderTest.StartAsync(kitXml: KitXml);
        await using var client = await bridge.ConnectAsync();
        var (index, _) = await client.CallAsync("kit_help");
        var text = index["text"]!.GetValue<string>();
        Assert.Contains("## ScriptContext", text, StringComparison.Ordinal);
        Assert.Contains("Sw: The attached SolidWorks instance.", text, StringComparison.Ordinal);
        Assert.Contains("Document: The document supplied by the route.", text, StringComparison.Ordinal);
        Assert.Contains("Params: The snippet parameters.", text, StringComparison.Ordinal);
        Assert.Contains("SetResult(object value)", text, StringComparison.Ordinal);
        var (member, _) = await client.CallAsync("kit_help", new { name = "ScriptContext.SetResult" });
        var help = member["text"]!.GetValue<string>();
        Assert.Contains("Available in sw_run_snippet and packaged scripts.", help, StringComparison.Ordinal);
        Assert.Contains("Sets a plain-data result once.", help, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Kit_help_reports_the_required_grant_for_journaled_preferences()
    {
        const string KitXml = """
            <doc><members>
            <member name="T:SwAgent.Kit.Prefs"><summary>Temporary application preferences.</summary></member>
            <member name="M:SwAgent.Kit.Prefs.With(SolidWorks.Interop.swconst.swUserPreferenceIntegerValue_e,System.Int32,System.Action)"><summary>Runs under the temporary value and restores the original.</summary></member>
            </members></doc>
            """;
        await using var bridge = await BridgeUnderTest.StartAsync(kitXml: KitXml);
        await using var client = await bridge.ConnectAsync();
        var (report, _) = await client.CallAsync("kit_help", new { name = "Kit.Prefs.With" });
        var text = report["text"]!.GetValue<string>();
        Assert.Contains("with an approved preference grant", text, StringComparison.Ordinal);
        Assert.Contains("restores the original", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Kit_help_names_the_route_for_each_batch_overload()
    {
        const string KitXml = """
            <doc><members>
            <member name="M:SwAgent.Kit.Batch(SolidWorks.Interop.sldworks.ModelDoc2)"><summary>Sets CommandInProgress.</summary></member>
            <member name="M:SwAgent.Kit.Batch(SwAgent.ClosedPartEditor)"><summary>Defers redraw.</summary></member>
            <member name="M:SwAgent.Kit.Batch(SwAgent.LivePartEditor)"><summary>Starts an in-memory batch.</summary></member>
            </members></doc>
            """;
        await using var bridge = await BridgeUnderTest.StartAsync(kitXml: KitXml);
        await using var client = await bridge.ConnectAsync();
        var (report, _) = await client.CallAsync("kit_help", new { name = "Kit.Batch" });
        var text = report["text"]!.GetValue<string>();
        Assert.Contains("agent-v1 isolated creation and live edits for ctx.Document", text, StringComparison.Ordinal);
        Assert.Contains("approved closed-part edit grant", text, StringComparison.Ordinal);
        Assert.Contains("approved live-part edit grant", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Kit_help_without_the_reference_installed_says_so()
    {
        await using var bridge = await BridgeUnderTest.StartAsync();
        await using var client = await bridge.ConnectAsync();
        var (result, isError) = await client.CallAsync("kit_help");
        Assert.True(isError);
        Assert.Equal("not_found", result["error"]!["code"]!.GetValue<string>());
        Assert.Contains("not installed", result["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(3, ClientRole.Agent, "newer than the bridge")]
    [InlineData(HelloLine.ProtocolVersion, ClientRole.Hook, "'hook' role")]
    public async Task A_hello_the_bridge_cannot_serve_is_refused_with_a_reason(int protocol, ClientRole role, string reason)
    {
        await using var bridge = await BridgeUnderTest.StartAsync();
        var ct = TestContext.Current.CancellationToken;
        await using var pipe = await FakeShim.ConnectAsync(bridge.PipeName, ct);
        await HelloLine.WriteAsync(pipe, FakeShim.Hello(protocol: protocol, role: role), ct);
        var reply = await HelloLine.ReadReplyAsync(pipe, ct);
        Assert.False(reply.Ok);
        Assert.Contains(reason, reply.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_malformed_hello_is_refused_and_the_server_keeps_serving()
    {
        await using var bridge = await BridgeUnderTest.StartAsync();
        var ct = TestContext.Current.CancellationToken;
        await using (var pipe = await FakeShim.ConnectAsync(bridge.PipeName, ct))
        {
            await pipe.WriteAsync("{\"role\":\"agent\"}\n"u8.ToArray(), ct);
            var reply = await HelloLine.ReadReplyAsync(pipe, ct);
            Assert.False(reply.Ok);
            Assert.Contains("hello", reply.Reason, StringComparison.Ordinal);
        }
        await using var client = await bridge.ConnectAsync();
        var (status, isError) = await client.CallAsync("sw_status");
        Assert.False(isError, status.ToJsonString());
    }

    [Fact]
    public void The_current_protocol_is_accepted() =>
        Assert.Null(AgentPipeServer.Refusal(FakeShim.Hello(protocol: HelloLine.ProtocolVersion)));
}
