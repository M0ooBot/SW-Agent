using System.Globalization;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Watchdog;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Slots;

/// <summary>
/// What a slot's watchdog reads (SPEC/02 §5.2): the desktop, the bridge's one dialog reader, and the Application log (issue
/// #12); and what answers known informational dialogs (SPEC/11 §14).
/// </summary>
/// <param name="Windows">The desktop, through Win32.</param>
/// <param name="Reader">The dialog reader thread (shared by every slot).</param>
/// <param name="AppEvents">The Application log's SolidWorks crash and hang reports; null to read none.</param>
/// <param name="Acknowledger">The dialog acknowledger thread (the user desktop's is shared by every slot; a study slot has its own); null to answer none.</param>
/// <param name="OwnsAcknowledger">The slot disposes <paramref name="Acknowledger"/> with itself (a study slot's).</param>
/// <param name="OwnedInstance">The SolidWorks SW-Agent started for this slot (the study slot's), watched from its start; null for none.</param>
internal sealed record SlotWatching(IWindowSource Windows, DialogReader? Reader, IAppEventSource? AppEvents = null,
    DialogAcknowledger? Acknowledger = null, bool OwnsAcknowledger = false, InstanceRef? OwnedInstance = null);

/// <summary>What one slot is built from.</summary>
/// <param name="Id">The slot.</param>
/// <param name="Supervisor">Its worker settings (the launch names the slot).</param>
/// <param name="Pinned">The pin read at start (already checked to be running), or null.</param>
/// <param name="AllowedOnly">The Debug allow list (SPEC/02 §2): null for no limit, empty for nothing.</param>
/// <param name="PinRefused">Why this slot takes no pin (Debug <c>--sw-pid</c> wins over a pin, SPEC/02 §9.2), or null.</param>
/// <param name="Recycle">When its worker is recycled.</param>
/// <param name="PersistsPin">Whether its pin is written to <c>settings.json</c> (the product's <c>user</c> slot).</param>
/// <param name="ReservedInstance">The exact instance owned by a disposable test slot from bridge startup.</param>
internal sealed record SlotConfig(
    SlotId Id,
    SupervisorOptions Supervisor,
    InstanceRef? Pinned = null,
    IReadOnlyList<InstanceRef>? AllowedOnly = null,
    string? PinRefused = null,
    RecycleThresholds? Recycle = null,
    bool PersistsPin = false,
    InstanceRef? ReservedInstance = null);

