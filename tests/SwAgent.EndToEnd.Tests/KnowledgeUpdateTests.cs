#if DEBUG
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows.Automation;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.EndToEnd.Tests.Support;
using SwAgent.Tests.Shared;
using Xunit;

namespace SwAgent.EndToEnd.Tests;

/// <summary>The real Windows bridge, update feed, Debug pipe and MCP sessions. Only the test process PID is allowed.</summary>
public sealed partial class KnowledgeUpdateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Cli_pin_update_regeneration_rollback_and_retry_through_the_real_bridge()
    {
        await using var feed = FakeKnowledgeFeed.Start();
        var pin = AddPin(feed);
        var instance = RealBridge.NewInstance();
        var root = DataRoot.ForCurrentUser(instance);
        Directory.CreateDirectory(root.PluginDir);
        File.WriteAllText(Path.Combine(root.PluginDir, "generate.json"), """{"windows":true,"wsl":null,"codexWindows":true}""");
        var first = await RunCliAsync(instance, "--install-pinned-knowledge", "--test-knowledge-feed", feed.Argument, "--test-knowledge-pin", pin);
        var repeat = await RunCliAsync(instance, "--install-pinned-knowledge", "--test-knowledge-feed", feed.Argument, "--test-knowledge-pin", pin);
        Assert.Contains("installed the pinned knowledge 2.0.0", first, StringComparison.Ordinal);
        Assert.Contains("nothing to do", repeat, StringComparison.Ordinal);
        Assert.Single(feed.Requests);
        Assert.Contains("codex-windows:", await RunCliAsync(instance, "--generate-plugin"), StringComparison.Ordinal);

        await using var bridge = await StartAsync(feed, pin, instance);
        feed.Latest = FeedRelease.Of(Package("2.1.0"));
        const string path = "/releases/download/v2.1.0/sw-macro-database-2.1.0.zip";
        feed.DelayResponse(path, TimeSpan.FromSeconds(3));
        var check = CommandAsync(bridge, "knowledge-check");
        await UntilAsync(() => feed.Requests.Any(request => request.Path == path), "the bridge to download under its knowledge lock");
        var waiting = RunCliAsync(instance, "--install-pinned-knowledge", "--test-knowledge-feed", feed.Argument, "--test-knowledge-pin", pin);
        await Task.Delay(500, Ct);
        Assert.False(waiting.IsCompleted, "The CLI did not wait for the bridge's knowledge lock.");
        Assert.StartsWith("installed: installed 2.1.0", await check, StringComparison.Ordinal);
        Assert.Contains("nothing to do", await waiting, StringComparison.Ordinal);
        Assert.Equal("2.1.0", (await bridge.CallAsync("sw_status")).Result["versions"]!["package"]!.GetValue<string>());
        var (search, searchError) = await bridge.CallAsync("db_search", new { query = "title" });
        Assert.False(searchError, search.ToJsonString());
        Assert.Contains("Index fixture 2.1.0", search.ToJsonString(), StringComparison.Ordinal);
        foreach (var (side, relative) in new[] { ("windows", Path.Combine(".claude-plugin", "marketplace.json")), ("codex-windows", Path.Combine(".agents", "plugins", "marketplace.json")) })
        {
            var sideDir = Path.Combine(root.PluginDir, side);
            var marketplace = JsonNode.Parse(File.ReadAllText(Path.Combine(sideDir, relative)))!;
            var source = marketplace["plugins"]![0]!["source"]!;
            var folder = source is JsonObject ? source["path"]!.GetValue<string>() : source.GetValue<string>();
            var skill = File.ReadAllText(Path.Combine(sideDir, folder, "skills", "sw-agent", "SKILL.md"));
            Assert.Contains("SW-Macro-Database 2.1.0", skill, StringComparison.Ordinal);
            Assert.Contains("Always review fixture 2.1.0", skill, StringComparison.Ordinal);
        }
        var current = JsonNode.Parse(File.ReadAllText(root.CurrentJsonPath))!;
        Assert.Equal("2.0.0", current["previous"]!.GetValue<string>());
        Assert.Contains("windows:", await CommandAsync(bridge, "generate-plugin"), StringComparison.Ordinal);
        Assert.Equal("Knowledge 2.0.0", await CommandAsync(bridge, "knowledge-rollback"));
        Assert.Contains("skipped", await CommandAsync(bridge, "knowledge-check"), StringComparison.Ordinal);
        Assert.Contains(feed.Requests, request => request.Path == "/releases/latest" && request.Status == 304 && request.IfNoneMatch is not null);
        feed.FailWith500 = true;
        Assert.Contains("HTTP 500", await CommandAsync(bridge, "knowledge-check"), StringComparison.Ordinal);
        Assert.NotNull(JsonNode.Parse(File.ReadAllText(root.KnowledgeUpdatePath))!["retryAfter"]);
        feed.FailWith500 = false;
        feed.Latest = FeedRelease.Of(Package("2.2.0"));
        Assert.StartsWith("installed: installed 2.2.0", await CommandAsync(bridge, "knowledge-check"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_pointer_commit_preserves_the_approved_candidate_across_process_restart()
    {
        await using var feed = FakeKnowledgeFeed.Start();
        var pin = AddPin(feed);
        await using var first = await StartAsync(feed, pin);
        const string candidate = "2.1.0";
        feed.Latest = FeedRelease.Of(Package(candidate, scriptChanged: true));
        Assert.StartsWith("pending:", await CommandAsync(first, "knowledge-check"), StringComparison.Ordinal);
        var root = first.DataRoot;
        var receipt = JsonNode.Parse(File.ReadAllText(root.PendingReleasePath(candidate)))!;
        var command = $"knowledge-install-pending {candidate} {receipt["packageSha256"]!.GetValue<string>()}";

        using (File.Open(root.CurrentJsonPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failure = await CommandAsync(first, command, expectFailure: true);
            Assert.Contains("was not installed", failure, StringComparison.Ordinal);
            Assert.True(Directory.Exists(root.PendingVersionDir(candidate)));
            Assert.True(File.Exists(root.PendingReleasePath(candidate)));
            Assert.Equal(0, await first.StopAsync());
        }

        await using var restarted = await StartAsync(feed, pin, first.Instance);
        Assert.Contains($"{candidate} waiting for review", await CommandAsync(restarted, "knowledge-status"), StringComparison.Ordinal);
        Assert.Equal($"Knowledge {candidate}", await CommandAsync(restarted, command));
        Assert.Equal(candidate, (await restarted.CallAsync("sw_status")).Result["versions"]!["package"]!.GetValue<string>());
        Assert.False(Directory.Exists(root.PendingVersionDir(candidate)));
        Assert.False(File.Exists(root.PendingReleasePath(candidate)));
        Assert.Equal($"Knowledge {candidate}", await CommandAsync(restarted, command));
    }

    [Fact]
    public async Task Review_window_uses_UIA_patterns_and_never_activates()
    {
        Assert.SkipUnless(Environment.UserInteractive, "UI Automation requires an interactive Windows desktop.");
        await using var feed = FakeKnowledgeFeed.Start();
        var pin = AddPin(feed);
        await using var bridge = await StartAsync(feed, pin);
        feed.Latest = FeedRelease.Of(Package("2.1.0", scriptChanged: true), "## Release notes fixture\n\n- The conversion script now uses settings.");
        Assert.StartsWith("pending:", await CommandAsync(bridge, "knowledge-check"), StringComparison.Ordinal);
        Assert.Contains("2.1.0 waiting for review", await CommandAsync(bridge, "knowledge-status"), StringComparison.Ordinal);
        var (status, _) = await bridge.CallAsync("sw_status", new { detail = "full" });
        Assert.Equal("2.1.0", status["knowledge"]!["pending"]!.GetValue<string>());
        await UntilAsync(() => (string?)StatusJsonFile.Read(bridge.DataRoot.StatusJsonPath)?["knowledge"]?["pending"] == "2.1.0",
            "status.json to show the pending package");

        await CommandAsync(bridge, "knowledge-review");
        var dialog = await FindDialogAsync(bridge.Pid);
        var handle = new IntPtr(dialog.Current.NativeWindowHandle);
        Assert.NotEqual(handle, GetForegroundWindow());
        Assert.True(AreDpiAwarenessContextsEqual(GetWindowDpiAwarenessContext(handle), new IntPtr(-4)), "The review window should be PerMonitorV2.");
        Assert.Contains("2.1.0", Text(dialog, AutomationElement.AutomationIdProperty, "KnowledgeHeader"), StringComparison.Ordinal);
        using (File.Open(bridge.DataRoot.PendingReleasePath("2.1.0"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await CommandAsync(bridge, "knowledge-review");
            Assert.Contains("review failed", Text(dialog, AutomationElement.AutomationIdProperty, "KnowledgeFeedback"), StringComparison.OrdinalIgnoreCase);
            Assert.False(Find(dialog, AutomationElement.AutomationIdProperty, "KnowledgeInstall").Current.IsEnabled);
            Assert.Contains("2.1.0 waiting for review", await CommandAsync(bridge, "knowledge-status"), StringComparison.Ordinal);
        }
        await CommandAsync(bridge, "knowledge-review");
        Assert.True(Find(dialog, AutomationElement.AutomationIdProperty, "KnowledgeInstall").Current.IsEnabled);
        var grid = Find(dialog, AutomationElement.AutomationIdProperty, "KnowledgeScripts");
        var row = grid.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem));
        Assert.NotNull(row);
        Assert.True(((SelectionItemPattern)row.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected);
        Assert.Contains("convert-step", row.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
            .Cast<AutomationElement>().Select(cell => cell.Current.Name));
        var metadata = Find(dialog, AutomationElement.NameProperty, "script.json");
        ((SelectionItemPattern)metadata.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        var source = Find(dialog, AutomationElement.NameProperty, "script.json source");
        var json = ((ValuePattern)source.GetCurrentPattern(ValuePattern.Pattern)).Current.Value;
        Assert.Contains("writes-new-files", json, StringComparison.Ordinal);
        var changed = Find(dialog, AutomationElement.NameProperty, "Changes");
        ((SelectionItemPattern)changed.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        var diff = Find(dialog, AutomationElement.NameProperty, "Script diff");
        var content = ((TextPattern)diff.GetCurrentPattern(TextPattern.Pattern)).DocumentRange.GetText(-1);
        Assert.Contains("+// Changed in 2.1.0.", content, StringComparison.Ordinal);
        Invoke(dialog, "KnowledgeLater");
        await UntilAsync(() => WindowFor(bridge.Pid) is null, "Later to close the dialog");
        Assert.Contains("2.1.0 waiting for review", await CommandAsync(bridge, "knowledge-status"), StringComparison.Ordinal);

        await CommandAsync(bridge, "knowledge-review");
        dialog = await FindDialogAsync(bridge.Pid);
        feed.Latest = FeedRelease.Of(Package("2.2.0", scriptChanged: true));
        Assert.StartsWith("pending:", await CommandAsync(bridge, "knowledge-check"), StringComparison.Ordinal);
        await UntilAsync(() => Text(dialog, AutomationElement.AutomationIdProperty, "KnowledgeHeader").Contains("2.2.0", StringComparison.Ordinal),
            "the open review to reload");
        Assert.Equal("A newer update replaced 2.1.0.", Text(dialog, AutomationElement.AutomationIdProperty, "KnowledgeFeedback"));
        Invoke(dialog, "KnowledgeInstall");
        await UntilAsync(() => WindowFor(bridge.Pid) is null, "Install to close the dialog");
        Assert.Equal("Knowledge 2.2.0", await CommandAsync(bridge, "knowledge-status"));
    }

    [Fact]
    public async Task A_large_verified_script_has_a_bounded_preview_with_the_complete_source_path()
    {
        Assert.SkipUnless(Environment.UserInteractive, "UI Automation requires an interactive Windows desktop.");
        await using var feed = FakeKnowledgeFeed.Start();
        var pin = AddPin(feed);
        await using var bridge = await StartAsync(feed, pin);
        var package = Package("2.1.0");
        var source = string.Concat(Enumerable.Repeat("// conversion settings\n", 5000)) + "return 42;";
        package.Scripts[0] = package.Scripts[0] with { Code = source };
        feed.Latest = FeedRelease.Of(package);
        Assert.StartsWith("pending:", await CommandAsync(bridge, "knowledge-check"), StringComparison.Ordinal);
        await CommandAsync(bridge, "knowledge-review");
        var dialog = await FindDialogAsync(bridge.Pid);

        var fullPath = Path.Combine(bridge.DataRoot.PendingVersionDir("2.1.0"), "scripts", "convert-step", "script.csx");
        var editor = Find(dialog, AutomationElement.NameProperty, "script.csx source");
        var preview = ((ValuePattern)editor.GetCurrentPattern(ValuePattern.Pattern)).Current.Value;
        Assert.StartsWith("[Preview only. Complete verified source: " + fullPath, preview, StringComparison.Ordinal);
        Assert.DoesNotContain("return 42;", preview, StringComparison.Ordinal);
        Assert.Equal(source, File.ReadAllText(fullPath));
        var changes = Find(dialog, AutomationElement.NameProperty, "Changes");
        ((SelectionItemPattern)changes.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        var diff = Find(dialog, AutomationElement.NameProperty, "Script diff");
        var text = ((TextPattern)diff.GetCurrentPattern(TextPattern.Pattern)).DocumentRange.GetText(-1);
        Assert.Contains("The full diff exceeds the review display limit", text, StringComparison.Ordinal);
        Invoke(dialog, "KnowledgeLater");
    }

    [Fact]
    public async Task A_sixty_second_job_leaves_lookup_latency_below_a_second()
    {
        await using var feed = FakeKnowledgeFeed.Start();
        var pin = AddPin(feed);
        await using var bridge = await StartAsync(feed, pin);
        var job = Stopwatch.StartNew();
        var sleep = bridge.CallWithHintsAsync("test_sleep", new { seconds = 60 });
        await using var lookups = await bridge.OpenSessionAsync();
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
        while ((await lookups.CallAsync("sw_status")).Result["running"]?["tool"]?.GetValue<string>() != "test_sleep")
        {
            Assert.False(sleep.IsCompleted, "The test job ended before it ran.");
            Assert.True(DateTimeOffset.UtcNow < deadline, "The test job was not dispatched.");
            await Task.Delay(100, Ct);
        }
        var tools = new (string Name, object Arguments)[]
        {
            ("db_search", new { query = "title" }),
            ("db_entry", new { id = "reading-01-read-the-title", section = "full" }),
            ("gotchas_for", new { members = new[] { "InsertCurveFilePoint" } }),
            ("api_status", new { member = "IModelDoc2.GetTitle" }),
        };
        for (var index = 0; index < 20; index++)
        foreach (var (name, arguments) in tools)
        {
            var clock = Stopwatch.StartNew();
            var (result, error) = await lookups.CallAsync(name, arguments);
            Assert.False(error, result.ToJsonString());
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"{name} took {clock.Elapsed.TotalMilliseconds:F1} ms");
        }
        var (reply, errorResult, hints) = await sleep;
        Assert.False(errorResult, reply.ToJsonString());
        var id = reply["id"]?.GetValue<string>();
        while (reply["pending"]?.GetValue<bool>() == true)
        {
            Assert.True(job.Elapsed < TimeSpan.FromSeconds(85), "The long job did not finish.");
            Assert.NotNull(id);
            await Task.Delay(400, Ct);
            (reply, errorResult, hints) = await bridge.CallWithHintsAsync("sw_change", new { id });
            Assert.False(errorResult, reply.ToJsonString());
        }
        Assert.True(job.Elapsed >= TimeSpan.FromSeconds(59), "The 60-second test job ended prematurely.");
        Assert.Contains(hints, hint => hint.Contains("SolidWorks took longer than expected", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_real_bridge_refuses_content_faults_and_retries_transient_downloads()
    {
        await using var feed = FakeKnowledgeFeed.Start();
        var pin = AddPin(feed);
        await using var bridge = await StartAsync(feed, pin);
        var revision = 0;
        foreach (var (fault, reason) in new[]
        {
            (PackageFault.UnlistedFile, "not in package.json"),
            (PackageFault.MissingFile, "not in the package"),
            (PackageFault.BadHash, "does not have the SHA-256"),
            (PackageFault.PathRuleName, "breaks the path rule"),
            (PackageFault.DuplicateNameInTwoCases, "ignoring case"),
            (PackageFault.SymlinkEntry, "symbolic link"),
            (PackageFault.OversizedEntry, "extracts to more than 256 MiB"),
            (PackageFault.ScriptMetadataDisagrees, "its script.json"),
        })
        {
            var builder = Package("2.1." + (++revision).ToString(System.Globalization.CultureInfo.InvariantCulture));
            builder.Fault = fault;
            feed.Latest = FeedRelease.Of(builder);
            var outcome = await CommandAsync(bridge, "knowledge-check");
            Assert.StartsWith("refused:", outcome, StringComparison.Ordinal);
            Assert.Contains(reason, outcome, StringComparison.Ordinal);
            Assert.Equal("Knowledge 2.0.0", await CommandAsync(bridge, "knowledge-status"));
        }
        var release = FeedRelease.Of(Package("2.2.0"));
        var asset = Assert.Single(release.Assets);
        feed.Latest = release with { Assets = [asset with { Digest = "sha256:" + new string('a', 64) }] };
        Assert.Contains("not the release's digest", await CommandAsync(bridge, "knowledge-check"), StringComparison.Ordinal);

        release = FeedRelease.Of(Package("2.3.0"));
        asset = Assert.Single(release.Assets);
        feed.Latest = release with { Assets = [asset with { State = "starter" }] };
        Assert.Contains("not uploaded yet", await CommandAsync(bridge, "knowledge-check"), StringComparison.Ordinal);
        feed.Latest = release with { Assets = [asset with { ServeBytes = asset.Bytes.Length / 2, CutConnection = true }] };
        Assert.StartsWith("failed:", await CommandAsync(bridge, "knowledge-check"), StringComparison.Ordinal);
        feed.Latest = release;
        Assert.StartsWith("installed: installed 2.3.0", await CommandAsync(bridge, "knowledge-check"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unchanged_minKit_release_is_reconsidered_after_a_real_bridge_restart()
    {
        await using var feed = FakeKnowledgeFeed.Start();
        var pin = AddPin(feed);
        await using var bridge = await StartAsync(feed, pin, null, "--test-kit-version", "0.1.0");
        var next = Package("2.1.0");
        next.MinKit = "0.2.0";
        feed.Latest = FeedRelease.Of(next);
        Assert.Contains("needs SW-Agent with Kit 0.2.0", await CommandAsync(bridge, "knowledge-check"), StringComparison.Ordinal);
        Assert.Equal(0, await bridge.StopAsync());

        await using var newer = await StartAsync(feed, pin, bridge.Instance, "--test-kit-version", "0.2.0");
        Assert.StartsWith("installed: installed 2.1.0", await CommandAsync(newer, "knowledge-check"), StringComparison.Ordinal);
        Assert.Contains(feed.Requests, request => request.Path == "/releases/latest" && request.Status == 304);
    }

    private static TestPackageBuilder Package(string version, bool scriptChanged = false)
    {
        var package = TestPackageBuilder.Standard(version);
        package.Entries[0] = package.Entries[0] with { Title = $"Read an open document's title — Index fixture {version}" };
        package.Gotchas[0] = package.Gotchas[0] with { Title = $"Always review fixture {version}" };
        if (scriptChanged)
            package.Scripts[0] = package.Scripts[0] with { Code = package.Scripts[0].Code + $"// Changed in {version}.\n" };
        return package;
    }

    private static string AddPin(FakeKnowledgeFeed feed)
    {
        var bytes = TestPackageBuilder.Standard().ZipBytes();
        feed.AddDownload("v2.0.0", new FeedAsset("sw-macro-database-2.0.0.zip", bytes));
        return $"v2.0.0 sha256:{TestPackageBuilder.Sha256(bytes)}";
    }

    private static async Task<RealBridge> StartAsync(FakeKnowledgeFeed feed, string pin, string? instance = null, params string[] options)
    {
        var bridge = await RealBridge.StartAsync(instance, ["--test-commands", "--test-sleep-job", "--test-dialog-no-activate",
            "--test-knowledge-feed", feed.Argument, "--test-knowledge-pin", pin, .. options]);
        try
        {
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
            while ((await bridge.CallAsync("sw_status")).Result["versions"]!["package"] is null)
            {
                Assert.True(DateTimeOffset.UtcNow < deadline, "Pinned package did not load.");
                await Task.Delay(100, Ct);
            }
            return bridge;
        }
        catch
        {
            await bridge.DisposeAsync();
            throw;
        }
    }

    private static async Task<string> CommandAsync(RealBridge bridge, string instruction, bool expectFailure = false)
    {
        var name = Endpoints.AgentPipeName(CurrentUser.Sid(), bridge.Instance);
        await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(5000, Ct);
        await HelloLine.WriteAsync(pipe, new AgentHello(ClientRole.Test, HelloLine.ProtocolVersion, "e2e", Guid.NewGuid().ToString()), Ct);
        var reply = await HelloLine.ReadReplyAsync(pipe, Ct);
        Assert.True(reply.Ok, reply.Reason);
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(instruction + "\n"), Ct);
        using var reader = new StreamReader(pipe, Encoding.UTF8);
        var answer = JsonNode.Parse(await reader.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(40), Ct)
            ?? throw new InvalidOperationException("The command returned no output."));
        Assert.True(answer?["ok"]?.GetValue<bool>() == !expectFailure, answer?.ToJsonString());
        return answer![expectFailure ? "error" : "message"]!.GetValue<string>();
    }

    private static async Task<string> RunCliAsync(string instance, params string[] arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "SwAgent.Bridge.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add("--instance");
        info.ArgumentList.Add(instance);
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        try { TestJob.Assign(process); }
        catch (Win32Exception assignmentError) when (assignmentError.NativeErrorCode == 5 && process.HasExited)
        {
            // A short-lived CLI can exit before Windows assigns it. Its exit code and output still apply.
        }
        var output = process.StandardOutput.ReadToEndAsync(Ct);
        var error = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(50), Ct);
        Assert.True(process.ExitCode == 0, await error);
        return await output;
    }

    private static async Task UntilAsync(Func<bool> condition, string expected)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, $"Timed out waiting for {expected}.");
            await Task.Delay(100, Ct);
        }
    }

    private static async Task<AutomationElement> FindDialogAsync(int pid)
    {
        AutomationElement? window = null;
        await UntilAsync(() => (window = WindowFor(pid)) is not null, "the review window");
        return window!;
    }

    private static AutomationElement? WindowFor(int pid) => AutomationElement.RootElement.FindFirst(TreeScope.Children, new AndCondition(
        new PropertyCondition(AutomationElement.ProcessIdProperty, pid),
        new PropertyCondition(AutomationElement.NameProperty, "SW-Agent: knowledge update")));

    private static AutomationElement Find(AutomationElement parent, AutomationProperty property, string value) =>
        parent.FindFirst(TreeScope.Descendants, new PropertyCondition(property, value))
        ?? throw new InvalidOperationException($"UI Automation could not find {value}.");

    private static string Text(AutomationElement parent, AutomationProperty property, string value) => Find(parent, property, value).Current.Name;

    private static void Invoke(AutomationElement parent, string id) =>
        ((InvokePattern)Find(parent, AutomationElement.AutomationIdProperty, id).GetCurrentPattern(InvokePattern.Pattern)).Invoke();

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetWindowDpiAwarenessContext(IntPtr hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AreDpiAwarenessContextsEqual(IntPtr first, IntPtr second);
}
#endif
