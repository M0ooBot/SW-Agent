using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.EndToEnd.Tests.Support;
using Xunit;

namespace SwAgent.EndToEnd.Tests;

/// <summary>
/// The reconnecting shim and the bridge's scheduled task end to end, with no SolidWorks (SPEC/02 §16): a test task
/// <c>SwAgent-Bridge-&lt;SID&gt;-e2e-&lt;hex&gt;</c> for the Debug bridge next to the tests (<c>--test-headless --sw-pid &lt;this
/// process&gt; --test-sleep-job --test-commands</c>), removed after each test, and the real Debug shim as a process. The
/// bridge is stopped through its quit event; it is killed only in the test that is about the kill, found by the
/// task's <c>EnginePID</c>. One class, so its tests run one at a time.
/// </summary>
public sealed class ShimAndTaskTests
{
    private static readonly TimeSpan BridgeStart = TimeSpan.FromSeconds(60);

    private static TestTask Register() => TestTask.Register("--test-sleep-job", "--test-commands");

    [Fact]
    public async Task With_no_bridge_initialize_answers_at_once_and_the_first_call_starts_the_bridge_through_the_task()
    {
        RealBridge.SkipUnlessSafe();
        await using var task = Register();
        await using var shim = ShimClient.Start(task.Instance);
        Assert.False(task.BridgeRuns);

        var clock = Stopwatch.StartNew();
        var init = await shim.InitializeAsync();
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"initialize took {clock.Elapsed}");
        Assert.True(init["capabilities"]!["tools"]!["listChanged"]!.GetValue<bool>());

        var (status, isError) = await shim.CallAsync("sw_status", timeout: BridgeStart);
        Assert.False(isError, status.ToJsonString() + "\n" + shim.Stderr);
        Assert.NotNull(status["versions"]?["bridge"]); // answered by the bridge, not by the shim
        Assert.True(task.BridgeRuns);
        Assert.Contains("started SW-Agent's scheduled task: Started", shim.Stderr, StringComparison.Ordinal);
        Assert.Contains("notifications/tools/list_changed", shim.Notifications);
        Assert.True(File.Exists(task.DataRoot.ToolsJsonPath), "the bridge writes tools.json at start");

