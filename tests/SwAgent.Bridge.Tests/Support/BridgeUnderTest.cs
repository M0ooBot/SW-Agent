using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Bridge.Tests.Support;

/// <summary>A whole bridge (pipe, sessions, queue, supervisor, knowledge) over a fake worker, on its own pipe and data root.</summary>
internal sealed class BridgeUnderTest : IAsyncDisposable
{
    private readonly TempFolder _temp = new();

    private BridgeUnderTest(TimeSpan inlineWindow, TimeSpan queueWait, string? kitXml, string[] workerArgs, bool testCommands = false, Action<DataRoot>? beforeStart = null)
    {
        DataRoot = new DataRoot(Path.Combine(_temp.Path, "data"));
        TempFolder.Copy(TestPaths.FixturePackage, DataRoot.SkillsVersionDir(TestPaths.FixtureVersion));
        var kitXmlPath = Path.Combine(_temp.Path, "SwAgent.Kit.xml");
        if (kitXml is not null)
            File.WriteAllText(kitXmlPath, kitXml);
        PipeName = Endpoints.AgentPipeName(CurrentUser.Sid(), FakeWorkers.NewInstance());
        Host = new BridgeHost(new BridgeConfig(
            DataRoot,
            PipeName,
            ToolCatalog.ForBridge(includeTestSleep: true),
            FakeWorkers.Options(false, workerArgs),
            new KnowledgeService(DataRoot, TestPaths.FixtureVersion, null),
            new KitHelp(kitXmlPath, null),
            Log,
            null,
            TimeProvider.System,
            new SchedulerOptions(queueWait, TimeSpan.FromHours(1), TimeSpan.FromMilliseconds(50)),
            new DispatcherOptions(inlineWindow),
            TestCommands: testCommands));
        Host.QuitRequested += why => QuitRequests.Enqueue(why);
        beforeStart?.Invoke(DataRoot);
    }

    /// <summary>What asked the bridge to quit, in order (the application would end on the first).</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> QuitRequests { get; } = new();

    public MemoryLog Log { get; } = new();

    public DataRoot DataRoot { get; }

    public string PipeName { get; }

    public BridgeHost Host { get; }

    public static Task<BridgeUnderTest> StartAsync(TimeSpan? inlineWindow = null, TimeSpan? queueWait = null, string? kitXml = null, params string[] workerArgs) =>
        StartAsync(inlineWindow, queueWait, kitXml, testCommands: false, beforeStart: null, workerArgs);

    /// <summary>Starts a bridge with the Debug pipe commands on, or with files placed in its data root before it starts.</summary>
    public static async Task<BridgeUnderTest> StartAsync(TimeSpan? inlineWindow, TimeSpan? queueWait, string? kitXml, bool testCommands, Action<DataRoot>? beforeStart, params string[] workerArgs)
    {
        var bridge = new BridgeUnderTest(inlineWindow ?? TimeSpan.FromSeconds(20), queueWait ?? TimeSpan.FromSeconds(5), kitXml, workerArgs, testCommands, beforeStart);
        _ = bridge.Host.Start();
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot().State == BridgeState.Ready, TimeSpan.FromSeconds(30), "the worker to be ready");
        return bridge;
    }

    /// <summary>Connects a fake shim and opens an MCP client session over the pipe.</summary>
    public async Task<Client> ConnectAsync(string? sessionId = null, bool? resumed = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = await HelloAsync(FakeShim.Hello(sessionId) with { Resumed = resumed });
        var mcp = await McpClient.CreateAsync(new StreamClientTransport(pipe, pipe), cancellationToken: ct);
        return new Client(pipe, mcp);
    }

    /// <summary>Connects, sends a hello and checks it was accepted; the pipe is at the first byte after the reply.</summary>
    public async Task<NamedPipeClientStream> HelloAsync(AgentHello hello)
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = await FakeShim.ConnectAsync(PipeName, ct);
        await HelloLine.WriteAsync(pipe, hello, ct);
        var reply = await HelloLine.ReadReplyAsync(pipe, ct);
        Assert.True(reply.Ok, reply.Reason);
        return pipe;
    }

    public async ValueTask DisposeAsync()
    {
        await Host.DisposeAsync();
        _temp.Dispose();
    }

    /// <summary>An MCP client over a pipe.</summary>
    internal sealed class Client(NamedPipeClientStream pipe, McpClient mcp) : IAsyncDisposable
    {
        public McpClient Mcp => mcp;

        /// <summary>Calls a tool and returns its JSON result and whether the call was marked as an error.</summary>
        public async Task<(JsonObject Result, bool IsError)> CallAsync(string tool, object? arguments = null, TimeSpan? timeout = null)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            limit.CancelAfter(timeout ?? TimeSpan.FromSeconds(60));
            var args = arguments is null
                ? new Dictionary<string, object?>()
                : JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))!;
            var result = await mcp.CallToolAsync(tool, args, cancellationToken: limit.Token);
            var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
            return (JsonNode.Parse(text)!.AsObject(), result.IsError == true);
        }

        public async ValueTask DisposeAsync()
        {
            await mcp.DisposeAsync();
            await pipe.DisposeAsync();
        }
    }
}
