using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Extensions;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Bridge.Tests.Mcp;

public sealed class ExtensionRoutingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly AgentSession Owner = new("private-test-session", CallerInfo.Wsl("Ubuntu"), "test", "Test client");
    private static readonly AgentSession Other = Owner with { SessionId = "other-private-test-session" };
    private static readonly JsonElement Empty = JsonElement.Parse("{}");

    [Fact]
    public async Task Shared_frontend_routes_two_sessions_and_only_translates_annotated_paths()
    {
        using var temp = new TempFolder();
        Install(temp.Path);
        await using var router = CreateRouter(temp.Path, inline: TimeSpan.FromSeconds(5));
        Assert.Null(await router.OpenAsync("echo", Ct));
        var path = JsonSerializer.SerializeToElement(new { path = "/mnt/c/Work/part.sldprt", ordinary = "/mnt/c/keep" });
        var first = router.CallAsync(Owner, "echo", "echo_path", path, Ct);
        var second = router.CallAsync(Other, "echo", "echo_path", path, Ct);
        var results = await Task.WhenAll(first, second);
        Assert.All(results, result => Assert.True(result.Ok, result.ToJsonString()));
        var one = results[0].ToJson();
        var two = results[1].ToJson();
        Assert.Equal(@"C:\Work\part.sldprt", one["received"]!.GetValue<string>());
        Assert.Equal("/mnt/c/Work/part.sldprt", one["rendered"]!.GetValue<string>());
        Assert.Equal("/mnt/c/keep", one["ordinary"]!.GetValue<string>());
        Assert.Equal(AgentSession.SessionRef(Owner.SessionId), one["sessionLabel"]!.GetValue<string>());
        Assert.Equal(AgentSession.SessionRef(Other.SessionId), two["sessionLabel"]!.GetValue<string>());
        Assert.Equal(one["pid"]!.GetValue<int>(), two["pid"]!.GetValue<int>());
        var invalid = await router.CallAsync(Owner, "echo", "echo_path", Empty, Ct);
        Assert.Equal(ErrorCode.InvalidArgument, invalid.Error);
        var pid = one["pid"]!.GetValue<int>();
        using var process = Process.GetProcessById(pid);
        Assert.False(process.HasExited);
        // Explicit stop exercises the same job closure the bridge uses on quit.
        await router.DisposeAsync();
        Assert.True(process.HasExited);
    }

    [Fact]
    public async Task Pending_progress_owner_checks_and_MCP_cancel_share_one_routed_id()
    {
        using var temp = new TempFolder();
        Install(temp.Path);
        await using var router = CreateRouter(temp.Path, inline: TimeSpan.FromSeconds(2));
        Assert.Null(await router.OpenAsync("echo", Ct));
        var progress = new RecordingProgress();
        var pending = await router.CallAsync(Owner, "echo", "echo_wait", Empty, Ct, progress);
        var id = AssertPending(pending);
        var active = Assert.Single(router.ActiveCalls());
        Assert.Equal(id, active.Id);
        Assert.Equal("echo_wait", active.Tool);
        Assert.Equal(AgentSession.SessionRef(Owner.SessionId), active.SessionLabel);
        Assert.Null(router.CallStatus(id, Other.SessionId));
        Assert.Equal("test progress", await progress.First.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Equal(ErrorCode.NotOwner, (await router.CancelAsync(Other, id)).Error);
        Assert.Equal(ErrorCode.NotOwner, (await router.PollAsync(Other, id, TimeSpan.Zero, null, Ct)).Error);
        Assert.True((await router.CancelAsync(Owner, id)).Ok);
        var done = await router.PollAsync(Owner, id, TimeSpan.FromSeconds(10), null, Ct);
        Assert.Equal(ErrorCode.Cancelled, done.Error);
        Assert.Empty(router.ActiveCalls());
        Assert.Equal("done", router.CallStatus(id, Owner.SessionId)?.Stage);
        await FakeWorkers.Until(() => File.Exists(Marker(temp.Path, "cancelled")), TimeSpan.FromSeconds(5), "frontend cancellation notification");
    }

    [Fact]
    public async Task Tool_deadline_cancels_that_rpc_and_the_same_frontend_answers_a_new_call()
    {
        using var temp = new TempFolder();
        Install(temp.Path);
        var clock = new FakeTimeProvider();
        await using var router = CreateRouter(temp.Path, clock, TimeSpan.FromMilliseconds(100));
        Assert.Null(await router.OpenAsync("echo", Ct));
        var call = router.CallAsync(Owner, "echo", "echo_wait", Empty, Ct);
        await FakeWorkers.Until(() => File.Exists(Marker(temp.Path, "waiting")), TimeSpan.FromSeconds(5), "frontend received slow call");
        clock.Advance(TimeSpan.FromSeconds(61));
        var result = await call.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        if (result.Has("pending"))
            result = await router.PollAsync(Owner, AssertPending(result), TimeSpan.FromSeconds(10), null, Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(ErrorCode.ExtensionTimeout, result.Error);
        var next = await router.CallAsync(Owner, "echo", "echo_path", JsonElement.Parse("""{"path":"/mnt/c/work"}"""), Ct)
            .WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(next.Ok, next.ToJsonString());
        Assert.Single(File.ReadAllLines(Marker(temp.Path, "starts")));
    }

    [Theory]
    [InlineData("echo_crash")]
    [InlineData("echo_invalid")]
    public async Task A_crashed_or_malformed_frontend_fails_the_call_and_restarts_on_the_next_call(string failingTool)
    {
        using var temp = new TempFolder();
        Install(temp.Path);
        await using var router = CreateRouter(temp.Path, inline: TimeSpan.FromSeconds(10));
        var failed = await CallToCompletionAsync(router, failingTool, Empty);
        Assert.Equal(ErrorCode.ExtensionUnavailable, failed.Error);
        var recovered = await CallToCompletionAsync(router, "echo_path", JsonElement.Parse("""{"path":"/mnt/c/work"}"""));
        Assert.True(recovered.Ok, recovered.ToJsonString());
        Assert.Equal(2, File.ReadAllLines(Marker(temp.Path, "starts")).Length);
    }

    [Fact]
    public async Task Different_live_tools_are_refused_before_calling_them()
    {
        using var temp = new TempFolder();
        Install(temp.Path, "mismatch");
        await using var router = CreateRouter(temp.Path);
        var error = await router.OpenAsync("echo", Ct);
        Assert.Equal(ErrorCode.ExtensionInvalid, error?.Error);
    }

    [Fact]
    public async Task Malformed_input_and_returned_paths_do_not_strand_a_call_or_the_frontend()
    {
        using var temp = new TempFolder();
        Install(temp.Path);
        // Force the pending path so the assertions run only after the route has completed.
        await using var router = CreateRouter(temp.Path, inline: TimeSpan.Zero);
        var good = JsonElement.Parse("""{"path":"/mnt/c/work"}""");
        var bad = JsonElement.Parse("""{"path":"relative/work"}""");
        Assert.Null(await router.OpenAsync("echo", Ct));
        Assert.Equal(ErrorCode.InvalidArgument, (await CallToCompletionAsync(router, "echo_path", bad)).Error);
        Assert.Empty(router.ActiveCalls());
        Assert.True((await CallToCompletionAsync(router, "echo_path", good)).Ok);
        Assert.Single(File.ReadAllLines(Marker(temp.Path, "starts")));
        Assert.Equal(ErrorCode.ExtensionUnavailable, (await CallToCompletionAsync(router, "echo_bad_path", Empty)).Error);
        Assert.Empty(router.ActiveCalls());
        Assert.True((await CallToCompletionAsync(router, "echo_path", good)).Ok);
        Assert.Equal(2, File.ReadAllLines(Marker(temp.Path, "starts")).Length);
        using var idle = await router.WaitForIdleAsync("echo", Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [Fact]
    public async Task Management_lease_serializes_disabling_with_a_frontend_still_starting()
    {
        using var temp = new TempFolder();
        Install(temp.Path, "startup-gated");
        await using var router = CreateRouter(temp.Path);
        var opening = router.OpenAsync("echo", Ct);
        await FakeWorkers.Until(() => File.Exists(Marker(temp.Path, "starts")), TimeSpan.FromSeconds(5), "frontend startup began");
        var management = new ExtensionManagement(temp.Path, (_, _) => Task.CompletedTask)
        {
            AcquireFrontendMutation = router.AcquireMutationAsync,
            StopFrontend = router.StopObsoleteAsync,
        };
        var disabling = management.SetEnabledAsync("echo", false, Ct);
        Assert.False(disabling.IsCompleted);
        var pid = int.Parse(File.ReadAllLines(Marker(temp.Path, "starts"))[0], System.Globalization.CultureInfo.InvariantCulture);
        using var process = Process.GetProcessById(pid);
        File.WriteAllText(Marker(temp.Path, "allow-startup"), "allow");
        Assert.Null(await opening);
        await disabling.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(process.HasExited);
        Assert.Equal(ErrorCode.ExtensionDisabled, (await router.OpenAsync("echo", Ct))?.Error);
        Assert.Single(File.ReadAllLines(Marker(temp.Path, "starts")));
    }

    [Fact]
    public async Task Update_lease_waits_for_admitted_job_after_the_frontend_already_answered()
    {
        using var temp = new TempFolder();
        Install(temp.Path, "service");
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            ExistingDataRoot = new(temp.Path), InstallPackage = false,
        });
        var router = bridge.Host.Router;
        var routed = await router.CallAsync(Owner, "echo", "echo_service_read", Empty, Ct);
        Assert.True(routed.Ok, routed.ToJsonString());
        var receipt = routed.ToJson()["receipt"];
        Assert.NotNull(receipt);
        Assert.NotEqual("done", receipt["state"]!.GetValue<string>());
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var lease = router.WaitForIdleAsync("echo", abort.Token);
        await Task.Delay(300, Ct);
        Assert.False(lease.IsCompleted);
        var blocked = router.OpenAsync("echo", Ct);
        Assert.False(blocked.IsCompleted);
        await abort.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lease);
        Assert.Null(await blocked.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        await ReleaseHeldJobAsync(bridge, receipt["id"]!.GetValue<string>());
        using var drained = await router.WaitForIdleAsync("echo", Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [Fact]
    public async Task Bridge_stop_drains_the_ledger_after_ending_delegated_work()
    {
        using var temp = new TempFolder();
        Install(temp.Path, "service");
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            ExistingDataRoot = new(temp.Path), InstallPackage = false,
        });
        var routed = await bridge.Host.Router.CallAsync(Owner, "echo", "echo_service_read", Empty, Ct);
        Assert.True(routed.Ok, routed.ToJsonString());
        var id = routed.ToJson()["receipt"]!["id"]!.GetValue<string>();
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot().HoldOffDeadline is not null,
            TimeSpan.FromSeconds(5), "the admitted service job is still running");
        await bridge.Host.StopAsync().WaitAsync(TimeSpan.FromSeconds(30), Ct);
        using var record = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(bridge.DataRoot.ClientJobsDir, id + ".json")));
        Assert.Equal(JsonValueKind.Object, record.RootElement.GetProperty("outcome").ValueKind);
    }

    [Fact]
    public async Task Qualification_frontend_answers_other_sessions_while_service_jobs_wait_and_cancel()
    {
        using var temp = new TempFolder();
        Install(temp.Path, "qualification");
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            ExistingDataRoot = new(temp.Path), InstallPackage = false, InlineWindow = TimeSpan.FromMilliseconds(500),
        });
        var router = bridge.Host.Router;
        Assert.Null(await router.OpenAsync("echo", Ct));
        var holding = JsonElement.Parse("""{"code":"holdoff"}""");
        var quick = JsonElement.Parse("""{"code":"OpenDocuments()"}""");
        var first = AssertPending(await router.CallAsync(Owner, "echo", "echo_test_query", holding, Ct));
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot().HoldOffDeadline is not null,
            TimeSpan.FromSeconds(5), "the service job is waiting in the worker");
        // Cross the 15-second frontend health-check interval with the held job still outstanding.
        await Task.Delay(TimeSpan.FromSeconds(15), Ct);
        var second = AssertPending(await router.CallAsync(Other, "echo", "echo_test_query", quick, Ct));
        var path = JsonElement.Parse("""{"path":"/mnt/c/Work/part.sldprt"}""");
        var response = await router.CallAsync(Other, "echo", "echo_path", path, Ct);
        Assert.True(response.Ok && !response.Has("pending"), response.ToJsonString());
        Assert.True((await router.CancelAsync(Owner, first)).Ok);
        var cancelled = await router.PollAsync(Owner, first, TimeSpan.FromSeconds(5), null, Ct);
        Assert.Equal(ErrorCode.Cancelled, cancelled.Error);
        await FakeWorkers.Until(() => File.Exists(Marker(temp.Path, "cancelled")),
            TimeSpan.FromSeconds(5), "the frontend read the MCP cancellation during the service wait");
        var completed = await router.PollAsync(Other, second, TimeSpan.FromSeconds(5), null, Ct);
        Assert.True(completed.Ok && !completed.Has("pending"), completed.ToJsonString());
        Assert.NotNull(completed.ToJson()["value"]);
        Assert.Single(File.ReadAllLines(Marker(temp.Path, "starts")));
    }

    [Theory]
    [InlineData("echo_job_cancel", "cancelled")]
    [InlineData("echo_job_crash", "extension_unavailable")]
    public async Task Cancelling_a_routed_call_cancels_its_jobs_but_a_frontend_crash_leaves_them_running(
        string tool, string routedError)
    {
        using var temp = new TempFolder();
        Install(temp.Path, "service");
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            ExistingDataRoot = new(temp.Path), InstallPackage = false, InlineWindow = TimeSpan.FromMilliseconds(500),
        });
        await using var agent = await bridge.ConnectAsync(Owner.SessionId);
        var router = bridge.Host.Router;
        Assert.Null(await router.OpenAsync("echo", Ct));
        var routed = await router.CallAsync(Owner, "echo", tool, Empty, Ct);
        if (routed.Has("pending"))
        {
            var id = AssertPending(routed);
            if (tool == "echo_job_cancel")
            {
                var (_, error) = await agent.CallAsync("sw_cancel", new { id });
                Assert.False(error);
            }
            var (done, isError) = await agent.CallAsync("sw_change", new { id, waitSeconds = 5 });
            Assert.True(isError, done.ToJsonString());
            Assert.Equal(routedError, done["error"]?["code"]?.GetValue<string>());
        }
        else
        {
            Assert.False(routed.Ok);
            Assert.Equal(routedError, routed.Error?.ToWire());
        }
        var marker = Marker(temp.Path, "job-id");
        await FakeWorkers.Until(() => File.Exists(marker) && new FileInfo(marker).Length > 0,
            TimeSpan.FromSeconds(5), "frontend submitted a job");
        var jobId = File.ReadAllText(marker);
        if (tool == "echo_job_crash")
            await ReleaseHeldJobAsync(bridge, jobId);
        var (job, jobError) = await agent.CallAsync("sw_change", new { id = jobId, waitSeconds = 5 });
        if (tool == "echo_job_crash")
        {
            Assert.False(jobError, job.ToJsonString());
            Assert.Equal("job continued after release", job["value"]?.GetValue<string>());
        }
        else
        {
            Assert.True(jobError, job.ToJsonString());
            Assert.Equal("cancelled", job["error"]?["code"]?.GetValue<string>());
        }
    }

    [Fact]
    public async Task Released_frontend_can_submit_for_owner_but_a_same_named_service_cannot_use_the_injected_grant()
    {
        using var temp = new TempFolder();
        Install(temp.Path, "service");
        var config = new BridgeSetup
        {
            ExistingDataRoot = new(temp.Path), InstallPackage = false, WorkerArgs = ["--fake-attached", "4321"],
        };
        string jobId;
        await using (var bridge = await BridgeUnderTest.StartAsync(config))
        {
            var routed = await bridge.Host.Router.CallAsync(Owner, "echo", "echo_service", Empty, Ct);
            if (routed.Has("pending"))
                routed = await bridge.Host.Router.PollAsync(Owner, AssertPending(routed), TimeSpan.FromSeconds(10), null, Ct);
            var receipt = routed.ToJson()["receipt"];
            Assert.True(receipt is not null, routed.ToJsonString() + string.Join("\n", bridge.Log.Lines));
            Assert.True(receipt["ok"]!.GetValue<bool>(), receipt.ToJsonString());
            Assert.Equal(AgentSession.SessionRef(Owner.SessionId), receipt["sessionLabel"]!.GetValue<string>());
            Assert.DoesNotContain(Owner.SessionId, receipt.ToJsonString(), StringComparison.Ordinal);
            Assert.Equal("invalid_argument", routed.ToJson()["unauthorized"]?["error"]?["code"]?.GetValue<string>());
            jobId = receipt["id"]!.GetValue<string>();
            using var drained = await bridge.Host.Router.WaitForIdleAsync("echo", Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
            await VerifyReadHistoryAsync(bridge, jobId);
        }
        await using var restarted = await BridgeUnderTest.StartAsync(config);
        await VerifyReadHistoryAsync(restarted, jobId);
    }

    [Fact]
    public void Injected_authority_is_limited_by_the_connection_and_effect_ceiling()
    {
        var grants = new ServiceGrants(TimeProvider.System);
        var authority = new ExtensionServiceAuthority(grants);
        var launch = authority.Begin("echo", "echo");
        var connecting = Guid.NewGuid();
        var spoofing = Guid.NewGuid();
        Assert.Null(authority.Connect(spoofing, "echo", new string('f', 64)));
        Assert.Same(launch, authority.Connect(connecting, "echo", launch.Token));
        Assert.Null(authority.Connect(spoofing, "echo", launch.Token));
        var token = grants.Inject(Owner, "echo", "read-only", DateTimeOffset.UtcNow.AddMinutes(1), connecting, _ => { });
        Assert.Equal(ErrorCode.InvalidArgument, grants.Authorize(token, "echo", "same-owner", spoofing, "read-only").Error?.Error);
        Assert.Equal(ErrorCode.InvalidArgument, grants.Authorize(token, "echo", "same-owner", connecting, "modifies-models").Error?.Error);
        Assert.Equal(Owner.SessionId, grants.Authorize(token, "echo", "same-owner", connecting, "read-only").Session?.SessionId);
        authority.End(launch);
        Assert.Equal(ErrorCode.InvalidArgument, grants.Authorize(token, "echo", "same-owner", connecting, "read-only").Error?.Error);
    }

    private static async Task VerifyReadHistoryAsync(BridgeUnderTest bridge, string id)
    {
        await using var agent = await bridge.ConnectAsync(Owner.SessionId);
        var (job, error) = await agent.CallAsync("sw_change", new { id, waitSeconds = 5 });
        Assert.False(error, job.ToJsonString());
        Assert.Equal("echo", job["extension"]?["id"]?.GetValue<string>());
        var (history, historyError) = await agent.CallAsync("sw_changes_list");
        Assert.False(historyError, history.ToJsonString());
        var row = Assert.Single(history["rows"]!.AsArray());
        Assert.Equal(id, row![0]!.GetValue<string>());
        Assert.Equal("ok", row[6]!.GetValue<string>());
        Assert.False(row[7]!.GetValue<bool>());
        Assert.Equal("echo", row[9]!["id"]!.GetValue<string>());
        Assert.DoesNotContain(Owner.SessionId, history.ToJsonString(), StringComparison.Ordinal);

        await using var other = await bridge.ConnectAsync(Other.SessionId);
        var (foreignHistory, _) = await other.CallAsync("sw_changes_list");
        Assert.Empty(foreignHistory["rows"]!.AsArray());
        var (_, foreignError) = await other.CallAsync("sw_change", new { id, waitSeconds = 0 });
        Assert.True(foreignError);
    }

    [Fact]
    public void Five_frontend_failures_quarantine_across_launches_and_user_can_clear_it()
    {
        using var temp = new TempFolder();
        var now = DateTimeOffset.UtcNow;
        for (var failure = 0; failure < 4; failure++)
            Assert.Null(ExtensionFaults.RecordFrontend(temp.Path, "echo", now.AddSeconds(failure)));
        Assert.Contains("five front-end failures", ExtensionFaults.RecordFrontend(temp.Path, "echo", now.AddSeconds(5)),
            StringComparison.Ordinal);
        Assert.NotNull(ExtensionFaults.Disabled(temp.Path, "echo"));
        ExtensionFaults.ClearQuarantine(temp.Path, "echo");
        Assert.Null(ExtensionFaults.Disabled(temp.Path, "echo"));
    }

    [Fact]
    public async Task Five_actual_frontend_exits_quarantine_the_package_and_stop_a_sixth_launch()
    {
        using var temp = new TempFolder();
        Install(temp.Path);
        var clock = new FakeTimeProvider();
        await using var router = CreateRouter(temp.Path, clock);
        var notice = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        router.Notice += message => notice.TrySetResult(message);
        var history = Path.Combine(temp.Path, "extensions", "faults.json");
        for (var failure = 1; failure <= 5; failure++)
        {
            var stopped = await CallToCompletionAsync(router, "echo_crash", Empty);
            Assert.Equal(ErrorCode.ExtensionUnavailable, stopped.Error);
            await FakeWorkers.Until(() => FrontendLosses() >= failure, TimeSpan.FromSeconds(5), "recorded front-end failure");
            clock.Advance(TimeSpan.FromSeconds(31));
        }
        Assert.Contains("five front-end failures", await notice.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct), StringComparison.Ordinal);
        Assert.Equal(ErrorCode.ExtensionDisabled, (await router.OpenAsync("echo", Ct))?.Error);
        Assert.Equal(5, File.ReadAllLines(Marker(temp.Path, "starts")).Length);

        int FrontendLosses()
        {
            try
            {
                using var stream = new FileStream(history, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var document = JsonDocument.Parse(stream);
                return document.RootElement.GetProperty("echo").GetProperty("frontendLosses").GetArrayLength();
            }
            catch (IOException)
            {
                // The producer atomically replaces this file. Retry while it is absent or briefly unavailable.
                return 0;
            }
        }
    }

    private static async Task<ToolResult> CallToCompletionAsync(ExtensionRouter router, string tool, JsonElement arguments)
    {
        var limit = TimeSpan.FromSeconds(30);
        var result = await router.CallAsync(Owner, "echo", tool, arguments, Ct).WaitAsync(limit, Ct);
        if (result.Has("pending"))
            result = await router.PollAsync(Owner, AssertPending(result), limit, null, Ct).WaitAsync(limit, Ct);
        Assert.False(result.Has("pending"), result.ToJsonString());
        return result;
    }

    private static string AssertPending(ToolResult result)
    {
        Assert.True(result.Ok, result.ToJsonString());
        Assert.True(result.ToJson()["pending"]!.GetValue<bool>());
        return result.ToJson()["id"]!.GetValue<string>();
    }

    private static string Marker(string root, string file) => Path.Combine(root, "extension-data", "echo", file);

    private static async Task ReleaseHeldJobAsync(BridgeUnderTest bridge, string id)
    {
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot().HoldOffDeadline is not null,
            TimeSpan.FromSeconds(5), "the admitted job reached the fake worker hold");
        var worker = bridge.Host.Supervisor.Snapshot();
        Assert.True(await bridge.Host.Supervisor.ReleaseInputAsync(JobId.Parse(id), worker.WorkerGeneration!));
    }

    internal static ExtensionRouter CreateRouter(string root, TimeProvider? clock = null, TimeSpan? inline = null)
    {
        var time = clock ?? TimeProvider.System;
        var grants = new ServiceGrants(time);
        return new(root, "unused-by-non-cad-tests", grants, new ExtensionServiceAuthority(grants),
            new ResultCut(Path.Combine(root, "results"), null), null, new MemoryLog(), time, inline ?? TimeSpan.FromSeconds(5));
    }

    internal static void Install(string root, string mode = "normal", string? skillText = null)
    {
        var folder = Path.Combine(root, "extensions", "echo", "1.0.0");
        var frontend = Directory.CreateDirectory(Path.Combine(folder, "frontend")).FullName;
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(FakeWorkers.ExePath)!))
            File.Copy(file, Path.Combine(frontend, Path.GetFileName(file)));
        Directory.CreateDirectory(Path.Combine(folder, "worker"));
        var worker = Path.Combine(folder, "worker", "Echo.dll");
        File.WriteAllText(worker, "fake worker library");
        var manifest = new ExtensionManifest(1, "echo", "Echo", "1.0.0", new("Fixture", "example"),
            "Echo tool testing fixture.", new(1, "*", "*"), [], "echo_",
            new("worker/Echo.dll", [new("revision", "Echo.Revision", ["read-only"])]),
            new(["frontend/" + Path.GetFileName(FakeWorkers.ExePath), "--fake-extension", mode], "echo", 10), "tools.json", skillText is null ? null : "skill/SKILL.md");
        if (skillText is not null)
        {
            Directory.CreateDirectory(Path.Combine(folder, "skill"));
            File.WriteAllText(Path.Combine(folder, "skill", "SKILL.md"), skillText);
        }
        File.WriteAllText(Path.Combine(folder, "extension.json"), JsonSerializer.Serialize(manifest, JsonSerializerOptions.Web));
        File.WriteAllText(Path.Combine(folder, "tools.json"), """
            {"tools":[
              {"name":"echo_path","description":"Echo a path.","inputSchema":{"type":"object","properties":{"path":{"type":"string","format":"sw-path"},"ordinary":{"type":"string"}},"required":["path"]},"annotations":{"readOnlyHint":true},"_meta":{"sw-agent/needsSolidWorks":false}},
              {"name":"echo_wait","description":"Wait for cancellation.","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true},"_meta":{"sw-agent/needsSolidWorks":false,"sw-agent/timeoutMinutes":1}},
              {"name":"echo_invalid","description":"Return an invalid envelope.","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true},"_meta":{"sw-agent/needsSolidWorks":false}},
              {"name":"echo_bad_path","description":"Return a malformed path.","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true},"_meta":{"sw-agent/needsSolidWorks":false}},
              {"name":"echo_crash","description":"Exit.","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true},"_meta":{"sw-agent/needsSolidWorks":false}},
              {"name":"echo_service","description":"Submit a service job.","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true}},
              {"name":"echo_service_read","description":"Submit a slow read.","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true}},
              {"name":"echo_job_cancel","description":"Submit a job and wait for cancellation.","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true}},
              {"name":"echo_test_query","description":"Submit and poll a test query.","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true}},
              {"name":"echo_job_crash","description":"Submit a job and then exit.","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true}}
            ]}
            """);
        var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(file => new { path = Path.GetRelativePath(folder, file).Replace('\\', '/'), sha256 = Hash(file) }).ToArray();
        var inventory = Path.Combine(folder, "package.json");
        File.WriteAllText(inventory, JsonSerializer.Serialize(new { files }, JsonSerializerOptions.Web));
        var installed = new InstalledExtension("echo", "1.0.0", null, new string('1', 64), manifest,
            new Dictionary<string, string> { ["Echo.dll"] = Hash(worker) }, true, DateTimeOffset.UtcNow, ["read-only"], Hash(inventory));
        File.WriteAllText(ExtensionJobs.RegistryPath(root), JsonSerializer.Serialize(new ExtensionRegistry(1, [installed]), JsonSerializerOptions.Web));

        static string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
    }

    private sealed class RecordingProgress : IProgressSink
    {
        internal TaskCompletionSource<string> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task SendAsync(int progress, string message)
        {
            First.TrySetResult(message);
            return Task.CompletedTask;
        }
    }
}
