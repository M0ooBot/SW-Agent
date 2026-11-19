using System.Globalization;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Slots;

/// <summary>What one slot is built from.</summary>
/// <param name="Id">The slot.</param>
/// <param name="Supervisor">Its worker settings (the launch names the slot).</param>
/// <param name="Pinned">The pin read at start (already checked to be running), or null.</param>
/// <param name="AllowedOnly">The Debug allow list (SPEC/02 §2): null for no limit, empty for nothing.</param>
/// <param name="PinRefused">Why this slot takes no pin (Debug <c>--sw-pid</c> wins over a pin, SPEC/02 §9.2), or null.</param>
/// <param name="Recycle">When its worker is recycled.</param>
/// <param name="PersistsPin">Whether its pin is written to <c>settings.json</c> (the product's <c>user</c> slot).</param>
internal sealed record SlotConfig(
    SlotId Id,
    SupervisorOptions Supervisor,
    InstanceRef? Pinned = null,
    IReadOnlyList<InstanceRef>? AllowedOnly = null,
    string? PinRefused = null,
    RecycleThresholds? Recycle = null,
    bool PersistsPin = false);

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
    public InstanceSlot(SlotConfig config, DataRoot dataRoot, IProcessJob? job, IBridgeLog log, TimeProvider time, ResultCut cut, IPathSystem? drives,
        SchedulerOptions scheduler, BridgeSettings? settings, Func<int, DateTimeOffset, bool?> isRunning)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(dataRoot);
        Config = config;
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _settings = config.PersistsPin ? settings : null;
        _isRunning = isRunning ?? throw new ArgumentNullException(nameof(isRunning));
        _recycle = config.Recycle ?? RecycleThresholds.Default;
        _pinned = config.PinRefused is null ? config.Pinned : null;
        _allowedOnly = config.AllowedOnly;
        _inflight = new InflightMarker(dataRoot.InflightPath(config.Id), log);
        Supervisor = new WorkerSupervisor(config.Supervisor with { Launch = config.Supervisor.Launch with { Slot = config.Id } }, job, log, time, BuildLocked(), _inflight);
        Scheduler = new JobScheduler(Supervisor, log, drives, cut, time, scheduler);
        Supervisor.StatusReceived += OnStatus;
        Supervisor.InstancesReceived += OnInstances;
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
    public void Start() => Supervisor.Start(_inflight.TakeAtStart(_isRunning));

    /// <summary>
    /// Pins the slot to an instance, or (null) back to Automatic (SPEC/02 §9.2): written to settings.json, sent to the
    /// worker, which switches between jobs. A switch the worker refuses (entries left in the current instance) puts
    /// the old choice back, and the user is told why.
    /// </summary>
    /// <param name="pin">The instance, or null for Automatic.</param>
    /// <returns>Null when the worker works by the new choice; else why not.</returns>
    public async Task<string?> PinAsync(InstanceRef? pin)
    {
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
    public void Exclude(IReadOnlyList<InstanceRef> excluded)
    {
        ArgumentNullException.ThrowIfNull(excluded);
        var pinDropped = false;
        lock (_gate)
        {
            if (_excluded.SequenceEqual(excluded))
                return;
            _excluded = [.. excluded];
            if (_pinned is { } pin && _excluded.Contains(pin))
            {
                _pinned = null; // another slot owns it now: exclusions win over a pin
                pinDropped = true;
            }
        }
        if (pinDropped)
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
        Scheduler.Dispose();
        await Supervisor.DisposeAsync().ConfigureAwait(false);
        _choosing.Dispose();
    }

    // Sends the slot's choice as it is now (whatever changed it last), after any change being made.
    private async Task SendChoiceAsync()
    {
        try
        {
            await _choosing.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return; // the bridge is stopping
        }
        try
        {
            SelectionMessage next;
            lock (_gate)
                next = BuildLocked();
            _ = await Supervisor.ChangeSelectionAsync(next).ConfigureAwait(false);
        }
        finally
        {
            ReleaseChoosing();
        }
    }

    // SPEC/02 §8: an idle worker past a threshold is recycled.
    private void OnStatus(StatusMessage status)
    {
        if (!_recycle.Due(status.PrivateBytes, status.ScriptsLoaded) || !Scheduler.IsIdle || Supervisor.Snapshot().State != BridgeState.Ready)
            return;
        var why = string.Create(CultureInfo.InvariantCulture, $"idle with {status.PrivateBytes / (1024 * 1024)} MB private and {status.ScriptsLoaded} scripts loaded (thresholds {_recycle.PrivateBytes / (1024 * 1024)} MB, {_recycle.ScriptsLoaded})");
        _ = Supervisor.RecycleAsync(why);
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

    // Holds _gate (or runs in the constructor). Exclusions win over a pin (another slot owns that instance, SPEC/02 §3.3).
    private SelectionMessage BuildLocked() =>
        new([.. _excluded], _pinned is { } pin && _excluded.Contains(pin) ? null : _pinned, _allowedOnly is null ? null : [.. _allowedOnly]);
}
