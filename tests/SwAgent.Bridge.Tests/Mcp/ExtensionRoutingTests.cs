using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Win32.SafeHandles;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Extensions;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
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
        Assert.Single(MarkerLines(Marker(temp.Path, "starts")));
    }

    [Fact]
    public async Task A_crashed_frontend_fails_the_call_and_restarts_on_the_next_call()
    {
        using var temp = new TempFolder();
        Install(temp.Path);
        await using var router = CreateRouter(temp.Path, inline: TimeSpan.FromSeconds(10));
        var failed = await CallToCompletionAsync(router, "echo_crash", Empty);
        Assert.Equal(ErrorCode.ExtensionUnavailable, failed.Error);
        var recovered = await CallToCompletionAsync(router, "echo_path", JsonElement.Parse("""{"path":"/mnt/c/work"}"""));
        Assert.True(recovered.Ok, recovered.ToJsonString());
        Assert.Equal(2, MarkerLines(Marker(temp.Path, "starts")).Length);
    }

    [Fact]
    public async Task Different_live_tools_are_refused_before_calling_them()
    {
        using var temp = new TempFolder();
        Install(temp.Path, "mismatch");
        var clock = new FakeTimeProvider();
        await using var router = CreateRouter(temp.Path, clock);
        var error = await router.OpenAsync("echo", Ct);
        Assert.Equal(ErrorCode.ExtensionInvalid, error?.Error);
        Assert.Equal(ErrorCode.ExtensionInvalid, (await CallToCompletionAsync(router, "echo_path", Empty)).Error);
        Assert.Single(MarkerLines(Marker(temp.Path, "starts")));
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(ErrorCode.ExtensionInvalid, (await router.OpenAsync("echo", Ct))?.Error);
        Assert.Equal(2, MarkerLines(Marker(temp.Path, "starts")).Length);
        Assert.False(File.Exists(Path.Combine(temp.Path, "extensions", "faults.json")));
    }

    [Fact]
    public async Task Tool_errors_leave_the_same_frontend_and_another_sessions_call_running()
    {
        using var temp = new TempFolder();
        Install(temp.Path);
        await using var router = CreateRouter(temp.Path, inline: TimeSpan.FromSeconds(2));
        Assert.Null(await router.OpenAsync("echo", Ct));
        var progress = new RecordingProgress();
        var other = AssertPending(await router.CallAsync(Other, "echo", "echo_wait", Empty, Ct, progress));
        await progress.First.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        foreach (var (tool, error) in new (string, ErrorCode)[]
        {
            ("echo_invalid", ErrorCode.ExtensionInvalid), ("echo_duplicate", ErrorCode.ExtensionInvalid),
            ("echo_bad_path", ErrorCode.ExtensionInvalid), ("echo_rpc_error", ErrorCode.ExtensionFailed),
            ("echo_text_error", ErrorCode.ExtensionFailed),
        })
        {
            var failure = await CallToCompletionAsync(router, tool, Empty);
            Assert.Equal(error, failure.Error);
            if (tool == "echo_text_error")
            {
                var detail = failure.ToJson()["detail"]!.GetValue<string>();
                Assert.StartsWith("Tool exception.", detail, StringComparison.Ordinal);
                Assert.True(detail.Length <= 2049);
            }
            Assert.Equal("running", router.CallStatus(other, Other.SessionId)?.Stage);
        }
        Assert.True((await CallToCompletionAsync(router, "echo_path", JsonElement.Parse("""{"path":"/mnt/c/work"}"""))).Ok);
        Assert.Single(MarkerLines(Marker(temp.Path, "starts")));
        Assert.False(File.Exists(Path.Combine(temp.Path, "extensions", "faults.json")));
        Assert.True((await router.CancelAsync(Other, other)).Ok);
    }

    [Fact]
    public async Task Cancelling_the_initial_inline_wait_cancels_an_unpublished_call()
    {
        using var temp = new TempFolder();
        Install(temp.Path);
        await using var router = CreateRouter(temp.Path, inline: TimeSpan.FromSeconds(19));
        Assert.Null(await router.OpenAsync("echo", Ct));
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var progress = new RecordingProgress();
        var waiting = router.CallAsync(Owner, "echo", "echo_wait", Empty, disconnect.Token, progress);
        await progress.First.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        var id = Assert.Single(router.ActiveCalls()).Id;
        await disconnect.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        var result = await router.PollAsync(Owner, id, TimeSpan.FromSeconds(5), null, Ct);
        Assert.Equal(ErrorCode.Cancelled, result.Error);
        await FakeWorkers.Until(() => File.Exists(Marker(temp.Path, "cancelled")), TimeSpan.FromSeconds(5), "frontend received cancellation");
    }

    [Fact]
    public async Task Serial_frontend_can_finish_a_call_past_the_ping_timeout()
    {
        using var temp = new TempFolder();
        Install(temp.Path, "serial");
        var clock = new FakeTimeProvider();
        await using var router = CreateRouter(temp.Path, clock);
        Assert.Null(await router.OpenAsync("echo", Ct));
        var call = router.CallAsync(Owner, "echo", "echo_wait", Empty, Ct);
        await FakeWorkers.Until(() => File.Exists(Marker(temp.Path, "waiting")), TimeSpan.FromSeconds(5), "serial front end is busy");
        clock.Advance(TimeSpan.FromSeconds(15));
        var id = AssertPending(await call.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        clock.Advance(TimeSpan.FromSeconds(6));
        File.WriteAllText(Marker(temp.Path, "release"), "release");
        var result = await router.PollAsync(Owner, id, TimeSpan.FromSeconds(5), null, Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(result.Ok, result.ToJsonString());
        Assert.Single(MarkerLines(Marker(temp.Path, "starts")));
    }

    [Fact]
    public async Task Unanswered_idle_ping_stops_the_frontend_and_records_a_strike()
    {
        using var temp = new TempFolder();
        Install(temp.Path, "ignore-ping");
        var clock = new FakeTimeProvider();
        await using var router = CreateRouter(temp.Path, clock);
        Assert.Null(await router.OpenAsync("echo", Ct));
        using var process = StartedProcess(temp.Path);
        clock.Advance(TimeSpan.FromSeconds(15));
        await FakeWorkers.Until(() => File.Exists(Marker(temp.Path, "ping")), TimeSpan.FromSeconds(5), "frontend received ping");
        clock.Advance(TimeSpan.FromSeconds(6));
        await process.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(File.Exists(Path.Combine(temp.Path, "extensions", "faults.json")));
    }

    [Fact]
    public async Task Frontend_with_no_open_sessions_stops_after_ten_minutes_idle()
    {
        using var temp = new TempFolder();
        Install(temp.Path);
        var clock = new IdleSweepTime();
        await using var router = CreateRouter(temp.Path, clock);
        Assert.Null(await router.OpenAsync("echo", Ct));
        using var process = StartedProcess(temp.Path);
        clock.Advance(TimeSpan.FromMinutes(9));
        Assert.False(process.HasExited);
        clock.Advance(TimeSpan.FromMinutes(1));
        await process.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.False(File.Exists(Path.Combine(temp.Path, "extensions", "faults.json")));
    }

    [Fact]
    public async Task Frontend_launch_preserves_its_arguments_and_prunes_only_its_older_stderr_logs()
    {
        using var temp = new TempFolder();
        Install(temp.Path, "--first-run-agent-setup");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var logFolder = Directory.CreateDirectory(Path.Combine(temp.Path, "logs", "extensions")).FullName;
        var old = Path.Combine(logFolder, "echo-2026-11-01.log");
        var recent = Path.Combine(logFolder, "echo-2026-11-30.log");
        var foreign = Path.Combine(logFolder, "echo-other-2026-11-01.log");
        foreach (var file in new[] { old, recent, foreign })
            File.WriteAllText(file, "Test stderr.");
        await using var router = CreateRouter(temp.Path, clock);
        Assert.Null(await router.OpenAsync("echo", Ct));
        await FakeWorkers.Until(() => !File.Exists(old), TimeSpan.FromSeconds(5), "old stderr was pruned");
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(foreign));
    }

    [Fact]
    public async Task Quit_finishes_even_when_another_process_still_holds_the_stderr_write_end()
    {
        using var temp = new TempFolder();
        Install(temp.Path, "stderr-handle");
        await using var router = CreateRouter(temp.Path);
        Assert.Null(await router.OpenAsync("echo", Ct));
        using var frontend = StartedProcess(temp.Path);
        using var test = Process.GetCurrentProcess();
        var rawHandle = long.Parse(File.ReadAllText(Marker(temp.Path, "stderr-handle")), CultureInfo.InvariantCulture);
        // Keep the pipe open after the front-end job closes, as an overlapping worker start can do.
        Assert.True(DuplicateHandle(frontend.SafeHandle, new IntPtr(rawHandle), test.SafeHandle, out var inherited,
            0, false, 2), $"Could not duplicate the stderr handle ({Marshal.GetLastPInvokeError()}).");
        using (inherited)
        {
            await router.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8), Ct);
            Assert.True(frontend.HasExited);
        }
    }

