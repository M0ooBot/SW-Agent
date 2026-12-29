using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Safety;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Status;
using SwAgent.Bridge.Timing;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Watchdog;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Journal;
using SwAgent.Core.Paths;
using SwAgent.Core.Processes;
using SwAgent.Core.Safety;

namespace SwAgent.Bridge;

/// <summary>
/// The bridge without its tray (DESIGN.md §4, SPEC/01 §5, SPEC/02 §3): the agent pipe and its MCP sessions, the
/// instance slots (each with its worker supervisor and job queue), the knowledge tools and their updater (SPEC/03 §13,
/// §17: <see cref="Knowledge"/>, whose actions the tray and the Debug pipe commands both call), <c>kit_help</c>, the result
/// cap, the timing log and <c>status.json</c>, wired together. UI-free: the tray shows the <c>user</c> slot's state
/// and calls <see cref="Retry"/>, <see cref="StopNowAsync"/>, <see cref="RestartWorkerAsync"/>, <see cref="PinAsync"/>,
/// <see cref="QuitByUser"/> and <see cref="StopAsync"/>, the handlers the Debug pipe commands call too; tests build it with a fake worker and
/// their own pipe name. A quit, from whatever asks for it (tray Quit, the quit event, a Debug pipe command), is
/// raised as <see cref="QuitRequested"/> for the application to end.
/// </summary>
internal sealed class BridgeHost : IAsyncDisposable
{
    /// <summary>Ordinary results older than this are pruned at start (SPEC/01 §5.1).</summary>
    public static readonly TimeSpan ResultRetention = TimeSpan.FromDays(7);

