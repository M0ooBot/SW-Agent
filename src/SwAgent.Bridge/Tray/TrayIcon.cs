using System.Diagnostics;
using System.Globalization;
using System.Windows.Threading;
using SwAgent.Bridge.Safety;
using SwAgent.Bridge.Updates;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Safety;

namespace SwAgent.Bridge.Tray;

/// <summary>
/// The WinForms tray icon lives on the WPF dispatcher and shows the user slot, worker controls,
/// knowledge, agent setup and the user's safety mode (SPEC/11 §5.1: a badge in Ask and Auto, the mode in the tooltip, a
/// Safety mode submenu, and a notification when the bridge starts in Ask or Auto). Desktop warnings are retained as Windows notifications. Each Review
/// action is bound to the pending package that caused it. The live hold-off window and tray menu
/// expose Release input, Stop now and Force stop for the current job.
/// </summary>
internal sealed partial class TrayIcon : IDisposable
{
    /// <summary>After this long in <c>waiting_for_solidworks</c> the tray says so (SPEC/01 §5.4).</summary>
    public static readonly TimeSpan WaitingNotice = TimeSpan.FromMinutes(2);

    private readonly BridgeHost _host;
    private readonly Action _quit;
    private readonly IBridgeLog _log;
    private readonly NotifyIcon _icon;
    private Icon _image;
    private SafetyMode _shownMode;
    private readonly ToolStripMenuItem _safetyMode;
    private AutoModeWindow? _autoModeWindow;
    private readonly string _title;
    private readonly ToolStripMenuItem _status;
    private readonly ToolStripMenuItem _options = new() { Enabled = false, Visible = false };
    private string _announcedOptions = "";
    private readonly ToolStripMenuItem _stopNow;
    private readonly ToolStripMenuItem _forceStop;
    private readonly ToolStripMenuItem _releaseInput;
    private readonly DesktopNotifications _notifications;
    private readonly ToolStripMenuItem _retry;
    private readonly ToolStripMenuItem _instances;
    private readonly ToolStripMenuItem _restart;
    private readonly ToolStripMenuItem _knowledgeStatus;
    private readonly ToolStripMenuItem _knowledgeReview;
    private readonly ToolStripMenuItem _knowledgeCheck;
    private readonly ToolStripMenuItem _knowledgeRollback;
    private readonly ToolStripMenuItem _quitItem;
    private readonly HashSet<int> _unreachableAnnounced = [];
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _waitingNotice;
    private (BridgeState State, DateTimeOffset Since)? _announced;
    private string? _reportAnnounced;
    private DispatcherTimer? _recheck;
    private ReleaseInputNotification? _releaseNotification;
    private (JobId JobId, string Generation)? _notificationJob;
    private readonly TrayJobMenu _jobMenu = new();
    private ForceStopConfirmation? _forceConfirmation;
    private readonly string? _instance;
    private AgentSetupWindow? _agentSetup;
    private readonly AppUpdater? _updater;
    private readonly ToolStripMenuItem? _appStatus;
    private readonly ToolStripMenuItem? _appCheck;
    private readonly ToolStripMenuItem? _appOffer;
    private readonly ToolStripMenuItem? _appCancel;
    private readonly string? _appActivationResult;
    private AppUpdateWindow? _updateWindow;
    private ExtensionsWindow? _extensionsWindow;