#pragma warning disable SYSLIB1054 // The bridge tests do not enable unsafe code.
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(SafeProcessHandle sourceProcess, IntPtr sourceHandle,
        SafeProcessHandle targetProcess, out SafeFileHandle targetHandle, uint access,
        [MarshalAs(UnmanagedType.Bool)] bool inheritable, uint options);
#pragma warning restore SYSLIB1054

    private static Process StartedProcess(string root) => Process.GetProcessById(int.Parse(
        Assert.Single(MarkerLines(Marker(root, "starts"))), CultureInfo.InvariantCulture));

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
        Assert.Single(MarkerLines(Marker(temp.Path, "starts")));
        Assert.Equal(ErrorCode.ExtensionInvalid, (await CallToCompletionAsync(router, "echo_bad_path", Empty)).Error);
        Assert.Empty(router.ActiveCalls());
        Assert.True((await CallToCompletionAsync(router, "echo_path", good)).Ok);
        Assert.Single(MarkerLines(Marker(temp.Path, "starts")));
        using var idle = await router.WaitForIdleAsync("echo", Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [Fact]
    public async Task Management_lease_serializes_disabling_with_a_frontend_still_starting()
    {
        using var temp = new TempFolder();
        Install(temp.Path, "startup-gated");
        await using var router = CreateRouter(temp.Path);
        var opening = router.OpenAsync("echo", Ct);
        await FakeWorkers.Until(() => File.Exists(Marker(temp.Path, "waiting-for-startup")), ProcessWait, "frontend reached its startup gate");
        var management = new ExtensionManagement(temp.Path, (_, _) => Task.CompletedTask)
        {
            AcquireFrontendMutation = router.AcquireMutationAsync,
            StopFrontend = router.StopObsoleteAsync,
        };
        var disabling = management.SetEnabledAsync("echo", false, Ct);
        Assert.False(disabling.IsCompleted);
        using var process = StartedProcess(temp.Path);
        File.WriteAllText(Marker(temp.Path, "allow-startup"), "allow");
        Assert.Null(await opening);
        await disabling.WaitAsync(ProcessWait, Ct);
        Assert.True(process.WaitForExit(ProcessWait));
        Assert.Equal(ErrorCode.ExtensionDisabled, (await router.OpenAsync("echo", Ct))?.Error);
        Assert.Single(MarkerLines(Marker(temp.Path, "starts")));
    }

    [Fact]
    public async Task Disabling_stops_an_inflight_frontend_and_revokes_access_before_waiting_for_worker_recycle()
    {
        using var temp = new TempFolder();
        Install(temp.Path);
        await using var router = CreateRouter(temp.Path, inline: TimeSpan.FromSeconds(2));
        Assert.Null(await router.OpenAsync("echo", Ct));
        var progress = new RecordingProgress();
        var routed = AssertPending(await router.CallAsync(Owner, "echo", "echo_wait", Empty, Ct, progress));
        await progress.First.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        var recycling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRecycle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var management = new ExtensionManagement(temp.Path, (_, _) =>
        {
            recycling.TrySetResult();
            return releaseRecycle.Task;
        })
        {
            AcquireFrontendMutation = router.AcquireMutationAsync,
            WaitForFrontendIdle = router.WaitForIdleAsync,
            StopFrontend = router.StopObsoleteAsync,
        };
        var disabling = management.SetEnabledAsync("echo", false, Ct);
        Task<string?>? enabling = null;
        try
        {
            await recycling.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.False(disabling.IsCompleted);
            Assert.False(Assert.Single(management.Read().Extensions).Enabled);
            Assert.Equal(ErrorCode.ExtensionDisabled, (await router.OpenAsync("echo", Ct))?.Error);
            var interrupted = await router.PollAsync(Owner, routed, TimeSpan.FromSeconds(5), null, Ct);
            Assert.Equal(ErrorCode.ExtensionUnavailable, interrupted.Error);
            enabling = management.SetEnabledAsync("echo", true, Ct);
            Assert.False(enabling.IsCompleted);
        }
        finally { releaseRecycle.TrySetResult(); }

        Assert.Null(await disabling.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.NotNull(enabling);
        Assert.Null(await enabling.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.True(Assert.Single(management.Read().Extensions).Enabled);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bridge_stop_drains_the_ledger_after_ending_delegated_work(bool ignoresCancel)
    {
        using var temp = new TempFolder();
        Install(temp.Path, "service");
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            ExistingDataRoot = new(temp.Path), InstallPackage = false,
            WorkerArgs = ignoresCancel ? ["--fake-ignore-cancel"] : [], KillEnabled = ignoresCancel,
            Supervisor = options => options with { StopJobWait = TimeSpan.FromSeconds(1) },
        });
        var routed = await bridge.Host.Router.CallAsync(Owner, "echo", "echo_service_read", Empty, Ct);
        Assert.True(routed.Ok, routed.ToJsonString());
        var id = routed.ToJson()["receipt"]!["id"]!.GetValue<string>();
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot().HoldOffDeadline is not null,
            TimeSpan.FromSeconds(5), "the admitted service job is still running");
        await bridge.Host.StopAsync().WaitAsync(TimeSpan.FromSeconds(30), Ct);
        using var record = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(bridge.DataRoot.ClientJobsDir, id + ".json")));
        var outcome = record.RootElement.GetProperty("outcome");
        Assert.Equal(JsonValueKind.Object, outcome.ValueKind);
        // The job that ignores cancel is one the quit lost.
        if (ignoresCancel)
            Assert.Equal("bridge_restarted", outcome.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_quit_with_SolidWorks_gone_records_no_fault_against_the_extension()
    {
        using var temp = new TempFolder();
        Install(temp.Path, "service");
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            ExistingDataRoot = new(temp.Path), InstallPackage = false,
            // No process has this id: the attached SolidWorks reads as exited, as it does when both close at sign-out.
            WorkerArgs = ["--fake-attached", "999999", "--fake-ignore-cancel", "--fake-hang-extension"], KillEnabled = true,
            InlineWindow = TimeSpan.FromMilliseconds(500),
            Supervisor = options => options with { StopJobWait = TimeSpan.FromSeconds(1) },
        });
        // echo_service submits the extension's own job; echo_service_read's query carries no extension.
        var routed = await bridge.Host.Router.CallAsync(Owner, "echo", "echo_service", Empty, Ct);
        Assert.True(routed.Ok, routed.ToJsonString()); // the front end's reply, or the call still pending on a slow start
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot().HoldOffDeadline is not null,
            TimeSpan.FromSeconds(5), "the extension's job is still running");
        var id = bridge.Host.Supervisor.Snapshot().RunningJob!.Value.Value;

        await bridge.Host.StopAsync().WaitAsync(TimeSpan.FromSeconds(30), Ct);

        using var record = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(bridge.DataRoot.ClientJobsDir, id + ".json")));
        // The job did end as one whose SolidWorks was gone, so only the quit keeps it from counting.
        Assert.Equal("sw_lost", record.RootElement.GetProperty("outcome").GetProperty("error").GetProperty("code").GetString());
        Assert.Null(ExtensionFaults.LastSolidWorksFault(temp.Path, "echo"));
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
        Assert.Single(MarkerLines(Marker(temp.Path, "starts")));
    }

    [Fact]
    public async Task A_call_cancelled_before_its_job_is_submitted_creates_no_job()
    {
        using var temp = new TempFolder();
        Install(temp.Path, "service");
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            ExistingDataRoot = new(temp.Path), InstallPackage = false, InlineWindow = TimeSpan.FromMilliseconds(500),
        });
        var router = bridge.Host.Router;
        Assert.Null(await router.OpenAsync("echo", Ct));
        Directory.CreateDirectory(Path.GetDirectoryName(Marker(temp.Path, "hold-submit"))!);
        File.WriteAllText(Marker(temp.Path, "hold-submit"), "");
        var id = AssertPending(await router.CallAsync(Owner, "echo", "echo_job_cancel", Empty, Ct));
        await FakeWorkers.Until(() => File.Exists(Marker(temp.Path, "submit-held")), TimeSpan.FromSeconds(5), "frontend about to submit");

        Assert.True((await router.CancelAsync(Owner, id)).Ok);
        Assert.Equal(ErrorCode.Cancelled, (await router.PollAsync(Owner, id, TimeSpan.FromSeconds(10), null, Ct)).Error);
        File.WriteAllText(Marker(temp.Path, "allow-submit"), "");

        await FakeWorkers.Until(() => File.Exists(Marker(temp.Path, "submit-refused")), TimeSpan.FromSeconds(10), "the late submission's refusal");
        var reply = Assert.Single(MarkerLines(Marker(temp.Path, "submit-refused")));
        Assert.False(JsonNode.Parse(reply)!["ok"]!.GetValue<bool>());
        Assert.False(Directory.Exists(bridge.DataRoot.ClientJobsDir) && Directory.EnumerateFiles(bridge.DataRoot.ClientJobsDir, "j_*.json").Any());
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
        // The inline wait can end before the front end has submitted its job, and a call cancelled that early
        // has its grant revoked before there is any job to cancel. Wait for the submission first.
        var marker = Marker(temp.Path, "job-id");
        await FakeWorkers.Until(() => File.Exists(marker), TimeSpan.FromSeconds(5), "frontend submitted a job");
        var jobId = Assert.Single(MarkerLines(marker));
        if (routed.Has("pending"))
        {
            var id = AssertPending(routed);
            if (tool == "echo_job_cancel")
            {
                var (_, error) = await agent.CallAsync("sw_cancel", new { id });
                Assert.False(error);
            }
            var (done, isError) = await PollToEndAsync(id);
            Assert.True(isError, done.ToJsonString());
            Assert.Equal(routedError, done["error"]?["code"]?.GetValue<string>());
        }
        else
        {
            Assert.False(routed.Ok);
            Assert.Equal(routedError, routed.Error?.ToWire());
        }
        if (tool == "echo_job_crash")
            await ReleaseHeldJobAsync(bridge, jobId);
        var (job, jobError) = await PollToEndAsync(jobId);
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

        // A long poll also returns at a stage change (the cancellation reaching the job), so poll until it ends.
        async Task<(JsonObject Result, bool IsError)> PollToEndAsync(string id)
        {
            var (result, isError) = await agent.CallAsync("sw_change", new { id, waitSeconds = 5 });
            for (var poll = 0; poll < 5 && !isError && result["pending"] is not null; poll++)
                (result, isError) = await agent.CallAsync("sw_change", new { id, waitSeconds = 5 });
            return (result, isError);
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

    [Fact]
    public async Task An_extension_write_runs_guarded_while_the_tray_is_in_auto()
    {
        using var temp = new TempFolder();
        Install(temp.Path, "service", firstSave: true);
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            ExistingDataRoot = new(temp.Path), InstallPackage = false, InlineWindow = TimeSpan.FromMilliseconds(500),
            WorkerArgs = ["--fake-attached", "4242", "--fake-first-save-write", "--fake-agent-write", "ok"],
            WriteApprovalPresenter = new DeclinedApproval(),
        });
        // SPEC/11 §5.2 item 6: an extension's change runs Guarded whatever the tray says.
        Assert.Null(bridge.Host.SetSafetyMode(SafetyMode.Auto, confirmAuto: true));
        var request = JsonElement.Parse("""{"title":"Part2","output":"C:\\Work\\export"}""");
        var routed = await bridge.Host.Router.CallAsync(Owner, "echo", "echo_first_save", request, Ct);
        await FakeWorkers.Until(() => bridge.Host.Changes.Recent(1) is [{ Outcome: not null }], TimeSpan.FromSeconds(20),
            "the extension write reached a final stage; routed: " + routed.ToJsonString() + "\n" + string.Join("\n", bridge.Log.Lines));
        var change = Assert.Single(bridge.Host.Changes.Recent(10));
        Assert.Equal("guarded", change.Policy!.Mode);
        Assert.Equal("guarded", change.Request.GetProperty("safetyMode").GetString());
        Assert.Equal("echo", change.Request.GetProperty("extension").GetProperty("id").GetString());
    }

    private sealed class DeclinedApproval : IWriteApprovalPresenter
    {
        public Task<bool> PresentAsync(WriteApproval approval, CancellationToken cancellationToken) => Task.FromResult(false);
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
        Assert.Null(row[9]); // an extension read is not a change: no safety mode
        Assert.Null(row[10]);
        Assert.Null(row[11]); // nor floor breaches
        Assert.Equal("echo", row[12]!["id"]!.GetValue<string>());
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
        const FileShare share = FileShare.Read | FileShare.Delete;
        for (var failure = 1; failure <= 5; failure++)
        {
            // Keep the previous snapshot open across an actual crash to exercise Windows replacement semantics.
            using var reader = failure == 2 ? new FileStream(history, FileMode.Open, FileAccess.Read, share) : null;
            var stopped = await CallToCompletionAsync(router, "echo_crash", Empty);
            Assert.Equal(ErrorCode.ExtensionUnavailable, stopped.Error);
            await FakeWorkers.Until(() => FrontendLosses() == failure, ProcessWait, $"recorded front-end failure {failure}");
            if (reader is not null)
                Assert.Equal(failure - 1, FrontendLossesIn(reader));
            clock.Advance(TimeSpan.FromSeconds(31));
        }
        Assert.Contains("five front-end failures", await notice.Task.WaitAsync(ProcessWait, Ct), StringComparison.Ordinal);
        Assert.Equal(ErrorCode.ExtensionDisabled, (await router.OpenAsync("echo", Ct))?.Error);
        Assert.Equal(5, MarkerLines(Marker(temp.Path, "starts")).Length);

        int FrontendLosses()
        {
            try
            {
                using var stream = new FileStream(history, FileMode.Open, FileAccess.Read, share);
                return FrontendLossesIn(stream);
            }
            catch (IOException)
            {
                // The producer atomically replaces this file. Retry while it is absent or briefly unavailable.
                return 0;
            }
        }

        static int FrontendLossesIn(Stream stream)
        {
            using var document = JsonDocument.Parse(stream);
            return document.RootElement.GetProperty("echo").GetProperty("frontendLosses").GetArrayLength();
        }
    }

    // What the router does here waits on real front-end processes starting, exiting and being reaped: a busy machine (a parallel
    // test run, other builds) can take seconds for each. The waits end as soon as the condition holds; the bound only catches a hang.
    private static readonly TimeSpan ProcessWait = TimeSpan.FromSeconds(30);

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

    // A fake front end appends its marker files (starts) while a test may read them. File.ReadAllLines shares only reading, so it
    // fails while an appender holds the file, and the appender fails while it is open; read with write and delete sharing, retried
    // while another process holds the file without them, as a scanner may.
    private static string[] MarkerLines(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }
            catch (IOException) when (attempt < 50 && File.Exists(path))
            {
                Thread.Sleep(20);
            }
        }
    }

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

    internal static void Install(string root, string mode = "normal", string? skillText = null, bool firstSave = false)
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
            new("worker/Echo.dll", firstSave
                ? [new("revision", "Echo.Revision", ["read-only"]), new("firstSave", "Echo.FirstSave", ["writes-new-files"])]
                : [new("revision", "Echo.Revision", ["read-only"])]),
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
              {"name":"echo_text_error","description":"Return a tool exception.","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true},"_meta":{"sw-agent/needsSolidWorks":false}},
              {"name":"echo_rpc_error","description":"Return a JSON-RPC error.","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true},"_meta":{"sw-agent/needsSolidWorks":false}},
              {"name":"echo_duplicate","description":"Return a duplicate result member.","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true},"_meta":{"sw-agent/needsSolidWorks":false}},
              {"name":"echo_bad_path","description":"Return a malformed path.","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true},"_meta":{"sw-agent/needsSolidWorks":false}},
              {"name":"echo_crash","description":"Exit.","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true},"_meta":{"sw-agent/needsSolidWorks":false}},
              {"name":"echo_service","description":"Submit a service job.","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true}},
              {"name":"echo_service_read","description":"Submit a slow read.","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true}},
              {"name":"echo_job_cancel","description":"Submit a job and wait for cancellation.","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true}},
              {"name":"echo_test_query","description":"Submit and poll a test query.","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true}},
              {"name":"echo_job_crash","description":"Submit a job and then exit.","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true}}
            ]}
            """);
        if (firstSave)
        {
            var tools = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "tools.json")))!;
            tools["tools"]!.AsArray().Add(JsonNode.Parse("""
                {"name":"echo_first_save","description":"Give an untitled part its first file path.","inputSchema":{"type":"object","properties":{"title":{"type":"string"},"output":{"type":"string"}}},"annotations":{"readOnlyHint":false},"_meta":{"sw-agent/effects":"writes-new-files"}}
                """));
            File.WriteAllText(Path.Combine(folder, "tools.json"), tools.ToJsonString());
        }
        var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(file => new { path = Path.GetRelativePath(folder, file).Replace('\\', '/'), sha256 = Hash(file) }).ToArray();
        var inventory = Path.Combine(folder, "package.json");
        File.WriteAllText(inventory, JsonSerializer.Serialize(new { files }, JsonSerializerOptions.Web));
        var installed = new InstalledExtension("echo", "1.0.0", null, new string('1', 64), manifest,
            new Dictionary<string, string> { ["Echo.dll"] = Hash(worker) }, true, DateTimeOffset.UtcNow,
            firstSave ? ["read-only", "writes-new-files"] : ["read-only"], Hash(inventory));
        File.WriteAllText(ExtensionJobs.RegistryPath(root), JsonSerializer.Serialize(new ExtensionRegistry(1, [installed]), JsonSerializerOptions.Web));

        static string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
    }

    private sealed class IdleSweepTime : FakeTimeProvider
    {
        // Advancing minutes of housekeeping time must allow the real process time to answer a ping.
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            dueTime == TimeSpan.FromSeconds(5) ? System.CreateTimer(callback, state, dueTime, period)
                : base.CreateTimer(callback, state, dueTime, period);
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
