using SolidWorks.Interop.sldworks;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ComponentModel;
using SwAgent.Core.Ipc;
using SwAgent.Host.Logging;
using SwAgent.Host.Sta;
using SwAgent.Internal;

namespace SwAgent.Host.Connection;

/// <summary>
/// The worker's SolidWorks connection and its state machine (DESIGN.md §7.1; SPEC/01 §5.2, Phase A
/// subset): <see cref="ConnectionState.NoSolidWorks"/>, <see cref="ConnectionState.Attached"/>,
/// <see cref="ConnectionState.Lost"/>. Attaches through <see cref="ISolidWorksFinder"/> (the Running
/// Object Table by moniker only, never a ProgID, never a launch), polls every 2 s while there is
/// none, watches the attached process, and on loss releases the connection on the STA thread and
/// goes back to <see cref="ConnectionState.NoSolidWorks"/>, from where it attaches again when a
/// usable SolidWorks appears.
/// </summary>
/// <remarks>
/// <see cref="StateChanged"/> is raised on the thread that made the change, outside any lock. The
/// application object (<see cref="AttachedInstance.App"/>) is used and released on the STA thread only.
/// </remarks>
internal sealed class SolidWorksConnection : IDisposable
{
    /// <summary>How often the worker looks for SolidWorks while it has none (SPEC/01 §5.2).</summary>
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(2);

    private readonly StaRunner _sta;
    private readonly ISolidWorksFinder _finder;
    private readonly int? _pinnedPid;
    private readonly IWorkerLog _log;
    private readonly Func<AttachedInstance, Action, IDisposable?> _watchExit;
    private readonly Func<AttachedInstance, bool> _hung;
    private readonly object _gate = new();
    private ConnectionState _state = ConnectionState.NoSolidWorks;
    private AttachedInstance? _instance;
    private IDisposable? _exitWatch;
    private string? _lastReason;
    private bool _disposed;

    /// <summary>Creates the connection, not yet attached.</summary>
    /// <param name="sta">The STA thread every COM call runs on.</param>
    /// <param name="finder">Finds the instance to attach to.</param>
    /// <param name="pinnedPid">The only process id allowed (<c>--sw-pid</c>, Debug builds), or null.</param>
    /// <param name="log">The worker log.</param>
    /// <param name="watchExit">
    /// Starts watching an attached instance's process and calls the action once when it exits;
    /// returns what stops the watch. Null watches the real process.
    /// </param>
    /// <param name="hung">Whether an instance's main window is hung. Null asks Windows.</param>
    public SolidWorksConnection(
        StaRunner sta,
        ISolidWorksFinder finder,
        int? pinnedPid,
        IWorkerLog log,
        Func<AttachedInstance, Action, IDisposable?>? watchExit = null,
        Func<AttachedInstance, bool>? hung = null)
    {
        ArgumentNullException.ThrowIfNull(sta);
        ArgumentNullException.ThrowIfNull(finder);
        ArgumentNullException.ThrowIfNull(log);
        _sta = sta;
        _finder = finder;
        _pinnedPid = pinnedPid;
        _log = log;
        _watchExit = watchExit ?? WatchProcessExit;
        _hung = hung ?? MainWindowHung;
    }

    /// <summary>Raised after every state change, with the message the bridge is sent.</summary>
    public event Action<StateMessage>? StateChanged;

    /// <summary>The current state.</summary>
    public ConnectionState State
    {
        get
        {
            lock (_gate)
                return _state;
        }
    }

    /// <summary>The attached instance, or null when not attached. Use its <see cref="AttachedInstance.App"/> on the STA thread only.</summary>
    public AttachedInstance? Instance
    {
        get
        {
            lock (_gate)
                return _state == ConnectionState.Attached ? _instance : null;
        }
    }

    /// <summary>The state as the bridge is told it.</summary>
    /// <returns>The state message.</returns>
    public StateMessage Describe()
    {
        lock (_gate)
            return Message(_state, _instance);
    }

    /// <summary>
    /// Looks for SolidWorks and attaches when one is usable. Does nothing unless the state is
    /// <see cref="ConnectionState.NoSolidWorks"/>. STA thread only.
    /// </summary>
    /// <returns>Whether the connection is attached afterwards.</returns>
    public bool TryAttach() => TryAttach(null);

