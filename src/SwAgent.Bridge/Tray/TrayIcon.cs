using System.Diagnostics;
using System.Globalization;
using System.Windows.Threading;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Tray;

/// <summary>
/// The tray icon (SPEC/01 §5.1, SPEC/02 §14): a WinForms <see cref="NotifyIcon"/> (WPF has none) on the WPF
/// dispatcher thread, showing the <c>user</c> slot. Menu, top to bottom: the status line (naming a SolidWorks dialog
/// while one holds a call, SPEC/02 §5.3), Stop now (while a job runs, §6), Retry (shown in <c>start_failed</c> and
/// <c>left_open</c>), SolidWorks instance ▸ (Automatic, then each SolidWorks of the last instances report, §9.2),
/// Restart worker (while a worker runs, §8), Open data folder, Quit. A balloon, once per occurrence, says when the
/// worker failed to start, when SolidWorks was left with documents open, when SolidWorks has not answered for 2
/// minutes, when a dialog holds a call or a kill waits for one, when a pin was cleared or a switch refused, when a
/// SolidWorks is unreachable at another elevation, and when the bridge itself runs elevated. Minimal on purpose: the
/// look comes later.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    /// <summary>After this long in <c>waiting_for_solidworks</c> the tray says so (SPEC/01 §5.4).</summary>
    public static readonly TimeSpan WaitingNotice = TimeSpan.FromMinutes(2);

    private readonly BridgeHost _host;
    private readonly Action _quit;
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _status;
    private readonly ToolStripMenuItem _stopNow;
    private readonly ToolStripMenuItem _retry;
    private readonly ToolStripMenuItem _instances;
    private readonly ToolStripMenuItem _restart;
    private readonly ToolStripMenuItem _quitItem;
    private readonly HashSet<int> _unreachableAnnounced = [];
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _waitingNotice;
    private (BridgeState State, DateTimeOffset Since)? _announced;
    private string? _reportAnnounced;

    /// <summary>Shows the icon; call on the UI thread.</summary>
    /// <param name="host">The bridge.</param>
    /// <param name="instance">The test instance name, shown in the tooltip; null for the product.</param>
    /// <param name="quit">Ends the application (the caller stops the bridge).</param>
    public TrayIcon(BridgeHost host, string? instance, Action quit)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _quit = quit ?? throw new ArgumentNullException(nameof(quit));
        _status = new ToolStripMenuItem("Starting…") { Enabled = false };
        _stopNow = new ToolStripMenuItem("Stop now", null, (_, _) => StopNow()) { Visible = false };
        _retry = new ToolStripMenuItem("Retry", null, (_, _) => _host.Retry()) { Visible = false };
        _instances = new ToolStripMenuItem("SolidWorks instance");
        _instances.DropDownItems.Add(new ToolStripMenuItem("Automatic")); // filled when it opens
        _instances.DropDownOpening += (_, _) => FillInstances();
        _restart = new ToolStripMenuItem("Restart worker", null, (_, _) => RestartWorker()) { Visible = false };
        var menu = new ContextMenuStrip();
        menu.Items.Add(_status);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_stopNow);
        menu.Items.Add(_retry);
        menu.Items.Add(_instances);
        menu.Items.Add(_restart);
        menu.Items.Add(new ToolStripMenuItem("Open data folder", null, (_, _) => OpenDataFolder()));
        _quitItem = new ToolStripMenuItem("Quit", null, (_, _) => _quit());
        menu.Items.Add(_quitItem);
        _icon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = instance is null ? "SW-Agent" : "SW-Agent (" + instance + ")",
            ContextMenuStrip = menu,
            Visible = true,
        };
        // The supervisor raises Changed on its own threads; the icon is refreshed on this one. The
        // 2-minute notice for a silent SolidWorks is a one-shot timer started when that state begins.
        _dispatcher = Dispatcher.CurrentDispatcher;
        _waitingNotice = new DispatcherTimer(DispatcherPriority.Background, _dispatcher);
        _waitingNotice.Tick += (_, _) =>
        {
            _waitingNotice.Stop();
            Refresh();
        };
        _host.Supervisor.Changed += OnChanged;
        _host.Notice += OnNotice;
        _host.QuitRequested += OnQuitRequested;
        Refresh();
        if (_host.QuitReportAtStart is { } quitReport)
            _icon.ShowBalloonTip(15_000, "SW-Agent", QuitBalloon(quitReport), ToolTipIcon.Warning);
        else if (_host.BridgeElevated)
            _icon.ShowBalloonTip(15_000, "SW-Agent", "SW-Agent is running as administrator; it cannot see a SolidWorks started normally", ToolTipIcon.Warning);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _host.Supervisor.Changed -= OnChanged;
        _host.Notice -= OnNotice;
        _host.QuitRequested -= OnQuitRequested;
        _waitingNotice.Stop();
        _icon.Visible = false;
        _icon.Dispose();
    }

    private void OnChanged() => _dispatcher.BeginInvoke(Refresh);

    private void OnQuitRequested(string _) => OnChanged();

    private void OnNotice(string line) => _dispatcher.BeginInvoke(() => _icon.ShowBalloonTip(10_000, "SW-Agent", Fit(line, 250), ToolTipIcon.Info));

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
                _icon.ShowBalloonTip(10_000, "SW-Agent", Fit("The call was not stopped: " + why, 250), ToolTipIcon.Warning);
        }
