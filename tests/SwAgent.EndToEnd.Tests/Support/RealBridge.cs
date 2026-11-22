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
/// The real bridge (<c>SwAgent.Bridge.exe</c>, Debug builds only) with the real worker in
/// <c>worker\</c> under it, and one MCP session to it over its agent pipe, as the shim makes.
/// <list type="bullet">
/// <item><c>--instance e2e-…</c>: its own mutex, pipe and data root, beside any installed bridge;</item>
/// <item><c>--sw-pid &lt;this test process&gt;</c>: the worker attaches only to a SolidWorks with that
/// process id, which cannot exist, so even a SolidWorks the user starts mid-run is never touched;</item>
/// <item><c>--test-headless</c>: no tray icon; closing its standard input stops it cleanly (it shuts
/// its worker down), so a run leaves no stale icon;</item>
/// <item>it runs in the test process's kill-on-close job (<see cref="TestJob"/>), so none outlives the run.</item>
/// </list>
/// </summary>
internal sealed class RealBridge : IAsyncDisposable
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    private readonly Process _process;
    private BridgeSession? _session;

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
        Assert.SkipWhen(SolidWorksRuns(), "SolidWorks is running: these tests start the real worker and never run beside a SolidWorks (they never touch it).");
    }

    /// <summary>Whether any SolidWorks process runs now.</summary>
    public static bool SolidWorksRuns()
    {
        var running = Process.GetProcessesByName("SLDWORKS");
        foreach (var process in running)
            process.Dispose();
        return running.Length > 0;
    }

    /// <summary>A fresh test instance name.</summary>
    public static string NewInstance() => "e2e-" + Guid.NewGuid().ToString("N")[..10];

    /// <summary>Starts the bridge process (headless, pinned, in the test's job) and returns at once.</summary>
    /// <param name="instance">The instance name.</param>
    /// <returns>The process; its standard input is the bridge's Quit.</returns>
    /// <param name="options">Additional Debug options scoped to this instance.</param>
    public static Process Launch(string instance, params string[] options)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "SwAgent.Bridge.exe");
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true };
        foreach (var arg in new[] { "--instance", instance, "--sw-pid", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), "--test-headless" })
            info.ArgumentList.Add(arg);
        foreach (var arg in options)
            info.ArgumentList.Add(arg);
        var process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {exe}.");
        try
        {
            TestJob.Assign(process);
        }
        catch
        {
            process.Kill(entireProcessTree: true);
            process.Dispose();
            throw;
        }
        return process;
    }

    /// <summary>Starts the bridge, connects a session and waits until the worker is ready.</summary>
    public static async Task<RealBridge> StartAsync(string? instance = null, params string[] options)
    {
        instance ??= NewInstance();
        var bridge = new RealBridge(instance, Launch(instance, options));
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

    /// <summary>Calls a tool in the bridge's first session and returns its JSON result and whether the call was marked as an error.</summary>
    public Task<(JsonObject Result, bool IsError)> CallAsync(string tool, object? arguments = null) => _session!.CallAsync(tool, arguments);

    public Task<(JsonObject Result, bool IsError, IReadOnlyList<string> Hints)> CallWithHintsAsync(string tool, object? arguments = null) =>
        _session!.CallWithHintsAsync(tool, arguments);

    /// <summary>Opens another MCP session to the bridge, as a second agent would.</summary>
    /// <returns>The session; dispose it.</returns>
    public Task<BridgeSession> OpenSessionAsync() => BridgeSession.ConnectAsync(Instance, _process);

    /// <summary>Waits until <c>sw_status</c> says the worker is ready (a minute at most).</summary>
    public async Task WaitUntilReadyAsync()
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

    /// <summary>
    /// Stops the bridge as a user's Quit does: the bridge shuts its worker down and exits. Killed if
    /// it does not exit within a minute.
    /// </summary>
    /// <returns>The bridge's exit code when it exited by itself; null when it had to be killed or had already ended.</returns>
    public async Task<int?> StopAsync()
    {
        if (_process.HasExited)
            return null;
        try
        {
            _process.StandardInput.Close();
            await _process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            return _process.ExitCode;
        }
        catch (TimeoutException)
        {
            _process.Kill(entireProcessTree: true);
            return null;
        }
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
        if (_session is not null)
            await _session.DisposeAsync().ConfigureAwait(false);
        var children = ProcessTree.Descendants(_process.Id);
        try
        {
            await StopAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // already gone: the processes below are checked and ended anyway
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

    private async Task ConnectAsync() => _session = await BridgeSession.ConnectAsync(Instance, _process).ConfigureAwait(false);
}

/// <summary>One MCP session to a real bridge over its agent pipe, with the handshake the shim makes.</summary>
internal sealed class BridgeSession : IAsyncDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(60);
    private readonly NamedPipeClientStream _pipe;
    private readonly McpClient _mcp;

    private BridgeSession(NamedPipeClientStream pipe, McpClient mcp)
    {
        _pipe = pipe;
        _mcp = mcp;
    }

    /// <summary>Connects to the bridge of a test instance (retrying while it opens its pipe) and starts an MCP session.</summary>
    /// <param name="instance">The instance name.</param>
    /// <param name="bridge">The bridge process, to stop waiting if it exits.</param>
    /// <returns>The session.</returns>
    public static async Task<BridgeSession> ConnectAsync(string instance, Process bridge)
    {
        var name = Endpoints.AgentPipeName(CurrentUser.Sid(), instance);
        var deadline = DateTime.UtcNow + ConnectTimeout;
        NamedPipeClientStream pipe;
        while (true)
        {
            Assert.False(bridge.HasExited, $"The bridge exited with code {(bridge.HasExited ? bridge.ExitCode : 0)} before opening its pipe.");
            pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.ConnectAsync(1000, TestContext.Current.CancellationToken).ConfigureAwait(false);
                break;
            }
            catch (TimeoutException) when (DateTime.UtcNow < deadline)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
            }
        }
        try
        {
            var ct = TestContext.Current.CancellationToken;
            await HelloLine.WriteAsync(pipe, new AgentHello(ClientRole.Agent, HelloLine.ProtocolVersion, "0.1.0", Guid.NewGuid().ToString(), CallerPlatform.Windows), ct).ConfigureAwait(false);
            var reply = await HelloLine.ReadReplyAsync(pipe, ct).ConfigureAwait(false);
            Assert.True(reply.Ok, reply.Reason);
            return new BridgeSession(pipe, await McpClient.CreateAsync(new StreamClientTransport(pipe, pipe), cancellationToken: ct).ConfigureAwait(false));
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Calls a tool and returns its JSON result and whether the call was marked as an error.</summary>
    public async Task<(JsonObject Result, bool IsError)> CallAsync(string tool, object? arguments = null)
    {
        var (result, isError, _) = await CallWithHintsAsync(tool, arguments).ConfigureAwait(false);
        return (result, isError);
    }

    /// <summary>Reads the primary JSON object and optional plain-text hints from an MCP result.</summary>
    public async Task<(JsonObject Result, bool IsError, IReadOnlyList<string> Hints)> CallWithHintsAsync(string tool, object? arguments = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(90));
        var args = arguments is null
            ? new Dictionary<string, object?>()
            : JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))!;
        var result = await _mcp.CallToolAsync(tool, args, cancellationToken: limit.Token).ConfigureAwait(false);
        Assert.NotEmpty(result.Content);
        var primary = Assert.IsType<TextContentBlock>(result.Content[0]).Text;
        var json = Assert.IsType<JsonObject>(JsonNode.Parse(primary));
        var isError = result.IsError == true;
        Assert.Equal(!isError, json["ok"]?.GetValue<bool>());
        var hints = result.Content.Skip(1).Select(block =>
        {
            var hint = Assert.IsType<TextContentBlock>(block).Text;
            Assert.False(string.IsNullOrWhiteSpace(hint));
            Assert.DoesNotContain('\r', hint);
            Assert.DoesNotContain('\n', hint);
            Assert.False(hint.TrimStart()[0] is '{' or '[', "Only the primary block may contain a JSON object or array.");
            return hint;
        }).ToArray();
        if (hints.Length > 0)
            Assert.True(primary.Length + hints.Sum(hint => hint.Length) <= 20_000);
        return (json, isError, hints);
    }

    public async ValueTask DisposeAsync()
    {
        await _mcp.DisposeAsync().ConfigureAwait(false);
        await _pipe.DisposeAsync().ConfigureAwait(false);
    }
}