    /// <summary>Shows the icon; call on the UI thread.</summary>
    /// <param name="host">The bridge.</param>
    /// <param name="instance">The test instance name, shown in the tooltip; null for the product.</param>
    /// <param name="quit">Ends the application (the caller stops the bridge).</param>
    /// <param name="log">The bridge log (`tray.*`).</param>
    /// <param name="updater">The packaged application's optional release updater.</param>
    public TrayIcon(BridgeHost host, string? instance, Action quit, IBridgeLog log, AppUpdater? updater = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _instance = instance;
        _quit = quit ?? throw new ArgumentNullException(nameof(quit));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _updater = updater;
        _appActivationResult = updater?.ReadActivationResult();
        _status = new ToolStripMenuItem("Starting…") { Enabled = false };
        _stopNow = new ToolStripMenuItem(TrayJobMenu.StopLabel, null, (_, _) =>
        {
            if (_jobMenu.ActionTarget is { } active)
                _ = ReportStopProblemAsync(() => RequestStopAsync(active.JobId, active.Generation));
        }) { Visible = false };
        _forceStop = new ToolStripMenuItem(TrayJobMenu.ForceLabel, null, (_, _) =>
        {
            if (_jobMenu.ActionTarget is { } active)
                _ = ReportStopProblemAsync(() => ConfirmForceStopAsync(active.JobId, active.Generation));
        }) { Visible = false };
        _releaseInput = new ToolStripMenuItem(TrayJobMenu.ReleaseLabel, null, (_, _) =>
        {
            if (_jobMenu.ActionTarget is { } active)
                _ = _host.Supervisor.ReleaseInputAsync(active.JobId, active.Generation);
        }) { Visible = false };
        _retry = new ToolStripMenuItem("Retry", null, (_, _) => _host.Retry()) { Visible = false };
        _instances = new ToolStripMenuItem("SolidWorks instance");
        _instances.DropDownItems.Add(new ToolStripMenuItem("Automatic")); // filled when it opens
        _instances.DropDownOpening += (_, _) => FillInstances();
        _restart = new ToolStripMenuItem("Restart worker", null, (_, _) => RestartWorker()) { Visible = false };
        // SPEC/11 §5.1 item 5: one radio item per mode, each with its one-line description.
        _safetyMode = new ToolStripMenuItem("Safety mode");
        foreach (var mode in SafetyModeText.All)
            _safetyMode.DropDownItems.Add(new ToolStripMenuItem(SafetyModeItemText(mode), null, (_, _) => ChooseSafetyMode(mode)) { Tag = mode });
        _safetyMode.DropDownOpening += (_, _) => FillAllowances();
        _knowledgeStatus = new ToolStripMenuItem("Knowledge…") { Enabled = false };
        _knowledgeReview = new ToolStripMenuItem("Review knowledge update…", null, (_, _) => _host.Knowledge.RequestReview()) { Visible = false };
        _knowledgeCheck = new ToolStripMenuItem("Check for knowledge updates", null, (_, _) => CheckKnowledge());
        _knowledgeRollback = new ToolStripMenuItem("Roll back knowledge", null, (_, _) => RollbackKnowledge()) { Visible = false };
        var menu = new ContextMenuStrip();
        menu.Items.Add(_status);
        menu.Items.Add(_options);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_stopNow);
        menu.Items.Add(_releaseInput);
        menu.Items.Add(_forceStop);
        menu.Opening += (_, _) =>
        {
            Refresh();
            _jobMenu.Open();
        };
        var studyStarting = new ToolStripMenuItem { Enabled = false, Visible = false };
        menu.Items.Add(studyStarting);
        menu.Opening += (_, _) =>
        {
            var starting = _host.StudyStartingLine;
            studyStarting.Text = starting;
            studyStarting.Visible = starting is not null;
        };
        var stopStudy = new ToolStripMenuItem("Stop study job", null, (_, _) => _host.StudyVariants.CancelFromTray());
        stopStudy.Visible = false;
        menu.Items.Add(stopStudy);
        menu.Opening += (_, _) => stopStudy.Visible = _host.StudyVariants.Status is not null;
        menu.Items.Add(_retry);
        menu.Items.Add(_instances);
        menu.Items.Add(_restart);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_safetyMode);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_knowledgeStatus);
        menu.Items.Add(_knowledgeReview);
        menu.Items.Add(_knowledgeCheck);
        menu.Items.Add(_knowledgeRollback);
        menu.Items.Add(new ToolStripSeparator());
        if (updater is not null)
        {
            _appStatus = new ToolStripMenuItem { Enabled = false };
            _appCheck = new ToolStripMenuItem("Check for SW-Agent updates", null, (_, _) => _ = updater.CheckAsync());
            _appOffer = new ToolStripMenuItem("Review SW-Agent update…", null,
                (_, _) => _ = OpenAppOfferAsync(updater.Status.Offer));
            _appCancel = new ToolStripMenuItem("Cancel SW-Agent update", null, (_, _) => updater.Cancel());
            menu.Items.AddRange([_appStatus, _appCheck, _appOffer, _appCancel, new ToolStripSeparator()]);
        }
        menu.Items.Add(new ToolStripMenuItem("Extensions…", null, (_, _) => OpenExtensions()));
        var developerExtensions = new ToolStripMenuItem("Developer extensions", null,
            (_, _) => _host.SetDeveloperExtensions(!_host.Grants.DeveloperEnabled));
        menu.Opening += (_, _) => developerExtensions.Checked = _host.Grants.DeveloperEnabled;
        menu.Items.Add(developerExtensions);
        menu.Items.Add(new ToolStripMenuItem("Agent setup…", null, (_, _) => OpenAgentSetup()));
        menu.Items.Add(new ToolStripMenuItem("Remove agent setup…", null, (_, _) => OpenAgentSetup(remove: true)));
        menu.Items.Add(new ToolStripMenuItem("Open data folder", null, (_, _) => OpenDataFolder()));
        _quitItem = new ToolStripMenuItem("Quit", null, (_, _) => _quit());
        menu.Items.Add(_quitItem);
        // Test instances keep their name in the icon text (SPEC/02 §14), the status line after it.
        _title = instance is null ? "SW-Agent" : "SW-Agent (" + instance + ")";
        _shownMode = _host.SafetyMode.Current;
        _image = TrayIconImage.Load(SystemInformation.SmallIconSize, _shownMode);
        _dispatcher = Dispatcher.CurrentDispatcher;
        _notifications = new DesktopNotifications(instance, _title, _log, _dispatcher);
        _icon = new NotifyIcon
        {
            Icon = _image,
            Text = _title,
            ContextMenuStrip = menu,
            Visible = true,
        };
#if DEBUG
        RegisterOwnedStopAcceptance();