#pragma warning disable CA1031 // A menu click must not bring the tray down.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _icon.ShowBalloonTip(10_000, "SW-Agent", Fit("The call was not stopped: " + ex.Message, 250), ToolTipIcon.Error);
        }
    }

    private void RestartWorker() => _ = RestartWorkerAsync();

    private async Task RestartWorkerAsync()
    {
        try
        {
            if (await _host.RestartWorkerAsync().ConfigureAwait(true) is { } why)
                _icon.ShowBalloonTip(10_000, "SW-Agent", Fit("The worker was not restarted: " + why, 250), ToolTipIcon.Warning);
        }
#pragma warning disable CA1031 // A menu click must not bring the tray down.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _icon.ShowBalloonTip(10_000, "SW-Agent", Fit("The worker was not restarted: " + ex.Message, 250), ToolTipIcon.Error);
        }
    }

    private void Refresh()
    {
        var snapshot = _host.Supervisor.Snapshot();
        ScheduleWaitingNotice(snapshot);
        var line = StatusLine(snapshot);
        _status.Text = Fit(line, 120);
        _icon.Text = Fit("SW-Agent: " + line, 127);
        var quitting = _host.Quitting || snapshot.State == BridgeState.Stopping;
        _stopNow.Visible = snapshot.RunningJob is not null;
        _stopNow.Enabled = StopNowEnabled(snapshot, quitting);
        _quitItem.Enabled = !quitting; // a second Quit would do nothing: the line says what the quit waits for
        _quitItem.Text = quitting ? "Quitting…" : "Quit";
        _retry.Visible = snapshot.State is BridgeState.StartFailed or BridgeState.LeftOpen;
        _restart.Visible = snapshot.WorkerPid is not null;
        _restart.Enabled = snapshot.State == BridgeState.Ready;
        AnnounceUnreachable(snapshot);
        Announce(snapshot);
    }

    // SPEC/02 §9.3: said once per process.
    private void AnnounceUnreachable(SupervisorSnapshot snapshot)
    {
        foreach (var instance in snapshot.Instances?.List ?? [])
        {
            if (instance.Reason != Win32.Processes.ElevationClassifier.ElevationMismatch || !_unreachableAnnounced.Add(instance.Pid))
                continue;
            _icon.ShowBalloonTip(10_000, "SW-Agent", Fit(string.Create(CultureInfo.InvariantCulture,
                $"SolidWorks PID {instance.Pid} and SW-Agent run at different elevation (one as administrator); restart SolidWorks normally"), 250), ToolTipIcon.Warning);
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
            _icon.ShowBalloonTip(10_000, "SW-Agent", Fit(ReportBalloon(snapshot.State, report), 250), snapshot.State == BridgeState.LeftOpen ? ToolTipIcon.Warning : ToolTipIcon.Info);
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
        _icon.ShowBalloonTip(10_000, "SW-Agent", Fit(text, 250), snapshot.State == BridgeState.StartFailed ? ToolTipIcon.Error : ToolTipIcon.Warning);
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
        return snapshot.Connection is { State: Core.Ipc.ConnectionState.Attached } attached
            ? $"Attached to SolidWorks {attached.Revision} (PID {attached.SwPid})"
            : snapshot.ConnectionState == Core.Ipc.ConnectionState.Lost ? "SolidWorks went away; waiting for it" : "Ready; no SolidWorks running";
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
            _icon.ShowBalloonTip(5_000, "SW-Agent", Fit("Could not open the data folder: " + ex.Message, 250), ToolTipIcon.Error);
        }
    }

    private static string Capitalised(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private static string Fit(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
