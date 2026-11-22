using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.EndToEnd.Tests.Support;
using Xunit;

namespace SwAgent.EndToEnd.Tests;

/// <summary>
/// One real bridge and worker shared by the tests of a class (starting them takes seconds). Each
/// test asks for it after its own SolidWorks check; a SolidWorks that has appeared since stops the
/// shared bridge before the test skips.
/// </summary>
public sealed class RealBridgeFixture : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private RealBridge? _bridge;

    internal async Task<RealBridge> GetAsync()
    {
        await _gate.WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            if (RealBridge.SolidWorksRuns())
            {
                if (_bridge is not null)
                    await _bridge.DisposeAsync();
                _bridge = null;
                Assert.Skip("SolidWorks started during the run: the shared bridge is stopped and the remaining tests skip.");
            }
            return _bridge ??= await RealBridge.StartAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_bridge is not null)
            await _bridge.DisposeAsync();
        _gate.Dispose();
    }
}

/// <summary>
/// <c>sw_query</c> end to end (SPEC/01 §8.2, §13): an MCP session to the real bridge, which queues
/// the job to the real worker, which compiles it in its compile server, runs it on its STA thread
/// and walks the value into JSON. No SolidWorks runs: a query that does not touch it succeeds, and
/// one that calls <c>Kit.Read</c> gets <c>sw_not_running</c>.
/// </summary>
public sealed class QueryThroughTheBridgeTests(RealBridgeFixture fixture) : IClassFixture<RealBridgeFixture>
{
    [Fact]
    public async Task A_query_that_does_not_touch_solidworks_succeeds()
    {
        RealBridge.SkipUnlessSafe();
        var bridge = await fixture.GetAsync();

        var (result, isError) = await bridge.CallAsync("sw_query", new { code = "return 1 + 1;" });

        Assert.False(isError, result.ToJsonString());
        Assert.True(result["ok"]!.GetValue<bool>());
        Assert.Equal("The query returned a number.", result["summary"]!.GetValue<string>());
        Assert.Equal(2, result["value"]!.GetValue<int>());
    }

    [Fact]
    public async Task Linq_over_constants_comes_back_as_json_objects()
    {
        RealBridge.SkipUnlessSafe();
        var bridge = await fixture.GetAsync();

        var (result, isError) = await bridge.CallAsync("sw_query", new
        {
            code = "Enumerable.Range(1, 4).Where(i => i % 2 == 0).Select(i => new { I = i, Name = \"item \" + i, Path = (SwPath)@\"C:\\Work\\a.sldprt\" })",
        });

        Assert.False(isError, result.ToJsonString());
        Assert.Equal("The query returned a list of 2 items.", result["summary"]!.GetValue<string>());
        Assert.Equal("""[{"I":2,"Name":"item 2","Path":"C:\\Work\\a.sldprt"},{"I":4,"Name":"item 4","Path":"C:\\Work\\a.sldprt"}]""", result["value"]!.ToJsonString());
    }

