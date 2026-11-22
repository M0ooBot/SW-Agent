using System.Diagnostics;
using System.Globalization;
using System.Windows.Threading;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;

namespace SwAgent.Bridge.Tray;

/// <summary>
/// The tray icon (SPEC/01 §5.1, SPEC/02 §14): a WinForms <see cref="NotifyIcon"/> (WPF has none) on the WPF
/// dispatcher thread, showing the <c>user</c> slot. Menu, top to bottom: the status line (naming a SolidWorks dialog
/// while one holds a call, SPEC/02 §5.3), Stop now (while a job runs, §6), Retry (shown in <c>start_failed</c> and
/// <c>left_open</c>), SolidWorks instance ▸ (Automatic, then each SolidWorks of the last instances report, §9.2),
/// Restart worker (while a worker runs, §8), then the knowledge items (SPEC/03 §17: a disabled status line, Review
/// knowledge update… while one is pending, Check for knowledge updates, Roll back knowledge to … while rollback is
/// offered), Open data folder, Quit. A balloon, once per occurrence, says when the
/// worker failed to start, when SolidWorks was left with documents open, when SolidWorks has not answered for 2
/// minutes, when a dialog holds a call or a kill waits for one, when a pin was cleared or a switch refused, when a
/// SolidWorks is unreachable at another elevation, and when the bridge itself runs elevated; when every SolidWorks is
/// unreachable for elevation the status line says so too. The knowledge side's balloons (installed, waiting for review,
/// refused, current unusable) come from <see cref="Knowledge.KnowledgeUpdater.Notice"/>, each once per version. A balloon
/// click acts on the balloon shown last (<c>BalloonTipClicked</c> does not say which was clicked): each balloon sets or
/// clears that action. Windows shows a balloon for a few seconds and keeps none in the notification centre, so each
/// balloon asked for is logged too (`tray.balloon`: asked for, not necessarily shown;
/// Windows drops one while the icon is absent or Focus is on), and the log says whether the notification area has the
/// icon and where (`tray.shown`, or `tray.notShown`, <see cref="TrayShownCheck"/>; Windows 11 puts a new icon under
/// the taskbar's ^ until the user turns it on in Settings). The icon is SwAgent.ico, the executable's icon too.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    /// <summary>After this long in <c>waiting_for_solidworks</c> the tray says so (SPEC/01 §5.4).</summary>
    public static readonly TimeSpan WaitingNotice = TimeSpan.FromMinutes(2);

    private readonly BridgeHost _host;
    private readonly Action _quit;
    private readonly IBridgeLog _log;
    private readonly NotifyIcon _icon;
    private readonly Icon _image;
    private readonly string _title;
    private readonly ToolStripMenuItem _status;
    private readonly ToolStripMenuItem _stopNow;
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
    private Action? _balloonAction; // what a click on the balloon shown last does (SPEC/03 §17)
    private ReleaseInputNotification? _releaseNotification;
    private (JobId JobId, string Generation)? _releaseJob;

    /// <summary>Shows the icon; call on the UI thread.</summary>
    /// <param name="host">The bridge.</param>
    /// <param name="instance">The test instance name, shown in the tooltip; null for the product.</param>
    /// <param name="quit">Ends the application (the caller stops the bridge).</param>
    /// <param name="log">The bridge log (`tray.*`).</param>
    public TrayIcon(BridgeHost host, string? instance, Action quit, IBridgeLog log)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _quit = quit ?? throw new ArgumentNullException(nameof(quit));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _status = new ToolStripMenuItem("Starting…") { Enabled = false };
        _stopNow = new ToolStripMenuItem("Stop now", null, (_, _) => StopNow()) { Visible = false };
        _retry = new ToolStripMenuItem("Retry", null, (_, _) => _host.Retry()) { Visible = false };
        _instances = new ToolStripMenuItem("SolidWorks instance");
        _instances.DropDownItems.Add(new ToolStripMenuItem("Automatic")); // filled when it opens
        _instances.DropDownOpening += (_, _) => FillInstances();
        _restart = new ToolStripMenuItem("Restart worker", null, (_, _) => RestartWorker()) { Visible = false };
        _knowledgeStatus = new ToolStripMenuItem("Knowledge…") { Enabled = false };
        _knowledgeReview = new ToolStripMenuItem("Review knowledge update…", null, (_, _) => _host.Knowledge.RequestReview()) { Visible = false };
        _knowledgeCheck = new ToolStripMenuItem("Check for knowledge updates", null, (_, _) => CheckKnowledge());
        _knowledgeRollback = new ToolStripMenuItem("Roll back knowledge", null, (_, _) => RollbackKnowledge()) { Visible = false };
        var menu = new ContextMenuStrip();
        menu.Items.Add(_status);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_stopNow);
        var stopStudy = new ToolStripMenuItem("Stop study job", null, (_, _) => _host.StudyVariants.CancelFromTray());
        stopStudy.Visible = false;
        menu.Items.Add(stopStudy);
        menu.Opening += (_, _) => stopStudy.Visible = _host.StudyVariants.Status is not null;
        menu.Items.Add(_retry);
        menu.Items.Add(_instances);
        menu.Items.Add(_restart);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_knowledgeStatus);
        menu.Items.Add(_knowledgeReview);
        menu.Items.Add(_knowledgeCheck);
        menu.Items.Add(_knowledgeRollback);
        menu.Items.Add(new ToolStripSeparator());
        AgentSetupWindow? agentSetup = null;
        menu.Items.Add(new ToolStripMenuItem("Agent setup…", null, (_, _) =>
        {
            if (agentSetup is not null)
            {
                _ = agentSetup.Activate();
                return;
            }
            agentSetup = new AgentSetupWindow(instance);
            agentSetup.Closed += (_, _) => agentSetup = null;
            agentSetup.Show();
        }));
        menu.Items.Add(new ToolStripMenuItem("Open data folder", null, (_, _) => OpenDataFolder()));
        _quitItem = new ToolStripMenuItem("Quit", null, (_, _) => _quit());
        menu.Items.Add(_quitItem);
        // Test instances keep their name in the icon text (SPEC/02 §14), the status line after it.
        _title = instance is null ? "SW-Agent" : "SW-Agent (" + instance + ")";
        _image = TrayIconImage.Load(SystemInformation.SmallIconSize);
        _dispatcher = Dispatcher.CurrentDispatcher;
        _icon = new NotifyIcon
        {
            Icon = _image,
            Text = _title,
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.BalloonTipClicked += (_, _) => BalloonClicked();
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
        _host.QuitRequested += OnQuitRequested;
        _host.Knowledge.Changed += OnKnowledgeChanged;
        _host.Knowledge.Notice += OnKnowledgeNotice;
        Refresh();
        RefreshKnowledge();
        if (_host.QuitReportAtStart is { } quitReport)
            Balloon(QuitBalloon(quitReport), ToolTipIcon.Warning);
        else if (_host.BridgeElevated)
            Balloon("SW-Agent is running as administrator; it cannot see a SolidWorks started normally", ToolTipIcon.Warning);
    }

    /// <summary>The icon, for tests.</summary>
    internal NotifyIcon NotifyIcon => _icon;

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

    // Windows shows a balloon for a few seconds (its own setting: Windows 10 and later ignore the timeout asked, which is
    // why every balloon asks for the same 10 s) and keeps none in the notification centre once it is gone: the log keeps
    // each one asked for.
    private void Balloon(string text, ToolTipIcon kind, Action? onClick = null)
    {
        _log.Event("tray.balloon", text);
        _balloonAction = onClick; // a click acts on this balloon from now on, or on none (SPEC/03 §17)
        _icon.ShowBalloonTip(10_000, "SW-Agent", text, kind);
    }

    private void BalloonClicked()
    {
        var action = _balloonAction;
        _balloonAction = null;
        action?.Invoke();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _host.Supervisor.Changed -= OnChanged;
        _host.Notice -= OnNotice;
        _host.QuitRequested -= OnQuitRequested;
        _host.Knowledge.Changed -= OnKnowledgeChanged;
        _host.Knowledge.Notice -= OnKnowledgeNotice;
        _waitingNotice.Stop();
        _recheck?.Stop();
        _releaseNotification?.Dismiss();
        _icon.Visible = false;
        _icon.Dispose();
        _image.Dispose();
    }

    private void OnChanged() => _dispatcher.BeginInvoke(Refresh);

    private void OnQuitRequested(string _) => OnChanged();

    private void OnNotice(string line) => _dispatcher.BeginInvoke(() => Balloon(Fit(line, 250), ToolTipIcon.Info));

    private void OnKnowledgeChanged() => _dispatcher.BeginInvoke(RefreshKnowledge);

    // SPEC/03 §17: the waiting-for-review balloon's click opens the review; the others act on nothing.
    private void OnKnowledgeNotice(Knowledge.KnowledgeNotice notice) => _dispatcher.BeginInvoke(() => Balloon(
        Fit(notice.Text, 250),
        notice.Kind is Knowledge.KnowledgeNoticeKind.Refused or Knowledge.KnowledgeNoticeKind.CurrentUnusable
            or Knowledge.KnowledgeNoticeKind.PluginFailed ? ToolTipIcon.Warning : ToolTipIcon.Info,
        notice.Kind == Knowledge.KnowledgeNoticeKind.WaitingForReview ? _host.Knowledge.RequestReview : null));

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
            var status = _host.Knowledge.Status;
            var warning = outcome.Kind is Knowledge.KnowledgeOutcomeKind.Failed or Knowledge.KnowledgeOutcomeKind.Refused
                or Knowledge.KnowledgeOutcomeKind.NoSource;
            Balloon(Fit(Capitalised(outcome.Text).TrimEnd('.') + ".", 250), warning ? ToolTipIcon.Warning : ToolTipIcon.Info,
                status.Pending is not null ? _host.Knowledge.RequestReview : null);
        }