    private readonly IBridgeLog _log;
    private readonly WorkerJob? _job; // disposed last: it ends any worker still running
    private readonly KnowledgeService _knowledge;
    private readonly StatusFile _status;
    private readonly MonitorFlagWatch _flagWatch;
    private readonly MonitorFlags _monitorFlags;
    private readonly List<IDisposable> _jobEnds = [];
    private readonly DialogReader _dialogReader; // one MTA thread for every slot's dialogs (SPEC/02 §5.2)
    private readonly DialogAcknowledger _dialogAcknowledger; // one MTA thread answering known informational dialogs on the user's desktop (SPEC/11 §14)
    private readonly int _pid = Environment.ProcessId;
    private readonly DateTimeOffset _processStart = ProcessStart();
    private int _observeQueued;
    private int _observeDirty;
    private readonly AgentPipeServer _pipeServer;
    private readonly CancellationTokenSource _stop = new();
    private readonly DataRoot _dataRoot;
    private readonly ExtensionLifecycle _extensions;
    private readonly ClientJobLedger _serviceLedger;
    private readonly ExtensionCatalog _extensionCatalog;
    private readonly Lock _toolsJsonGate = new();
    private readonly TimeProvider _time;
    private readonly InstanceSlot? _externalStudySlot;
    private Task? _pipeTask;
    private readonly Lock _stopGate = new();
    private Task? _stopTask; // guarded by _stopGate: every caller awaits the one stop
    private int _quitRequested;
    private readonly UpdateAdmission _updateAdmission = new();
    private readonly TaskCompletionSource _trialCommitted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Builds the bridge.</summary>
    /// <param name="config">What to build it from.</param>
    public BridgeHost(BridgeConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _dataRoot = config.DataRoot;
        _log = config.Log;
        _time = config.Time;
        _externalStudySlot = config.StudyWorker;
        _job = config.UseJobObject ? new WorkerJob() : null;
        BridgeElevated = config.BridgeElevated;
        var cut = new ResultCut(_dataRoot.ResultsDir, config.Drives);
        Settings = new BridgeSettings(_dataRoot.SettingsJsonPath, _log);
        SafetyMode = new SafetyModeSetting(Settings, _dataRoot.SafetyModeRecordPath, _log, config.Time);
        // The tray-held setting decides everywhere; only a test host substitutes a fixed mode.
        ISafetyModeSource safetyModes = config.SafetyModeOverride ?? SafetyMode;
        _dialogReader = new DialogReader(config.DialogText, config.Time, _log);
        _dialogAcknowledger = new DialogAcknowledger(config.DialogInspector, config.Time, _log);
        var watching = new SlotWatching(config.Windows, _dialogReader, config.AppEvents, _dialogAcknowledger);
        Slots = new BridgeSlots([.. SlotConfigs(config).Select(slot => new InstanceSlot(
            slot, _dataRoot, _job, _log, config.Time, cut, config.Drives, config.Scheduler, Settings, config.IsRunning, watching))], _log);
        foreach (var slot in Slots.All)
            slot.Scheduler.UpdateAdmission = _updateAdmission;
        if (_externalStudySlot is { } configuredStudy)
            configuredStudy.Scheduler.UpdateAdmission = _updateAdmission;
        if (config.StudyExecutable is { } studyExecutable)
        {
            Study = new StudySlotLifecycle(studyExecutable, Path.Combine(_dataRoot.Root, "study-process.json"), _dataRoot.StudyPeerScopePath, Slots,
                (instance, desktop, job) =>
                {
                    var launch = new WorkerLaunch(config.Supervisor.Launch.ExePath, config.StudyWorkerArguments)
                    {
                        Slot = SlotId.Study,
                        Desktop = desktop.StartupName,
                    };
                    var study = new SlotConfig(SlotId.Study, config.Supervisor with { Launch = launch },
                        AllowedOnly: [instance], PinRefused: "The study slot has a fixed owned process generation.");
                    var slot = new InstanceSlot(study, _dataRoot, job, _log, config.Time, cut, config.Drives, config.Scheduler,
                        Settings, config.IsRunning, new SlotWatching(new Win32WindowSource(desktop), _dialogReader, config.AppEvents,
                            new DialogAcknowledger(config.DialogInspector, config.Time, _log, desktop), OwnsAcknowledger: true, OwnedInstance: instance));
                    slot.Scheduler.UpdateAdmission = _updateAdmission;
                    slot.Supervisor.Changed += ObserveChanged;
                    slot.Scheduler.Changed += ObserveChanged;
                    JobEnds.Watch(slot.Scheduler, ObserveStudyCompletion); // as long as the slot lives
                    return slot;
                }, _log, config.Time, config.StudyIdleClose, config.StudyTimings, config.StudyExecutableCheck, config.StudyInputDesktop, config.StudyDesktopWindows);
        }
        foreach (var slot in Slots.All)
            slot.Notice += line => Notice?.Invoke(line);
        if (Study is not null)
            Study.Notice += line => Notice?.Invoke(line);
        _knowledge = config.Knowledge;
        Knowledge = new KnowledgeUpdater(_dataRoot, config.KnowledgeUpdates, _knowledge, _log, config.Time);
        var versions = BridgeVersions.Current();
        Versions = versions;
        Sessions = new SessionRegistry(_log, config.Time, config.SessionGrace);
        Observations = new BridgeObservations(config.Time, new TimingLog(_dataRoot, _log));
        var monitorSettings = MonitorSettings.Read(_dataRoot.MonitorJsonPath, _log);
        _monitorFlags = new MonitorFlags(monitorSettings);
        Changes = new ChangeHistory(_dataRoot.ChangesDir, config.Time, cut, _dataRoot.ResultsDir) { Log = _log };
        StudyChanges = new ChangeHistory(_dataRoot.StudyChangesDir, config.Time, cut);
        ObservedReads = new ObservedReadHistory(_dataRoot.ObservedReadsPath, _log, config.Time);
        _serviceLedger = new ClientJobLedger(_dataRoot.ClientJobsDir, _log, Changes, StudyChanges, config.Time)
        { UpdateAdmission = _updateAdmission };
        StudyVariants = new StudyVariantAdmission(StudyChanges, Changes, _serviceLedger, config.StudyExecutor ?? (Study is { } lifecycle ? lifecycle.RunAsync : null),
            _dataRoot, _log, config.Time, config.IsRunning) { UpdateAdmission = _updateAdmission };
        // SPEC/11 §8: Ask's override review, shown by the tray's presenter, with the session allowances it grants. In memory: a bridge
        // restart ends every allowance and every open question.
        Allowances = new SessionAllowances(config.Time);
        OverrideReviews = new OverrideReviewGate(config.WriteApprovalPresenter as IOverrideReviewPresenter, Allowances, config.Time, _log,
            config.WriteApprovalTimeout);
        ReadReviews = new ReadReviews(OverrideReviews, config.Time, _log) { History = ObservedReads };
        Writes = new WriteAdmission(Changes, Slots.User, _log, config.Time, _dataRoot.BackupsDir,
            config.WriteApprovalPresenter, config.IsRunning, config.WriteApprovalTimeout, config.OpenStepProbeTarget)
        { UpdateAdmission = _updateAdmission, SafetyModes = safetyModes, Reviews = OverrideReviews };
        Grants = new ServiceGrants(config.Time) { DeveloperEnabled = Settings.DeveloperExtensions };
        var extensionAuthority = new ExtensionServiceAuthority(Grants);
        Router = new ExtensionRouter(_dataRoot.Root, config.PipeName, Grants, extensionAuthority, cut, config.Drives, _log,
            config.Time, config.Dispatcher.InlineWindow, config.BridgeElevated, config.CurrentExtensionApi);
        Router.Notice += notice => Notice?.Invoke(notice);
        Sessions.Expired += Grants.RevokeSession;
        Sessions.Expired += Writes.SessionExpired;
        Sessions.Expired += Allowances.RevokeSession;
        Sessions.Expired += ReadReviews.SessionExpired;
        Supervisor.CommitWriteBoundary = Writes.CommitBoundary;
        Supervisor.Changed += Writes.WorkerChanged;
        ExtensionManagement = new ExtensionManagement(_dataRoot.Root, RecycleForExtensionChangeAsync, config.ExtensionFeed, config.CurrentExtensionApi)
        {
            WaitForJobsIdle = WaitForExtensionJobsIdleAsync,
            WaitForFrontendIdle = Router.WaitForIdleAsync,
            AcquireFrontendMutation = Router.AcquireMutationAsync,
            StopFrontend = Router.StopObsoleteAsync,
        };
        try { ExtensionManagement.RecheckCompatibility(); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            _log.Event("extension.compatibilityCheckFailed", error.Message);
        }
        try { ExtensionManagement.CleanAbandonedPackages(); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            _log.Event("extension.packageCleanupFailed", error.Message);
        }
        _extensionCatalog = new ExtensionCatalog(_dataRoot.Root, Router, _log, config.Time, config.Drives, config.CurrentExtensionApi);
        ExtensionManagement.Changed += _extensionCatalog.Refresh;
        _extensionCatalog.CatalogChanged += WriteToolsJson;
        _extensions = new ExtensionLifecycle(_dataRoot.Root, Grants, Supervisor, _log, config.CurrentExtensionApi);
        UserSlot.Scheduler.BeforeDispatch = _extensions.BeforeDispatch;
        Supervisor.RunDispatching = _extensions.RecordDispatch;
        UserSlot.Scheduler.WorkerLost += RecordExtensionWorkerLoss;
        UserSlot.Scheduler.WorkerCompleted += RecordExtensionResult;
        var dispatcher = new ToolDispatcher(new DispatcherServices(
            config.Catalog,
            Slots,
            _knowledge,
            config.KitHelp,
            cut,
            null,
            versions,
            config.Drives,
            _log,
            config.Dispatcher)
        {
            Changes = Changes,
            ServiceJobs = _serviceLedger,
            ObservedReads = ObservedReads,
            ReadReviews = ReadReviews,
            Allowances = Allowances,
            StudyChanges = StudyChanges,
            StudyStatus = () => StudyVariants.Status,
            Writes = Writes,
            Grants = Grants,
            ExtensionDataRoot = _dataRoot.Root,
            CurrentExtensionApi = config.CurrentExtensionApi,
            ExtensionLifecycle = _extensions,
            ExtensionRouter = Router,
            ExtensionCatalog = _extensionCatalog,
            Sessions = () => Sessions.ConnectedAgents,
            UnrestoredOptions = UnrestoredOptions,
            BridgeElevated = config.BridgeElevated,
            Observations = Observations,
            ObserveCompletion = _monitorFlags.OnCall,
            Time = config.Time,
            KnowledgeState = () => Knowledge.Status,
            SafetyMode = () => SafetyMode.Stored,
            SafetyModes = safetyModes,
        });
        var mcp = new McpSessionHost(config.Catalog, dispatcher, versions.Bridge, Grants, _extensionCatalog);
        var serviceClients = new ServicePipeSession(_serviceLedger, UserSlot.Scheduler, Changes, Writes, StudyVariants, cut, _log,
            static () => { }, Observations, config.Time, _updateAdmission, dispatcher, Grants, _dataRoot.Root, extensionAuthority, config.CurrentExtensionApi);

        // status.json follows the user slot, its running job and the sessions (SPEC/02 §12.2).
        _status = new StatusFile(_dataRoot.StatusJsonPath, StatusView, _log, config.Time);
        _flagWatch = new MonitorFlagWatch(Observations, monitorSettings, _dataRoot, config.Time);
        Observations.Changed += _status.Changed;
        // SPEC/11 §9 item 4: the day's waived changes and observed reads, next to the direct-COM advisories the flag watch counts.
        Observations.SeedSafety();
        Changes.Finished += Observations.RecordFinishedChange;
        ObservedReads.Ran += Observations.RecordObservedRead;
        Router.ActiveCallsChanged += ObserveChanged;
        Changes.StatusChanged += ObserveChanged;
        StudyChanges.StatusChanged += ObserveChanged;
        StudyVariants.StatusChanged += ObserveChanged;
        if (Study is not null)
            Study.Changed += ObserveChanged;
        if (_externalStudySlot is { } externalStudy)
        {
            externalStudy.Supervisor.Changed += ObserveChanged;
            externalStudy.Scheduler.Changed += ObserveChanged;
            _jobEnds.Add(JobEnds.Watch(externalStudy.Scheduler, ObserveStudyCompletion));
        }
        Supervisor.Changed += ObserveChanged;
        UserSlot.Scheduler.Changed += ObserveChanged;
        _jobEnds.Add(JobEnds.Watch(UserSlot.Scheduler, ObserveUserCompletion));
        Sessions.Changed += ObserveChanged;
        Sessions.Expired += Observations.RetireSession;
        Supervisor.Changed += _status.Changed;
        UserSlot.Scheduler.Changed += _status.Changed;
        Sessions.Changed += _status.Changed;
        Knowledge.Changed += _status.Changed;
        SafetyMode.Changed += OnSafetyModeChanged;
        SafetyMode.Tightened += OnSafetyModeTightened;
#if DEBUG
        TestCommands = config.TestCommands ? NewTestCommands(config.WriteApprovalPresenter) : null;
        _pipeServer = new AgentPipeServer(config.PipeName, mcp.ServeAsync, _log, Sessions)
        {
            TestCommands = TestCommands,
            ServiceClients = serviceClients,
            Monitor = Observations,
        };
#else
        _pipeServer = new AgentPipeServer(config.PipeName, mcp.ServeAsync, _log, Sessions)
        {
            ServiceClients = serviceClients,
            Monitor = Observations,
        };
#endif
    }

    /// <summary>Raised once, on any thread, when something asks the bridge to quit; the argument says what.</summary>
    public event Action<string>? QuitRequested;

    /// <summary>Raised, on any thread, with a line for the user's tray balloon (a pin cleared, a switch refused).</summary>
    public event Action<string>? Notice;

