using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading.Channels;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;

namespace SwAgent.Smoke;

/// <summary>
/// Stands in for the bridge (build step 5) in front of a real worker process: creates the private
/// pipe, starts <c>SwAgent.Host</c> with <c>--pipe</c>, <c>--slot user</c>, <c>--sw-pid</c> and <c>--instance</c>, and
/// sends it jobs over the protocol of SPEC/01 §5.1.
/// </summary>
internal sealed class WorkerDriver : IAsyncDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);
    private readonly Process _process;
    private readonly NamedPipeServerStream _pipe;
    private readonly FramedChannel _channel;
    private readonly Channel<IpcMessage> _received = Channel.CreateUnbounded<IpcMessage>();
    private readonly Task _reader;

    private WorkerDriver(Process process, NamedPipeServerStream pipe)
    {
        _process = process;
        _pipe = pipe;
        _channel = new FramedChannel(pipe, leaveOpen: true);
        _reader = ReadAsync();
    }

    /// <summary>The last <c>status</c> the worker sent.</summary>
    public StatusMessage? LastStatus { get; private set; }

    /// <summary>The last <c>state</c> the worker sent.</summary>
    public StateMessage? LastState { get; private set; }

    private readonly List<RecoveryMessage> _recovery = [];

    /// <summary>The <c>recovery</c> messages the worker has sent so far, in order (a worker sends them before <c>ready</c>).</summary>
    public IReadOnlyList<RecoveryMessage> Recovery
    {
        get
        {
            lock (_recovery)
                return [.. _recovery];
        }
    }

    /// <summary>Starts the worker and waits for it to connect.</summary>
    /// <param name="workerExe">The worker executable.</param>
    /// <param name="swPid">The SolidWorks it is pinned to (<c>--sw-pid</c>).</param>
    /// <param name="instance">The test instance (<c>--instance</c>).</param>
    /// <param name="more">More arguments, as the bridge passes them (<c>--recovering</c>, <c>--test-delay-open &lt;s&gt;</c>).</param>
    public static async Task<WorkerDriver> StartAsync(string workerExe, int swPid, string instance, params string[] more)
    {
        var name = Endpoints.NewWorkerPipeName();
        var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var info = new ProcessStartInfo(workerExe) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "--pipe", name, WorkerSwitches.Slot, SlotId.User.Value, "--sw-pid", swPid.ToString(System.Globalization.CultureInfo.InvariantCulture), "--instance", instance }.Concat(more))
            info.ArgumentList.Add(arg);
        var process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {workerExe}.");
        try
        {
            await pipe.WaitForConnectionAsync().WaitAsync(ConnectTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            var exited = process.HasExited ? $"it exited with code {process.ExitCode}" : "it is still running";
            if (!process.HasExited)
                process.Kill();
            process.Dispose();
            throw new InvalidOperationException($"The worker did not connect within {ConnectTimeout.TotalSeconds:0} s ({exited}).");
        }
        return new WorkerDriver(process, pipe);
    }

    /// <summary>Waits for a <c>recovery</c> message the worker sends (all of them are also kept in <see cref="Recovery"/>).</summary>
    public Task<RecoveryMessage> RecoveryAsync(Func<RecoveryMessage, bool> wanted, TimeSpan timeout) => NextAsync(wanted, timeout);

    /// <summary>Waits for <c>ready</c>, and for the <c>state</c> that follows when attached.</summary>
    public async Task<ReadyMessage> ReadyAsync(TimeSpan timeout)
    {
        var ready = await NextAsync<ReadyMessage>(_ => true, timeout).ConfigureAwait(false);
        if (ready.State == ConnectionState.Attached)
            await NextAsync<StateMessage>(_ => true, timeout).ConfigureAwait(false);
        return ready;
    }

    /// <summary>Whether the worker process has ended.</summary>
    public bool HasExited => _process.HasExited;

    /// <summary>Runs one tool job and returns its result and the phases it went through.</summary>
    public async Task<(ResultMessage Result, IReadOnlyList<JobPhase> Phases)> RunToolAsync(string tool, object payload, CallerInfo caller, TimeSpan timeout) =>
        await ResultAsync(await SendToolAsync(tool, payload, caller).ConfigureAwait(false), timeout).ConfigureAwait(false);

    /// <summary>Sends one tool job without waiting for it.</summary>
    public async Task<JobId> SendToolAsync(string tool, object payload, CallerInfo caller)
    {
        var run = new RunMessage(JobId.New(), JobKind.Tool, JsonSerializer.SerializeToElement(payload), caller, new JobDeadlines(30_000, 600_000), tool);
        await _channel.SendAsync(run).ConfigureAwait(false);
        return run.JobId;
    }

    /// <summary>Sends one Debug test job (SPEC/02 §7.3: <c>run {kind: "test", payload: {what, args}}</c>) without waiting for it.</summary>
    public async Task<JobId> SendTestJobAsync(string what, object args, int computeMs = 30_000)
    {
        var run = new RunMessage(JobId.New(), JobKind.Test, JsonSerializer.SerializeToElement(new { what, args }), CallerInfo.Windows, new JobDeadlines(computeMs, 600_000));
        await _channel.SendAsync(run).ConfigureAwait(false);
        return run.JobId;
    }

    /// <summary>Waits for a message the worker sends that <paramref name="wanted"/> accepts (messages before it are passed over).</summary>
    public Task<T> MessageAsync<T>(Func<T, bool> wanted, TimeSpan timeout)
        where T : IpcMessage => NextAsync(wanted, timeout);

    /// <summary>Passes over every message received so far, for a check that wants only what the worker sends from now on.</summary>
    /// <returns>How many were passed over.</returns>
    public int SkipReceived()
    {
        var skipped = 0;
        while (_received.Reader.TryRead(out _))
            skipped++;
        return skipped;
    }

    /// <summary>Sends one <c>sw_query</c> job, as the bridge does (payload <c>{code}</c>), without waiting for it.</summary>
    public async Task<JobId> SendQueryAsync(string code, CallerInfo caller, int computeMs = 30_000)
    {
        var run = new RunMessage(JobId.New(), JobKind.Query, JsonSerializer.SerializeToElement(new { code }), caller, new JobDeadlines(computeMs, 600_000));
        await _channel.SendAsync(run).ConfigureAwait(false);
        return run.JobId;
    }

    /// <summary>Runs one <c>sw_query</c> job and returns its result and the phases it went through.</summary>
    public async Task<(ResultMessage Result, IReadOnlyList<JobPhase> Phases)> RunQueryAsync(string code, CallerInfo caller, TimeSpan timeout) =>
        await ResultAsync(await SendQueryAsync(code, caller).ConfigureAwait(false), timeout).ConfigureAwait(false);

    /// <summary>Waits for a job's result, collecting the phases it reports on the way.</summary>
    public async Task<(ResultMessage Result, IReadOnlyList<JobPhase> Phases)> ResultAsync(JobId job, TimeSpan timeout)
    {
        var phases = new List<JobPhase>();
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            var message = await NextAsync<IpcMessage>(m => m is PhaseMessage p && p.JobId == job || m is ResultMessage r && r.JobId == job, timeout - deadline.Elapsed).ConfigureAwait(false);
            if (message is PhaseMessage phase)
                phases.Add(phase.Phase);
            else
                return ((ResultMessage)message, phases);
        }
    }

    /// <summary>Waits until a job reports <paramref name="phase"/>.</summary>
    public Task<PhaseMessage> PhaseAsync(JobId job, JobPhase phase, TimeSpan timeout) =>
        NextAsync<PhaseMessage>(p => p.JobId == job && p.Phase == phase, timeout);

    /// <summary>Sends <c>cancel</c> for a job, as the bridge does for <c>sw_cancel</c>.</summary>
    public Task CancelAsync(JobId job) => _channel.SendAsync(new CancelMessage(job));

    /// <summary>Ends the worker process and its compile server at once, as the bridge's deadline kill does, and waits for it to be gone.</summary>
    public async Task KillAsync()
    {
        if (!_process.HasExited)
            _process.Kill(entireProcessTree: true);
        await _process.WaitForExitAsync().ConfigureAwait(false);
    }

    /// <summary>Asks the worker to shut down and waits for it to exit.</summary>
    /// <returns>Its exit code, or null if it had to be killed.</returns>
    public async Task<int?> ShutdownAsync(TimeSpan timeout)
    {
        await _channel.SendAsync(new ShutdownMessage()).ConfigureAwait(false);
        using var wait = new CancellationTokenSource(timeout);
        try
        {
            await _process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
            return _process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            _process.Kill();
            return null;
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await _channel.DisposeAsync().ConfigureAwait(false);
        await _pipe.DisposeAsync().ConfigureAwait(false);
        try
        {
            await _reader.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or IpcProtocolException or IpcChannelFaultedException)
        {
            // the pipe is closed
        }
        if (!_process.HasExited)
            _process.Kill();
        _process.Dispose();
    }

    private async Task<T> NextAsync<T>(Func<T, bool> wanted, TimeSpan timeout)
        where T : IpcMessage
    {
        using var cancel = new CancellationTokenSource(timeout > TimeSpan.Zero ? timeout : TimeSpan.Zero);
        while (true)
        {
            IpcMessage message;
            try
            {
                message = await _received.Reader.ReadAsync(cancel.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"No {typeof(T).Name} from the worker within {timeout.TotalSeconds:0} s.");
            }
            catch (ChannelClosedException)
            {
                throw new InvalidOperationException($"The worker closed the pipe (exit code {(_process.HasExited ? _process.ExitCode : null)}).");
            }
            if (message is T typed && wanted(typed))
                return typed;
        }
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await _channel.ReceiveAsync().ConfigureAwait(false) is { } message)
            {
                switch (message)
                {
                    case StatusMessage status:
                        LastStatus = status;
                        break;
                    case StateMessage state:
                        LastState = state;
                        break;
                    case RecoveryMessage recovery:
                        lock (_recovery)
                            _recovery.Add(recovery);
                        break;
                }
                await _received.Writer.WriteAsync(message).ConfigureAwait(false);
            }
        }
        finally
        {
            _received.Writer.TryComplete();
        }
    }
}
