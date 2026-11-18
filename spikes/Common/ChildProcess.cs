using System.Diagnostics;
using System.Text.Json.Nodes;

namespace SwAgent.Spikes;

/// <summary>A command the child reported as failed (<c>cmd.failed</c>).</summary>
public sealed class ChildCommandException(string message, JsonObject line) : Exception(message)
{
    public JsonObject Line { get; } = line;
}

/// <summary>
/// A second spike executable run as the "worker" (SPEC/00 "Harness"), so a spike can kill it at a chosen moment.
/// Workers live in a kill-on-close job (<see cref="WorkerJob"/>), so they die with the parent.
/// The protocol is one JSON object per line: commands to the child's stdin (<c>{"cmd": "...", "id": n, ...}</c>),
/// events from its stdout. Every command ends with <c>cmd.done</c> or <c>cmd.failed</c> carrying its id (see
/// <see cref="ChildProtocol"/>). Every event is forwarded to the parent's log with the time it was received.
/// </summary>
public sealed class ChildProcess : IDisposable
{
    private readonly Process _process;
    private readonly JsonLog _log;
    private readonly List<JsonObject> _events = [];
    private readonly object _gate = new();
    private readonly Task _stdout;
    private readonly Task _stderr;
    private TaskCompletionSource _changed = NewSignal();
    private int _nextId;
    private bool _ended;

    private ChildProcess(Process process, JsonLog log, string name)
    {
        _process = process;
        _log = log;
        Name = name;
        _stdout = Task.Run(ReadStdout);
        _stderr = Task.Run(ReadStderr);
    }

    public string Name { get; }

    public int Pid => _process.Id;

    public bool HasExited => _process.HasExited;

    /// <summary>When <see cref="Kill"/> was called (UTC), if it was.</summary>
    public DateTime? KilledAtUtc { get; private set; }

    public static ChildProcess Start(string exePath, IEnumerable<string> args, JsonLog log, string name)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(log);
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = ChildProtocol.Utf8,
            StandardOutputEncoding = ChildProtocol.Utf8,
            StandardErrorEncoding = ChildProtocol.Utf8,
            WorkingDirectory = Path.GetDirectoryName(exePath)!,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        var process = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {exePath}.");
        try
        {
            // Right after start: the child first parses its arguments, starts its STA and checks the owned-instance
            // record, so it is in the job long before it can be inside a SolidWorks call.
            WorkerJob.Assign(process);
        }
        catch
        {
            process.Kill(entireProcessTree: true);
            process.Dispose();
            throw;
        }
        process.StandardInput.AutoFlush = true;
        log.Event("child.started", new { name, pid = process.Id, exe = exePath, args = psi.ArgumentList.ToArray() });
        return new ChildProcess(process, log, name);
    }

    /// <summary>Sends a command and waits for its <c>cmd.done</c>; throws on <c>cmd.failed</c>, on exit, on timeout.</summary>
    public async Task<JsonObject> Request(string cmd, object? args, TimeSpan timeout, CancellationToken ct = default)
    {
        int id = Send(cmd, args);
        return await WaitFor(e => IdOf(e) == id && Ev(e) is "cmd.done" or "cmd.failed", timeout, failOn: true, ct).ConfigureAwait(false);
    }

    /// <summary>Sends a command without waiting; returns its id.</summary>
    public int Send(string cmd, object? args = null)
    {
        int id = Interlocked.Increment(ref _nextId);
        var line = args is null ? new JsonObject() : (JsonLog.ToNode(args) as JsonObject ?? new JsonObject());
        line["cmd"] = cmd;
        line["id"] = id;
        _log.Event("child.send", new { child = Name, pid = Pid, line = line.DeepClone() });
        _process.StandardInput.WriteLine(line.ToJsonString());
        return id;
    }

    /// <summary>
    /// Waits for the first event (received at any time, earlier ones included) that <paramref name="match"/> accepts.
    /// With <paramref name="failOn"/>, a matching <c>cmd.failed</c> throws.
    /// </summary>
    public async Task<JsonObject> WaitFor(Func<JsonObject, bool> match, TimeSpan timeout, bool failOn = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(match);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        int seen = 0;
        while (true)
        {
            Task signal;
            lock (_gate)
            {
                for (; seen < _events.Count; seen++)
                {
                    var e = _events[seen];
                    if (!match(e)) continue;
                    if (failOn && Ev(e) == "cmd.failed")
                        throw new ChildCommandException($"{Name}: {e["cmd"]} failed: {e["error"]}", e);
                    return e;
                }
                if (_ended) throw new InvalidOperationException($"{Name} (PID {Pid}) ended before the awaited event.");
                signal = _changed.Task;
            }
            try { await signal.WaitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"{Name} (PID {Pid}): no awaited event within {timeout.TotalSeconds:0.#} s.");
            }
        }
    }

    /// <summary>Every event so far.</summary>
    public IReadOnlyList<JsonObject> Events()
    {
        lock (_gate) return _events.ToList();
    }

    /// <summary>Kills the child and everything it started (<c>Process.Kill(entireProcessTree: true)</c>), now.</summary>
    public DateTime Kill()
    {
        var at = DateTime.UtcNow;
        KilledAtUtc = at;
        try { _process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { /* already exited */ }
        _log.Event("child.killed", new { child = Name, pid = Pid, at = at.ToString("O", System.Globalization.CultureInfo.InvariantCulture) });
        return at;
    }

    /// <summary>Waits for the process to exit and its output to be read to the end.</summary>
    public async Task<bool> WaitForExit(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            await Task.WhenAll(_stdout, _stderr).WaitAsync(cts.Token).ConfigureAwait(false);
            _log.Event("child.exited", new { child = Name, pid = Pid, exitCode = _process.ExitCode });
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public static int? IdOf(JsonObject e) => e["id"] is JsonValue v && v.TryGetValue(out int id) ? id : null;

    public static string? Ev(JsonObject e) => e["ev"]?.GetValue<string>();

    private async Task ReadStdout()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } text)
            {
                string rx = JsonLog.Now();
                var line = JsonLog.TryParse(text) ?? new JsonObject { ["t"] = rx, ["src"] = Name, ["ev"] = "stdout.text", ["text"] = text };
                _log.Forward((JsonObject)line.DeepClone(), rx);
                line["rx"] = rx;
                Add(line);
            }
        }
        finally
        {
            lock (_gate)
            {
                _ended = true;
                Signal();
            }
        }
    }

    private async Task ReadStderr()
    {
        while (await _process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } text)
            _log.Event("child.stderr", new { child = Name, pid = Pid, text });
    }

    private void Add(JsonObject line)
    {
        lock (_gate)
        {
            _events.Add(line);
            Signal();
        }
    }

    private void Signal()
    {
        var old = _changed;
        _changed = NewSignal();
        old.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Dispose()
    {
        if (!_process.HasExited) Kill();
        _process.Dispose();
    }
}
