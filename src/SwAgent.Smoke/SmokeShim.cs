using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using SwAgent.Core.Processes;

namespace SwAgent.Smoke;

/// <summary>
/// The real Debug shim (<c>SwAgent.Shim.exe</c>, built next to Smoke) for a test instance, driven over stdio as an
/// MCP client drives it (SPEC/02 §16: Smoke's Phase B cases run through the real bridge and the real shim). Every
/// line it writes is kept, so a call's answer can be waited for while the notifications that came meanwhile stay
/// readable. Closing its standard input ends it.
/// </summary>
internal sealed class SmokeShim : IAsyncDisposable
{
    private static readonly Lazy<KillOnCloseJob> Job = new(() => new KillOnCloseJob());
    private readonly Process _process;
    private readonly List<JsonObject> _seen = [];
    private readonly StringBuilder _stderr = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private TaskCompletionSource _more = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _ended;
    private Task _reader = Task.CompletedTask;
    private int _nextId = 100;

    private SmokeShim(Process process)
    {
        _process = process;
    }

    /// <summary>What the shim wrote to stderr so far (its own log lines).</summary>
    public string Stderr
    {
        get
        {
            lock (_stderr)
                return _stderr.ToString();
        }
    }

    /// <summary>Starts the shim for a test instance and initializes the MCP session (the shim answers that itself, SPEC/02 §10.2).</summary>
    /// <param name="instance">The test instance.</param>
    /// <param name="distro">The WSL caller's distro with the standard automount, or null for Windows.</param>
    /// <returns>The session.</returns>
    public static async Task<SmokeShim> StartAsync(string instance, string? distro = null)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "SwAgent.Shim.exe");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            ArgumentList = { "--caller", "windows", "--instance", instance },
        };
        if (distro is not null)
        {
            start.ArgumentList.Clear();
            foreach (var arg in new[] { "--caller", "wsl", "--distro", distro, "--automount", "/mnt/", "--instance", instance })
                start.ArgumentList.Add(arg);
        }
        var process = new Process { StartInfo = start };
        var shim = new SmokeShim(process);
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
                return;
            lock (shim._stderr)
                shim._stderr.AppendLine(e.Data);
        };
        if (!process.Start())
            throw new InvalidOperationException($"Could not start {exe}.");
        try
        {
            Job.Value.Assign(process); // never outlives Smoke
            process.BeginErrorReadLine();
            shim._reader = Task.Run(shim.ReadAsync);
            var answer = await shim.RequestAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "SwAgent.Smoke", ["version"] = "1" },
            }, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            if (answer["result"] is null)
                throw new InvalidOperationException("The shim refused initialize: " + answer.ToJsonString());
            await shim.SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }).ConfigureAwait(false);
            return shim;
        }
        catch
        {
            await shim.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Calls a tool and waits for its answer: the parsed result text and whether it was marked as an error.</summary>
    /// <param name="tool">The tool.</param>
    /// <param name="arguments">Its arguments (an anonymous object or a JSON object), or null.</param>
    /// <param name="timeout">How long to wait; two minutes by default.</param>
    /// <returns>The result.</returns>
    public async Task<(JsonObject Result, bool IsError)> CallAsync(string tool, object? arguments = null, TimeSpan? timeout = null) =>
        Parse(await StartCall(tool, arguments, timeout ?? TimeSpan.FromMinutes(2)).ConfigureAwait(false));

    /// <summary>Starts a tool call and returns at once; the task ends with the answer.</summary>
    /// <param name="tool">The tool.</param>
    /// <param name="arguments">Its arguments, or null.</param>
    /// <param name="timeout">How long to wait for the answer.</param>
    /// <returns>The answer, parsed.</returns>
    public Task<(JsonObject Result, bool IsError)> StartCallAsync(string tool, object? arguments, TimeSpan timeout) =>
        StartCall(tool, arguments, timeout).ContinueWith(t => Parse(t.GetAwaiter().GetResult()), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    /// <summary>
    /// Calls a tool and, when the answer is <c>pending</c> (a call still running after the 20 s inline window), polls
    /// <c>sw_change</c> until the job ends.
    /// </summary>
    /// <param name="tool">The tool.</param>
    /// <param name="arguments">Its arguments.</param>
    /// <param name="timeout">How long the whole call may take.</param>
    /// <returns>The final result.</returns>
    public async Task<(JsonObject Result, bool IsError)> CallToEndAsync(string tool, object? arguments, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        var (result, isError) = await CallAsync(tool, arguments, timeout).ConfigureAwait(false);
        while (result["pending"]?.GetValue<bool>() == true && result["id"]?.GetValue<string>() is { } id)
        {
            var left = timeout - clock.Elapsed;
            if (left <= TimeSpan.Zero)
                throw new TimeoutException($"{tool} was still pending after {timeout.TotalSeconds:0} s: {result.ToJsonString()}");
            (result, isError) = await CallAsync("sw_change", new { id, waitSeconds = 45 }, left + TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        }
        return (result, isError);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.StandardInput.Close();
                try
                {
                    await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    _process.Kill();
                }
            }
        }
        catch (InvalidOperationException)
        {
            // it never started
        }
        await _reader.ConfigureAwait(false);
        _process.Dispose();
        _send.Dispose();
    }

    private static (JsonObject Result, bool IsError) Parse(JsonObject answer)
    {
        var result = answer["result"] ?? throw new InvalidOperationException("tools/call failed: " + answer.ToJsonString());
        var text = result["content"]?[0]?["text"]?.GetValue<string>() ?? throw new InvalidOperationException("tools/call answered no text: " + answer.ToJsonString());
        return (JsonNode.Parse(text)!.AsObject(), result["isError"]?.GetValue<bool>() == true);
    }

    private Task<JsonObject> StartCall(string tool, object? arguments, TimeSpan timeout)
    {
        var args = arguments switch
        {
            null => new JsonObject(),
            JsonObject json => json,
            _ => System.Text.Json.JsonSerializer.SerializeToNode(arguments)!.AsObject(),
        };
        return RequestAsync("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = args }, timeout);
    }

    private async Task<JsonObject> RequestAsync(string method, JsonNode parameters, TimeSpan timeout)
    {
        var id = Interlocked.Increment(ref _nextId);
        await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }).ConfigureAwait(false);
        return await WaitForAsync(l => l["id"] is JsonValue v && v.TryGetValue<int>(out var got) && got == id && l["method"] is null, timeout, $"the answer to {method} ({id})").ConfigureAwait(false);
    }

    private async Task<JsonObject> WaitForAsync(Func<JsonObject, bool> match, TimeSpan timeout, string what)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            Task more;
            lock (_seen)
            {
                if (_seen.FirstOrDefault(match) is { } seen)
                {
                    _seen.Remove(seen);
                    return seen;
                }
                if (_ended)
                    throw new EndOfStreamException($"The shim closed its output before {what}. Its stderr:\n{Stderr}");
                more = _more.Task;
            }
            var left = timeout - clock.Elapsed;
            if (left <= TimeSpan.Zero)
                throw new TimeoutException($"No {what} within {timeout.TotalSeconds:0} s.");
            await Task.WhenAny(more, Task.Delay(left)).ConfigureAwait(false);
        }
    }

    private async Task SendAsync(JsonObject message)
    {
        await _send.WaitAsync().ConfigureAwait(false);
        try
        {
            await _process.StandardInput.WriteAsync(message.ToJsonString() + "\n").ConfigureAwait(false);
            await _process.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _send.Release();
        }
    }

    private void Pulse(Action change)
    {
        TaskCompletionSource pulsed;
        lock (_seen)
        {
            change();
            pulsed = _more;
            _more = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        pulsed.TrySetResult();
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } text)
            {
                if (text.Length == 0)
                    continue;
                JsonObject line;
                try
                {
                    line = JsonNode.Parse(text)!.AsObject();
                }
                catch (System.Text.Json.JsonException)
                {
                    continue; // never expected: the shim writes JSON-RPC lines only
                }
                if (line["id"] is null)
                    continue; // a notification (list_changed, progress): nothing waits for one
                Pulse(() => _seen.Add(line));
            }
        }
        finally
        {
            Pulse(() => _ended = true);
        }
    }
}
