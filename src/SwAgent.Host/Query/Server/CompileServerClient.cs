using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;

namespace SwAgent.Host.Query.Server;

/// <summary>
/// The worker's side of the compile server (<see cref="CompileServer"/>): starts
/// <c>SwAgent.Host.exe --compile-server</c> in a <see cref="JobObject"/> (killed with the worker,
/// committed memory capped at <see cref="QueryLimits.ServerMemoryLimitBytes"/>, its GC heap held to
/// three quarters of that so running out is an <see cref="OutOfMemoryException"/> it can report),
/// and talks to it over two anonymous pipes of their own (never its standard output). One
/// request at a time: the request is written and the answer read in one task, which the caller
/// waits on for at most <see cref="QueryLimits.ServerWallClockLimit"/> and as long as its token
/// allows. A server that cannot be started, runs past the limit, dies, answers something that
/// cannot be read, or reports it is exhausted is killed, the request gets
/// <see cref="CompileResponse.Exhausted"/> with the reason, and the next request starts a fresh
/// one; the SolidWorks worker is never touched. Thread-safe.
/// </summary>
internal sealed class CompileServerClient : IDisposable
{
    // Exit codes that mean the process ran out of memory (E_OUTOFMEMORY, STATUS_NO_MEMORY).
    private const int EOutOfMemory = unchecked((int)0x8007000E);
    private const int StatusNoMemory = unchecked((int)0xC0000017);

    private readonly string _executable;
    private readonly IReadOnlyList<string> _extraArguments;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private RunningServer? _server;
    private int _starts;
    private volatile bool _disposed;

    /// <summary>A client for the compile server at <paramref name="executable"/>.</summary>
    /// <param name="executable">SwAgent.Host.exe; by default the one next to this assembly.</param>
    /// <param name="extraArguments">Arguments after the pipe handles (tests: <see cref="CompileServer.FaultSwitch"/>).</param>
    internal CompileServerClient(string? executable = null, IReadOnlyList<string>? extraArguments = null)
    {
        _executable = executable ?? Path.Combine(AppContext.BaseDirectory, "SwAgent.Host.exe");
        _extraArguments = extraArguments ?? [];
    }

    /// <summary>How many servers this client has started (the first, and one after each kill).</summary>
    internal int Starts => Volatile.Read(ref _starts);

    /// <summary>The running server's process id, or null.</summary>
    internal int? ServerProcessId => Volatile.Read(ref _server)?.Process.Id;

    /// <summary>The reason given when a compilation ran the server out of memory.</summary>
    /// <param name="limits">The limits it ran under.</param>
    /// <returns>The reason.</returns>
    internal static string MemoryReason(QueryLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        return string.Create(CultureInfo.InvariantCulture,
            $"it needed more than the compiler's {limits.ServerMemoryLimitBytes / (1024 * 1024)} MiB of memory");
    }

