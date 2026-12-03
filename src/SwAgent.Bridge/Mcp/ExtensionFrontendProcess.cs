using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SwAgent.Core.Errors;
using SwAgent.Core.Processes;
using SwAgent.Win32.Processes;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Mcp;

internal sealed partial class ExtensionFrontendProcess : IAsyncDisposable
{
    internal const string PipeVariable = "SW_AGENT_PIPE";
    internal const string TokenVariable = "SW_AGENT_SERVICE_TOKEN";
    internal const string DataVariable = "SW_AGENT_EXTENSION_DATA";
    private const int StderrLimit = 256 * 1024;

    private readonly KillOnCloseJob _job;
    private readonly Process _process;
    private readonly AnonymousPipeServerStream _input;
    private readonly AnonymousPipeServerStream _output;
    private readonly AnonymousPipeServerStream _error;
    private readonly Task _stderr;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _pingGate = new(1);
    private int _activeRequests;
    private McpClient? _client;

    internal ExtensionFrontendProcess(string[] command, string folder, string pipe, string token, string data,
        string logFolder, string id, TimeProvider time, IBridgeLog log)
    {
        var start = new ProcessStartInfo(Path.Combine(folder, command[0]));
        start.Environment[PipeVariable] = pipe;
        start.Environment[TokenVariable] = token;
        start.Environment[DataVariable] = data;
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(logFolder);
        _time = time;
        AnonymousPipeServerStream? input = null, output = null, error = null;
        KillOnCloseJob? job = null;
        Process? process = null;
        try
        {
            _input = input = new(PipeDirection.Out, HandleInheritability.Inheritable);
            _output = output = new(PipeDirection.In, HandleInheritability.Inheritable);
            _error = error = new(PipeDirection.In, HandleInheritability.Inheritable);
            _job = job = new KillOnCloseJob(dieOnUnhandledException: true);
            using var suspended = _job.UseLaunchHandle(handle => SuspendedDesktopProcess.CreateRedirected(start.FileName,
                BridgeOptions.ProcessCommandLine([start.FileName, .. command.Skip(1)]), folder, handle,
                start.Environment, _input, _output, _error));
            _input.DisposeLocalCopyOfClientHandle();
            _output.DisposeLocalCopyOfClientHandle();
            _error.DisposeLocalCopyOfClientHandle();
            suspended.Resume();
            _process = process = suspended.Process;
            Exited = _process.WaitForExitAsync();
            _stderr = Task.Run(() => WriteStderrAsync(logFolder, id, log));
        }
        catch
        {
            job?.Dispose();
            process?.Dispose();
            input?.Dispose();
            output?.Dispose();
            error?.Dispose();
            throw;
        }
    }

    internal Task Exited { get; }
    internal bool TransportStopped => Exited.IsCompleted || Client.Completion.IsCompleted;
    internal McpClient Client => _client ?? throw new InvalidOperationException("The front end has not initialized.");

    internal async Task InitializeAsync(ToolInfo[] tools, TimeSpan startup, IBridgeLog log,
        string id, CancellationToken cancellationToken)
    {
        _client = await McpClient.CreateAsync(new StreamClientTransport(_input, _output), new McpClientOptions
        {
            ClientInfo = new Implementation { Name = "SW-Agent", Version = "1" },
            ProtocolVersion = "2025-11-25",
            InitializationTimeout = startup,
            TimeProvider = _time,
        }, cancellationToken: cancellationToken).ConfigureAwait(false);

        var reviewed = tools.ToDictionary(tool => tool.Name, tool => tool.Definition, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var response = await Client.SendRequestAsync(new JsonRpcRequest
            {
                Method = "tools/list",
                Params = cursor is null ? null : new JsonObject { ["cursor"] = cursor },
            }, cancellationToken).ConfigureAwait(false);
            if (response.Result?["tools"] is not JsonArray live)
                throw Invalid("The front end returned an invalid tools/list answer.");
            foreach (var entry in live)
            {
                var name = (entry as JsonObject)?["name"] as JsonValue;
                if (name?.TryGetValue<string>(out var value) != true || value is null ||
                    !reviewed.TryGetValue(value, out var expected) || !seen.Add(value))
                    throw Invalid("The front end returned an unexpected, unnamed or repeated tool.");
                if (!JsonElement.DeepEquals(JsonSerializer.SerializeToElement(entry), expected))
                    throw Invalid($"The description, schema, annotations or metadata for '{value}' differ from tools.json.");
            }
            var nextCursor = response.Result["nextCursor"];
            cursor = null;
            if (nextCursor is not null && (nextCursor is not JsonValue valueNode || !valueNode.TryGetValue(out cursor)))
                throw Invalid("The front end returned an invalid tools/list cursor.");
            if (cursor is not null && (cursors.Count >= 32 || !cursors.Add(cursor)))
                throw Invalid("The front end returned an invalid tools/list cursor.");
        }
        while (cursor is not null);
        if (seen.Count != reviewed.Count)
            throw Invalid($"The live tool list is missing '{reviewed.Keys.First(name => !seen.Contains(name))}'.");
        return;

        ExtensionUnavailableException Invalid(string difference)
        {
            log.Event("extension.toolsMismatch", $"{id}: {difference}");
            return new(ErrorCode.ExtensionInvalid, difference);
        }
    }

