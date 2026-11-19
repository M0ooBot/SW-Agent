using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Processes;

namespace SwAgent.Smoke;

/// <summary>
/// The real bridge (<c>SwAgent.Bridge.exe</c>, Debug, built next to Smoke, its worker in <c>worker\</c>)
/// for Smoke's own SolidWorks: <c>--instance</c> (its own mutex, pipe and data root) and
/// <c>--test-headless</c> (no tray icon; closing its standard input is Quit, so it never outlives Smoke), with
/// what limits its workers to Smoke's own SolidWorks (<c>--sw-pid</c>, or the Debug allow list, SPEC/02 §2). Phase
/// A's check talks to it over one MCP session on its pipe, as the shim makes (<see cref="StartAsync"/>); Phase B's
/// cases through the real shim (<see cref="OpenShimAsync"/>) and the Debug pipe commands (<see cref="CommandAsync"/>).
/// It runs in a kill-on-close job of Smoke's, so a Smoke that dies takes it (and its workers) along.
/// </summary>
internal sealed partial class SmokeBridge : IAsyncDisposable
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    private static readonly Lazy<KillOnCloseJob> Job = new(() => new KillOnCloseJob());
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

    /// <summary>The bridge's process id.</summary>
    public int Pid => _process.Id;

    /// <summary>Whether the bridge process has ended.</summary>
    public bool HasExited => _process.HasExited;

    /// <summary>Starts the bridge and opens a session.</summary>
    /// <param name="swPid">Smoke's own SolidWorks.</param>
    /// <param name="instance">The instance name.</param>
    /// <returns>The bridge with its session.</returns>
    public static async Task<SmokeBridge> StartAsync(int swPid, string instance)
    {
        var bridge = Launch(instance, ["--sw-pid", swPid.ToString(CultureInfo.InvariantCulture)]);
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

    /// <summary>
    /// Starts the bridge with <c>--instance &lt;instance&gt; --test-headless</c> and the case's own switches, and waits until
    /// its agent pipe is there (looked for with <c>WaitNamedPipe</c>, never opened, so no session is counted).
    /// </summary>
    /// <param name="instance">The instance name.</param>
    /// <param name="arguments">The case's switches: what limits its workers (<c>--sw-pid</c>, <c>--test-allow</c>, <c>--test-allow-none</c>) and the test switches it needs.</param>
    /// <returns>The bridge, without a session.</returns>
    public static async Task<SmokeBridge> LaunchAsync(string instance, IReadOnlyList<string> arguments)
    {
        var bridge = Launch(instance, arguments);
        try
        {
            var name = Endpoints.AgentPipeName(CurrentUser.Sid(), instance);
            var clock = Stopwatch.StartNew();
            while (!PipePresent(name))
            {
                if (bridge._process.HasExited)
                    throw new InvalidOperationException($"The bridge exited with code {bridge._process.ExitCode} before opening its pipe (see {bridge.DataRoot.LogsDir}).");
                if (clock.Elapsed > StartTimeout)
                    throw new TimeoutException($"The bridge did not open its pipe within {StartTimeout.TotalSeconds:0} s.");
                await Task.Delay(100).ConfigureAwait(false);
            }
            return bridge;
        }
        catch
        {
            await bridge.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Opens an agent session to this bridge through the real shim.</summary>
    /// <returns>The session; dispose it.</returns>
    public Task<SmokeShim> OpenShimAsync() => SmokeShim.StartAsync(Instance);

    /// <summary>
    /// Sends one Debug pipe command (SPEC/02 §16, <c>--test-commands</c>): a hello with role <c>test</c>, the command
    /// line, and the bridge's one answer line, which comes when the command's action has finished.
    /// </summary>
    /// <param name="line">The command, such as <c>restart-worker</c> or <c>allow &lt;pid&gt;@&lt;start&gt;</c>.</param>
    /// <returns>Null when it worked; else the bridge's error.</returns>
    public async Task<string?> CommandAsync(string line)
    {
        await using var pipe = new NamedPipeClientStream(".", Endpoints.AgentPipeName(CurrentUser.Sid(), Instance), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        await pipe.ConnectAsync(10_000, limit.Token).ConfigureAwait(false);
        await HelloLine.WriteAsync(pipe, new AgentHello(ClientRole.Test, HelloLine.ProtocolVersion, "smoke", Guid.NewGuid().ToString()), limit.Token).ConfigureAwait(false);
        var reply = await HelloLine.ReadReplyAsync(pipe, limit.Token).ConfigureAwait(false);
        if (!reply.Ok)
            return "the bridge refused the test connection: " + reply.Reason;
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), limit.Token).ConfigureAwait(false);
        await pipe.FlushAsync(limit.Token).ConfigureAwait(false);
        using var reader = new StreamReader(pipe, Encoding.UTF8);
        var answer = await reader.ReadLineAsync(limit.Token).ConfigureAwait(false) ?? "";
        var json = JsonNode.Parse(answer.Length == 0 ? "{}" : answer)?.AsObject();
        return json?["ok"]?.GetValue<bool>() == true ? null : json?["error"]?.GetValue<string>() ?? $"no answer ('{answer}')";
    }

    /// <summary>The bridge's worker processes now, with the slot each serves (from its <c>--slot</c>).</summary>
    /// <returns>Process id and slot.</returns>
    public IReadOnlyList<(int Pid, string Slot)> WorkerSlots()
    {
        using var search = new ManagementObjectSearcher(
            $"SELECT ProcessId, CommandLine FROM Win32_Process WHERE ParentProcessId = {_process.Id} AND Name = 'SwAgent.Host.exe'");
        using var found = search.Get();
        return [.. found.Cast<ManagementObject>().Select(p =>
        {
            using (p)
            {
                var line = p["CommandLine"] as string ?? "";
                var at = line.IndexOf("--slot ", StringComparison.Ordinal);
                var slot = at < 0 ? "?" : line[(at + 7)..].Split(' ', 2)[0].Trim('"');
                return ((int)(uint)p["ProcessId"], slot);
            }
        })];
    }

    /// <summary>Kills the bridge process only (its kill-on-close job ends its workers), as a crash would end it.</summary>
    /// <returns>A task that ends when it has exited.</returns>
    public async Task KillAsync()
    {
        if (_process.HasExited)
            return;
        _process.Kill(entireProcessTree: false);
        await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
    }

    private static SmokeBridge Launch(string instance, IReadOnlyList<string> arguments)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "SwAgent.Bridge.exe");
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true };
        foreach (var arg in (string[])["--instance", instance, "--test-headless", .. arguments])
            info.ArgumentList.Add(arg);
        var process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {exe}.");
        try
        {
            Job.Value.Assign(process);
        }
        catch
        {
            process.Kill(entireProcessTree: true);
            process.Dispose();
            throw;
        }
        return new SmokeBridge(instance, process);
    }

    // SPEC/02 §10.3's check: WaitNamedPipe answers ERROR_FILE_NOT_FOUND for an absent pipe, success or ERROR_SEM_TIMEOUT for one there.
    private static bool PipePresent(string name)
    {
        if (WaitNamedPipe(@"\\.\pipe\" + name, 1))
            return true;
        return Marshal.GetLastPInvokeError() == ErrorSemTimeout;
    }

    private const int ErrorSemTimeout = 121;

    [LibraryImport("kernel32.dll", EntryPoint = "WaitNamedPipeW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WaitNamedPipe(string name, uint timeoutMs);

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
            if (status["state"]?.GetValue<string>() == "ready" && status["connection"]?.GetValue<string>() == "attached")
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
