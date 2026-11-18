using System.Diagnostics;
using System.Globalization;

namespace SwAgent.Host.Query.Server;

/// <summary>
/// The worker's side of the compile server (<see cref="CompileServer"/>): starts
/// <c>SwAgent.Host.exe --compile-server</c> in a <see cref="JobObject"/> (killed with the worker,
/// committed memory capped at <see cref="QueryLimits.ServerMemoryLimitBytes"/>, its GC heap held to
/// three quarters of that so running out is an <see cref="OutOfMemoryException"/> it can report),
/// sends one request at a time and waits at most <see cref="QueryLimits.ServerWallClockLimit"/>.
/// A server that runs past it, dies, or reports it is exhausted is killed, and the next request
/// starts a fresh one: the request gets <see cref="CompileResponse.Exhausted"/> with the reason,
/// and the SolidWorks worker is never touched. Thread-safe: requests are served one at a time.
/// </summary>
internal sealed class CompileServerClient : IDisposable
{
    private readonly string _executable;
    private readonly Lock _gate = new();
    private RunningServer? _server;
    private int _starts;
    private bool _disposed;

    /// <summary>A client for the compile server at <paramref name="executable"/>.</summary>
    /// <param name="executable">SwAgent.Host.exe; by default the one next to this assembly.</param>
    internal CompileServerClient(string? executable = null)
    {
        _executable = executable ?? Path.Combine(AppContext.BaseDirectory, "SwAgent.Host.exe");
    }

    /// <summary>How many servers this client has started (the first, and one after each kill).</summary>
    internal int Starts => Volatile.Read(ref _starts);

    /// <summary>The running server's process id, or null.</summary>
    internal int? ServerProcessId
    {
        get
        {
            lock (_gate)
                return _server?.Process.Id;
        }
    }

    /// <summary>Starts the server now, if it is not running (it warms Roslyn as it starts).</summary>
    /// <param name="limits">The limits whose memory limit the server gets.</param>
    internal void Start(QueryLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _server ??= StartServer(limits);
        }
    }

    /// <summary>Has the server compile one query.</summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancels the wait; the server, which cannot be interrupted, is killed.</param>
    /// <returns>The server's answer, or <see cref="CompileResponse.Exhausted"/> when it had to be killed.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    internal CompileResponse Compile(CompileRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var limits = request.Limits;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var server = _server ??= StartServer(limits);
            server.Job.SetMemoryLimit(limits.ServerMemoryLimitBytes);
            var started = Stopwatch.GetTimestamp();
            try
            {
                CompileProtocol.Write(server.Input, request);
            }
            catch (IOException)
            {
                // It died while idle; one fresh start for this request.
                Kill(server);
                server = _server = StartServer(limits);
                CompileProtocol.Write(server.Input, request);
            }

            var reply = Task.Run(() => CompileProtocol.ReadResponse(server.Output), CancellationToken.None);
            var remaining = limits.ServerWallClockLimit - Stopwatch.GetElapsedTime(started);
            bool answered;
            try
            {
                answered = reply.Wait(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Kill(server);
                Observe(reply);
                throw;
            }

            if (!answered)
            {
                Kill(server);
                Observe(reply);
                return new CompileResponse.Exhausted(string.Create(CultureInfo.InvariantCulture,
                    $"it took longer than {limits.ServerWallClockLimit.TotalSeconds:0.#} s"));
            }

            CompileResponse? response = reply.Status == TaskStatus.RanToCompletion ? reply.Result : null;
            Observe(reply);
            switch (response)
            {
                case null:
                    var reason = Died(server, limits);
                    Kill(server);
                    return new CompileResponse.Exhausted(reason);
                case CompileResponse.Exhausted:
                    Kill(server);
                    return response;
                default:
                    return response;
            }
        }
    }

    /// <summary>Ends the server.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            if (_server is { } server)
                Kill(server);
        }
    }

    private RunningServer StartServer(QueryLimits limits)
    {
        var start = new ProcessStartInfo(_executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add(CompileServer.Switch);
        // The GC fails a costly compilation with OutOfMemoryException, which the server reports,
        // before the job's harder limit kills the process (the job is joined just after start, too
        // late for the runtime to size its heap from it).
        start.Environment["DOTNET_GCHeapHardLimit"] = "0x" + (limits.ServerMemoryLimitBytes / 4 * 3).ToString("X", CultureInfo.InvariantCulture);

        var job = JobObject.Create(limits.ServerMemoryLimitBytes);
        Process? process = null;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("The compile server did not start.");
            job.Assign(process.SafeHandle);
            var server = new RunningServer(process, job);
            process.ErrorDataReceived += server.OnError;
            process.BeginErrorReadLine();
            Interlocked.Increment(ref _starts);
            return server;
        }
        catch
        {
            if (process is not null)
            {
                try
                {
                    process.Kill();
                }
                catch (InvalidOperationException)
                {
                    // already gone
                }
                process.Dispose();
            }
            job.Dispose();
            throw;
        }
    }

    /// <summary>Why a server stopped answering: its memory peak, else its exit code and last error line.</summary>
    private static string Died(RunningServer server, QueryLimits limits)
    {
        // The GC heap is held to three quarters of the limit; a peak past seven tenths is a memory death.
        if (server.Job.PeakProcessMemoryUsed >= limits.ServerMemoryLimitBytes / 10 * 7)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"it needed more than the compiler's {limits.ServerMemoryLimitBytes / (1024 * 1024)} MiB of memory");
        }
        server.Process.WaitForExit(TimeSpan.FromSeconds(5));
        var exit = server.Process.HasExited ? server.Process.ExitCode.ToString("X8", CultureInfo.InvariantCulture) : "none";
        return $"the compiler stopped (exit code 0x{exit}{(server.LastError is { } line ? "; " + line : "")})";
    }

    private void Kill(RunningServer server)
    {
        if (ReferenceEquals(_server, server))
            _server = null;
        server.Dispose();
    }

    private static void Observe(Task task) => _ = task.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    /// <summary>A started server: its process, its pipes and its job.</summary>
    private sealed class RunningServer(Process process, JobObject job) : IDisposable
    {
        internal Process Process { get; } = process;

        internal JobObject Job { get; } = job;

        internal Stream Input { get; } = process.StandardInput.BaseStream;

        internal Stream Output { get; } = process.StandardOutput.BaseStream;

        /// <summary>The last line the server wrote on its standard error (the runtime's last words).</summary>
        internal string? LastError { get; private set; }

        internal void OnError(object sender, DataReceivedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                LastError = e.Data.Length > 200 ? e.Data[..200] : e.Data;
        }

        /// <summary>Ends the process (the job kills it and anything it started) and releases everything.</summary>
        public void Dispose()
        {
            Job.Terminate();
            Job.Dispose();
            try
            {
                Input.Dispose();
            }
            catch (IOException)
            {
                // the pipe is already broken
            }
            Process.Dispose();
        }
    }
}