    internal async Task<CallToolResult> CallToolAsync(string name, Dictionary<string, object?> arguments,
        IProgress<ProgressNotificationValue> progress, RequestOptions options, CancellationToken cancellationToken)
    {
        await _pingGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _activeRequests);
        _pingGate.Release();
        try
        {
            var rpc = Client.CallToolAsync(name, arguments, progress, options, cancellationToken);
            return await rpc.AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _activeRequests);
        }
    }

    internal async Task CheckHealthAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15), _time);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            // A serial front end cannot answer a ping until its current tool call replies.
            // Hold admission through the ping so a new tool call cannot race ahead of it.
            await _pingGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _activeRequests) != 0)
                    continue;
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5), _time);
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
                await Client.PingAsync((RequestOptions?)null, stop.Token).AsTask().WaitAsync(stop.Token).ConfigureAwait(false);
            }
            catch (McpProtocolException) when (!cancellationToken.IsCancellationRequested && !TransportStopped)
            {
                // A JSON-RPC response establishes that the peer is alive, even when it refuses a ping.
            }
            finally
            {
                _pingGate.Release();
            }
        }
    }

    private async Task WriteStderrAsync(string logFolder, string id, IBridgeLog log)
    {
        var logDate = DateOnly.FromDateTime(_time.GetLocalNow().DateTime);
        PruneStderr(logFolder, id, log, logDate);
        try
        {
            // Never buffer an unbounded line. Drop lines larger than this fixed buffer, including their prefix.
            using var reader = new StreamReader(_error, Encoding.UTF8, leaveOpen: true);
            var buffer = new char[4096];
            var line = new StringBuilder(buffer.Length);
            var oversized = false;
            for (var count = await reader.ReadAsync(buffer).ConfigureAwait(false); count != 0;
                count = await reader.ReadAsync(buffer).ConfigureAwait(false))
            {
                for (var offset = 0; offset < count; offset++)
                {
                    if (buffer[offset] == '\n')
                    {
                        if (!oversized)
                            Append(line);
                        line.Clear();
                        oversized = false;
                    }
                    else if (line.Length < buffer.Length)
                        line.Append(buffer[offset]);
                    else
                        oversized = true;
                }
            }
            if (!oversized && line.Length > 0)
                Append(line);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            log.Event("extension.stderrUnavailable", $"{id}: {error.GetType().Name}");
        }

        void Append(StringBuilder line)
        {
            var date = DateOnly.FromDateTime(_time.GetLocalNow().DateTime);
            if (date != logDate)
            {
                logDate = date;
                PruneStderr(logFolder, id, log, logDate);
            }
            var path = Path.Combine(logFolder, $"{id}-{logDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.log");
            using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            var bytes = Encoding.UTF8.GetBytes(SecretPattern().Replace(line.ToString(), "[redacted]") + "\n");
            if (file.Length + bytes.Length <= StderrLimit)
                file.Write(bytes);
        }
    }

    private static void PruneStderr(string folder, string id, IBridgeLog log, DateOnly logDate)
    {
        var cutoff = logDate.AddDays(-14);
        try
        {
            foreach (var path in Directory.EnumerateFiles(folder, id + "-*.log"))
            {
                var name = Path.GetFileNameWithoutExtension(path).AsSpan(id.Length + 1);
                if (DateOnly.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) &&
                    date < cutoff)
                    File.Delete(path);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log.Event("extension.stderrPruneFailed", $"{id}: {error.GetType().Name}");
        }
    }

    internal void Stop() => _job.Dispose();

    public async ValueTask DisposeAsync()
    {
        Stop();
        try
        {
            // A concurrently launched process can retain a copy of a pipe handle even after
            // the front end exits. Bound teardown and close our streams on timeout.
            await Task.Run(DrainAsync).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        finally
        {
            _input.Dispose();
            _output.Dispose();
            _error.Dispose();
            _process.Dispose();
        }
    }

    private async Task DrainAsync()
    {
        await Exited.ConfigureAwait(false);
        if (_client is not null)
            await _client.DisposeAsync().ConfigureAwait(false);
        await _stderr.ConfigureAwait(false);
    }

    [GeneratedRegex("[0-9A-Fa-f]{64}", RegexOptions.CultureInvariant)]
    private static partial Regex SecretPattern();
}