    /// <summary>The bridge-owned private study slot when its launch is enabled.</summary>
    internal StudySlotLifecycle? Study { get; }

    /// <summary>The instance slots (SPEC/02 §3).</summary>
    public BridgeSlots Slots { get; }

    /// <summary>The <c>user</c> slot: the one the tray, <c>sw_status</c> and <c>status.json</c> show.</summary>
    public InstanceSlot UserSlot => Slots.User;

    /// <summary>The settings (the pin, the recycle thresholds).</summary>
    public BridgeSettings Settings { get; }

    /// <summary>The user's safety mode (SPEC/11 §5.1): read once at start, changed only through <see cref="SetSafetyMode"/>.</summary>
    public SafetyModeSetting SafetyMode { get; }

    public ChangeHistory Changes { get; }

    /// <summary>The recent observed reads (SPEC/11 §6.1 item 6).</summary>
    public ObservedReadHistory ObservedReads { get; }

    /// <summary>The session allowances (SPEC/11 §8.3), which the tray lists with Revoke.</summary>
    public SessionAllowances Allowances { get; }

    /// <summary>Ask mode's override review gate (SPEC/11 §8).</summary>
    internal OverrideReviewGate OverrideReviews { get; }

    /// <summary>The observed reads Ask asks about (SPEC/11 §6.1 item 7).</summary>
    internal ReadReviews ReadReviews { get; }

    internal ChangeHistory StudyChanges { get; }
    internal StudyVariantAdmission StudyVariants { get; }

    private WriteAdmission Writes { get; }

    /// <summary>Whether the bridge runs elevated (SPEC/02 §9.3): it then cannot see a SolidWorks started normally.</summary>
    public bool BridgeElevated { get; }

    /// <summary>The agent sessions, connected and in their grace.</summary>
    public SessionRegistry Sessions { get; }

    internal ServiceGrants Grants { get; }
    internal ExtensionRouter Router { get; }

    internal ExtensionManagement ExtensionManagement { get; }

    private async Task WaitForExtensionJobsIdleAsync(string id, CancellationToken cancellationToken)
    {
        while (UserSlot.Scheduler.HasExtensionWork(id) ||
               Changes.Active()?.Extension is { } extension && extension.GetProperty("id").GetString() == id)
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
    }

    private async Task RecycleForExtensionChangeAsync(string id, CancellationToken cancellationToken)
    {
        if (!_extensions.HasPreparedLibrary(id))
            return;
        var reason = await Supervisor.RecycleAsync($"extension configuration changed for {id}").WaitAsync(cancellationToken).ConfigureAwait(false);
        if (reason is not null && Supervisor.Snapshot().WorkerGeneration is not null)
            throw new IOException($"The worker could not recycle for extension '{id}'. {reason}");
    }

    /// <summary>
    /// Sets the user's safety mode (SPEC/11 §5.1 item 2): the tray's handler, which the Debug <c>safety-mode</c> command calls
    /// too. Changes already admitted keep the mode they were admitted with.
    /// </summary>
    /// <param name="mode">The mode.</param>
    /// <param name="confirmAuto">The user just confirmed Auto's first-time window.</param>
    /// <returns>Null when set; otherwise why not, for the user. The mode is then unchanged.</returns>
    internal string? SetSafetyMode(SafetyMode mode, bool confirmAuto = false) => SafetyMode.Set(mode, confirmAuto);

    private void OnSafetyModeChanged(SafetyModeChange change)
    {
        // SPEC/11 §8.3: an allowance lasts until the mode changes, in either direction.
        Allowances.RevokeAll();
        _status.Changed();
        ObserveChanged();
    }

    // SPEC/11 §5.2 item 5: a stricter mode withdraws every open Ask question; changes already admitted finish under their frozen mode.
    private void OnSafetyModeTightened(SafetyModeChange change) => OverrideReviews.Tighten();

    internal bool SetDeveloperExtensions(bool enabled)
    {
        if (!Settings.SetDeveloperExtensions(enabled))
            return false;
        Grants.DeveloperEnabled = enabled;
        _extensions.DeveloperChanged(enabled);
        return true;
    }

    private void RecordExtensionWorkerLoss(WorkerEnd end, Job? job, bool executing)
    {
        if (end.Quitting)
            return; // at sign-out SolidWorks and the worker close too: no extension did that
        try
        {
            var attribution = end.Pid is { } pid && end.Kind == WorkerEndKind.Exited
                ? ExtensionFaults.ReadWorkerFault(_dataRoot.Root, pid) : null;
            if (end.SolidWorksExited && job is not null && JobResults.Extension(job) is { } active)
            {
                if (ExtensionFaults.Record(_dataRoot.Root, active.GetProperty("id").GetString()!,
                    DateTimeOffset.UtcNow, solidWorks: true) is { } swNotice)
                    Notice?.Invoke(swNotice);
                return;
            }
            if (attribution is null && executing && (end.IsStackOverflow || end.Kind == WorkerEndKind.DeadlineKill) &&
                job is not null && JobResults.Extension(job) is { } extension)
                attribution = extension.GetProperty("id").GetString();
            if (attribution is not null &&
                ExtensionFaults.Record(_dataRoot.Root, attribution, DateTimeOffset.UtcNow, solidWorks: false) is { } notice)
                Notice?.Invoke(notice);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _log.Event("extension.fault.notRecorded", error.Message);
        }
    }

    private void RecordExtensionResult(Job job)
    {
        if (job.Result?.Error is not (ErrorCode.SwLost or ErrorCode.SwFaulted) || JobResults.Extension(job) is not { } extension)
            return;
        try
        {
            if (ExtensionFaults.Record(_dataRoot.Root, extension.GetProperty("id").GetString()!,
                DateTimeOffset.UtcNow, solidWorks: true) is { } notice)
                Notice?.Invoke(notice);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _log.Event("extension.fault.notRecorded", error.Message);
        }
    }

    internal BridgeObservations Observations { get; }

#if DEBUG
    /// <summary>The Debug pipe commands, or null when they are off (SPEC/02 §16).</summary>
    public TestCommands? TestCommands { get; }
#endif

    /// <summary>The <c>user</c> slot's worker supervisor (state for the tray).</summary>
    public WorkerSupervisor Supervisor => UserSlot.Supervisor;

    /// <summary>The versions <c>sw_status</c> reports.</summary>
    public BridgeVersions Versions { get; }

    /// <summary>The knowledge updater (SPEC/03 §13, §17): its status line and the actions the tray and the Debug pipe commands call.</summary>
    public KnowledgeUpdater Knowledge { get; }

    /// <summary>The data root.</summary>
    public string DataRootPath => _dataRoot.Root;

    /// <summary>What the last Quit may have left in SolidWorks when it had to kill the worker (<see cref="QuitReport"/>), read at <see cref="Start"/>; null when nothing.</summary>
    public QuitReportFound? QuitReportAtStart { get; private set; }

    /// <summary>What the last quit had to tell of the study slot and could not, read at <see cref="Start"/>; null when nothing.</summary>
    public string? StudyNoticeAtStart { get; private set; }

    /// <summary>The tray's line while the study slot's hidden SolidWorks is still starting; else null.</summary>
    public string? StudyStartingLine => Study is { Starting: true } ? StudySlotLifecycle.StartingLine : null;

    /// <summary>The SolidWorks options SW-Agent changed and has not set back, for sw_status and the tray.</summary>
    public IReadOnlyList<string> UnrestoredOptions() => OptionNotices.Read(_dataRoot);

