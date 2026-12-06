using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using SwAgent.Core.Processes;

namespace SwAgent.Host.Query.Server;

/// <summary>
/// The worker's side of the compile server (<see cref="CompileServer"/>): starts
/// <c>SwAgent.Host.exe --compile-server</c> in a <see cref="KillOnCloseJob"/> (killed with the worker,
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

    /// <summary>The reason given when the client is disposed while a compilation waits or runs.</summary>
    private const string ShutDown = "it was shut down";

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

    /// <summary>Whether a compilation holds the server now (another waits behind it).</summary>
    internal bool Busy => _gate.CurrentCount == 0;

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
            _ = EnsureServer(limits);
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
                server = EnsureServer(limits);
                server.Job.SetLimits(limits.ServerMemoryLimitBytes);
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or ObjectDisposedException)
            {
                if (_server is { } broken)
                    Kill(broken);
                if (_disposed)
                    return new CompileResponse.Exhausted(ShutDown, Costly: false);
                return new CompileResponse.Exhausted($"it could not be started ({ex.Message})", Costly: false);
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
            if (response is null && _disposed)
            {
                Kill(server);
                Observe(exchange);
                return new CompileResponse.Exhausted(ShutDown, Costly: false);
            }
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

    /// <summary>
    /// The running server, or a new one, published before <see cref="_disposed"/> is looked at
    /// again: <see cref="Dispose"/> sets that flag before it takes the server, and both sides
    /// exchange the field with a full fence, so either Dispose sees the new server and kills it,
    /// or this sees the flag and does.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The client was disposed while the server started.</exception>
    private RunningServer EnsureServer(QueryLimits limits)
    {
        if (Volatile.Read(ref _server) is { } running)
            return running;
        var started = StartServer(limits);
        Interlocked.Exchange(ref _server, started);
        if (_disposed)
        {
            Kill(started); // it must not outlive the client
            throw new ObjectDisposedException(nameof(CompileServerClient));
        }
        return started;
    }

    private RunningServer StartServer(QueryLimits limits)
    {
        // The protocol's own pipes. Not inheritable: ServerProcess hands the child exactly their
        // client ends, and nothing else, so no other child can hold them open.
        var toServer = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None);
        var fromServer = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
        List<string> arguments = [CompileServer.Switch, toServer.GetClientHandleAsString(), fromServer.GetClientHandleAsString(), .. _extraArguments];
        // The process joins its job before it runs, so the runtime sizes its heap from the job's
        // limit; the explicit GC limit says the same, and is what the server would get anyway.
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["DOTNET_GCHeapHardLimit"] = "0x" + (limits.ServerMemoryLimitBytes / 4 * 3).ToString("X", CultureInfo.InvariantCulture),
        };

        KillOnCloseJob? job = null;
        ServerProcess? process = null;
        try
        {
            job = new KillOnCloseJob(dieOnUnhandledException: true, processMemoryLimitBytes: limits.ServerMemoryLimitBytes);
            process = ServerProcess.Start(_executable, arguments, environment, [toServer.ClientSafePipeHandle, fromServer.ClientSafePipeHandle], job);
            toServer.DisposeLocalCopyOfClientHandle();
            fromServer.DisposeLocalCopyOfClientHandle();
            Interlocked.Increment(ref _starts);
            return new RunningServer(process, job, toServer, fromServer);
        }
        catch
        {
            job?.Terminate();
            process?.Dispose();
            job?.Dispose();
            toServer.DisposeLocalCopyOfClientHandle();
            fromServer.DisposeLocalCopyOfClientHandle();
            toServer.Dispose();
            fromServer.Dispose();
            throw;
        }
    }

    /// <summary>Why a server stopped answering: its exit code first, then its memory peak, else what broke.</summary>
    private static (string Reason, bool Costly) Died(RunningServer server, QueryLimits limits, Exception? failure)
    {
        try
        {
            return DiedUnguarded(server, limits, failure);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            return (ShutDown, false); // the client was disposed while the compilation ran
        }
    }

    private static (string Reason, bool Costly) DiedUnguarded(RunningServer server, QueryLimits limits, Exception? failure)
    {
        // A server that answered something unreadable is alive but out of step: no point waiting
        // for it to exit; it is killed at once. One whose stream ended is given a moment to exit.
        var exited = failure is InvalidDataException
            ? server.Process.HasExited
            : server.Process.WaitForExit(TimeSpan.FromSeconds(2));
        var exitCode = exited ? server.Process.ExitCode : null;
        if (exitCode is EOutOfMemory or StatusNoMemory)
            return (MemoryReason(limits), true);
        // The GC heap is held to three quarters of the limit; a peak past seven tenths is a memory
        // death. A server serves until it fails, so its peak is this request's.
        if (exited && server.Job.PeakProcessMemoryUsed >= limits.ServerMemoryLimitBytes / 10 * 7)
            return (MemoryReason(limits), true);
        var detail = exitCode is { } code
            ? string.Create(CultureInfo.InvariantCulture, $"it stopped with exit code 0x{code:X8}")
            : failure is null ? "it stopped answering" : $"it answered something that could not be read ({failure.GetType().Name}: {failure.Message})";
        return (detail + (server.Process.LastError is { } line ? "; " + line : ""), false);
    }

    private void Kill(RunningServer server)
    {
        Interlocked.CompareExchange(ref _server, null, server);
        server.Dispose();
    }

    private static void Observe(Task task) => _ = task.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    /// <summary>A started server: its process, its job and the protocol's pipes.</summary>
    private sealed class RunningServer(ServerProcess process, KillOnCloseJob job, AnonymousPipeServerStream input, AnonymousPipeServerStream output) : IDisposable
    {
        private int _disposed;

        internal ServerProcess Process { get; } = process;

        internal KillOnCloseJob Job { get; } = job;

        internal Stream Input { get; } = input;

        internal Stream Output { get; } = output;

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
