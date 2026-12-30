using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using SwAgent.Bridge.Pipes;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Win32.Processes;

namespace SwAgent.Bridge.Worker;

/// <summary>How to start a worker: its executable and the arguments it gets besides <c>--pipe</c> and <c>--slot</c>.</summary>
/// <param name="ExePath">The worker executable (<c>worker\SwAgent.Host.exe</c> under the bridge's folder; a fake in the same place in tests).</param>
/// <param name="Arguments">More arguments: the forwarded test switches.</param>
internal sealed record WorkerLaunch(string ExePath, IReadOnlyList<string> Arguments)
{
    /// <summary>The instance slot the worker serves (<c>--slot</c>, SPEC/02 §4.1).</summary>
    public SlotId Slot { get; init; } = SlotId.User;

    /// <summary>The slot's instance choice the worker starts with (<c>--selection</c>, SPEC/02 §4.1), applied before its first ranking, bind or replay; none when null.</summary>
    public SelectionMessage? Selection { get; init; }

    /// <summary>The private desktop the study worker shares with its owned SolidWorks.</summary>
    public string? Desktop { get; init; }
}

/// <summary>
/// One worker process and its private pipe (SPEC/01 §5.1): the bridge creates
/// <c>\\.\pipe\SwAgent-worker-&lt;guid&gt;</c> (current user only), starts the worker with the name on its
/// command line inside the kill-on-close job, and talks to it in frames once it connects. Reading
/// stops at the first protocol error: a channel that broke the protocol is finished.
/// </summary>
internal sealed class WorkerProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly NamedPipeServerStream _pipe;
    private readonly FramedChannel _channel;
    private int _disposed;

    private WorkerProcess(Process process, NamedPipeServerStream pipe, string pipeName)
    {
        PipeName = pipeName;
        _process = process;
        _pipe = pipe;
        _channel = new FramedChannel(pipe, leaveOpen: true);
        Pid = process.Id;
        Exited = WaitForExitAsync(process);
    }

    /// <summary>The private pipe's name (for tests that race the worker to it).</summary>
    internal string PipeName { get; }

    /// <summary>The worker's process id.</summary>
    public int Pid { get; }

    /// <summary>Completes with the exit code when the process ends.</summary>
    public Task<int> Exited { get; }

    /// <summary>Starts a worker.</summary>
    /// <param name="launch">What to start.</param>
    /// <param name="job">The kill-on-close job the process goes into; null only in tests that check the job object separately.</param>
    /// <param name="recovering">Its predecessor was killed or crashed while running a job or a replay: it gets <c>--recovering</c> (SPEC/01 §5.4).</param>
    /// <param name="recoveringInstance">With <paramref name="recovering"/>: the SolidWorks the predecessor was attached to, when known (<c>--recovering-instance</c>).</param>
    /// <returns>The started worker; it has not connected yet.</returns>
    /// <exception cref="WorkerStartException">The process could not be started.</exception>
    public static WorkerProcess Start(WorkerLaunch launch, IProcessJob? job, bool recovering = false, (int Pid, DateTimeOffset Start)? recoveringInstance = null)
    {
        ArgumentNullException.ThrowIfNull(launch);
        var name = Endpoints.NewWorkerPipeName();
        NamedPipeServerStream pipe;
        try
        {
            pipe = SecurePipe.CreateServer(name, maxInstances: 1, firstInstance: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new WorkerStartException($"Could not create the worker's pipe: {ex.Message}", ex);
        }
        var info = new ProcessStartInfo(launch.ExePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            // Never inherit the bridge's working directory (a UNC folder when started from WSL).
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(launch.ExePath)) ?? AppContext.BaseDirectory,
        };
        info.ArgumentList.Add("--pipe");
        info.ArgumentList.Add(name);
        info.ArgumentList.Add(WorkerSwitches.Slot);
        info.ArgumentList.Add(launch.Slot.Value ?? throw new ArgumentException("The launch names no slot.", nameof(launch)));
        if (launch.Selection is { } selection && (selection.Pinned is not null || selection.Excluded.Count > 0 || selection.AllowedOnly is not null))
        {
            info.ArgumentList.Add(WorkerSwitches.Selection);
            info.ArgumentList.Add(selection.ToCommandLine());
        }
        if (recovering)
        {
            info.ArgumentList.Add(Endpoints.WorkerRecoveringSwitch);
            if (recoveringInstance is { } instance)
            {
                info.ArgumentList.Add(Endpoints.WorkerRecoveringInstanceSwitch);
                info.ArgumentList.Add(Endpoints.FormatInstance(instance.Pid, instance.Start));
            }
        }
        foreach (var argument in launch.Arguments)
            info.ArgumentList.Add(argument);

        Process? process;
        try
        {
            if (launch.Desktop is { } desktop)
            {
                var command = BridgeOptions.RestartCommandLine([info.FileName, .. info.ArgumentList]);
                SuspendedDesktopProcess Create(SafeHandle? handle) =>
                    SuspendedDesktopProcess.Create(info.FileName, command, info.WorkingDirectory, desktop, handle);
                using var suspended = job is WorkerJob ownedJob ? ownedJob.UseLaunchHandle(Create) : Create(null);
                process = suspended.Process;
                if (job is not WorkerJob)
                    job?.Assign(process);
                suspended.Resume();
            }
            else
            {
                process = Process.Start(info);
            }
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            pipe.Dispose();
            throw new WorkerStartException($"Could not start the worker {launch.ExePath}: {ex.Message}", ex);
        }
        if (process is null)
        {
            pipe.Dispose();
            throw new WorkerStartException($"Could not start the worker {launch.ExePath}.");
        }

        try
        {
            if (launch.Desktop is null)
                job?.Assign(process);
        }
        catch (Win32Exception) when (process.HasExited)
        {
            // It ended at once (a crash at start): there is nothing to assign; its exit is the answer.
        }
        catch (Win32Exception ex)
        {
            // A worker outside the job object would outlive the bridge: never run one.
            var pid = process.Id; // read before KillStarted disposes the process object
            KillStarted(process);
            pipe.Dispose();
            throw new WorkerStartException($"Could not put the worker (pid {pid}) in the bridge's job object: {ex.Message}", ex);
        }
        return new WorkerProcess(process, pipe, name);
    }

    /// <summary>
    /// Waits for the worker to connect to its pipe, and checks that the client is the process the
    /// bridge started (the pipe admits only the current user, but any of the user's processes could
    /// race the worker to it).
    /// </summary>
    /// <param name="timeout">How long to wait.</param>
    /// <param name="cancellationToken">Stops the wait.</param>
    /// <returns>Null when the worker connected; otherwise why not (the process ended first, the time ran out, another process connected).</returns>
    public async Task<string?> WaitForConnectionAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var connect = _pipe.WaitForConnectionAsync(wait.Token);
        var first = await Task.WhenAny(connect, Exited, Task.Delay(timeout, wait.Token)).ConfigureAwait(false);
        if (first == connect && connect.IsCompletedSuccessfully)
        {
            var client = SecurePipe.ClientProcessId(_pipe);
            if (client == Pid)
                return null;
            ClosePipe();
            return $"a process other than the worker (pid {client?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}, not {Pid}) connected to its pipe";
        }
        await wait.CancelAsync().ConfigureAwait(false);
        try
        {
            await connect.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // not connected
        }
        return Exited.IsCompleted
            ? "the worker exited before connecting to its pipe"
            : cancellationToken.IsCancellationRequested ? "the bridge is stopping" : "the worker did not connect to its pipe in time";
    }

    /// <summary>Reads messages until the pipe closes or breaks the protocol.</summary>
    /// <param name="onMessage">Called for each message, on the reading thread.</param>
    /// <returns>Why reading stopped: null when the pipe closed cleanly, else what went wrong.</returns>
    public async Task<string?> ReadAsync(Action<IpcMessage> onMessage)
    {
        ArgumentNullException.ThrowIfNull(onMessage);
        try
        {
            while (await _channel.ReceiveAsync().ConfigureAwait(false) is { } message)
                onMessage(message);
            return null;
        }
        catch (IpcProtocolException ex)
        {
            return "protocol error: " + ex.Message;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or IpcChannelFaultedException or OperationCanceledException)
        {
            return null; // the pipe closed (the worker ended, or the bridge closed it)
        }
    }

    /// <summary>Sends a message.</summary>
    /// <param name="message">The message.</param>
    /// <returns>False when the pipe is closed or broken.</returns>
    public async Task<bool> SendAsync(IpcMessage message)
    {
        try
        {
            await _channel.SendAsync(message).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or IpcChannelFaultedException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Closes the pipe: a worker reading it sees the bridge gone and ends by itself.</summary>
    public void ClosePipe()
    {
        _channel.Dispose();
        _pipe.Dispose();
    }

    /// <summary>
    /// Ends the process and its children at once (SPEC/01 §5.4). Only <see cref="WorkerSupervisor"/>
    /// calls this, and only when <see cref="SupervisorOptions.KillEnabled"/>.
    /// </summary>
    /// <param name="afterKill">Tests only: stands for a failure of the kill, thrown once the processes are ended.</param>
    /// <returns>Why not all of them could be ended, when the caller has to see whether the worker itself did; else null.</returns>
    public string? Kill(Action? afterKill = null)
    {
        try
        {
            _process.Kill(entireProcessTree: true);
            afterKill?.Invoke();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // It has exited already.
        }
        catch (AggregateException ex)
        {
            // A child that cannot be ended (the compiler server, say) is reported so; the worker itself must still go.
            try
            {
                _process.Kill();
            }
            catch (Exception again) when (again is InvalidOperationException or Win32Exception)
            {
                // It has exited already.
            }
            return ex.Message;
        }
        return null;
    }

    private static void KillStarted(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // It has exited already.
        }
        process.Dispose();
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        ClosePipe();
        try
        {
            await Exited.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            _process.Dispose();
        }
        catch (TimeoutException)
        {
            // Still running (the kill is switched off): the job object ends it with the bridge. The
            // process object stays undisposed, since Exited still waits on it.
        }
    }

    private static async Task<int> WaitForExitAsync(Process process)
    {
        await process.WaitForExitAsync().ConfigureAwait(false);
        return process.ExitCode;
    }
}

/// <summary>The worker process could not be started at all.</summary>
internal sealed class WorkerStartException : Exception
{
    public WorkerStartException()
    {
    }

    public WorkerStartException(string message)
        : base(message)
    {
    }

    public WorkerStartException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
