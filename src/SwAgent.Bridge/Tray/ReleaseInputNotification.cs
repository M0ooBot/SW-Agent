using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;
using Button = System.Windows.Controls.Button;
using Orientation = System.Windows.Controls.Orientation;
using SystemColors = System.Windows.SystemColors;

namespace SwAgent.Bridge.Tray;

internal sealed class ReleaseInputNotification : Window
{
    private const string HoldInstructions = "To release input, click Release input or switch to SolidWorks and press Esc twice.";
    private const string StoppingInstructions = "Stopping… Waiting for the current operation to finish cancelling. If it is still running after the stop wait, SW-Agent will stop its worker automatically.";
    private const string DialogInstructions = "Stopping… Waiting for the SolidWorks dialog to close. If the operation is still running after the stop wait, SW-Agent will stop its worker automatically.";

    private readonly Func<Task<bool>> _release;
    private readonly Button _button;
    private readonly Button _stopButton;
    private readonly Func<Task<string?>> _stop;
    private readonly Func<Task<string?>>? _force;
    private readonly Button _forceButton;
    private readonly TextBlock _instructions;
    private readonly TextBlock _problem;
    private bool _dismissing;
    private bool _stopping;
    private bool _canForceStop;
    private bool _forceRequestPending;
    private readonly TextBlock _countdown;
    private DateTimeOffset _deadline;
    private TimeSpan? _pausedRemaining;
    private string? _stage;

    internal ReleaseInputNotification(string title, DateTimeOffset deadline, Func<Task<bool>> release, Func<Task<string?>> stop,
        Func<Task<string?>>? force = null)
    {
        _deadline = deadline;
        _release = release;
        _stop = stop;
        _force = force;
        Title = title;
        Width = 340;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.ToolWindow;
        ShowActivated = false;
        ShowInTaskbar = false;
        Topmost = true;
        SetResourceReference(BackgroundProperty, SystemColors.WindowBrushKey);
        SetResourceReference(ForegroundProperty, SystemColors.WindowTextBrushKey);

        var panel = new StackPanel { Margin = new Thickness(16), Orientation = Orientation.Vertical };
        _instructions = new TextBlock
        {
            Text = HoldInstructions,
            TextWrapping = TextWrapping.Wrap,
        };
        AutomationProperties.SetLiveSetting(_instructions, AutomationLiveSetting.Polite);
        panel.Children.Add(_instructions);
        _countdown = new TextBlock { Margin = new Thickness(0, 8, 0, 12), TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(_countdown);
        _button = new Button
        {
            Content = "Release input",
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Padding = new Thickness(12, 5, 12, 5),
        };
        _button.Click += (_, _) => _ = RequestReleaseAsync();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        buttons.Children.Add(_button);
        _stopButton = new Button { Content = "Stop now", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 5, 12, 5) };
        _problem = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
        AutomationProperties.SetLiveSetting(_problem, AutomationLiveSetting.Polite);
        _stopButton.Click += (_, _) => _ = RequestStopAsync(_stopButton, _stop);
        buttons.Children.Add(_stopButton);
        _forceButton = new Button
        {
            Content = "Force stop",
            Padding = new Thickness(12, 5, 12, 5),
            Visibility = Visibility.Collapsed,
        };
        _forceButton.Click += (_, _) =>
        {
            if (_force is not null)
                _ = RequestStopAsync(_forceButton, _force);
        };
        buttons.Children.Add(_forceButton);
        panel.Children.Add(buttons);
        panel.Children.Add(_problem);
        Content = panel;

        UpdateCountdown();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => UpdateCountdown();
        Closed += (_, _) => timer.Stop();
        ContentRendered += (_, _) => PositionNearTray();
        SizeChanged += (_, _) => PositionNearTray();
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 16;
        Top = area.Bottom - 200;
        timer.Start();
    }

    private void PositionNearTray()
    {
        var work = SystemParameters.WorkArea;
        Left = work.Right - ActualWidth - 16;
        Top = work.Bottom - ActualHeight - 16;
    }

    internal void UpdateStopping(bool stopping, bool canForceStop, bool waitingForDialog = false)
    {
        _canForceStop = canForceStop;
        _forceButton.IsEnabled = canForceStop && !_forceRequestPending;
        var instructions = stopping
            ? (waitingForDialog ? DialogInstructions : StoppingInstructions)
            : HoldInstructions;
        if (_instructions.Text != instructions)
        {
            _instructions.Text = instructions;
            UIElementAutomationPeer.FromElement(_instructions)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
        if (stopping == _stopping)
            return;
        var hadKeyboardFocus = IsKeyboardFocusWithin;
        _stopping = stopping;
        var holdControls = stopping ? Visibility.Collapsed : Visibility.Visible;
        _countdown.Visibility = holdControls;
        _button.Visibility = holdControls;
        _stopButton.Visibility = holdControls;
        _forceButton.Visibility = stopping ? Visibility.Visible : Visibility.Collapsed;
        if (stopping)
        {
            _problem.Visibility = Visibility.Collapsed;
            _instructions.Margin = new Thickness(0, 0, 0, 12);
            if (hadKeyboardFocus && _forceButton.IsEnabled)
                _forceButton.Focus();
        }
        else
        {
            _instructions.Margin = new Thickness(0);
        }
    }

    internal void UpdateClock(DateTimeOffset deadline, TimeSpan? pausedRemaining, string? stage = null)
    {
        _deadline = deadline;
        _pausedRemaining = pausedRemaining;
        _stage = stage;
        UpdateCountdown();
    }

    private void UpdateCountdown()
    {
        var remaining = _pausedRemaining ?? _deadline - DateTimeOffset.UtcNow;
        var seconds = Math.Max(0, Math.Ceiling(remaining.TotalSeconds));
        if (_stage is { } stage)
        {
            var label = Jobs.OwnedStageDisplay.Label(stage);
            _countdown.Text = _pausedRemaining is null
                ? string.Create(CultureInfo.CurrentCulture, $"{seconds:0} s to finish {label}. SW-Agent stops its worker at zero.")
                : string.Create(CultureInfo.CurrentCulture, $"The deadline for {label} is paused with {seconds:0} s remaining.");
        }
        else
            _countdown.Text = _pausedRemaining is null
                ? string.Create(CultureInfo.CurrentCulture, $"Input hold time remaining: {seconds:0} s")
                : string.Create(CultureInfo.CurrentCulture, $"Input hold paused. Time remaining: {seconds:0} s");
    }

    internal void Dismiss()
    {
        _dismissing = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_dismissing)
            return;
        e.Cancel = true;
        if (!_stopping)
            _ = RequestReleaseAsync();
    }

    private async Task RequestStopAsync(Button button, Func<Task<string?>> stop)
    {
        if (!button.IsEnabled || button.Visibility != Visibility.Visible)
            return;
        var forcing = button == _forceButton;
        if (forcing)
            _forceRequestPending = true;
        button.IsEnabled = false;
        _problem.Visibility = Visibility.Collapsed;
        if (await stop().ConfigureAwait(true) is { } why)
        {
            _problem.Text = why;
            _problem.Visibility = Visibility.Visible;
            UIElementAutomationPeer.FromElement(_problem)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            if (!forcing)
                button.IsEnabled = true;
        }
        if (forcing)
        {
            _forceRequestPending = false;
            button.IsEnabled = _canForceStop;
        }
    }

    private async Task RequestReleaseAsync()
    {
        if (_stopping || !_button.IsEnabled)
            return;
        _button.IsEnabled = false;
        if (!await _release().ConfigureAwait(true))
            _button.IsEnabled = true;
    }
}