#endif
        new TrayShownCheck(_log, _title, () => TrayPresence.Find(_icon),
            id => Environment.ProcessPath is { } exe ? TrayPresence.Promoted(exe, id) : null, AddAgain, Later).Run();
        // The supervisor raises Changed on its own threads; the icon is refreshed on this one. The
        // 2-minute notice for a silent SolidWorks is a one-shot timer started when that state begins.
        _waitingNotice = new DispatcherTimer(DispatcherPriority.Background, _dispatcher);
        _waitingNotice.Tick += (_, _) =>
        {
            _waitingNotice.Stop();
            Refresh();
        };
        _host.Supervisor.Changed += OnChanged;
        _host.Notice += OnNotice;
        foreach (var slot in _host.Slots.All)
            slot.Scheduler.ReadOnlyHandoff += OnReadOnlyHandoff;
        _host.QuitRequested += OnQuitRequested;
        _host.Knowledge.Changed += OnKnowledgeChanged;
        _host.Knowledge.Notice += OnKnowledgeNotice;
        _host.SafetyMode.Changed += OnSafetyModeChanged;
        if (updater is not null)
        {
            updater.Changed += OnAppUpdateChanged;
            updater.Offered += OnAppUpdateOffered;
            RefreshAppUpdates();
        }
        Refresh();
        RefreshKnowledge();
        RefreshSafetyMode();
        AnnounceSafetyModeAtStart();
        if (_host.QuitReportAtStart is { } quitReport)
            Notify(QuitBalloon(quitReport), ToolTipIcon.Warning);
        else if (_host.BridgeElevated)
            Notify("SW-Agent is running as administrator; it cannot see a SolidWorks started normally", ToolTipIcon.Warning);
        if (_host.StudyNoticeAtStart is { } studyNotice)
            Notify(studyNotice, ToolTipIcon.Warning);
    }

    /// <summary>The icon, for tests.</summary>
    internal NotifyIcon NotifyIcon => _icon;

    internal void OpenAgentSetup(bool firstRun = false, bool remove = false)
    {
        if (_agentSetup is not null)
        {
            _agentSetup.SetRemovalMode(remove);
            if (_agentSetup.WindowState == System.Windows.WindowState.Minimized)
                _agentSetup.WindowState = System.Windows.WindowState.Normal;
            _ = _agentSetup.Activate();
            return;
        }
        var setup = new AgentSetupWindow(_instance, firstRun, remove, _host.SafetyMode.Current, ChooseSafetyMode);
        _agentSetup = setup;
        setup.Closed += (_, _) => _agentSetup = null;
        setup.Show();
    }

    // TrayShownCheck: the icon added once more when the notification area still lacks it.
    private void AddAgain()
    {
        _icon.Visible = false;
        _icon.Visible = true;
    }

    // TrayShownCheck: one later check, on this thread, stopped with the icon.
    private void Later(TimeSpan delay, Action action)
    {
        _recheck?.Stop();
        _recheck = new DispatcherTimer(delay, DispatcherPriority.Background, (_, _) =>
        {
            _recheck?.Stop();
            action();
        }, _dispatcher);
    }

    private void Notify(string text, ToolTipIcon kind, Knowledge.KnowledgeReviewTarget? review = null)
    {
        var title = kind is ToolTipIcon.Warning or ToolTipIcon.Error ? "SW-Agent warning" : "SW-Agent";
        if (review is null)
            _notifications.Show(title, text);
        else
            _notifications.Show("Knowledge update " + review.Version, text, "Review",
                () => _host.Knowledge.RequestReviewAsync(review));
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_updater is { } updater)
        {
            updater.Changed -= OnAppUpdateChanged;
            updater.Offered -= OnAppUpdateOffered;
        }
        _host.Supervisor.Changed -= OnChanged;
        _host.Notice -= OnNotice;
        foreach (var slot in _host.Slots.All)
            slot.Scheduler.ReadOnlyHandoff -= OnReadOnlyHandoff;
        _notifications.Dispose();
        _host.QuitRequested -= OnQuitRequested;
        _host.Knowledge.Changed -= OnKnowledgeChanged;
        _host.Knowledge.Notice -= OnKnowledgeNotice;
        _host.SafetyMode.Changed -= OnSafetyModeChanged;
        _autoModeWindow?.Close();
        _extensionsWindow?.Close();
        _waitingNotice.Stop();
        _recheck?.Stop();
        _forceConfirmation?.Close();
        _releaseNotification?.Dismiss();
        _icon.Visible = false;
        _icon.Dispose();
        _image.Dispose();
    }

    private void OpenExtensions()
    {
        if (_extensionsWindow is { } existing)
        {
            existing.Activate();
            return;
        }
        var window = new ExtensionsWindow(_host.ExtensionManagement);
        _extensionsWindow = window;
        window.Closed += (_, _) => _extensionsWindow = null;
        window.Show();
    }

    private void OnChanged() => _dispatcher.BeginInvoke(Refresh);

    private void OnSafetyModeChanged(SafetyModeChange change) => _dispatcher.BeginInvoke(RefreshSafetyMode);

    // The submenu's check and title, the badge and the tooltip follow the mode the bridge holds.
    private void RefreshSafetyMode()
    {
        var mode = _host.SafetyMode.Current;
        _safetyMode.Text = "Safety mode: " + SafetyModeText.Name(mode);
        foreach (var item in _safetyMode.DropDownItems.OfType<ToolStripMenuItem>())
            item.Checked = item.Tag is SafetyMode choice && choice == mode;
        if (mode != _shownMode)
        {
            var previous = _image;
            _image = TrayIconImage.Load(SystemInformation.SmallIconSize, mode);
            _icon.Icon = _image;
            previous.Dispose();
            _shownMode = mode;
        }
        _agentSetup?.ShowSafetyMode(mode);
        Refresh();
    }

    /// <summary>
    /// The user chose a safety mode in the tray menu, the setup window or a notification. Auto shows its window the first
    /// time; a change that cannot be saved is reported and the mode stays as it was.
    /// </summary>
    /// <param name="mode">The mode.</param>
    /// <returns>Whether that mode is now set.</returns>
    internal bool ChooseSafetyMode(SafetyMode mode)
    {
        var current = _host.SafetyMode.Stored;
        if (mode == current.Mode)
            return true;
        var confirmed = false;
        if (mode == SafetyMode.Auto && !current.AutoConfirmed)
        {
            if (_autoModeWindow is { } open)
            {
                open.Activate();
                return false;
            }
            var window = new AutoModeWindow();
            if (_agentSetup is { IsVisible: true } setup)
                window.Owner = setup;
            _autoModeWindow = window;
            try { window.ShowDialog(); }
            finally { _autoModeWindow = null; }
            if (!window.Confirmed)
                return false;
            confirmed = true;
        }
        if (_host.SetSafetyMode(mode, confirmed) is { } refused)
        {
            Notify(Fit($"The safety mode is still {SafetyModeText.Name(_host.SafetyMode.Current)}: {refused}", 250), ToolTipIcon.Warning);
            RefreshSafetyMode();
            return false;
        }
        RefreshSafetyMode();
        return true;
    }

    // SPEC/11 §8.3: after the modes, the session allowances in force, each a Revoke item.
    internal void FillAllowances()
    {
        var items = _safetyMode.DropDownItems;
        while (items.Count > SafetyModeText.All.Count)
        {
            var old = items[^1];
            items.Remove(old);
            old.Dispose();
        }
        var allowances = _host.Allowances.Current();
        if (allowances.Count == 0)
            return;
        items.Add(new ToolStripSeparator());
        items.Add(new ToolStripMenuItem("Session allowances (click to revoke)") { Enabled = false });
        foreach (var allowance in allowances)
        {
            var id = allowance.Id;
            items.Add(new ToolStripMenuItem(AllowanceItemText(allowance), null, (_, _) => _host.Allowances.Revoke(id))
            {
                ToolTipText = $"Allowed for {allowance.Client} by the review of {allowance.GrantedFor}: " + string.Join(", ", allowance.RuleIds),
            });
        }
    }

    /// <summary>A session allowance's Revoke item: the agent, the rules and when it ends on its own.</summary>
    /// <param name="allowance">The allowance.</param>
    /// <returns>The item's text.</returns>
    internal static string AllowanceItemText(SessionAllowance allowance) =>
        Fit($"Revoke · {allowance.Client} ({Mcp.AgentSession.SessionRef(allowance.SessionId)}) · {string.Join(", ", allowance.RuleIds)} · until {allowance.ExpiresAt.ToLocalTime().ToString("t", CultureInfo.CurrentCulture)}", 140);

    // The start-up notice: clicking its body does nothing but dismiss it; only its button changes the mode.
    private void AnnounceSafetyMode(SafetyMode mode, bool changedOutsideTray) => _notifications.ShowActions(
        $"SW-Agent is in {SafetyModeText.Name(mode)} mode",
        (changedOutsideTray ? "The mode was changed outside the tray. " : "") + SafetyModePolicy.NoticeBody(mode),
        static () => Task.FromResult(true),
        new DesktopNoticeAction("Switch to Guarded", () => Task.FromResult(ChooseSafetyMode(SafetyMode.Guarded))));

    // SPEC/11 §5.1 item 3: what the bridge found at start, said once.
    private void AnnounceSafetyModeAtStart()
    {
        switch (_host.SafetyMode.StartNotice)
        {
            case SafetyModeStartNotice.SettingsUnreadable:
                Notify(Fit(SettingsUnreadableNotice, 250), ToolTipIcon.Warning);
                break;
            case SafetyModeStartNotice.AutoNotConfirmed:
                Notify(Fit(AutoNotConfirmedNotice, 250), ToolTipIcon.Warning);
                break;
        }
        if (_shownMode != SafetyMode.Guarded)
            AnnounceSafetyMode(_shownMode, _host.SafetyMode.StartNotice == SafetyModeStartNotice.ChangedOutsideTray);
    }

    internal const string SettingsUnreadableNotice =
        "SW-Agent cannot read settings.json, so the safety mode is Guarded. Repair or remove the file (Open data folder).";

    internal const string AutoNotConfirmedNotice =
        "settings.json asks for Auto mode, which was not turned on in the SW-Agent tray, so SW-Agent started in Guarded. Choose Auto in the tray menu to turn it on.";

    /// <summary>A safety mode's tray menu item: its name and its one-line description.</summary>
    internal static string SafetyModeItemText(SafetyMode mode) => SafetyModeText.Name(mode) + " · " + SafetyModeText.Description(mode);

    /// <summary>The icon's tooltip: the title, the safety mode and the status line, within the notification area's 127 characters.</summary>
    internal static string TooltipText(string title, SafetyMode mode, string line) =>
        Fit($"{title} · {SafetyModeText.Name(mode)} mode: {line}", 127);

    private void OnAppUpdateChanged() => _dispatcher.BeginInvoke(RefreshAppUpdates);

    private void OnAppUpdateOffered(AppRelease release) => _dispatcher.BeginInvoke(() =>
    {
        var deferred = false;
        _notifications.ShowActions($"SW-Agent {release.Version} is available", "SW-Agent will restart when SolidWorks work is complete.",
            () => deferred ? Task.FromResult(false) : OpenAppOfferAsync(release),
            new("Update", () => deferred ? Task.FromResult(false) : _updater!.ApproveAsync(release)),
            new("Later", () =>
            {
                deferred = true;
                return Task.FromResult(true);
            }),
            new("Release notes", () => Task.FromResult(AppUpdateWindow.OpenNotes(release, _log))));
    });

    private async Task<bool> OpenAppOfferAsync(AppRelease? release)
    {
        if (release is null || _updater is not { Status: { Phase: AppUpdatePhase.Idle, Offer: { } current } } || current != release)
            return false;
        if (_updateWindow is not null)
        {
            _ = _updateWindow.Activate();
            return false;
        }
        _updateWindow = new AppUpdateWindow(release, _log);
        var approved = false;
        try { approved = _updateWindow.ShowDialog() == true; }
        finally { _updateWindow = null; }
        return approved && await _updater.ApproveAsync(release).ConfigureAwait(true);
    }

    private void RefreshAppUpdates()
    {
        var status = _updater!.Status;
        var detail = status.Detail ?? (status.Phase == AppUpdatePhase.Checking
            ? "Checking for SW-Agent updates…" : _appActivationResult);
        _appStatus!.Text = Fit(detail ?? "", 120);
        if (status.Phase == AppUpdatePhase.Waiting)
            _appStatus.Text = Fit($"Update waiting: {status.Detail}", 120);
        _appStatus.Visible = _appStatus.Text.Length > 0;
        _appStatus.ToolTipText = detail;
        _appOffer!.Text = $"SW-Agent {status.Offer?.Version} update…";
        _appOffer.Visible = status is { Phase: AppUpdatePhase.Idle, Offer: not null };
        _appCheck!.Enabled = status.Phase == AppUpdatePhase.Idle;
        _appCancel!.Visible = status.Phase is AppUpdatePhase.Downloading or AppUpdatePhase.Waiting;
    }

    private void OnQuitRequested(string _) => OnChanged();

    private void OnNotice(string line) => _dispatcher.BeginInvoke(() =>
    {
        Notify(Fit(line, 250), ToolTipIcon.Info);
        _extensionsWindow?.Refresh();
    });

    private void OnReadOnlyHandoff(JobFinding finding) => _dispatcher.BeginInvoke(() =>
        _notifications.Show("SolidWorks left the document read-only",
            Fit($"{finding.Path}. {finding.Detail} Close and reopen it for editing when it is safe.", 430)));

    private void OnKnowledgeChanged() => _dispatcher.BeginInvoke(RefreshKnowledge);

    private void OnKnowledgeNotice(Knowledge.KnowledgeNotice notice) => _dispatcher.BeginInvoke(() => Notify(
        Fit(notice.Text, 250),
        notice.Kind is Knowledge.KnowledgeNoticeKind.Refused or Knowledge.KnowledgeNoticeKind.CurrentUnusable
            or Knowledge.KnowledgeNoticeKind.PluginFailed ? ToolTipIcon.Warning : ToolTipIcon.Info,
        notice.Review));

    private void RefreshKnowledge()
    {
        var status = _host.Knowledge.Status;
        _knowledgeStatus.Text = Fit(status.StatusLine, 120);
        _knowledgeReview.Visible = status.Pending is not null;
        _knowledgeReview.Text = status.Pending is { } pending ? $"Review knowledge update {pending}…" : "Review knowledge update…";
        _knowledgeCheck.Visible = _host.Knowledge.HasSource;
        _knowledgeRollback.Visible = status.RollbackTo is not null;
        _knowledgeRollback.Text = status.RollbackTo is { } previous ? $"Roll back knowledge to {previous}" : "Roll back knowledge";
    }

    private void CheckKnowledge() => _ = CheckKnowledgeAsync();

    // A manual check always reports its actual outcome, including repeated pending/refused versions.
    private async Task CheckKnowledgeAsync()
    {
        try
        {
            var outcome = await _host.Knowledge.CheckAsync(fromTray: true).ConfigureAwait(true);
            if (outcome.Announced)
                return;
            var warning = outcome.Kind is Knowledge.KnowledgeOutcomeKind.Failed or Knowledge.KnowledgeOutcomeKind.Refused
                or Knowledge.KnowledgeOutcomeKind.NoSource;
            Notify(Fit(Capitalised(outcome.Text).TrimEnd('.') + ".", 250), warning ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }
#pragma warning disable CA1031 // A menu click must not bring the tray down.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Notify(Fit("The knowledge check failed: " + ex.Message, 250), ToolTipIcon.Error);
        }
    }

    private void RollbackKnowledge() => _ = RollbackKnowledgeAsync();

    private async Task RollbackKnowledgeAsync()
    {
        try
        {
            var why = await _host.Knowledge.RollbackAsync().ConfigureAwait(true);
            Notify(Fit(why is null ? $"Knowledge rolled back: {_host.Knowledge.StatusLine}." : "Knowledge was not rolled back: " + why, 250),
                why is null ? ToolTipIcon.Info : ToolTipIcon.Warning);
        }
#pragma warning disable CA1031 // A menu click must not bring the tray down.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Notify(Fit("Knowledge was not rolled back: " + ex.Message, 250), ToolTipIcon.Error);
        }
    }

    // SPEC/02 §9.2: Automatic (checked when nothing is pinned), then one item per SolidWorks of the last
    // instances report, the pinned one checked, an unusable one disabled with its reason.
    private void FillInstances()
    {
        var snapshot = _host.Supervisor.Snapshot();
        var items = _instances.DropDownItems;
        while (items.Count > 0)
        {
            var old = items[0];
            items.RemoveAt(0);
            old.Dispose();
        }
        var refused = _host.UserSlot.Config.PinRefused;
        var pending = PendingNote(snapshot);
        items.Add(new ToolStripMenuItem("Automatic" + (snapshot.Pinned is null ? pending : ""), null, (_, _) => Pin(null)) { Checked = snapshot.Pinned is null, Enabled = refused is null });
        var list = snapshot.Instances?.List ?? [];
        if (list.Count == 0)
            items.Add(new ToolStripMenuItem("No SolidWorks running") { Enabled = false });
        foreach (var instance in list)
        {
            var pin = instance.Start is { } start ? new InstanceRef(instance.Pid, start) : null;
            var chosen = pin is not null && snapshot.Pinned == pin;
            var item = new ToolStripMenuItem(InstanceText(instance) + (instance.Usable ? "" : $" ({instance.Reason})") + (chosen ? pending : ""), null, (_, _) => Pin(pin))
            {
                Checked = chosen,
                Enabled = instance.Usable && pin is not null && refused is null,
            };
            items.Add(item);
        }
    }

    /// <summary>
    /// What the checked choice of the SolidWorks instance menu adds while the worker has not taken it yet: " (applies at
    /// the next start)" in <c>start_failed</c> (no worker until Retry), " (switching…)" while the worker applies it, else nothing.
    /// </summary>
    /// <param name="snapshot">The user slot now.</param>
    /// <returns>The note, with its leading space, or empty.</returns>
    internal static string PendingNote(SupervisorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!snapshot.SelectionPending)
            return "";
        return snapshot.State == BridgeState.StartFailed ? " (applies at the next start)" : " (switching…)";
    }

    /// <summary>"SolidWorks 2026 · PID 12345 · &lt;window title&gt; · started 09:12" (SPEC/02 §9.2).</summary>
    internal static string InstanceText(InstanceInfo instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var major = instance.ExeVersion is { } version && Version.TryParse(version, out var parsed) ? parsed.Major : (int?)null;
        var parts = new List<string> { major is { } m ? string.Create(CultureInfo.InvariantCulture, $"SolidWorks {m + 1992}") : "SolidWorks", string.Create(CultureInfo.InvariantCulture, $"PID {instance.Pid}") };
        if (!string.IsNullOrWhiteSpace(instance.Title))
            parts.Add(Fit(instance.Title, 60));
        if (instance.Start is { } start)
            parts.Add("started " + start.ToLocalTime().ToString("HH:mm", CultureInfo.CurrentCulture));
        return string.Join(" · ", parts);
    }

    private void Pin(InstanceRef? pin) => _ = _host.PinAsync(pin); // a refusal comes back as a notice

    private async Task ReportStopProblemAsync(Func<Task<string?>> stop)
    {
        if (await stop().ConfigureAwait(true) is { } why)
            Notify(Fit("The call was not stopped: " + why, 250), ToolTipIcon.Warning);
    }

    private Task<string?> RequestStopAsync(JobId jobId, string generation) =>
        RunStopActionAsync(() => _host.Supervisor.StopNowAsync(jobId, generation));

    private Task<string?> ConfirmForceStopAsync(JobId jobId, string generation) => RunStopActionAsync(async () =>
    {
        if (!CanForceStop(_host.Supervisor.Snapshot(), _host.Quitting, jobId, generation))
            return "The selected job can no longer be force stopped.";
        if (_forceConfirmation is { } existing)
        {
            existing.Activate();
            return null;
        }

        var confirmation = new ForceStopConfirmation(_title);
        _forceConfirmation = confirmation;
#if DEBUG
        _forceConfirmationJob = (jobId, generation);
#endif
        bool approved;
        try { approved = confirmation.ShowDialog() == true; }
        finally
        {
            _forceConfirmation = null;
#if DEBUG
            _forceConfirmationJob = null;
#endif
        }
        if (!approved)
            return null;
        if (!CanForceStop(_host.Supervisor.Snapshot(), _host.Quitting, jobId, generation))
            return "The selected job can no longer be force stopped.";
        return await _host.Supervisor.ForceStopAsync(jobId, generation).ConfigureAwait(true);
    });

    internal static bool CanForceStop(SupervisorSnapshot snapshot, bool quitting, JobId jobId, string generation) =>
        !quitting && snapshot.State != BridgeState.Stopping && snapshot.CanForceStop &&
        snapshot.RunningJob == jobId && snapshot.WorkerGeneration == generation;

    private static async Task<string?> RunStopActionAsync(Func<Task<string?>> stop)
    {
        try
        {
            return await stop().ConfigureAwait(true);
        }
#pragma warning disable CA1031 // A menu click must not bring the tray down.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return ex.Message;
        }
    }

    private void RestartWorker() => _ = RestartWorkerAsync();

    private async Task RestartWorkerAsync()
    {
        try
        {
            if (await _host.RestartWorkerAsync().ConfigureAwait(true) is { } why)
                Notify(Fit("The worker was not restarted: " + why, 250), ToolTipIcon.Warning);
        }
#pragma warning disable CA1031 // A menu click must not bring the tray down.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Notify(Fit("The worker was not restarted: " + ex.Message, 250), ToolTipIcon.Error);
        }
    }

    private void Refresh()
    {
        var snapshot = _host.Supervisor.Snapshot();
        var changedMenuTarget = _jobMenu.Refresh(snapshot.RunningJob, snapshot.WorkerGeneration);
        if (changedMenuTarget && _icon.ContextMenuStrip is { Visible: true } menu)
            menu.Close();
        ScheduleWaitingNotice(snapshot);
        var line = StatusLine(snapshot);
        _status.Text = Fit(_title == "SW-Agent" ? line : _title + ": " + line, 120);
        _icon.Text = TooltipText(_title, _host.SafetyMode.Current, line);
        var quitting = _host.Quitting || snapshot.State == BridgeState.Stopping;
        _stopNow.Visible = snapshot.RunningJob is not null;
        _stopNow.Enabled = _jobMenu.Displayed is not null && StopNowEnabled(snapshot, quitting);
        _forceStop.Visible = snapshot.CanForceStop && !quitting && _jobMenu.Displayed is not null;
        RefreshReleaseInput(snapshot, quitting);
        _quitItem.Enabled = !quitting; // a second Quit would do nothing: the line says what the quit waits for
        _quitItem.Text = quitting ? "Quitting…" : "Quit";
        _retry.Visible = snapshot.State is BridgeState.StartFailed or BridgeState.LeftOpen;
        _restart.Visible = snapshot.WorkerPid is not null;
        _restart.Enabled = snapshot.State == BridgeState.Ready;
        AnnounceUnreachable(snapshot);
        Announce(snapshot);
        ShowUnrestoredOptions();
    }

    // The options that did not go back: in the menu while any is left, and said once when the list changes.
    private void ShowUnrestoredOptions()
    {
        var options = _host.UnrestoredOptions();
        var text = string.Join(Environment.NewLine, options);
        _options.Visible = options.Count > 0;
        _options.Text = Fit(options.Count == 1 ? options[0] : options.Count + " SolidWorks options are not set back", 120);
        _options.ToolTipText = text;
        if (text == _announcedOptions)
            return;
        _announcedOptions = text;
        if (options.Count > 0)
            Notify(Fit(text, 250), ToolTipIcon.Warning);
    }

    private void RefreshReleaseInput(SupervisorSnapshot snapshot, bool quitting)
    {
        var holdActive = !quitting && snapshot.HoldOffDeadline is not null;
        var pending = !quitting && snapshot.StopNowPending;
        var job = holdActive || pending ? _jobMenu.Displayed : null;
        _releaseInput.Visible = holdActive && job is not null;
        if (job == _notificationJob)
        {
            if (snapshot.HoldOffDeadline is { } currentDeadline)
                _releaseNotification?.UpdateClock(currentDeadline, snapshot.HoldOffPausedRemaining, snapshot.HoldOffStage);
            _releaseNotification?.UpdateStopping(pending, snapshot.CanForceStop, snapshot.KillWaitsFor is not null);
            return;
        }
        _notificationJob = job;
        _releaseNotification?.Dismiss();
        if (job is not { } active)
            return;
        var deadline = snapshot.HoldOffDeadline ?? DateTimeOffset.UtcNow;
        var notification = new ReleaseInputNotification(_title, deadline,
            () => _host.Supervisor.ReleaseInputAsync(active.JobId, active.Generation),
            () => RequestStopAsync(active.JobId, active.Generation),
            () => ConfirmForceStopAsync(active.JobId, active.Generation));
        _releaseNotification = notification;
        notification.UpdateClock(deadline, snapshot.HoldOffPausedRemaining, snapshot.HoldOffStage);
        notification.UpdateStopping(pending, snapshot.CanForceStop, snapshot.KillWaitsFor is not null);
        notification.Closed += (_, _) =>
        {
            if (ReferenceEquals(_releaseNotification, notification))
                _releaseNotification = null;
        };
        notification.Show();
    }

    // SPEC/02 §9.3: said once per process.
    private void AnnounceUnreachable(SupervisorSnapshot snapshot)
    {
        foreach (var instance in snapshot.Instances?.List ?? [])
        {
            if (instance.Reason != Win32.Processes.ElevationClassifier.ElevationMismatch || !_unreachableAnnounced.Add(instance.Pid))
                continue;
            Notify(Fit(ElevationNotes.Mismatched([instance.Pid]), 250), ToolTipIcon.Warning);
        }
    }

    private void ScheduleWaitingNotice(SupervisorSnapshot snapshot)
    {
        if (snapshot.State != BridgeState.WaitingForSolidWorks)
        {
            _waitingNotice.Stop();
            return;
        }
        var due = WaitingNotice - (DateTimeOffset.UtcNow - snapshot.Since);
        if (due > TimeSpan.Zero && !_waitingNotice.IsEnabled)
        {
            _waitingNotice.Interval = due;
            _waitingNotice.Start();
        }
    }

    private void Announce(SupervisorSnapshot snapshot)
    {
        if (snapshot.RecoveryReport is { } report && report != _reportAnnounced)
        {
            // What replay left alone on purpose (documents that look stray, entries too old): said once.
            _reportAnnounced = report;
            Notify(Fit(ReportBalloon(snapshot.State, report), 250), snapshot.State == BridgeState.LeftOpen ? ToolTipIcon.Warning : ToolTipIcon.Info);
            return;
        }
        var waitingLong = snapshot.State == BridgeState.WaitingForSolidWorks && DateTimeOffset.UtcNow - snapshot.Since >= WaitingNotice;
        if (snapshot.State is not (BridgeState.StartFailed or BridgeState.LeftOpen) && !waitingLong)
            return;
        if (_announced == (snapshot.State, snapshot.Since))
            return;
        _announced = (snapshot.State, snapshot.Since);
        var text = snapshot.State == BridgeState.StartFailed && snapshot.Problem is { } problem
            ? $"The SolidWorks worker failed to start: {problem}. Use Retry in the tray menu."
            : waitingLong && snapshot.Dialog is null
                ? "SolidWorks has not answered for 2 minutes; a SolidWorks dialog may be waiting: answer No."
                : Capitalised(snapshot.What) + ".";
        Notify(Fit(text, 250), snapshot.State == BridgeState.StartFailed ? ToolTipIcon.Error : ToolTipIcon.Warning);
    }

    /// <summary>
    /// Whether Stop now can be clicked. Disable it while a stop is pending, a kill waits for a dialog, or SW-Agent quits.
    /// </summary>
    /// <param name="snapshot">The user slot now.</param>
    /// <param name="quitting">A quit has been asked for.</param>
    /// <returns>True when enabled.</returns>
    internal static bool StopNowEnabled(SupervisorSnapshot snapshot, bool quitting)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return !snapshot.StopNowPending && snapshot.KillWaitsFor is null && !quitting && snapshot.State != BridgeState.Stopping;
    }

    /// <summary>The quit report's notification: short, pointing where the report is in full (the log, or the kept file when the log could not take it).</summary>
    internal static string QuitBalloon(QuitReportFound report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var where = report.KeptAt is null
            ? "the bridge log (tray menu, Open data folder, logs)"
            : $"{System.IO.Path.GetFileName(report.KeptAt)} (tray menu, Open data folder)";
        return "When SW-Agent was last quit, SolidWorks may have been left with settings changed or documents open hidden. Details: " + where + ".";
    }

    /// <summary>
    /// The notification for what the last recovery reported: after <c>done</c>, SolidWorks was set back and the report says what
    /// was left alone on purpose; after <c>left_open</c> it was not (or, a dialog having stayed up, there was nothing to
    /// set back), and the report says why.
    /// </summary>
    /// <param name="state">The slot's state.</param>
    /// <param name="report">The report.</param>
    /// <returns>The text.</returns>
    internal static string ReportBalloon(BridgeState state, string report) =>
        state == BridgeState.LeftOpen
            ? "Recovery after a stopped call reported: " + report + "."
            : "After a stopped call SolidWorks was set back; " + report + ".";

    /// <summary>The menu's status line: connection and lifecycle, the dialog's title while one holds a call or recovery (SPEC/02 §14).</summary>
    /// <param name="snapshot">The user slot now.</param>
    /// <returns>The line.</returns>
    internal static string StatusLine(SupervisorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Line(snapshot) + (snapshot.NotResponding ? " · SolidWorks is not responding" : "");
    }

    private static string Line(SupervisorSnapshot snapshot)
    {
        if (snapshot.KillWaitsFor is { } waiting)
            return $"SW-Agent will stop its call when you answer “{waiting.Title}” in SolidWorks";
        if (snapshot.StopNowPending)
            return "Stopping…";
        if (snapshot.Notice is { } notice)
            return notice;
        if (snapshot.ModalDialog is { } dialog)
            return snapshot.Answer.Connection == Slots.SlotConnection.WaitingOnDialog
                ? $"SolidWorks is waiting for an answer to “{dialog.Title}” before it can finish starting"
                : $"SolidWorks dialog waiting: “{dialog.Title}”";
        if (snapshot.State != BridgeState.Ready || snapshot.PinWaitingFor is not null)
            return Capitalised(snapshot.What);
        if (snapshot.Connection is { State: Core.Ipc.ConnectionState.Attached } attached)
            return $"Attached to SolidWorks {attached.Revision} (PID {attached.SwPid})";
        // SPEC/02 §9.3: every SolidWorks running is unreachable for elevation; the same words as sw_status.
        if (ElevationNotes.EveryoneMismatched(snapshot.Instances))
            return ElevationNotes.Mismatched(ElevationNotes.MismatchedPids(snapshot.Instances));
        return snapshot.ConnectionState == Core.Ipc.ConnectionState.Lost ? "SolidWorks went away; waiting for it" : "Ready; no SolidWorks running";
    }

    private void OpenDataFolder()
    {
        try
        {
            System.IO.Directory.CreateDirectory(_host.DataRootPath);
            using var _ = Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { _host.DataRootPath }, UseShellExecute = false });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or System.IO.IOException or UnauthorizedAccessException)
        {
            Notify(Fit("Could not open the data folder: " + ex.Message, 250), ToolTipIcon.Error);
        }
    }

    private static string Capitalised(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private static string Fit(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}

internal sealed class TrayJobMenu
{
    internal const string StopLabel = "Stop now";
    internal const string ReleaseLabel = "Release input";
    internal const string ForceLabel = "Force stop";

    private bool _opened;
    private (JobId JobId, string Generation)? _openedFor;

    internal (JobId JobId, string Generation)? Displayed { get; private set; }

    // Keep a delayed click bound to the old job until the menu is opened again.
    internal (JobId JobId, string Generation)? ActionTarget => _opened ? _openedFor : Displayed;

    internal void Open()
    {
        _openedFor = Displayed;
        _opened = true;
    }

    // The tray closes a visible menu before showing controls for a different job or worker.
    internal bool Refresh(JobId? jobId, string? generation)
    {
        Displayed = jobId is { } id && generation is not null ? (id, generation) : null;
        return _opened && Displayed != _openedFor;
    }
}