    /// <summary>Starts the worker, the pipe server, and (in the background) the knowledge package.</summary>
    /// <param name="updateTrial">Bind the pipe but leave connections and startup work on hold for a candidate release.</param>
    /// <returns>The pipe server's task: it faults when the pipe name cannot be taken.</returns>
    public Task Start(bool updateTrial = false)
    {
        _log.Event("bridge.start", $"version={Versions.Bridge} dataRoot={_dataRoot.Root}");
        if (!updateTrial)
            CompleteStartup();
        _pipeTask = Task.Run(() => _pipeServer.RunAsync(_stop.Token, updateTrial ? _trialCommitted.Task : null));
        _pipeTask.ContinueWith(
            t => _log.Event("pipe.failed", t.Exception?.GetBaseException().Message ?? "unknown"),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
        return _pipeTask;
    }

    internal void CompleteStartup(bool updateTrial = false)
    {
        // A start, by hand, at logon or by a shim's trigger, ends what kept shims from starting the bridge (SPEC/02 §11.3, §11.6).
        foreach (var marker in new[] { _dataRoot.QuitByUserPath, _dataRoot.StartFailedPath })
        {
            if (File.Exists(marker) && BridgeStartMarkers.TryDelete(marker) is { } problem)
                _log.Event("bridge.markerNotDeleted", $"{marker}: {problem}");
        }
        if (BridgeElevated)
            _log.Event("bridge.elevated", "SW-Agent runs as administrator: it cannot see a SolidWorks started normally (SPEC/02 §9.3)");
        // Before any worker starts (SPEC/02 §7.1): Phase A's journal becomes the user slot's.
        JournalMigration.Run(_dataRoot, _log);
        Writes.SettleInterruptedPreflight();
        if (!updateTrial)
            WriteToolsJson();
        QuitReportAtStart = QuitReport.Take(_dataRoot, _log);
        StudyNoticeAtStart = StudySlotLifecycle.TakeNotice(_dataRoot.Root, _log);
        PruneResults();
        if (!updateTrial)
            Knowledge.Start(); // in the background: the repair, the current package loaded, the pinned install when due, the schedule
        CaptureObservation();
        Slots.Start();
        StudyVariants.Resume();
        _status.Changed();
    }

    internal void CommitStartup()
    {
        WriteToolsJson();
        Knowledge.Start();
        _trialCommitted.TrySetResult();
    }

    /// <summary>Tray Retry (the <c>user</c> slot).</summary>
    public void Retry()
    {
        using var admission = _updateAdmission.Enter();
        if (admission is not null)
            Supervisor.Retry();
    }

    /// <summary>
    /// Tray Stop now (SPEC/02 §6; the Debug <c>stop-now</c> command calls this too): kills the <c>user</c> slot's running
    /// job's worker, which recovers as after a deadline kill; the job ends <c>cancelled</c>. A dialog holding the call is
    /// waited for first.
    /// </summary>
    /// <returns>Null once the worker has been stopped; else why not.</returns>
    public Task<string?> StopNowAsync() => Writes.StopConfirmation() ? Task.FromResult<string?>(null) : UserSlot.StopNowAsync();

    /// <summary>Tray Restart worker (SPEC/02 §8; the Debug <c>restart-worker</c> command calls this too): now if idle, else after the running job.</summary>
    /// <returns>Null once the new worker is ready; else why not.</returns>
    public async Task<string?> RestartWorkerAsync()
    {
        using var admission = _updateAdmission.Enter();
        return admission is null ? "SW-Agent is restarting to install an update." :
            await UserSlot.RestartWorkerAsync().ConfigureAwait(false);
    }

    /// <summary>Tray SolidWorks instance (SPEC/02 §9.2; the Debug <c>pin</c>/<c>unpin</c> commands call this too).</summary>
    /// <param name="pin">The instance, or null for Automatic.</param>
    /// <returns>Null when the worker works by the new choice; else why not (the old choice is kept).</returns>
    public async Task<string?> PinAsync(InstanceRef? pin)
    {
        using var admission = _updateAdmission.Enter();
        return admission is null ? "SW-Agent is restarting to install an update." :
            await Writes.PinAsync(pin).ConfigureAwait(false);
    }

    /// <summary>
    /// Tray Quit (SPEC/02 §11.3): the user's choice, kept. Writes <c>quit-by-user.json</c>, so shims do not start
    /// the bridge again until the user does, then asks the application to quit. The Debug <c>quit-by-user</c>
    /// command calls this too.
    /// </summary>
    public void QuitByUser()
    {
        var path = _dataRoot.QuitByUserPath;
        try
        {
            BridgeStartMarkers.WriteQuitByUser(path, _time.GetUtcNow());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Quit anyway: the user asked. Shims will start the bridge again, which is the lesser harm.
            _log.Event("bridge.quitMarkerFailed", $"{path}: {ex.Message}");
        }
        RequestQuit("tray Quit (quit-by-user.json written)");
    }

    /// <summary>Whether something has asked the bridge to quit (the tray shows Quitting… and offers no Stop now).</summary>
    public bool Quitting => Volatile.Read(ref _quitRequested) != 0;

    internal (IDisposable? Admission, string? Reason) TryReserveUpdate()
    {
        var admission = _updateAdmission.TryClose();
        if (admission is null)
            return (null, UpdateBlocker() ?? "CAD work is being admitted.");
        var reason = UpdateBlocker();
        if (reason is null)
            return (admission, null);
        admission.Dispose();
        return (null, reason);
    }

    internal Task PipeReady => _pipeServer.Ready;

    private string? UpdateBlocker()
    {
        if (Quitting)
            return "SW-Agent is shutting down.";
        if (Study is { Starting: true })
            return "SW-Agent's hidden SolidWorks is still starting; the update waits until it has finished. Quitting SW-Agent ends it.";
        if (Changes.SlotStatus is { } user)
            return $"User change {user.ChangeId} is {user.Stage}.";
        if (StudyVariants.Status is { } study)
            return $"Study change {study.ChangeId} is {study.Stage}.";
        foreach (var slot in Slots.All.Append(Study?.ActiveSlot ?? _externalStudySlot).OfType<InstanceSlot>())
        {
            var state = slot.Supervisor.Snapshot();
            if (state.State != BridgeState.Ready && state.State != BridgeState.StartFailed)
                return $"{slot.Id.Value} slot: {state.State.What()}.";
            if (state.Dialog is not null || state.SelectionPending || !slot.Scheduler.IsQuiescentForUpdate || state.RunningJob is not null)
                return $"{slot.Id.Value} slot is handling SolidWorks work.";
        }
        foreach (var slot in new[] { SlotId.User, SlotId.Study })
        {
            try
            {
                if (new JournalStore(_dataRoot.JournalPath(slot)).Load() is { } journal &&
                    UnfinishedRecovery(journal, ProcessIdentity.IsRunning) ||
                    File.Exists(_dataRoot.InflightPath(slot)))
                    return $"{slot.Value} slot has unfinished recovery.";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return $"{slot.Value} slot's recovery journal could not be checked.";
            }
        }
        return null;
    }

    /// <summary>
    /// Whether the journal holds anything an update must wait for. A preference entry of a SolidWorks that is gone is not: it
    /// waits, maybe for long, for the next SolidWorks of its version, which any build replays.
    /// </summary>
    internal static bool UnfinishedRecovery(JournalDocument journal, Func<int, DateTimeOffset, bool?> isRunning) =>
        journal.Instances.Any(instance => isRunning(instance.SwPid, instance.SwStart) != false ||
            instance.Entries.Any(entry => entry is not PreferenceEntry));

    /// <summary>Asks the application to quit (raises <see cref="QuitRequested"/> once).</summary>
    /// <param name="why">What asked.</param>
    public void RequestQuit(string why)
    {
        if (Interlocked.Exchange(ref _quitRequested, 1) != 0)
            return;
        _log.Event("bridge.quitRequested", why);
        QuitRequested?.Invoke(why);
    }

    /// <summary>
    /// Stops sessions, then the worker (asked to shut down, 30 s; a held call's dialog waited for first, SPEC/02 §6).
    /// Every caller gets the same stop and awaits its end: the application's end (<see cref="DisposeAsync"/>) never runs
    /// beside a stop still under way.
    /// </summary>
    /// <returns>A task that ends when stopped.</returns>
    public Task StopAsync()
    {
        lock (_stopGate)
            return _stopTask ??= Task.Run(StopCoreAsync);
    }

    private async Task StopCoreAsync()
    {
        _flagWatch.Dispose();
        Writes.StopWaiting();
        _log.Event("bridge.stop");
        await _stop.CancelAsync().ConfigureAwait(false);
        await Router.DisposeAsync().ConfigureAwait(false);
        if (_pipeTask is { } pipe)
        {
            try
            {
                await pipe.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                _log.Event("bridge.pipeStop", ex.GetType().Name);
            }
        }
        // At once: the study slot may wait minutes for a SolidWorks still starting, and no other slot's stop waits for that.
        await Task.WhenAll(Slots.All.Select(slot => slot.Supervisor.StopAsync()).Append(StopStudyAsync())).ConfigureAwait(false);
        // The ledger persists outcomes after the scheduler and any write transaction finish reporting.
        // Release deferred admissions and queued work while the scheduler can still process cancellation.
        var serviceOutcomes = _serviceLedger.StopDelegatedAsync();
        await Writes.DrainAsync().ConfigureAwait(false);
        await serviceOutcomes.ConfigureAwait(false);
        if (Slots.All.Any(slot => slot.Supervisor.KilledAtStop || slot.Supervisor.LostJobAtStop))
            QuitReport.WriteIfNeeded(_dataRoot, _log, _time);
        // At every quit, forced or not: an option that did not go back outlives the worker and SolidWorks.
        OptionNotices.ReportAtQuit(_dataRoot, _log);
        await Knowledge.StopAsync().ConfigureAwait(false); // its operation under way is cancelled and waited for (10 s)
        _status.WriteStopped(); // the last state (SPEC/02 §12.2)
    }

    private async Task StopStudyAsync()
    {
        try
        {
            if (Study is { } study)
                await study.DisposeAsync().ConfigureAwait(false);
            await StudyVariants.DisposeAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The rest of the quit (pending changes, the ledger, the journals) goes on whatever the study slot does.
        catch (Exception error)
#pragma warning restore CA1031
        {
            _log.Event("bridge.studyStop", error.ToString());
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        try { await StopAsync().ConfigureAwait(false); }
        finally { Writes.Dispose(); }
        Supervisor.Changed -= _status.Changed;
        UserSlot.Scheduler.Changed -= _status.Changed;
        Sessions.Changed -= _status.Changed;
        Knowledge.Changed -= _status.Changed;
        Observations.Changed -= _status.Changed;
        Changes.Finished -= Observations.RecordFinishedChange;
        ObservedReads.Ran -= Observations.RecordObservedRead;
        Router.ActiveCallsChanged -= ObserveChanged;
        Changes.StatusChanged -= ObserveChanged;
        StudyChanges.StatusChanged -= ObserveChanged;
        StudyVariants.StatusChanged -= ObserveChanged;
        if (Study is not null)
            Study.Changed -= ObserveChanged;
        if (_externalStudySlot is { } externalStudy)
        {
            externalStudy.Supervisor.Changed -= ObserveChanged;
            externalStudy.Scheduler.Changed -= ObserveChanged;
        }
        Supervisor.Changed -= ObserveChanged;
        UserSlot.Scheduler.Changed -= ObserveChanged;
        foreach (var watching in _jobEnds)
            watching.Dispose();
        SafetyMode.Changed -= OnSafetyModeChanged;
        SafetyMode.Tightened -= OnSafetyModeTightened;
        Sessions.Changed -= ObserveChanged;
        Sessions.Expired -= Observations.RetireSession;
        _status.Dispose();
        ExtensionManagement.Changed -= _extensionCatalog.Refresh;
        _extensionCatalog.CatalogChanged -= WriteToolsJson;
        _extensionCatalog.Dispose();
        Supervisor.RunDispatching = null;
        _extensions.Dispose();
        await Knowledge.DisposeAsync().ConfigureAwait(false);
        await Slots.DisposeAsync().ConfigureAwait(false);
        await Writes.DrainAsync().ConfigureAwait(false);
        _dialogReader.Dispose();
        _dialogAcknowledger.Dispose();
        _knowledge.Dispose();
        Sessions.Expired -= Writes.SessionExpired;
        Sessions.Expired -= Allowances.RevokeSession;
        Sessions.Expired -= ReadReviews.SessionExpired;
        Supervisor.CommitWriteBoundary = null;
        Supervisor.Changed -= Writes.WorkerChanged;
        Sessions.Dispose();
        _job?.Dispose(); // ends any worker still running
        _stop.Dispose();
        SafetyMode.Dispose();
    }

#if DEBUG
    // SPEC/02 §16: each command calls the handler the tray uses and answers when its action has finished.
    private TestCommands NewTestCommands(IWriteApprovalPresenter? presenter)
    {
        var commands = new TestCommands();
        commands.Add("developer-extensions", (args, _) => Task.FromResult(args is [var value] &&
            bool.TryParse(value, out var enabled)
                ? (SetDeveloperExtensions(enabled) ? TestCommandOutcome.Ok() : TestCommandOutcome.Fail("could not write developer extension settings"))
                : TestCommandOutcome.Fail("developer-extensions takes true or false")));
        // SPEC/11 §5.1 item 8, test instances only: no argument answers the mode the bridge holds; a mode sets it as the tray does,
        // without the tray's first-time Auto window, which is the tray's own.
        if (_dataRoot.Instance is not null)
        {
            commands.Add("safety-mode", (args, _) => Task.FromResult(args switch
            {
                [] => TestCommandOutcome.Answer(SafetyModeText.ToWire(SafetyMode.Current)),
                [var value] when SafetyModeText.Parse(value) is { } mode => SetSafetyMode(mode) is { } refused
                    ? TestCommandOutcome.Fail("the safety mode was not changed: " + refused)
                    : TestCommandOutcome.Ok(),
                _ => TestCommandOutcome.Fail("safety-mode takes guarded, ask or auto"),
            }));
        }
        if (presenter is Tray.WriteApprovalPresenter { TestApprovalTarget: not null } approvals)
        {
            commands.Add("approve-write", (args, cancel) => DevWriteApprovalCommand.RunAsync(approvals, args, cancel));
            commands.Add("decline-write", (args, cancel) => DevWriteApprovalCommand.RunAsync(approvals, args, cancel, decline: true));
            if (Tray.DevWriteApprovalEvidence.Requested)
                commands.Add("inspect-write", (args, cancel) => DevWriteApprovalCommand.RunAsync(approvals, args, cancel, inspect: true));
            // SPEC/11 §8.2 item 5: the same, for Ask's override review.
            commands.Add("approve-override", (args, cancel) => DevOverrideReviewCommand.RunAsync(approvals, args, DevOverrideReviewCommand.Verb.Approve, cancel));
            commands.Add("decline-override", (args, cancel) => DevOverrideReviewCommand.RunAsync(approvals, args, DevOverrideReviewCommand.Verb.Decline, cancel));
            if (Tray.DevWriteApprovalEvidence.Requested)
                commands.Add("inspect-override", (args, cancel) => DevOverrideReviewCommand.RunAsync(approvals, args, DevOverrideReviewCommand.Verb.Inspect, cancel));
            commands.Add("inject-service-grant", (args, _) =>
            {
                if (args is not [var sessionLabel, var service])
                    return Task.FromResult(TestCommandOutcome.Fail("inject-service-grant takes the session label and service name"));
                var session = Sessions.Snapshot().SingleOrDefault(item => AgentSession.SessionRef(item.SessionId) == sessionLabel &&
                    item.Role == ClientRole.Agent && item.DisconnectedAt is null);
                var token = session is null ? null : Grants.InjectForTest(new AgentSession(session.SessionId, CallerInfo.Windows,
                    session.Client, session.ClientName), service);
                return Task.FromResult(token is null ? TestCommandOutcome.Fail("No unique fixture connection and active session matched.") :
                    TestCommandOutcome.Answer(token));
            });
        }
        // SPEC/11 §8.3: the tray's Revoke for one session allowance, by the id sw_status.safetyMode.allowances names.
        commands.Add("revoke-allowance", (args, _) => Task.FromResult(args is [var allowance]
            ? Allowances.Revoke(allowance) ? TestCommandOutcome.Ok() : TestCommandOutcome.Fail("no such allowance is in force")
            : TestCommandOutcome.Fail("revoke-allowance takes the allowance id")));
        commands.Add("quit-by-user", (args, _) => Task.FromResult(args.Count == 0
            ? TestCommandOutcome.Ok(after: QuitByUser)
            : TestCommandOutcome.Fail("quit-by-user takes no arguments")));
        commands.Add("stop-now", async (args, cancel) =>
        {
            if (args.Count != 0)
                return TestCommandOutcome.Fail("stop-now takes no arguments");
            var why = await StopNowAsync().WaitAsync(cancel).ConfigureAwait(false);
            return why is null ? TestCommandOutcome.Ok() : TestCommandOutcome.Fail("not stopped: " + why);
        });
        commands.Add("restart-worker", async (args, cancel) =>
        {
            if (args.Count != 0)
                return TestCommandOutcome.Fail("restart-worker takes no arguments");
            var why = await RestartWorkerAsync().WaitAsync(cancel).ConfigureAwait(false);
            return why is null ? TestCommandOutcome.Ok() : TestCommandOutcome.Fail("the worker was not restarted: " + why);
        });
        commands.Add("pin", async (args, cancel) =>
        {
            if (args.Count != 1 || !Endpoints.TryParseInstance(args[0], out var parsed))
                return TestCommandOutcome.Fail("pin takes one <pid>@<start>");
            var pin = new InstanceRef(parsed.Pid, parsed.Start);
            var why = await PinAsync(pin).WaitAsync(cancel).ConfigureAwait(false);
            if (why is not null)
                return TestCommandOutcome.Fail("not pinned: " + why);
            await UntilAsync(() => Supervisor.Snapshot().Attached == pin, cancel).ConfigureAwait(false); // attached to the chosen instance
            return TestCommandOutcome.Ok();
        });
        commands.Add("unpin", async (args, cancel) =>
        {
            if (args.Count != 0)
                return TestCommandOutcome.Fail("unpin takes no arguments");
            var why = await PinAsync(null).WaitAsync(cancel).ConfigureAwait(false); // answered once the worker has re-ranked
            return why is null ? TestCommandOutcome.Ok() : TestCommandOutcome.Fail("not unpinned: " + why);
        });
        commands.Add("allow", async (args, cancel) =>
        {
            if (args.Count == 0)
                return TestCommandOutcome.Fail("allow takes one or more <pid>@<start> (allow-none is the empty list)");
            var allowed = new List<InstanceRef>();
            foreach (var arg in args)
            {
                if (!Endpoints.TryParseInstance(arg, out var instance))
                    return TestCommandOutcome.Fail($"'{arg}' is not <pid>@<start>");
                allowed.Add(new InstanceRef(instance.Pid, instance.Start));
            }
            return await AllowAsync(allowed, cancel).ConfigureAwait(false);
        });
        commands.Add("allow-none", async (args, cancel) => args.Count != 0
            ? TestCommandOutcome.Fail("allow-none takes no arguments")
            : await AllowAsync([], cancel).ConfigureAwait(false));
        AddKnowledgeCommands(commands);
        return commands;
    }

    // SPEC/03 §17: each calls the KnowledgeUpdater action the tray calls, and answers when it has ended.
    private void AddKnowledgeCommands(TestCommands commands)
    {
        commands.Add("knowledge-check", async (args, cancel) =>
        {
            if (args.Count != 0)
                return TestCommandOutcome.Fail("knowledge-check takes no arguments");
            var outcome = await Knowledge.CheckAsync(fromTray: true, cancel).ConfigureAwait(false);
            return TestCommandOutcome.Answer($"{outcome.Kind.ToString().ToLowerInvariant()}: {outcome.Text}");
        });
        commands.Add("knowledge-review", async (args, _) =>
        {
            if (args.Count != 0)
                return TestCommandOutcome.Fail("knowledge-review takes no arguments");
            return await Knowledge.RequestReviewAsync().ConfigureAwait(false)
                ? TestCommandOutcome.Answer(Knowledge.StatusLine)
                : TestCommandOutcome.Fail("no knowledge review window is available");
        });
        commands.Add("knowledge-install-pending", async (args, cancel) =>
        {
            if (args.Count != 2)
                return TestCommandOutcome.Fail("knowledge-install-pending takes <version> <sha256> (the package.json SHA-256 the review shows)");
            var why = await Knowledge.InstallPendingAsync(args[0], args[1], cancel).ConfigureAwait(false);
            return why is null ? TestCommandOutcome.Answer(Knowledge.StatusLine) : TestCommandOutcome.Fail(why);
        });
        commands.Add("knowledge-later", (args, _) => Task.FromResult(args.Count != 0
            ? TestCommandOutcome.Fail("knowledge-later takes no arguments")
            : TestCommandOutcome.Answer(Knowledge.Later())));
        commands.Add("knowledge-rollback", async (args, cancel) =>
        {
            if (args.Count != 0)
                return TestCommandOutcome.Fail("knowledge-rollback takes no arguments");
            var why = await Knowledge.RollbackAsync(cancel).ConfigureAwait(false);
            return why is null ? TestCommandOutcome.Answer(Knowledge.StatusLine) : TestCommandOutcome.Fail("not rolled back: " + why);
        });
        commands.Add("generate-plugin", async (args, cancel) =>
        {
            if (args.Count != 0)
                return TestCommandOutcome.Fail("generate-plugin takes no arguments");
            var outcome = await Knowledge.GeneratePluginAsync(cancel).ConfigureAwait(false);
            return outcome.Kind == KnowledgeOutcomeKind.Failed ? TestCommandOutcome.Fail(outcome.Text) : TestCommandOutcome.Answer(outcome.Text);
        });
        commands.Add("knowledge-status", (args, _) => Task.FromResult(args.Count != 0
            ? TestCommandOutcome.Fail("knowledge-status takes no arguments")
            : TestCommandOutcome.Answer(Knowledge.StatusLine)));
    }

    // The Debug allow list goes to every slot (SPEC/02 §2): answered once each worker has the new list.
    private async Task<TestCommandOutcome> AllowAsync(IReadOnlyList<InstanceRef> allowed, CancellationToken cancel)
    {
        var outcomes = await Task.WhenAll(Slots.All.Select(slot => slot.AllowOnlyAsync(allowed))).WaitAsync(cancel).ConfigureAwait(false);
        return outcomes.FirstOrDefault(o => o is not null) is { } why ? TestCommandOutcome.Fail("the allow list was not taken: " + why) : TestCommandOutcome.Ok();
    }

    // Waits for the user slot's state to satisfy a condition, re-checked at each change.
    private async Task UntilAsync(Func<bool> condition, CancellationToken cancel)
    {
        while (true)
        {
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Signal() => changed.TrySetResult();
            Supervisor.Changed += Signal;
            try
            {
                if (condition())
                    return;
                await changed.Task.WaitAsync(TimeSpan.FromSeconds(1), cancel).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // looked at again
            }
            finally
            {
                Supervisor.Changed -= Signal;
            }
        }
    }
#endif

    // The slots this bridge runs: user (its pin from settings.json unless refused or gone), then the Debug test slots.
    private IEnumerable<SlotConfig> SlotConfigs(BridgeConfig config)
    {
        var pinned = Settings.Pinned(SlotId.User);
        if (pinned is not null && config.PinRefused is { } refused)
        {
            _log.Event("slot.pinIgnored", $"user: {Endpoints.FormatInstance(pinned.Pid, pinned.Start)} in settings.json is ignored: {refused}");
            pinned = null;
        }
        else if (pinned is not null && config.IsRunning(pinned.Pid, pinned.Start) == false)
        {
            // SPEC/02 §9.2: a pin is to a process; one read at start for a process no longer running is dropped.
            _log.Event("slot.pinDropped", $"user: SolidWorks PID {pinned.Pid} pinned in settings.json no longer runs; back to Automatic");
            Settings.SetPinned(SlotId.User, null);
            pinned = null;
        }
        yield return new SlotConfig(SlotId.User, config.Supervisor, pinned, config.AllowedOnly, config.PinRefused, Settings.Recycle, PersistsPin: true);
        foreach (var test in config.TestSlots)
            yield return test with { Recycle = test.Recycle ?? Settings.Recycle };
    }

    private void ObserveChanged()
    {
        // The scheduler, change history and supervisor can signal while holding their own locks.
        // Sample their public state off those stacks; at most one sampler is outstanding.
        Volatile.Write(ref _observeDirty, 1);
        ScheduleObservation();
    }

    private void ObserveUserCompletion(Job job) => ObserveCompletion(SlotId.User, job);

    private void ObserveStudyCompletion(Job job) => ObserveCompletion(SlotId.Study, job);

    private void ObserveCompletion(SlotId slot, Job job)
    {
        if (job.Request.Service is not null || job.Request.Durable is not null)
            ThreadPool.UnsafeQueueUserWorkItem(
                _ => Observations.RecordWorkerCompletion(slot.Value, job, _monitorFlags.OnCall), this, preferLocal: false);
    }

    private void ScheduleObservation()
    {
        if (!_stop.IsCancellationRequested && Interlocked.CompareExchange(ref _observeQueued, 1, 0) == 0)
            ThreadPool.UnsafeQueueUserWorkItem(static host => host.SampleObservation(), this, preferLocal: false);
    }

    private void SampleObservation()
    {
        try
        {
            Volatile.Write(ref _observeDirty, 0);
            if (!_stop.IsCancellationRequested)
                CaptureObservation();
        }
        finally
        {
            Volatile.Write(ref _observeQueued, 0);
            if (Volatile.Read(ref _observeDirty) != 0)
                ScheduleObservation();
        }
    }

    private void CaptureObservation()
    {
        var sessions = Sessions.Snapshot().Where(info => info.Role == ClientRole.Agent)
            .OrderBy(info => info.SessionId, StringComparer.Ordinal).Select(info => new MonitorSession(info.SessionId,
                info.Label, info.ClientName, info.Caller, info.Distro, info.ConnectedAt, info.DisconnectedAt)).ToArray();
        Observations.UpdateState(sessions, [Slot(UserSlot, SlotId.User, Changes.SlotStatus),
            Slot(Study?.ActiveSlot ?? _externalStudySlot, SlotId.Study, StudyVariants.Status)], Router.ActiveCalls());

        MonitorSlot Slot(InstanceSlot? slot, SlotId id, HeldWrite? held)
        {
            MonitorActivity? activity = null;
            if (slot?.Scheduler.Running is { } job)
            {
                var service = ObserveService(job.Request.Service, job.Id.Value);
                var session = job.Request.Service is { } origin ? origin.InitiatingSessionId : job.Request.SessionId;
                activity = new MonitorActivity(service?.JobId ?? job.Request.Durable?.ChangeId ?? job.Id.Value,
                    job.Request.Durable?.PublicTool ?? job.Request.Tool, job.Stage.ToWire(),
                    job.DispatchedAt ?? job.CreatedAt, session, sessions.FirstOrDefault(s => s.SessionId == session)?.Label, service,
                    job.Id.Value, job.Request.Durable?.ChangeId);
            }
            var writeService = ObserveService(held?.Service);
            var write = held is null ? null : new MonitorWrite(held.ChangeId,
                held.Service is { } owner ? owner.InitiatingSessionId : held.Session,
                held.Agent, held.Stage, held.Stage == "confirming" ? held.StageSince ?? held.Since : held.Since, id.Value, writeService);
            var state = slot?.Supervisor.Snapshot().State.ToWire() ?? (held is null ? "offline" : "starting");
            return new MonitorSlot(id.Value, state, activity, write);
        }
    }

    private static MonitorService? ObserveService(ServiceJobAttribution? attribution, string? jobId = null) => attribution is null ? null :
        new MonitorService(attribution.ClientName, attribution.StudyId, attribution.MonitorInitiator, attribution.BridgeJobId ?? jobId, attribution.Extension);

    private StatusView StatusView()
    {
        var observation = Observations.State;
        var knowledge = Knowledge.Status;
        return new StatusView(Versions.Bridge, _pid, _processStart, Supervisor.Snapshot(), UserSlot.Scheduler.Running, Sessions.ConnectedAgents,
            observation.LastCallAt)
        {
            KnowledgeVersion = _knowledge.PackageVersion,
            KnowledgePending = knowledge.Pending,
            WriteChange = Changes.SlotStatus,
            StudyWriteChange = StudyVariants.Status,
            Observation = observation,
            SafetyMode = SafetyMode.Stored,
        };
    }

    private static DateTimeOffset ProcessStart()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        return new DateTimeOffset(self.StartTime.ToUniversalTime(), TimeSpan.Zero); // as ProcessIdentity reads it
    }

    private void WriteToolsJson()
    {
        try
        {
            lock (_toolsJsonGate)
                ToolsJson.Write(_dataRoot.ToolsJsonPath, Versions.Bridge, _time.GetUtcNow(), _extensionCatalog.OfflineTools);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Shims fall back to the list built into them.
            _log.Event("toolsJson.failed", ex.Message);
        }
    }

    private void PruneResults()
    {
        try
        {
            if (!Directory.Exists(_dataRoot.ResultsDir))
                return;
            var cutoff = DateTime.UtcNow - ResultRetention;
            var pruned = 0;
            foreach (var path in Directory.EnumerateFiles(_dataRoot.ResultsDir, "*.json"))
            {
                if (File.GetLastWriteTimeUtc(path) < cutoff &&
                    !(JobId.TryParse(Path.GetFileNameWithoutExtension(path), out var id) &&
                      ClientJobLedger.HasRecord(_dataRoot.ClientJobsDir, id)))
                {
                    File.Delete(path);
                    pruned++;
                }
            }
            if (pruned > 0)
                _log.Event("results.pruned", pruned.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Event("results.pruneFailed", ex.Message);
        }
    }
}

/// <summary>What a <see cref="BridgeHost"/> is built from; <see cref="ForProduct"/> gives the real one.</summary>
/// <param name="DataRoot">The data root.</param>
/// <param name="PipeName">The agent pipe name.</param>
/// <param name="Catalog">The tools.</param>
/// <param name="Supervisor">The worker settings.</param>
/// <param name="Knowledge">The knowledge tools.</param>
/// <param name="KitHelp">The Kit reference.</param>
/// <param name="Log">The bridge log.</param>
/// <param name="Drives">Mapped-drive answers for rendering paths for WSL callers.</param>
/// <param name="Time">The clock.</param>
/// <param name="Scheduler">The queue timings.</param>
/// <param name="Dispatcher">The inline window.</param>
/// <param name="UseJobObject">Whether workers go into a kill-on-close job object (always, in the product).</param>
/// <param name="TestCommands">Whether the Debug pipe commands are served (<c>--test-commands</c>).</param>
/// <remarks><see cref="Supervisor"/> is the <c>user</c> slot's; Debug test slots come in <see cref="TestSlots"/>.</remarks>
internal sealed record BridgeConfig(
    DataRoot DataRoot,
    string PipeName,
    ToolCatalog Catalog,
    SupervisorOptions Supervisor,
    KnowledgeService Knowledge,
    KitHelp KitHelp,
    IBridgeLog Log,
    IPathSystem? Drives,
    TimeProvider Time,
    SchedulerOptions Scheduler,
    DispatcherOptions Dispatcher,
    bool UseJobObject = true,
    bool TestCommands = false)
{
    /// <summary>The worker's file name.</summary>
    public const string WorkerFileName = "SwAgent.Host.exe";

    public int CurrentExtensionApi { get; init; } = ExtensionJobs.CurrentExtensionApi;

    internal HttpClient? ExtensionFeed { get; init; }

    public TimeSpan? SessionGrace { get; init; }

    public IWriteApprovalPresenter? WriteApprovalPresenter { get; init; }

    public TimeSpan? WriteApprovalTimeout { get; init; }

    /// <summary>
    /// Tests only: a fixed safety mode instead of the user's tray setting (SPEC/11 §5.1). Null, as the product leaves it, means
    /// the setting the bridge reads from settings.json decides admissions, refusals and status alike.
    /// </summary>
    public ISafetyModeSource? SafetyModeOverride { get; init; }

    public StudyVariantExecutor? StudyExecutor { get; init; }

    /// <summary>An external study executor's worker when it supplies its own slot lifecycle.</summary>
    public InstanceSlot? StudyWorker { get; init; }

    public string? StudyExecutable { get; init; }

    public IReadOnlyList<string> StudyWorkerArguments { get; init; } = [];

    public TimeSpan? StudyIdleClose { get; init; }

    public StudyTimings? StudyTimings { get; init; }

    /// <summary>Tests only: admits a stand-in, under its own name, for the installed SolidWorks.</summary>
    public Func<string, bool>? StudyExecutableCheck { get; init; }

    /// <summary>Tests only: reads the input desktop's name.</summary>
    public Func<string>? StudyInputDesktop { get; init; }

    /// <summary>Tests only: reads the study desktop's windows.</summary>
    public Func<Win32.Windows.PrivateDesktop, IReadOnlyList<Win32.Windows.TopWindow>>? StudyDesktopWindows { get; init; }

    /// <summary>The knowledge updater's pin, Kit and source (SPEC/03 §13); by default the compiled pin and Kit and no source (no HTTP).</summary>
    public KnowledgeUpdaterOptions KnowledgeUpdates { get; init; } = new(KnowledgePin.Compiled, BuiltKit.Version, BridgeVersions.Current().Bridge);

    /// <summary>Debug <c>--test-slots</c>: the test slots beside <c>user</c> (SPEC/02 §3.4).</summary>
    public IReadOnlyList<SlotConfig> TestSlots { get; init; } = [];

    /// <summary>The Debug allow list every slot's worker starts with (SPEC/02 §2): null for no limit.</summary>
    public IReadOnlyList<InstanceRef>? AllowedOnly { get; init; }

    /// <summary>Why the <c>user</c> slot takes no pin (Debug <c>--sw-pid</c> wins, SPEC/02 §9.2), or null.</summary>
    public string? PinRefused { get; init; }

    /// <summary>Whether the bridge runs elevated (SPEC/02 §9.3).</summary>
    public bool BridgeElevated { get; init; }

    /// <summary>The desktop the slots' watchdogs read (SPEC/02 §5.2); tests give recorded windows.</summary>
    public IWindowSource Windows { get; init; } = new Win32WindowSource();

    /// <summary>The exact disposable SolidWorks generation opted into the Debug STEP revision experiment.</summary>
    public InstanceRef? OpenStepProbeTarget { get; init; }

    /// <summary>What reads a dialog's text on the dialog reader thread (SPEC/02 §5.2); tests give a fake.</summary>
    public IDialogTextReader DialogText { get; init; } = new Win32DialogTextReader();

    /// <summary>What reads a dialog's controls and presses its button on the acknowledger thread (SPEC/11 §14); tests give a fake.</summary>
    public IDialogInspector DialogInspector { get; init; } = new Win32DialogInspector();

    /// <summary>Where the slots' watchdogs read SolidWorks crash and hang reports (issue #12); tests give recorded ones or none (null).</summary>
    public IAppEventSource? AppEvents { get; init; } = new WindowsAppEventSource();

    /// <summary>Whether a process with that id and start time runs (null: cannot tell): the pin and in-flight checks.</summary>
    public Func<int, DateTimeOffset, bool?> IsRunning { get; init; } = ProcessIdentity.IsRunning;

    /// <summary>
    /// The worker's folder under the bridge's: the worker is a self-contained app with its own
    /// runtime set, which must not share files with the bridge's (SPEC/01 §3, §10).
    /// </summary>
    public const string WorkerFolderName = "worker";

    /// <summary>The worker executable for a bridge in <paramref name="bridgeDirectory"/>: <c>worker\SwAgent.Host.exe</c> under it.</summary>
    /// <param name="bridgeDirectory">The bridge's folder.</param>
    /// <returns>The path.</returns>
    public static string WorkerExePath(string bridgeDirectory) => Path.Combine(bridgeDirectory, WorkerFolderName, WorkerFileName);

    /// <summary>The product's configuration for these options.</summary>
    /// <param name="options">The command line.</param>
    /// <param name="log">The bridge log.</param>
    /// <returns>The configuration.</returns>
    public static BridgeConfig ForProduct(BridgeOptions options, IBridgeLog log)
    {
        ArgumentNullException.ThrowIfNull(options);
        var dataRoot = DataRoot.ForCurrentUser(options.Instance);
        var drives = new WindowsPathSystem();
        var exe = WorkerExePath(AppContext.BaseDirectory);
        SupervisorOptions Supervising(SlotId slot) => new(new WorkerLaunch(exe, options.WorkerArguments(slot)) { Slot = slot }, KillGate.Spike1Settled)
        {
            PrerequisiteProblem = Release.ReleaseLifecycle.IsPackaged ? SwAgent.Release.InstalledInterop.PrerequisiteProblem : null,
        };
        return new BridgeConfig(
            dataRoot,
            Endpoints.AgentPipeName(CurrentUser.Sid(), options.Instance),
            ToolCatalog.ForBridge(options.TestSleepJob, options.TestJobs, options.TestSlots > 0),
            Supervising(SlotId.User),
            KnowledgeService.ForProduct(dataRoot),
            KitHelp.NextToBridge(drives),
            log,
            drives,
            TimeProvider.System,
            SchedulerOptions.Default,
            DispatcherOptions.Default,
            TestCommands: options.TestCommands)
        {
            TestSlots = [.. options.Slots.Where(s => s.IsTest).Select(s => new SlotConfig(s, Supervising(s),
                AllowedOnly: options.AllowedOnly, PinRefused: "a test slot takes no pin",
                ReservedInstance: options.AllowedOnly?.SingleOrDefault(instance => instance.Pid == options.SwPidOf(s))))],
            AllowedOnly = options.AllowedOnly,
#if DEBUG
            OpenStepProbeTarget = options.TestApproveWrites ? options.TestAllow![0] : null,
            StudyExecutable = options.TestStudyExecutable ?? (options.Instance is null ? Win32.Processes.StudyInstall.Discover() : null),
            StudyWorkerArguments = options.WorkerArguments(SlotId.Study),
#else
            StudyExecutable = Win32.Processes.StudyInstall.Discover(),
#endif
            PinRefused = options.SwPid is not null ? "--sw-pid names the only SolidWorks this test bridge's worker may attach to; it wins over a pin" : null,
            BridgeElevated = Win32.Processes.ProcessScan.SelfElevated(),
            KnowledgeUpdates = KnowledgeUpdaterOptions.ForBridge(options),
        };
    }
}