    [Fact]
    public async Task The_worker_is_pinned_to_a_process_that_cannot_be_solidworks()
    {
        RealBridge.SkipUnlessSafe();
        var bridge = await fixture.GetAsync();

        // The worker logs its command line's pin at start; the test process is no SolidWorks.
        var logs = Directory.GetFiles(bridge.DataRoot.LogsDir, "worker-*.log");
        var text = string.Concat(logs.Select(ReadShared));
        Assert.Contains($"swPid={Environment.ProcessId}", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_query_that_reads_solidworks_without_it_is_sw_not_running()
    {
        RealBridge.SkipUnlessSafe();
        var bridge = await fixture.GetAsync();

        var (result, isError) = await bridge.CallAsync("sw_query", new { code = "Read.OpenDocuments().Count" });

        Assert.True(isError);
        Assert.Equal("sw_not_running", result["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_service_read_reports_sw_not_running_through_the_real_worker()
    {
        RealBridge.SkipUnlessSafe();
        var bridge = await fixture.GetAsync();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var pipeName = Endpoints.AgentPipeName(CurrentUser.Sid(), bridge.Instance);
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(5000, ct);
        const string operation = ServiceProtocol.ListOpenDocuments;
        var registration = new ServiceClientRegistration("Sim", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
            [ServiceProtocol.Version], [operation]);
        await HelloLine.WriteAsync(pipe, new AgentHello(ClientRole.App, HelloLine.ProtocolVersion,
            "0.1.0", Guid.NewGuid().ToString(), CallerPlatform.Windows, Service: registration), ct);
        var hello = await HelloLine.ReadReplyAsync(pipe, ct);
        Assert.True(hello.Ok, hello.Reason);
        Assert.Equal(operation, Assert.Single(hello.Service!.Operations));

        await using var service = new FramedChannel(pipe, leaveOpen: true, maxFrameBytes: ServiceProtocol.MaxFrameBytes);
        await service.SendAsync(new ServiceSubmitMessage("real-worker-read", operation, JsonElement.Parse("{}")), ct);
        var receipt = Assert.IsType<ServiceReplyMessage>(await service.ReceiveAsync(ct)).Result;
        Assert.True(JobId.TryParse(receipt.GetProperty("id").GetString(), out var id), receipt.GetRawText());
        while (receipt.GetProperty("state").GetString() != "done")
        {
            await Task.Delay(100, ct);
            await service.SendAsync(new ServicePollMessage(id), ct);
            receipt = Assert.IsType<ServiceReplyMessage>(await service.ReceiveAsync(ct)).Result;
        }

        var outcome = receipt.GetProperty("outcome");
        Assert.False(outcome.GetProperty("ok").GetBoolean(), outcome.GetRawText());
        Assert.Equal("sw_not_running", outcome.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Compile_errors_and_refused_members_come_back_named()
    {
        RealBridge.SkipUnlessSafe();
        var bridge = await fixture.GetAsync();

        var (compile, _) = await bridge.CallAsync("sw_query", new { code = "return 1 +;" });
        Assert.Equal("compile_error", compile["error"]!["code"]!.GetValue<string>());

        var (rejected, _) = await bridge.CallAsync("sw_query", new { code = "System.IO.File.ReadAllText(@\"C:\\x.txt\")" });
        Assert.Equal("rejected_symbol", rejected["error"]!["code"]!.GetValue<string>());
        Assert.Contains("System.IO.File", rejected["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_long_list_is_cut_with_the_whole_value_in_a_file()
    {
        RealBridge.SkipUnlessSafe();
        var bridge = await fixture.GetAsync();

        await using var client = await bridge.OpenSessionAsync();
        var (result, isError, hints) = await client.CallWithHintsAsync("sw_query", new { code = "Enumerable.Range(0, 20_000).Select(i => \"item \" + i)" });

        Assert.False(isError, result.ToJsonString());
        Assert.Contains(hints, hint => hint.Contains("This result is large", StringComparison.Ordinal));
        Assert.True(result.ToJsonString().Length <= 20_000);
        Assert.True(result["truncated"]!.GetValue<bool>());
        Assert.StartsWith("The query returned a list; its first ", result["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        var full = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(result["fullResultPath"]!.GetValue<string>(), TestContext.Current.CancellationToken))!.AsArray();
        Assert.Equal(20_000, full.Count);
    }

    // The worker keeps its log open while it runs.
    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

/// <summary>
/// How the bridge and its processes end. The compile server's place in the process tree (SPEC/01
/// §8.2): the worker starts it as its own child, warmed before <c>ready</c>; killing the bridge ends
/// the worker through the bridge's kill-on-close job, and the compile server with it (it runs in the
/// worker's own kill-on-close job, nested in the bridge's). A headless test bridge stops cleanly.
/// </summary>
public sealed class BridgeLifetimeTests
{
    [Fact]
    public async Task A_headless_bridge_that_cannot_open_its_pipe_logs_it_and_exits_1_without_a_dialog()
    {
        RealBridge.SkipUnlessSafe();
        var instance = RealBridge.NewInstance();
        // Hold the bridge's agent pipe name first: it takes the first instance only, so it cannot open it.
        using var taken = new System.IO.Pipes.NamedPipeServerStream(
            SwAgent.Core.Ipc.Endpoints.AgentPipeName(SwAgent.Core.Ipc.CurrentUser.Sid(), instance),
            System.IO.Pipes.PipeDirection.InOut, 1, System.IO.Pipes.PipeTransmissionMode.Byte,
            System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
        using var process = RealBridge.Launch(instance);
        var root = SwAgent.Core.DataRoot.ForCurrentUser(instance).Root;
        try
        {
            // A message box would hold it open until someone clicked; headless, it ends by itself.
            await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            Assert.Equal(1, process.ExitCode);
            var log = string.Concat(Directory.GetFiles(Path.Combine(root, "logs"), "bridge-*.log").Select(File.ReadAllText));
            Assert.Contains("bridge.pipeFailed", log, StringComparison.Ordinal);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            foreach (var pid in ProcessTree.Descendants(process.Id))
                ProcessTree.EndIfRunning(pid, TimeSpan.FromSeconds(10));
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task A_headless_bridge_stops_cleanly_with_its_worker_when_its_input_closes()
    {
        RealBridge.SkipUnlessSafe();
        await using var bridge = await RealBridge.StartAsync();
        var below = ProcessTree.Descendants(bridge.Pid);
        Assert.NotEmpty(below); // the worker and its compile server

        Assert.Equal(0, await bridge.StopAsync());

        Assert.All(below, pid => Assert.True(ProcessTree.EndIfRunning(pid, TimeSpan.FromSeconds(15)), $"process {pid} outlived the bridge's clean stop"));
    }

    [Fact]
    public async Task The_compile_server_is_the_workers_child_and_ends_when_the_bridge_is_killed()
    {
        RealBridge.SkipUnlessSafe();
        await using var bridge = await RealBridge.StartAsync();

        var workers = ProcessTree.Children(bridge.Pid).Where(ProcessTree.IsWorkerProcess).ToList();
        var worker = Assert.Single(workers);
        var servers = ProcessTree.Children(worker).Where(ProcessTree.IsWorkerProcess).ToList();
        var server = Assert.Single(servers); // started at worker start (the warm-up), before ready

        await bridge.KillAsync();

        Assert.True(ProcessTree.EndIfRunning(worker, TimeSpan.FromSeconds(15)), "the worker outlived the bridge");
        Assert.True(ProcessTree.EndIfRunning(server, TimeSpan.FromSeconds(15)), "the compile server outlived the bridge and its worker");
    }
}