    /// <summary>
    /// As <see cref="TryAttach()"/>, but looks only at the SolidWorks with process id
    /// <paramref name="onlyPid"/> when it is given (a recovering worker waiting for its predecessor's
    /// instance); <c>--sw-pid</c>, when set, still wins. STA thread only.
    /// </summary>
    /// <param name="onlyPid">The only process id to bind, or null to rank every instance.</param>
    /// <returns>Whether the connection is attached afterwards.</returns>
    public bool TryAttach(int? onlyPid)
    {
        RequireSta();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state != ConnectionState.NoSolidWorks)
                return _state == ConnectionState.Attached;
        }

        var (found, reason) = _finder.Find(_pinnedPid ?? onlyPid);
        if (found is null)
        {
            if (reason != _lastReason)
                _log.Event("attach.none", reason);
            _lastReason = reason;
            return false;
        }
        return Adopt(found);
    }

    /// <summary>
    /// Ranks again while attached (SPEC/02 §9.2: the slot's instance choice changed), with the attached
    /// instance as a candidate as it is (never bound a second time): when it is chosen again it is kept,
    /// with no state change; otherwise it is let go (<see cref="ConnectionState.NoSolidWorks"/> is
    /// reported) and the chosen one, if any, attached. Not attached, it is <see cref="TryAttach()"/>.
    /// STA thread only.
    /// </summary>
    /// <param name="why">Why the instance is let go, for the log.</param>
    /// <returns>Whether the attached instance was kept.</returns>
    public bool Reattach(string why)
    {
        RequireSta();
        AttachedInstance? current;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            current = _state == ConnectionState.Attached ? _instance : null;
        }
        if (current is null)
        {
            TryAttach();
            return false;
        }

        var (found, reason) = _finder.Find(_pinnedPid, current);
        if (found is not null && found.Pid == current.Pid && found.Started == current.Started)
        {
            if (!ReferenceEquals(found.App, current.App))
                ComObjects.ReleaseFinal(found.App);
            _log.Event("attach.kept", $"pid={current.Pid}: ranked first again ({reason})");
            return true;
        }
        Leave(why);
        if (found is null)
        {
            _lastReason = reason;
            _log.Event("attach.none", reason);
            return false;
        }
        _ = Adopt(found);
        return false;
    }

    // Takes a found instance as the attached one and announces it.
    private bool Adopt(AttachedInstance found)
    {
        _lastReason = null;

        // The watch starts before anything is announced, so an exit is never missed; an exit seen
        // before Attached is announced is reported right after it, so the bridge sees the two in order.
        var exitedEarly = false;
        var announced = false;
        var watch = _watchExit(found, () =>
        {
            lock (_gate)
            {
                if (!announced)
                {
                    exitedEarly = true;
                    return;
                }
            }
            ReportLost(found, "its process exited");
        });
        if (!(found.Selection?.TryAdopt(found, Commit) ?? Commit(strict: false)))
        {
            watch?.Dispose();
            ComObjects.ReleaseFinal(found.App);
            _log.Event("attach.none", $"PID {found.Pid} is no longer an allowed running generation.");
            return false;
        }
        _log.Event("attach.done", $"pid={found.Pid} started={found.Started:O} revision={found.Revision}");
        Raise(Message(ConnectionState.Attached, found));
        bool lostMeanwhile;
        lock (_gate)
        {
            announced = true;
            lostMeanwhile = exitedEarly;
        }
        if (lostMeanwhile)
            ReportLost(found, "its process exited while it was being attached");
        return true;

        bool Commit(bool strict)
        {
            lock (_gate)
            {
                if (strict && exitedEarly)
                    return false;
                _instance = found;
                _exitWatch = watch;
                _state = ConnectionState.Attached;
                return true;
            }
        }
    }

    /// <summary>
    /// Records that <paramref name="instance"/> is gone (its process exited, or a call failed with
    /// a disconnect). The state becomes <see cref="ConnectionState.Lost"/> at once; the connection
    /// is released on the STA thread after the work already queued there (the job in flight), and
    /// the state then becomes <see cref="ConnectionState.NoSolidWorks"/>. Any thread; repeated
    /// reports are ignored.
    /// </summary>
    /// <param name="instance">The instance that was lost; a report about an earlier instance is ignored.</param>
    /// <param name="why">What showed it, for the log.</param>
    public void ReportLost(AttachedInstance instance, string why)
    {
        ArgumentNullException.ThrowIfNull(instance);
        lock (_gate)
        {
            if (_state != ConnectionState.Attached || !ReferenceEquals(_instance, instance))
                return;
            _state = ConnectionState.Lost;
        }
        _log.Event("attach.lost", $"pid={instance.Pid}: {why}");
        Raise(Message(ConnectionState.Lost, instance));
        try
        {
            _ = _sta.RunAsync(() => Release(instance));
        }
        catch (ObjectDisposedException)
        {
            // stopping: the process is exiting anyway
        }
    }

    /// <summary>How long a rejected probe call is retried: a SolidWorks that stays busy longer has not answered.</summary>
    private static readonly TimeSpan ProbeWindow = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Whether SolidWorks is still there after a failure whose only disconnect is RPC_E_DISCONNECTED, which a closed document
    /// gives for its own objects. The one place that decides it (<see cref="Answers"/>); any other failure leaves it lost.
    /// A yes is recorded on the exception (<see cref="ComErrors.IsDocumentClosed"/>).
    /// </summary>
    /// <param name="instance">The instance the job is bound to.</param>
    /// <param name="error">What failed.</param>
    /// <returns>True when the connection is to be kept.</returns>
    public bool SurvivedDisconnect(AttachedInstance instance, Exception error)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(error);
        if (!ComErrors.IsObjectDisconnect(error) || !Answers(instance))
            return false;
        ComErrors.MarkDocumentClosed(error);
        _log.Event("attach.documentDisconnected", $"pid={instance.Pid}: SolidWorks answered after a disconnected object");
        return true;
    }

    /// <summary>
    /// Whether the attached instance answers now: asked for its process id on the STA thread, unless its main window is hung.
    /// A call that fails or stays rejected, another process answering, or an exit seen meanwhile is no.
    /// </summary>
    /// <param name="instance">The instance.</param>
    public bool Answers(AttachedInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        if (!_sta.IsCurrentThread || !ReferenceEquals(Instance, instance) || instance.App is not ISldWorks app || _hung(instance))
            return false;
        try
        {
            using var window = _sta.Filter.Brief(ProbeWindow);
            if (app.GetProcessID() != instance.Pid)
                return false;
        }
#pragma warning disable CA1031 // Whatever the call failed with, SolidWorks has not answered.
        catch (Exception failed)
#pragma warning restore CA1031
        {
            _log.Event("attach.probeFailed", $"pid={instance.Pid}: {failed.GetType().Name} {ComErrors.Hex(failed.HResult)}");
            return false;
        }
        return ReferenceEquals(Instance, instance);
    }

    /// <summary>
    /// Waits up to <paramref name="window"/> for the instance to be let go. A SolidWorks that is shutting down closes its
    /// documents first and still answers; its exit follows. Any thread but the STA's work is not needed.
    /// </summary>
    /// <param name="instance">The instance.</param>
    /// <param name="window">How long to wait.</param>
    /// <returns>True when it is no longer the attached instance.</returns>
    public async Task<bool> LostWithinAsync(AttachedInstance instance, TimeSpan window)
    {
        var waited = Stopwatch.StartNew();
        while (ReferenceEquals(Instance, instance))
        {
            if (waited.Elapsed >= window)
                return false;
            await Task.Delay(TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
        }
        return true;
    }

    // Asked of Windows, not of SolidWorks. A process or window that cannot be looked at is not called hung: the call tells.
    private static bool MainWindowHung(AttachedInstance instance)
    {
        try
        {
            using var process = Process.GetProcessById(instance.Pid);
            var window = process.MainWindowHandle;
            return window != 0 && IsHungAppWindow(window);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsHungAppWindow(nint window);

    /// <summary>Looks for SolidWorks every <paramref name="interval"/> while there is none, until cancelled.</summary>
    /// <param name="interval">The polling interval.</param>
    /// <param name="cancellationToken">Stops the loop.</param>
    /// <returns>A task that ends when the loop stops.</returns>
    public async Task RunAttachLoopAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (State == ConnectionState.NoSolidWorks)
            {
                try
                {
                    await _sta.RunAsync(TryAttach).ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
#pragma warning disable CA1031 // A failed look must not end the loop; the next one may succeed.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    _log.Event("attach.failed", $"{ex.GetType().Name}: {ex.Message}");
                }
            }
            try
            {
                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Lets go of the attached instance and reports <see cref="ConnectionState.NoSolidWorks"/>: the slot's
    /// instance choice changed (SPEC/02 §9.2, §3.3) and the worker attaches by the new choice next. Does
    /// nothing unless attached. STA thread only.
    /// </summary>
    /// <param name="why">Why, for the log.</param>
    public void Leave(string why)
    {
        RequireSta();
        AttachedInstance? instance;
        IDisposable? watch;
        lock (_gate)
        {
            if (_state != ConnectionState.Attached || _instance is null)
                return;
            instance = _instance;
            watch = _exitWatch;
            _instance = null;
            _exitWatch = null;
            _state = ConnectionState.NoSolidWorks;
        }
        watch?.Dispose();
        ComObjects.ReleaseFinal(instance.App);
        _lastReason = null;
        _log.Event("attach.left", $"pid={instance.Pid}: {why}");
        Raise(Message(ConnectionState.NoSolidWorks, null));
    }

    /// <summary>Releases the connection without reporting a state change (the worker is exiting). STA thread only.</summary>
    public void Detach()
    {
        RequireSta();
        AttachedInstance? instance;
        IDisposable? watch;
        lock (_gate)
        {
            instance = _instance;
            watch = _exitWatch;
            _instance = null;
            _exitWatch = null;
            _state = ConnectionState.NoSolidWorks;
        }
        watch?.Dispose();
        if (instance is not null)
        {
            ComObjects.ReleaseFinal(instance.App);
            _log.Event("attach.detached", $"pid={instance.Pid}");
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        IDisposable? watch;
        lock (_gate)
        {
            _disposed = true;
            watch = _exitWatch;
            _exitWatch = null;
        }
        watch?.Dispose();
    }

    private void Release(AttachedInstance instance)
    {
        IDisposable? watch;
        lock (_gate)
        {
            if (!ReferenceEquals(_instance, instance))
                return;
            watch = _exitWatch;
            _instance = null;
            _exitWatch = null;
            _state = ConnectionState.NoSolidWorks;
        }
        watch?.Dispose();
        ComObjects.ReleaseFinal(instance.App);
        Raise(Message(ConnectionState.NoSolidWorks, null));
    }

    private void Raise(StateMessage message)
    {
        try
        {
            StateChanged?.Invoke(message);
        }
#pragma warning disable CA1031 // A listener's failure must not leave the state machine half-way through a change.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.Event("state.listenerFailed", $"{message.State}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void RequireSta()
    {
        if (!_sta.IsCurrentThread)
            throw new InvalidOperationException("The SolidWorks connection is used on its STA thread only.");
    }

    private static StateMessage Message(ConnectionState state, AttachedInstance? instance) => state switch
    {
        ConnectionState.Attached => new StateMessage(state, instance!.Pid, instance.Started, instance.Revision),
        ConnectionState.Lost => new StateMessage(state, instance?.Pid),
        _ => new StateMessage(ConnectionState.NoSolidWorks),
    };

    /// <summary>
    /// Watches the real process: the one with that id and start time (a reused id is not it). A
    /// process that cannot be watched, or has already exited, counts as exited.
    /// </summary>
    private static Process? WatchProcessExit(AttachedInstance instance, Action onExit)
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById(instance.Pid);
            if (new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero) != instance.Started)
            {
                process.Dispose();
                onExit();
                return null;
            }
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => onExit();
            if (process.HasExited)
                onExit();
            return process;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            process?.Dispose();
            onExit();
            return null;
        }
    }
}
