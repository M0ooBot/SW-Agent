using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Management;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;

namespace SwAgent.Smoke;

/// <summary>
/// The real bridge (<c>SwAgent.Bridge.exe</c>, Debug, built next to Smoke, its worker in <c>worker\</c>)
/// for Smoke's own SolidWorks, and one MCP session to it as the shim makes: <c>--instance</c> (its own
/// mutex, pipe and data root), <c>--sw-pid</c> (its worker attaches to Smoke's SolidWorks only) and
/// <c>--test-headless</c> (no tray icon; closing its standard input is Quit, so it never outlives Smoke).
/// </summary>
internal sealed class SmokeBridge : IAsyncDisposable
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    private readonly Process _process;
    private NamedPipeClientStream? _pipe;
    private McpClient? _mcp;

    private SmokeBridge(string instance, Process process)
    {
        Instance = instance;
        _process = process;
    }

    /// <summary>The instance name.</summary>
    public string Instance { get; }

    /// <summary>The bridge's data root (logs, journal).</summary>
    public DataRoot DataRoot => DataRoot.ForCurrentUser(Instance);

    /// <summary>Starts the bridge and opens a session.</summary>
    /// <param name="swPid">Smoke's own SolidWorks.</param>
    /// <param name="instance">The instance name.</param>
    /// <returns>The bridge with its session.</returns>
    public static async Task<SmokeBridge> StartAsync(int swPid, string instance)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "SwAgent.Bridge.exe");
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true };
        foreach (var arg in new[] { "--instance", instance, "--sw-pid", swPid.ToString(CultureInfo.InvariantCulture), "--test-headless" })
            info.ArgumentList.Add(arg);
        var bridge = new SmokeBridge(instance, Process.Start(info) ?? throw new InvalidOperationException($"Could not start {exe}."));
        try
        {
            await bridge.ConnectAsync().ConfigureAwait(false);
            return bridge;
        }
        catch
        {
            await bridge.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Calls a tool; returns its JSON result and whether it was marked as an error.</summary>
    public async Task<(JsonObject Result, bool IsError)> CallAsync(string tool, object? arguments = null)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var args = arguments is null
            ? new Dictionary<string, object?>()
            : JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))!;
        var result = await _mcp!.CallToolAsync(tool, args, cancellationToken: limit.Token).ConfigureAwait(false);
        var text = result.Content.OfType<TextContentBlock>().Single().Text;
        return (JsonNode.Parse(text)!.AsObject(), result.IsError == true);
    }

    /// <summary>Waits until <c>sw_status</c> says ready and attached; returns the last status.</summary>
    public async Task<JsonObject> WaitUntilReadyAsync(TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        JsonObject status;
        do
        {
            (status, _) = await CallAsync("sw_status").ConfigureAwait(false);
            if (status["state"]?.GetValue<string>() == "ready" && status["connection"]?.GetValue<string>() == "Attached")
                return status;
            await Task.Delay(200).ConfigureAwait(false);
        }
        while (clock.Elapsed < timeout);
        return status;
    }

    /// <summary>The bridge's worker processes now (its children named SwAgent.Host.exe).</summary>
    public IReadOnlyList<int> Workers()
    {
        using var search = new ManagementObjectSearcher(
            $"SELECT ProcessId FROM Win32_Process WHERE ParentProcessId = {_process.Id} AND Name = 'SwAgent.Host.exe'");
        using var found = search.Get();
        return [.. found.Cast<ManagementObject>().Select(p =>
        {
            using (p)
                return (int)(uint)p["ProcessId"];
        })];
    }

    /// <summary>The bridge's and its workers' log lines so far, for checks on what they did.</summary>
    public string Logs(string pattern)
    {
        if (!Directory.Exists(DataRoot.LogsDir))
            return "";
        return string.Concat(Directory.GetFiles(DataRoot.LogsDir, pattern).Select(path =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }));
    }

    /// <summary>Quits the bridge as the tray's Quit does (it shuts its worker down); killed after a minute.</summary>
    /// <returns>Its exit code, or null when it had to be killed.</returns>
    public async Task<int?> StopAsync()
    {
        if (_process.HasExited)
            return _process.ExitCode;
        _process.StandardInput.Close();
        try
        {
            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            return _process.ExitCode;
        }
        catch (TimeoutException)
        {
            _process.Kill(entireProcessTree: true);
            return null;
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_mcp is not null)
            await _mcp.DisposeAsync().ConfigureAwait(false);
        if (_pipe is not null)
            await _pipe.DisposeAsync().ConfigureAwait(false);
        await StopAsync().ConfigureAwait(false);
        _process.Dispose();
    }

    private async Task ConnectAsync()
    {
        var name = Endpoints.AgentPipeName(CurrentUser.Sid(), Instance);
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (_process.HasExited)
                throw new InvalidOperationException($"The bridge exited with code {_process.ExitCode} before opening its pipe (see {DataRoot.LogsDir}).");
            var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.ConnectAsync(1000).ConfigureAwait(false);
                _pipe = pipe;
                break;
            }
            catch (TimeoutException) when (clock.Elapsed < StartTimeout)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
            }
        }
        await HelloLine.WriteAsync(_pipe, new AgentHello(ClientRole.Agent, HelloLine.ProtocolVersion, "0.1.0", Guid.NewGuid().ToString(), CallerPlatform.Windows), CancellationToken.None).ConfigureAwait(false);
        var reply = await HelloLine.ReadReplyAsync(_pipe, CancellationToken.None).ConfigureAwait(false);
        if (!reply.Ok)
            throw new InvalidOperationException("The bridge refused the session: " + reply.Reason);
        _mcp = await McpClient.CreateAsync(new StreamClientTransport(_pipe, _pipe)).ConfigureAwait(false);
    }
}
