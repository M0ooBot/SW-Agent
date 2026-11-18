using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.EndToEnd.Tests.Support;

/// <summary>
/// The real bridge, started as the dev install would start it (<c>SwAgent.Bridge.exe --instance</c>,
/// Debug builds only), with the real worker in <c>worker\</c> under it, and one MCP session to it
/// over its agent pipe, as the shim makes. Stopped by killing the bridge process: its kill-on-close
/// job then ends the worker (and the worker's compile server).
/// </summary>
internal sealed class RealBridge : IAsyncDisposable
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    private readonly Process _process;
    private NamedPipeClientStream? _pipe;
    private McpClient? _mcp;

    private RealBridge(string instance, Process process)
    {
        Instance = instance;
        _process = process;
    }

    /// <summary>The test instance name: the bridge's mutex, agent pipe and data root carry it.</summary>
    public string Instance { get; }

    /// <summary>The bridge's process id.</summary>
    public int Pid => _process.Id;

    /// <summary>The instance's data root (logs, results, journal).</summary>
    public DataRoot DataRoot => DataRoot.ForCurrentUser(Instance);

    /// <summary>
    /// Skips the test when it cannot run safely or meaningfully: a Release build (no
    /// <c>--instance</c>), or any SolidWorks running (the worker would attach to it).
    /// </summary>
    public static void SkipUnlessSafe()
    {
#if !DEBUG
        Assert.Skip("The real bridge takes --instance in Debug builds only (SPEC/01 §2).");
#endif
        var running = Process.GetProcessesByName("SLDWORKS");
        foreach (var process in running)
            process.Dispose();
        Assert.SkipWhen(running.Length > 0, "SolidWorks is running: the real worker would attach to it, so these tests do not run (they never touch SolidWorks).");
    }

    /// <summary>Starts the bridge, connects a session and waits until the worker is ready.</summary>
    public static async Task<RealBridge> StartAsync()
    {
        var instance = "e2e-" + Guid.NewGuid().ToString("N")[..10];
        var exe = Path.Combine(AppContext.BaseDirectory, "SwAgent.Bridge.exe");
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add("--instance");
        info.ArgumentList.Add(instance);
        var process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {exe}.");
        var bridge = new RealBridge(instance, process);
        try
        {
            await bridge.ConnectAsync().ConfigureAwait(false);
            await bridge.WaitUntilReadyAsync().ConfigureAwait(false);
            return bridge;
        }
        catch
        {
            await bridge.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Calls a tool and returns its JSON result and whether the call was marked as an error.</summary>
    public async Task<(JsonObject Result, bool IsError)> CallAsync(string tool, object? arguments = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(90));
        var args = arguments is null
            ? new Dictionary<string, object?>()
            : JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))!;
        var result = await _mcp!.CallToolAsync(tool, args, cancellationToken: limit.Token).ConfigureAwait(false);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        return (JsonNode.Parse(text)!.AsObject(), result.IsError == true);
    }

    /// <summary>Kills the bridge process only (not its tree): what its kill-on-close job ends is the point.</summary>
    public async Task KillAsync()
    {
        if (_process.HasExited)
            return;
        _process.Kill(entireProcessTree: false);
        await _process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_mcp is not null)
            await _mcp.DisposeAsync().ConfigureAwait(false);
        if (_pipe is not null)
            await _pipe.DisposeAsync().ConfigureAwait(false);
        var children = ProcessTree.Descendants(_process.Id);
        try
        {
            await KillAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            // already gone, or will be: the processes below are checked and ended anyway
        }
        foreach (var pid in children)
            ProcessTree.EndIfRunning(pid, TimeSpan.FromSeconds(10));
        _process.Dispose();
        try
        {
            if (Directory.Exists(DataRoot.Root))
                Directory.Delete(DataRoot.Root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // a log still held for a moment by an ending process; the folder is the test instance's own
        }
    }

    private async Task ConnectAsync()
    {
        var name = Endpoints.AgentPipeName(CurrentUser.Sid(), Instance);
        var deadline = DateTime.UtcNow + StartTimeout;
        while (true)
        {
            Assert.False(_process.HasExited, $"The bridge exited with code {(_process.HasExited ? _process.ExitCode : 0)} before opening its pipe.");
            var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.ConnectAsync(1000, TestContext.Current.CancellationToken).ConfigureAwait(false);
                _pipe = pipe;
                break;
            }
            catch (TimeoutException) when (DateTime.UtcNow < deadline)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
            }
        }
        var ct = TestContext.Current.CancellationToken;
        await HelloLine.WriteAsync(_pipe, new AgentHello(ClientRole.Agent, HelloLine.ProtocolVersion, "0.1.0", Guid.NewGuid().ToString(), CallerPlatform.Windows), ct).ConfigureAwait(false);
        var reply = await HelloLine.ReadReplyAsync(_pipe, ct).ConfigureAwait(false);
        Assert.True(reply.Ok, reply.Reason);
        _mcp = await McpClient.CreateAsync(new StreamClientTransport(_pipe, _pipe), cancellationToken: ct).ConfigureAwait(false);
    }

    private async Task WaitUntilReadyAsync()
    {
        var deadline = DateTime.UtcNow + StartTimeout;
        string? state = null;
        while (DateTime.UtcNow < deadline)
        {
            var (status, _) = await CallAsync("sw_status").ConfigureAwait(false);
            state = status["state"]?.GetValue<string>();
            if (state == "ready")
                return;
            await Task.Delay(200, TestContext.Current.CancellationToken).ConfigureAwait(false);
        }
        Assert.Fail($"The worker was not ready within {StartTimeout.TotalSeconds:0} s (state {state}).");
    }
}
