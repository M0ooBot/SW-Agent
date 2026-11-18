using System.Diagnostics;
using System.Windows.Threading;
using SwAgent.Bridge.Worker;

namespace SwAgent.Bridge.Tray;

/// <summary>
/// The tray icon (SPEC/01 §5.1): a WinForms <see cref="NotifyIcon"/> (WPF has none) on the WPF
/// dispatcher thread. Menu: one status line, Retry (shown in <c>start_failed</c> and <c>left_open</c>),
/// Open data folder, Quit. A balloon says when the worker failed to start, when SolidWorks was left
/// with documents open, and when SolidWorks has not answered for 2 minutes. Minimal on purpose: the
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
    private readonly ToolStripMenuItem _retry;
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
        _retry = new ToolStripMenuItem("Retry", null, (_, _) => _host.Retry()) { Visible = false };
        var menu = new ContextMenuStrip();
        menu.Items.Add(_status);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_retry);
        menu.Items.Add(new ToolStripMenuItem("Open data folder", null, (_, _) => OpenDataFolder()));
        menu.Items.Add(new ToolStripMenuItem("Quit", null, (_, _) => _quit()));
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
        Refresh();
        if (_host.QuitReportAtStart is { } quitReport)
            _icon.ShowBalloonTip(15_000, "SW-Agent", QuitBalloon(quitReport), ToolTipIcon.Warning);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _host.Supervisor.Changed -= OnChanged;
        _waitingNotice.Stop();
        _icon.Visible = false;
        _icon.Dispose();
    }

    private void OnChanged() => _dispatcher.BeginInvoke(Refresh);

    private void Refresh()
    {
        var snapshot = _host.Supervisor.Snapshot();
        ScheduleWaitingNotice(snapshot);
        var line = StatusLine(snapshot);
        _status.Text = Fit(line, 120);
        _icon.Text = Fit("SW-Agent: " + line, 127);
        _retry.Visible = snapshot.State is BridgeState.StartFailed or BridgeState.LeftOpen;
        Announce(snapshot);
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
            _icon.ShowBalloonTip(10_000, "SW-Agent", Fit("After a stopped call SolidWorks was set back; " + report + ".", 250), ToolTipIcon.Info);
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

    /// <summary>The quit report's balloon: short, pointing where the report is in full (the log, or the kept file when the log could not take it).</summary>
    internal static string QuitBalloon(QuitReportFound report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var where = report.KeptAt is null
            ? "the bridge log (tray menu, Open data folder, logs)"
            : $"{System.IO.Path.GetFileName(report.KeptAt)} (tray menu, Open data folder)";
        return "When SW-Agent was last quit, SolidWorks may have been left with settings changed or documents open hidden. Details: " + where + ".";
    }

    private static string StatusLine(SupervisorSnapshot snapshot)
    {
        if (snapshot.Notice is { } notice)
            return notice;
        if (snapshot.State != BridgeState.Ready)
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