/// <summary>
/// An instance slot (SPEC/02 §3.1, DESIGN.md §4.1): everything that serves one SolidWorks. Its worker
/// supervisor (start, restart cap, recovery, recycle), its job queue, its in-flight marker, and its instance choice:
/// the pin (tray, settings.json), the exclusions other slots' instances put on it (§3.3) and the Debug allow list
/// (§2), sent to the worker as <c>selection</c> changes. Its worker is recycled when it is idle and past a
/// threshold (§8); a pinned process that exits clears the pin (§9.2).
/// </summary>
internal sealed class InstanceSlot : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _choosing = new(1, 1);
    private readonly IBridgeLog _log;
    private readonly BridgeSettings? _settings;
    private readonly InflightMarker _inflight;
    private readonly Func<int, DateTimeOffset, bool?> _isRunning;
    private readonly RecycleThresholds _recycle;
    private readonly TimeProvider _time;
    private readonly SlotWatchdog? _watchdog;
    private readonly AppEventWatch? _appEvents;
    private readonly DialogAcknowledger? _acknowledger;
    private readonly bool _ownsAcknowledger;
    private readonly InstanceRef? _ownedInstance;
    private int? _recycledByThreshold; // the worker (pid) last recycled for a threshold
    private bool _recycleGaveUp; // a recycle did not bring the worker under the threshold: no more until it is under
    private InstanceRef? _pinned;
    private IReadOnlyList<InstanceRef> _excluded = [];
    private IReadOnlyList<InstanceRef>? _allowedOnly;

    /// <summary>Builds the slot; <see cref="Start"/> starts its first worker.</summary>
    /// <param name="config">What it is built from.</param>
    /// <param name="dataRoot">The data root (its in-flight marker).</param>
    /// <param name="job">The kill-on-close job its workers go into (null only in tests).</param>
    /// <param name="log">The bridge log.</param>
    /// <param name="time">The clock.</param>
    /// <param name="cut">The result cap.</param>
    /// <param name="drives">Mapped-drive answers for rendering paths for WSL callers.</param>
    /// <param name="scheduler">The queue timings.</param>
    /// <param name="settings">Where its pin is kept, when <see cref="SlotConfig.PersistsPin"/>.</param>
    /// <param name="isRunning">Whether a process with that id and start time runs (null: cannot tell).</param>
    /// <param name="watching">What its watchdog reads; null for no watchdog.</param>
    public InstanceSlot(SlotConfig config, DataRoot dataRoot, IProcessJob? job, IBridgeLog log, TimeProvider time, ResultCut cut, IPathSystem? drives,
        SchedulerOptions scheduler, BridgeSettings? settings, Func<int, DateTimeOffset, bool?> isRunning, SlotWatching? watching = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(dataRoot);
        Config = config;
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _settings = config.PersistsPin ? settings : null;
        _isRunning = isRunning ?? throw new ArgumentNullException(nameof(isRunning));
        _recycle = config.Recycle ?? RecycleThresholds.Default;
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _pinned = config.PinRefused is null ? config.Pinned : null;
        _allowedOnly = config.AllowedOnly;
        _inflight = new InflightMarker(dataRoot.InflightPath(config.Id), log);
        Supervisor = new WorkerSupervisor(config.Supervisor with { Launch = config.Supervisor.Launch with { Slot = config.Id } }, job, log, time, BuildLocked(), _inflight);
        Scheduler = new JobScheduler(Supervisor, log, drives, cut, time, scheduler);
        Supervisor.StatusReceived += OnStatus;
        Supervisor.InstancesReceived += OnInstances;
        Supervisor.Notice += Tell;
        if (watching is not null)
        {
            // SPEC/02 §5.2: one watchdog thread per slot, watching what the supervisor says; SPEC/11 §14: and, while nothing
            // is attached, the SolidWorks processes starting that the slot could attach to.
            _acknowledger = watching.Acknowledger;
            _ownsAcknowledger = watching.OwnsAcknowledger;
            _ownedInstance = watching.OwnedInstance;
            _watchdog = new SlotWatchdog(config.Id, Supervisor.WatchTarget, watching.Windows, watching.Reader, time, log,
                StartingTargets, _acknowledger, (pid, start) => IsOwned(new InstanceRef(pid, start)));
            _watchdog.Changed += Supervisor.OnWatchdog;
            _watchdog.Acknowledged += Supervisor.OnDialogAcknowledged;
            Supervisor.InstancesReceived += WakeWatchdog;
            if (watching.AppEvents is { } appEvents)
            {
                // Issue #12: crash and hang reports, on a thread of their own so the event log never delays the watchdog.
                _appEvents = new AppEventWatch(config.Id, Supervisor.WatchTarget, appEvents, time, log);
                _appEvents.Seen += Supervisor.OnAppEvents;
            }
            Supervisor.WatchTargetChanged += _watchdog.Wake;
        }
    }

    /// <summary>Raised with a line for the user (the tray's balloon): a pin cleared, a switch refused.</summary>
    public event Action<string>? Notice;

    /// <summary>The slot.</summary>
    public SlotId Id => Config.Id;

    /// <summary>What it was built from.</summary>
    public SlotConfig Config { get; }

    /// <summary>Its worker supervisor.</summary>
    public WorkerSupervisor Supervisor { get; }

    /// <summary>Its job queue.</summary>
    public JobScheduler Scheduler { get; }

    /// <summary>Starts the first worker: recovering when the previous bridge left an in-flight marker for a SolidWorks that still runs (SPEC/02 §4.1).</summary>
    public void Start()
    {
        var recover = _inflight.TakeAtStart(_isRunning);
        if (recover is { } predecessor && Excluded.Contains(new InstanceRef(predecessor.Pid, predecessor.Start)))
        {
            _log.Event("slot.recoveryExcluded", $"{Id}: the prior call's SolidWorks instance belongs to another slot");
            recover = null;
        }
        Supervisor.Start(recover);
        _watchdog?.Start();
        _appEvents?.Start();
    }

    /// <summary>
    /// Tray Stop now (SPEC/02 §6; the Debug <c>stop-now</c> command calls this too): kills the running job's worker and
    /// runs recovery as a deadline kill does; the job ends <c>cancelled</c>, "stopped from the tray". While a dialog
    /// holds the call, the kill waits for it to close first, and the user is told which.
    /// </summary>
    /// <returns>Null once the worker has been stopped; else why not (no call runs, the call finished meanwhile).</returns>
    public Task<string?> StopNowAsync()
    {
        if (Scheduler.Running is not { } job)
            return Task.FromResult<string?>("no call is running");
        _log.Event("slot.stopNow", $"{Id}: {job.Id} {job.Request.Tool}");
        return Supervisor.StopNowAsync(job.Id);
    }

    /// <summary>
    /// Pins the slot to an instance, or (null) back to Automatic (SPEC/02 §9.2): written to settings.json, sent to the
    /// worker, which switches between jobs. A switch the worker refuses (entries left in the current instance) puts
    /// the old choice back, and the user is told why.
    /// </summary>
    /// <param name="pin">The instance, or null for Automatic.</param>
    /// <returns>Null when the worker works by the new choice; else why not.</returns>
    public async Task<string?> PinAsync(InstanceRef? pin)
    {
        if (Id == SlotId.Study)
            return "The study slot has a fixed owned process generation.";
        if (pin is not null && Config.PinRefused is { } refused)
            return refused;
        await _choosing.WaitAsync().ConfigureAwait(false);
        try
        {
            InstanceRef? previous;
            SelectionMessage next;
            lock (_gate)
            {
                if (pin is not null && _excluded.Contains(pin))
                    return string.Create(CultureInfo.InvariantCulture, $"SolidWorks PID {pin.Pid} is used by another slot");
                previous = _pinned;
                _pinned = pin;
                next = BuildLocked();
            }
            _settings?.SetPinned(Id, pin);
            _log.Event("slot.pin", $"{Id}: {(pin is null ? "Automatic" : Endpoints.FormatInstance(pin.Pid, pin.Start))}");
            var result = await Supervisor.ChangeSelectionAsync(next).ConfigureAwait(false);
            if (result.Applied)
                return null;

            // The worker keeps the pin it had (SPEC/02 §9.2): so does the slot, and the user is told why.
            SelectionMessage kept;
            lock (_gate)
            {
                if (_pinned == pin)
                    _pinned = previous;
                kept = BuildLocked();
            }
            Supervisor.KeepSelection(next, kept);
            _settings?.SetPinned(Id, previous);
            var why = result.Reason ?? "the worker did not take it";
            _log.Event("slot.switchRefused", $"{Id}: {why}");
            Tell($"SolidWorks instance not switched: {why}");
            return why;
        }
        finally
        {
            _choosing.Release();
        }
    }

    /// <summary>The Debug allow list (SPEC/02 §2), changed: the worker sees, ranks and binds only these instances.</summary>
    /// <param name="allowed">The instances; empty for none.</param>
    /// <returns>Null once the worker has the new list; else why not.</returns>
    public async Task<string?> AllowOnlyAsync(IReadOnlyList<InstanceRef> allowed)
    {
        ArgumentNullException.ThrowIfNull(allowed);
        await _choosing.WaitAsync().ConfigureAwait(false);
        try
        {
            SelectionMessage next;
            lock (_gate)
            {
                _allowedOnly = [.. allowed];
                next = BuildLocked();
            }
            var result = await Supervisor.ChangeSelectionAsync(next).ConfigureAwait(false);
            return result.Applied ? null : result.Reason ?? "the worker did not take it";
        }
        finally
        {
            _choosing.Release();
        }
    }

    /// <summary>The instances other slots own (SPEC/02 §3.3): never ranked, never bound by this slot's worker. Kept at once, sent in the background.</summary>
    /// <param name="excluded">The instances.</param>
    public void Exclude(IReadOnlyList<InstanceRef> excluded) => AfterExclusion(SetExclusion(excluded));

    /// <summary>The exclusions as the slot has them now (what its next <c>selection</c> carries).</summary>
    public IReadOnlyList<InstanceRef> Excluded
    {
        get
        {
            lock (_gate)
                return _excluded;
        }
    }

    /// <summary>
    /// The first half of <see cref="Exclude"/>: keeps the list at once, never blocking (the caller holds the lock that
    /// orders exclusions between slots, SPEC/02 §3.3). <see cref="AfterExclusion"/> does the rest outside it.
    /// </summary>
    /// <param name="excluded">The instances.</param>
    /// <returns>What <see cref="AfterExclusion"/> has to do: null when nothing changed.</returns>
    internal ExclusionChange? SetExclusion(IReadOnlyList<InstanceRef> excluded)
    {
        ArgumentNullException.ThrowIfNull(excluded);
        lock (_gate)
        {
            if (_excluded.SequenceEqual(excluded))
                return null;
            _excluded = [.. excluded];
            if (_pinned is not { } pin || !_excluded.Contains(pin))
                return new ExclusionChange(false);
            _pinned = null; // another slot owns it now: exclusions win over a pin
            return new ExclusionChange(true);
        }
    }

    /// <summary>The second half of <see cref="Exclude"/>: the dropped pin written and told, the choice sent in the background.</summary>
    /// <param name="change">What <see cref="SetExclusion"/> returned.</param>
    internal void AfterExclusion(ExclusionChange? change)
    {
        if (change is null)
            return;
        if (change.PinDropped)
        {
            _settings?.SetPinned(Id, null);
            Tell("The pinned SolidWorks is used by another slot; back to Automatic");
        }
        _ = SendChoiceAsync();
    }

    /// <summary>Tray Restart worker (SPEC/02 §8): now if idle, else after the running job.</summary>
    /// <returns>Null once the new worker is ready; else why not.</returns>
    public Task<string?> RestartWorkerAsync() => Supervisor.RecycleAsync("Restart worker");

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        Supervisor.StatusReceived -= OnStatus;
        Supervisor.InstancesReceived -= OnInstances;
        Supervisor.Notice -= Tell;
        Scheduler.Dispose();
        await Supervisor.DisposeAsync().ConfigureAwait(false); // the watchdog runs until the worker is gone: a kill may wait for a dialog
        if (_watchdog is not null)
        {
            Supervisor.WatchTargetChanged -= _watchdog.Wake;
            Supervisor.InstancesReceived -= WakeWatchdog;
            _watchdog.Changed -= Supervisor.OnWatchdog;
            _watchdog.Acknowledged -= Supervisor.OnDialogAcknowledged;
            _watchdog.Dispose();
        }
        if (_ownsAcknowledger)
            _acknowledger?.Dispose();
        if (_appEvents is not null)
        {
            _appEvents.Seen -= Supervisor.OnAppEvents;
            _appEvents.Dispose();
        }
        _choosing.Dispose();
    }

    // Sends the slot's choice as it is now (whatever changed it last), after any change being made.
    internal async Task<bool> SendChoiceAsync()
    {
        try
        {
            await _choosing.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return false; // the bridge is stopping
        }
        try
        {
            SelectionMessage next;
            lock (_gate)
                next = BuildLocked();
            return (await Supervisor.ChangeSelectionAsync(next).ConfigureAwait(false)).Applied;
        }
        finally
        {
            ReleaseChoosing();
        }
    }

    // SPEC/02 §8: an idle worker past a threshold is recycled. Not within StableUptime of its ready (a fresh worker is
    // never recycled for what it starts with), once per worker, and once only when the recycle did not help: a worker
    // that is still past the threshold after one is left alone, logged, until a status under it.
    private void OnStatus(StatusMessage status)
    {
        var due = _recycle.Due(status.PrivateBytes, status.ScriptsLoaded);
        var snapshot = Supervisor.Snapshot();
        bool giveUp;
        lock (_gate)
        {
            if (!due)
            {
                _recycledByThreshold = null;
                _recycleGaveUp = false;
                return;
            }
            if (_recycleGaveUp || !Scheduler.IsIdle || snapshot.State != BridgeState.Ready || snapshot.WorkerPid is not { } pid
                || snapshot.ReadyAt is not { } readyAt || _time.GetUtcNow() - readyAt < Config.Supervisor.StableUptime
                || _recycledByThreshold == pid)
                return;
            giveUp = _recycledByThreshold is not null; // the last recycle's new worker is past it too
            if (giveUp)
                _recycleGaveUp = true;
            else
                _recycledByThreshold = pid;
        }
        var what = string.Create(CultureInfo.InvariantCulture, $"{status.PrivateBytes / (1024 * 1024)} MB private and {status.ScriptsLoaded} scripts loaded (thresholds {_recycle.PrivateBytes / (1024 * 1024)} MB, {_recycle.ScriptsLoaded})");
        if (giveUp)
        {
            _log.Event("worker.recycleGaveUp", $"{Id}: the worker is past its threshold again after a recycle ({what}); not recycled again until it is under it");
            return;
        }
        _ = Supervisor.RecycleAsync("idle with " + what);
    }

    // SPEC/02 §9.2: a pin is to a process; when it exits, the pin goes.
    private void OnInstances(InstancesMessage instances)
    {
        InstanceRef? pin;
        lock (_gate)
            pin = _pinned;
        if (pin is null || _isRunning(pin.Pid, pin.Start) != false)
            return;
        _ = ClearGonePinAsync(pin);
    }

    private async Task ClearGonePinAsync(InstanceRef gone)
    {
        try
        {
            await _choosing.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        try
        {
            SelectionMessage next;
            lock (_gate)
            {
                if (_pinned != gone)
                    return;
                _pinned = null;
                next = BuildLocked();
            }
            _settings?.SetPinned(Id, null);
            _log.Event("slot.pinCleared", $"{Id}: SolidWorks PID {gone.Pid} exited");
            Tell("Pinned SolidWorks closed; back to Automatic");
            _ = await Supervisor.ChangeSelectionAsync(next).ConfigureAwait(false);
        }
        finally
        {
            ReleaseChoosing();
        }
    }

    private void ReleaseChoosing()
    {
        try
        {
            _choosing.Release();
        }
        catch (ObjectDisposedException)
        {
            // the bridge is stopping
        }
    }

    private void Tell(string line)
    {
        try
        {
            Notice?.Invoke(line);
        }
#pragma warning disable CA1031 // A listener must not break the slot.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.Event("slot.listenerFailed", $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Whether the slot's acknowledger is answering this dialog, or has pressed it and it is closing (SPEC/11 §14): the
    /// study slot waits for it rather than failing at the sight of it.
    /// </summary>
    /// <param name="hwnd">The dialog.</param>
    /// <returns>True while it is.</returns>
    public bool AcknowledgingDialog(nint hwnd) => _acknowledger?.IsHandling(hwnd) == true;

    // SPEC/11 §14: what the startup watch looks at while nothing is attached: the starting processes the worker reports,
    // and the SolidWorks SW-Agent started for this slot from its first moment (before the worker's first report).
    private StartingTargets StartingTargets()
    {
        var targets = Supervisor.StartingTargets();
        var own = _ownedInstance ?? Config.ReservedInstance;
        if (own is not { } instance || targets.Reported.Contains(instance) || _isRunning(instance.Pid, instance.Start) == false)
            return targets;
        return new([instance, .. targets.Reported], [.. targets.Beside.Where(i => i != instance)]);
    }

    // A SolidWorks SW-Agent started: the study slot's own, or the disposable instance of a test slot. A test slot's
    // reservation comes from the Debug --test-slot-sw-pid it was given, which must name a disposable SolidWorks the test
    // started (DESIGN.md §7.3): an owned-only entry may answer one button of several there.
    private bool IsOwned(InstanceRef instance) => instance == _ownedInstance || instance == Config.ReservedInstance;

    private void WakeWatchdog(InstancesMessage _) => _watchdog?.Wake();

    // Holds _gate (or runs in the constructor). Exclusions win over a pin (another slot owns that instance, SPEC/02 §3.3).
    private SelectionMessage BuildLocked()
    {
        IReadOnlyList<InstanceRef>? allowed = _allowedOnly is null ? null : [.. _allowedOnly];
        if (Config.ReservedInstance is { } reserved)
            allowed = _allowedOnly is null || _allowedOnly.Contains(reserved) ? [reserved] : [];
        return new([.. _excluded], _pinned is { } pin && _excluded.Contains(pin) ? null : _pinned, allowed);
    }
}

/// <summary>What a slot's exclusions changing leaves to do outside the lock that orders them (<see cref="InstanceSlot.AfterExclusion"/>).</summary>
/// <param name="PinDropped">The pin was to an instance another slot now owns, and was dropped.</param>
internal sealed record ExclusionChange(bool PinDropped);