    /// <summary>Starts the server now, if it is not running (it warms Roslyn as it starts).</summary>
    /// <param name="limits">The limits whose memory limit the server gets.</param>
    /// <param name="cancellationToken">Cancels the wait for another request in progress.</param>
    /// <exception cref="Win32Exception">The server could not be started.</exception>
    internal void Start(QueryLimits limits, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(limits);
        _gate.Wait(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _server ??= StartServer(limits);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Has the server compile one query.</summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancels the wait (for the request in progress, or for this one); the server, which cannot be interrupted, is then killed.</param>
    /// <returns>The server's answer, or <see cref="CompileResponse.Exhausted"/> when it could not answer and was killed.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    internal CompileResponse Compile(CompileRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var limits = request.Limits;
        var started = Stopwatch.GetTimestamp();
        _gate.Wait(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_server is { } idle && idle.Process.HasExited)
                Kill(idle); // died while idle: start a fresh one rather than fail this request

            RunningServer server;
            try
            {
                server = _server ??= StartServer(limits);
                server.Job.SetMemoryLimit(limits.ServerMemoryLimitBytes);
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
            {
                if (_server is { } broken)
                    Kill(broken);
                return new CompileResponse.Exhausted($"the compiler could not be started ({ex.Message})", Costly: false);
            }

            var exchange = Task.Run(
                () =>
                {
                    CompileProtocol.Write(server.Input, request);
                    return CompileProtocol.ReadResponse(server.Output);
                },
                CancellationToken.None);
            var remaining = limits.ServerWallClockLimit - Stopwatch.GetElapsedTime(started);
            bool finished;
            try
            {
                finished = exchange.Wait((int)Math.Clamp(remaining.TotalMilliseconds, 0, int.MaxValue), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Kill(server);
                Observe(exchange);
                throw;
            }
            catch (AggregateException)
            {
                finished = true; // faulted: handled below with the other failures
            }

            if (!finished)
            {
                Kill(server);
                Observe(exchange);
                return new CompileResponse.Exhausted(string.Create(CultureInfo.InvariantCulture,
                    $"it took longer than {limits.ServerWallClockLimit.TotalSeconds:0.#} s"), Costly: true);
            }

            var response = exchange.Status == TaskStatus.RanToCompletion ? exchange.Result : null;
            if (response is null)
            {
                // Faulted (a broken pipe, an unreadable answer, a stream that ended inside a frame)
                // or the stream ended: either way the server is dead or out of step with us.
                var (reason, costly) = Died(server, limits, exchange.Exception?.InnerException);
                Kill(server);
                Observe(exchange);
                return new CompileResponse.Exhausted(reason, costly);
            }
            if (response is CompileResponse.Exhausted)
                Kill(server);
            return response;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Ends the server (a request in progress then ends as a dead server).</summary>
    public void Dispose()
    {
        _disposed = true;
        Interlocked.Exchange(ref _server, null)?.Dispose();
    }

    private RunningServer StartServer(QueryLimits limits)
    {
        // The protocol's own pipes: the server inherits their client ends.
        var toServer = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        var fromServer = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var start = new ProcessStartInfo(_executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add(CompileServer.Switch);
        start.ArgumentList.Add(toServer.GetClientHandleAsString());
        start.ArgumentList.Add(fromServer.GetClientHandleAsString());
        foreach (var argument in _extraArguments)
            start.ArgumentList.Add(argument);
        // The GC fails a costly compilation with OutOfMemoryException, which the server reports,
        // before the job's harder limit kills the process (the job is joined just after start, too
        // late for the runtime to size its heap from it).
        start.Environment["DOTNET_GCHeapHardLimit"] = "0x" + (limits.ServerMemoryLimitBytes / 4 * 3).ToString("X", CultureInfo.InvariantCulture);

        JobObject? job = null;
        Process? process = null;
        try
        {
            job = JobObject.Create(limits.ServerMemoryLimitBytes);
            process = Process.Start(start) ?? throw new InvalidOperationException("The compile server did not start.");
            toServer.DisposeLocalCopyOfClientHandle();
            fromServer.DisposeLocalCopyOfClientHandle();
            job.Assign(process.SafeHandle);
            var server = new RunningServer(process, job, toServer, fromServer);
            process.StandardInput.Close(); // it reads nothing there
            process.OutputDataReceived += static (_, _) => { }; // drained, ignored: not the protocol
            process.ErrorDataReceived += server.OnError;
            process.BeginOutputReadLine();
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
            job?.Dispose();
            toServer.Dispose();
            fromServer.Dispose();
            throw;
        }
    }

    /// <summary>Why a server stopped answering: its exit code first, then its memory peak, else what broke.</summary>
    private static (string Reason, bool Costly) Died(RunningServer server, QueryLimits limits, Exception? failure)
    {
        var exited = server.Process.WaitForExit(TimeSpan.FromSeconds(2));
        var exitCode = exited ? server.Process.ExitCode : (int?)null;
        if (exitCode is EOutOfMemory or StatusNoMemory)
            return (MemoryReason(limits), true);
        // The GC heap is held to three quarters of the limit; a peak past seven tenths is a memory
        // death. A server serves until it fails, so its peak is this request's.
        if (exited && server.Job.PeakProcessMemoryUsed >= limits.ServerMemoryLimitBytes / 10 * 7)
            return (MemoryReason(limits), true);
        var detail = exitCode is { } code
            ? string.Create(CultureInfo.InvariantCulture, $"it stopped with exit code 0x{code:X8}")
            : failure is null ? "it stopped answering" : $"it answered something that could not be read ({failure.GetType().Name}: {failure.Message})";
        return ($"the compiler failed: {detail}{(server.LastError is { } line ? "; " + line : "")}", false);
    }

    private void Kill(RunningServer server)
    {
        Interlocked.CompareExchange(ref _server, null, server);
        server.Dispose();
    }

    private static void Observe(Task task) => _ = task.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    /// <summary>A started server: its process, its job and the protocol's pipes.</summary>
    private sealed class RunningServer(Process process, JobObject job, AnonymousPipeServerStream input, AnonymousPipeServerStream output) : IDisposable
    {
        private int _disposed;

        internal Process Process { get; } = process;

        internal JobObject Job { get; } = job;

        internal Stream Input { get; } = input;

        internal Stream Output { get; } = output;

        /// <summary>The last line the server wrote on its standard error (the runtime's last words).</summary>
        internal string? LastError { get; private set; }

        internal void OnError(object sender, DataReceivedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                LastError = e.Data.Length > 200 ? e.Data[..200] : e.Data;
        }

        /// <summary>Ends the process (the job kills it and anything it started) and releases everything; idempotent.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            Job.Terminate();
            Job.Dispose();
            foreach (var stream in new[] { Input, Output })
            {
                try
                {
                    stream.Dispose();
                }
                catch (IOException)
                {
                    // the pipe is already broken
                }
            }
            Process.Dispose();
        }
    }
}
