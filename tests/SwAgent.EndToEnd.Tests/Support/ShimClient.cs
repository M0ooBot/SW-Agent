using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace SwAgent.EndToEnd.Tests.Support;

/// <summary>
/// The real Debug shim (<c>SwAgent.Shim.exe</c>, copied next to the tests) started as a process with a test instance,
/// driven over stdio as an MCP client drives it. Every line it writes is collected, so a test can wait for the
/// answer to one request and still see the notifications that came meanwhile.
/// </summary>
internal sealed class ShimClient : IAsyncDisposable
{
    private readonly Process _process;
    private readonly List<JsonObject> _seen = [];
    private TaskCompletionSource _more = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _ended;
    private readonly StringBuilder _stderr = new();
    private Task _reader = Task.CompletedTask;
    private int _nextId = 100;

    private ShimClient(Process process)
    {
        _process = process;
    }

    /// <summary>What the shim wrote to stderr so far.</summary>
    public string Stderr
    {
        get
        {
            lock (_stderr)
                return _stderr.ToString();
        }
    }

    /// <summary>The session id the shim logged at start.</summary>
    public string SessionId
    {
        get
        {
            var match = System.Text.RegularExpressions.Regex.Match(Stderr, "session ([0-9a-f-]{36})");
            Assert.True(match.Success, "The shim logged no session id. Its stderr: " + Stderr);
            return match.Groups[1].Value;
        }
    }

    /// <summary>The notifications received so far, by method.</summary>
    public IReadOnlyList<string> Notifications
    {
        get
        {
            lock (_seen)
                return [.. _seen.Where(l => l["id"] is null && l["method"] is not null).Select(l => l["method"]!.GetValue<string>())];
        }
    }

    /// <summary>Starts the shim for a test instance.</summary>
    public static ShimClient Start(string instance)
    {
        // SWAGENT_E2E_SHIM runs the same tests against another shim build, such as a Debug Native AOT publish.
        var exe = Environment.GetEnvironmentVariable("SWAGENT_E2E_SHIM") is { Length: > 0 } other ? other : Path.Combine(AppContext.BaseDirectory, "SwAgent.Shim.exe");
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
        var process = new Process { StartInfo = start };
        var client = new ShimClient(process);
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
                return;
            lock (client._stderr)
                client._stderr.AppendLine(e.Data);
        };
        process.Start();
        process.BeginErrorReadLine();
        client._reader = Task.Run(client.ReadAsync);
        TestJob.Assign(process);
        return client;
    }

    /// <summary>Sends initialize and notifications/initialized; returns the initialize result.</summary>
    public async Task<JsonObject> InitializeAsync()
    {
        var result = await RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "e2e", ["version"] = "1" },
        }, TimeSpan.FromSeconds(5));
        await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });
        return result["result"]!.AsObject();
    }

    /// <summary>Calls a tool; returns the parsed result text and whether the call was marked as an error.</summary>
    public async Task<(JsonObject Result, bool IsError)> CallAsync(string tool, JsonObject? arguments = null, TimeSpan? timeout = null)
    {
        var answer = await RequestAsync("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments ?? new JsonObject() }, timeout ?? TimeSpan.FromSeconds(60));
        var result = answer["result"] ?? throw new InvalidOperationException("tools/call failed: " + answer.ToJsonString());
        var text = result["content"]![0]!["text"]!.GetValue<string>();
        return (JsonNode.Parse(text)!.AsObject(), result["isError"]?.GetValue<bool>() == true);
    }

    /// <summary>Starts a tool call and returns at once; await the task for its answer.</summary>
    public Task<JsonObject> StartCallAsync(string tool, JsonObject? arguments, TimeSpan timeout) =>
        RequestAsync("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments ?? new JsonObject() }, timeout);

    /// <summary>Sends a request and waits for its answer.</summary>
    public async Task<JsonObject> RequestAsync(string method, JsonNode? parameters, TimeSpan timeout)
    {
        var id = Interlocked.Increment(ref _nextId);
        var request = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (parameters is not null)
            request["params"] = parameters;
        await SendAsync(request);
        return await WaitForAsync(l => l["id"] is JsonValue v && v.TryGetValue<int>(out var got) && got == id, timeout, $"the answer to {method} ({id})");
    }

    /// <summary>Waits for a line (seen before or still to come) that matches.</summary>
    public async Task<JsonObject> WaitForAsync(Func<JsonObject, bool> match, TimeSpan timeout, string what)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            Task more;
            lock (_seen)
            {
                if (_seen.FirstOrDefault(match) is { } seen)
                    return seen;
                if (_ended)
                    throw new EndOfStreamException($"The shim closed stdout before {what}. Its stderr:\n{Stderr}");
                more = _more.Task;
            }
            var left = timeout - clock.Elapsed;
            if (left <= TimeSpan.Zero)
                throw new TimeoutException($"No {what} within {timeout.TotalSeconds:0} s. The shim's stderr:\n{Stderr}");
            await Task.WhenAny(more, Task.Delay(left, TestContext.Current.CancellationToken));
        }
    }

    /// <summary>Closes stdin and waits for the shim to exit; returns its exit code.</summary>
    public async Task<int> CloseAsync()
    {
        _process.StandardInput.Close();
        await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return _process.ExitCode;
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
        {
            try
            {
                await CloseAsync();
            }
            catch (TimeoutException)
            {
                _process.Kill();
            }
        }
        await _reader.ConfigureAwait(false);
        _process.Dispose();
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

    private async Task SendAsync(JsonObject message)
    {
        await _process.StandardInput.WriteAsync(message.ToJsonString() + "\n");
        await _process.StandardInput.FlushAsync();
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync() is { } text)
            {
                var line = JsonNode.Parse(text)!.AsObject();
                Pulse(() => _seen.Add(line));
            }
        }
        finally
        {
            Pulse(() => _ended = true);
        }
    }
}