#pragma warning disable CA1031 // A menu click must not bring the tray down.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Balloon(Fit("The knowledge check failed: " + ex.Message, 250), ToolTipIcon.Error);
        }
    }

    private void RollbackKnowledge() => _ = RollbackKnowledgeAsync();

    private async Task RollbackKnowledgeAsync()
    {
        try
        {
            var why = await _host.Knowledge.RollbackAsync().ConfigureAwait(true);
            Balloon(Fit(why is null ? $"Knowledge rolled back: {_host.Knowledge.StatusLine}." : "Knowledge was not rolled back: " + why, 250),
                why is null ? ToolTipIcon.Info : ToolTipIcon.Warning);
        }
#pragma warning disable CA1031 // A menu click must not bring the tray down.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Balloon(Fit("Knowledge was not rolled back: " + ex.Message, 250), ToolTipIcon.Error);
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

    private void StopNow() => _ = StopNowAsync();

    // SPEC/02 §6: kills the running job's worker (after the dialog holding its call closes, which the supervisor says).
    private async Task StopNowAsync()
    {
        try
        {
            if (await _host.StopNowAsync().ConfigureAwait(true) is { } why)
                Balloon(Fit("The call was not stopped: " + why, 250), ToolTipIcon.Warning);
        }
#pragma warning disable CA1031 // A menu click must not bring the tray down.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Balloon(Fit("The call was not stopped: " + ex.Message, 250), ToolTipIcon.Error);
        }
    }

    private void RestartWorker() => _ = RestartWorkerAsync();

    private async Task RestartWorkerAsync()
    {
        try
        {
            if (await _host.RestartWorkerAsync().ConfigureAwait(true) is { } why)
                Balloon(Fit("The worker was not restarted: " + why, 250), ToolTipIcon.Warning);
        }
#pragma warning disable CA1031 // A menu click must not bring the tray down.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Balloon(Fit("The worker was not restarted: " + ex.Message, 250), ToolTipIcon.Error);
        }
    }

    private void Refresh()
    {
        var snapshot = _host.Supervisor.Snapshot();
        ScheduleWaitingNotice(snapshot);
        var line = StatusLine(snapshot);
        _status.Text = Fit(_title == "SW-Agent" ? line : _title + ": " + line, 120);
        _icon.Text = Fit(_title + ": " + line, 127);
        var quitting = _host.Quitting || snapshot.State == BridgeState.Stopping;
        _stopNow.Visible = snapshot.RunningJob is not null;
        _stopNow.Enabled = StopNowEnabled(snapshot, quitting);
        RefreshReleaseInput(snapshot, quitting);
        _quitItem.Enabled = !quitting; // a second Quit would do nothing: the line says what the quit waits for
        _quitItem.Text = quitting ? "Quitting…" : "Quit";
        _retry.Visible = snapshot.State is BridgeState.StartFailed or BridgeState.LeftOpen;
        _restart.Visible = snapshot.WorkerPid is not null;
        _restart.Enabled = snapshot.State == BridgeState.Ready;
        AnnounceUnreachable(snapshot);
        Announce(snapshot);
    }

    private void RefreshReleaseInput(SupervisorSnapshot snapshot, bool quitting)
    {
        (JobId JobId, string Generation)? job = !quitting && snapshot.HoldOffDeadline is not null &&
            snapshot.RunningJob is { } id && snapshot.WorkerGeneration is { } generation ? (id, generation) : null;
        if (job == _releaseJob)
            return;
        _releaseJob = job;
        _releaseNotification?.Dismiss();
        if (job is not { } active || snapshot.HoldOffDeadline is not { } deadline)
            return;
        var notification = new ReleaseInputNotification(_title, deadline,
            () => _host.Supervisor.ReleaseInputAsync(active.JobId, active.Generation));
        _releaseNotification = notification;
        notification.Closed += (_, _) => _releaseNotification = null;
        notification.Show();
    }

    // SPEC/02 §9.3: said once per process.
    private void AnnounceUnreachable(SupervisorSnapshot snapshot)
    {
        foreach (var instance in snapshot.Instances?.List ?? [])
        {
            if (instance.Reason != Win32.Processes.ElevationClassifier.ElevationMismatch || !_unreachableAnnounced.Add(instance.Pid))
                continue;
            Balloon(Fit(ElevationNotes.Mismatched([instance.Pid]), 250), ToolTipIcon.Warning);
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
            Balloon(Fit(ReportBalloon(snapshot.State, report), 250), snapshot.State == BridgeState.LeftOpen ? ToolTipIcon.Warning : ToolTipIcon.Info);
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
        Balloon(Fit(text, 250), snapshot.State == BridgeState.StartFailed ? ToolTipIcon.Error : ToolTipIcon.Warning);
    }

    /// <summary>
    /// Whether Stop now can be clicked: not while a kill already waits for a dialog (it would wait for the same one), nor
    /// while SW-Agent quits (the quit sees to the running call's worker).
    /// </summary>
    /// <param name="snapshot">The user slot now.</param>
    /// <param name="quitting">A quit has been asked for.</param>
    /// <returns>True when enabled.</returns>
    internal static bool StopNowEnabled(SupervisorSnapshot snapshot, bool quitting)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.KillWaitsFor is null && !quitting && snapshot.State != BridgeState.Stopping;
    }

    /// <summary>The quit report's balloon: short, pointing where the report is in full (the log, or the kept file when the log could not take it).</summary>
    internal static string QuitBalloon(QuitReportFound report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var where = report.KeptAt is null
            ? "the bridge log (tray menu, Open data folder, logs)"
            : $"{System.IO.Path.GetFileName(report.KeptAt)} (tray menu, Open data folder)";
        return "When SW-Agent was last quit, SolidWorks may have been left with settings changed or documents open hidden. Details: " + where + ".";
    }

    /// <summary>
    /// The balloon for what the last recovery reported: after <c>done</c>, SolidWorks was set back and the report says what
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
        if (snapshot.Notice is { } notice)
            return notice;
        if (snapshot.ModalDialog is { } dialog)
            return $"SolidWorks dialog waiting: “{dialog.Title}”";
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
            Balloon(Fit("Could not open the data folder: " + ex.Message, 250), ToolTipIcon.Error);
        }
    }

    private static string Capitalised(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private static string Fit(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