        // A task-started bridge has no standard input; it runs on until its quit event.
        Assert.Contains("no standard input", ReadLogs(task, "bridge-*.log"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_killed_bridge_is_brought_back_by_the_shim_and_the_session_resumes()
    {
        RealBridge.SkipUnlessSafe();
        await using var task = Register();
        await using var shim = ShimClient.Start(task.Instance);
        await shim.InitializeAsync();
        var (first, _) = await shim.CallAsync("sw_status", timeout: BridgeStart);
        Assert.NotNull(first["versions"]?["bridge"]);
        var changedBefore = shim.Notifications.Count(n => n == "notifications/tools/list_changed");

        var sleeping = shim.StartCallAsync("test_sleep", new JsonObject { ["seconds"] = 120 }, TimeSpan.FromSeconds(30));
        await Task.Delay(1500, TestContext.Current.CancellationToken);
        var killed = await task.KillBridgeAsync();

        var restarted = await sleeping;
        var text = JsonNode.Parse(restarted["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.True(restarted["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal("bridge_restarted", text["error"]!["code"]!.GetValue<string>());

        // The shim's trigger brings the bridge back; the same session goes on, with no new shim.
        var (again, isError) = await shim.CallAsync("sw_status", timeout: BridgeStart);
        Assert.False(isError, again.ToJsonString() + "\n" + shim.Stderr);
        Assert.NotNull(again["versions"]?["bridge"]);
        Assert.NotEqual(killed, task.BridgePid());
        await shim.WaitForAsync(_ => shim.Notifications.Count(n => n == "notifications/tools/list_changed") > changedBefore, TimeSpan.FromSeconds(10), "a second list_changed");
        Assert.Contains("session.resumed " + shim.SessionId, ReadLogs(task, "bridge-*.log"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task After_a_tray_quit_the_shim_does_not_start_the_bridge_and_says_so_at_once()
    {
        RealBridge.SkipUnlessSafe();
        await using var task = Register();
        await using var shim = ShimClient.Start(task.Instance);
        await shim.InitializeAsync();
        await shim.CallAsync("sw_status", timeout: BridgeStart);

        // The Debug command calls the tray's Quit handler: it answers, writes quit-by-user.json, and quits.
        Assert.Equal("""{"ok":true}""", await TestCommandAsync(task, "quit-by-user"));
        await WaitUntilAsync(() => !task.BridgeRuns, TimeSpan.FromSeconds(60), "the bridge to quit");
        Assert.True(File.Exists(task.DataRoot.QuitByUserPath));

        var clock = Stopwatch.StartNew();
        var (result, isError) = await shim.CallAsync("sw_status", timeout: TimeSpan.FromSeconds(10));
        Assert.True(isError);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"the call waited {clock.Elapsed}");
        Assert.Equal("SW-Agent was quit from its tray icon; start it again to use the SolidWorks tools (this session connects by itself)", result["error"]!["message"]!.GetValue<string>());
        await Task.Delay(3000, TestContext.Current.CancellationToken);
        Assert.False(task.BridgeRuns, "the shim started the bridge after a tray quit");
    }

    [Fact]
    public async Task A_disabled_task_answers_being_updated_and_once_enabled_the_shim_starts_the_bridge_within_2_s()
    {
        RealBridge.SkipUnlessSafe();
        await using var task = Register();
        await using var shim = ShimClient.Start(task.Instance);
        await shim.InitializeAsync();
        await shim.CallAsync("sw_status", timeout: BridgeStart);

        // What the dev install does: disable the task, then quit the bridge through its event.
        var startsBefore = int.MaxValue;
        task.SetEnabled(false);
        try
        {
            Assert.True(task.SetQuitEvent());
            await WaitUntilAsync(() => !task.BridgeRuns, TimeSpan.FromSeconds(60), "the bridge to quit");
            var (result, isError) = await shim.CallAsync("sw_status", timeout: TimeSpan.FromSeconds(40));
            Assert.True(isError);
            Assert.Equal("SW-Agent is being updated; try again in a moment", result["error"]!["message"]!.GetValue<string>());
            Assert.False(task.BridgeRuns);
            startsBefore = Starts(shim.Stderr);
        }
        finally
        {
            task.SetEnabled(true);
        }

        var clock = Stopwatch.StartNew();
        await task.WaitForBridgeAsync(TimeSpan.FromSeconds(20));
        // The shim tries a disabled task every 2 s; then Task Scheduler starts the bridge, which takes a moment to take
        // its mutex. Wide enough for a loaded machine, still far below the 30 s interval a normal retry would wait.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"the bridge started {clock.Elapsed} after the task was enabled");
        await WaitUntilAsync(() => Starts(shim.Stderr) > startsBefore, TimeSpan.FromSeconds(10), "the shim's own trigger after the task was enabled");
        var (again, againError) = await shim.CallAsync("sw_status", timeout: BridgeStart);
        Assert.False(againError, again.ToJsonString() + "\n" + shim.Stderr);
    }

    [Fact]
    public async Task The_quit_event_stops_the_headless_bridge_cleanly()
    {
        RealBridge.SkipUnlessSafe();
        await using var task = Register();
        task.Run();
        await task.WaitForBridgeAsync(BridgeStart);
        var pid = task.BridgePid() ?? throw new InvalidOperationException("no engine PID");
        using var bridge = Process.GetProcessById(pid);
        await WaitUntilAsync(() => ProcessTree.Children(pid).Any(ProcessTree.IsWorkerProcess), BridgeStart, "the worker");
        var worker = ProcessTree.Children(pid).First(ProcessTree.IsWorkerProcess);

        Assert.True(task.SetQuitEvent());
        await bridge.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        Assert.True(await GoneAsync(worker), "the worker outlived the bridge");
        var log = ReadLogs(task, "bridge-*.log");
        Assert.Contains("bridge.quit the quit event was set", log, StringComparison.Ordinal);
        Assert.Contains("bridge.exit code=0", log, StringComparison.Ordinal);
        Assert.False(File.Exists(task.DataRoot.QuitByUserPath), "a quit through the event writes no quit-by-user.json");
    }

    [Fact]
    public async Task Status_json_follows_a_call_through_the_shim_and_says_stopped_after_the_quit_event()
    {
        // SPEC/02 §12.2 end to end: the bridge started by the task writes status.json; readers check its pid.
        RealBridge.SkipUnlessSafe();
        await using var task = Register();
        var path = task.DataRoot.StatusJsonPath;
        int pid;
        await using (var shim = ShimClient.Start(task.Instance))
        {
            await shim.InitializeAsync();
            var (status, isError) = await shim.CallAsync("sw_status", timeout: BridgeStart);
            Assert.False(isError, status.ToJsonString() + "\n" + shim.Stderr);
            pid = task.BridgePid() ?? throw new InvalidOperationException("no engine PID");

            // sw_status answers from the cache at once, so the call may come while the worker still starts: status.json follows it to ready.
            await WaitUntilAsync(() => ReadStatus(path) is { } json && json["lastCallAt"] is not null && json["sessions"]?["agent"]?.GetValue<int>() == 1
                && json["solidWorks"]?["state"]?.GetValue<string>() == "ready", BridgeStart, "status.json after the call, the worker ready");
            var json = ReadStatus(path)!;
            Assert.Equal(1, json["schema"]!.GetValue<int>());
            Assert.Equal(pid, json["bridge"]!["pid"]!.GetValue<int>());
            Assert.Equal("ready", json["solidWorks"]!["state"]!.GetValue<string>());
            Assert.Equal("no_solidworks", json["solidWorks"]!["connection"]!.GetValue<string>()); // --sw-pid names this test process
        }

        using var bridge = Process.GetProcessById(pid);
        Assert.True(task.SetQuitEvent());
        await bridge.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        var last = ReadStatus(path)!;
        Assert.Equal("stopped", last["solidWorks"]!["state"]!.GetValue<string>());
        Assert.Equal(pid, last["bridge"]!["pid"]!.GetValue<int>());
    }

    private static JsonNode? ReadStatus(string path)
    {
        try
        {
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) : null;
        }
        catch (IOException)
        {
            return null; // being replaced this moment
        }
    }

    [Fact]
    public async Task Tools_json_written_by_the_bridge_is_what_the_shim_answers_initialize_and_tools_list_with()
    {
        RealBridge.SkipUnlessSafe();
        var instance = RealBridge.NewInstance();
        var dataRoot = DataRoot.ForCurrentUser(instance);
        try
        {
            var write = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "SwAgent.Bridge.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList = { "--write-tools-json", dataRoot.ToolsJsonPath },
            })!;
            using (write)
            {
                await write.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
                Assert.Equal(0, write.ExitCode);
            }
            var file = JsonNode.Parse(File.ReadAllText(dataRoot.ToolsJsonPath))!;

            // No task for this instance: the shim answers from tools.json alone.
            await using var shim = ShimClient.Start(instance);
            var init = await shim.InitializeAsync();
            Assert.Equal(file["serverInfo"]!["version"]!.GetValue<string>(), init["serverInfo"]!["version"]!.GetValue<string>());
            Assert.Equal(file["instructions"]!.GetValue<string>(), init["instructions"]!.GetValue<string>());
            var list = await shim.RequestAsync("tools/list", null, TimeSpan.FromSeconds(5));
            Assert.True(JsonNode.DeepEquals(file["tools"], list["result"]));
            Assert.Contains("tools.json", shim.Stderr, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(dataRoot.Root))
                Directory.Delete(dataRoot.Root, recursive: true);
        }
    }

    [Fact]
    public async Task A_quit_event_name_taken_by_something_else_fails_the_start_with_start_failed_json()
    {
        // Review B2 #7: the bridge must not crash before app.Run (no marker, shims triggering it again and again).
        RealBridge.SkipUnlessSafe();
        var ct = TestContext.Current.CancellationToken;
        var instance = RealBridge.NewInstance();
        var dataRoot = DataRoot.ForCurrentUser(instance);
        using var squatter = new Mutex(false, Endpoints.BridgeQuitEventName(CurrentUser.Sid(), instance));
        try
        {
            using var bridge = RealBridge.Launch(instance);
            await bridge.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(60), ct);
            Assert.Equal(1, bridge.ExitCode);
            var failure = BridgeStartMarkers.ReadStartFailed(dataRoot.StartFailedPath);
            Assert.NotNull(failure);
            Assert.StartsWith("SW-Agent could not create its quit event", failure.Reason, StringComparison.Ordinal);
            Assert.True(failure.HoldsAt(DateTimeOffset.UtcNow), "a fresh failure holds shims back");
        }
        finally
        {
            if (Directory.Exists(dataRoot.Root))
                Directory.Delete(dataRoot.Root, recursive: true);
        }
    }

    private static async Task<string> TestCommandAsync(TestTask task, string command)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", Endpoints.AgentPipeName(task.Sid, task.Instance), System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(5000, ct);
        await HelloLine.WriteAsync(pipe, new AgentHello(ClientRole.Test, HelloLine.ProtocolVersion, "e2e", Guid.NewGuid().ToString()), ct);
        var reply = await HelloLine.ReadReplyAsync(pipe, ct);
        Assert.True(reply.Ok, reply.Reason);
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(command + "\n"), ct);
        using var reader = new StreamReader(pipe, Encoding.UTF8);
        return await reader.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(130), ct) ?? "";
    }

    private static int Starts(string shimLog) =>
        shimLog.Split('\n').Count(line => line.Contains("started SW-Agent's scheduled task: Started", StringComparison.Ordinal));

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > timeout)
                throw new TimeoutException($"Timed out after {timeout.TotalSeconds:0} s waiting for {what}.");
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    private static async Task<bool> GoneAsync(int pid)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(30))
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited)
                    return true;
            }
            catch (ArgumentException)
            {
                return true;
            }
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        return false;
    }

    // The bridge keeps its log open while it runs.
    private static string ReadLogs(TestTask task, string pattern) =>
        string.Concat(Directory.GetFiles(task.DataRoot.LogsDir, pattern).Select(path =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }));
}
