using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Button = System.Windows.Controls.Button;
using Orientation = System.Windows.Controls.Orientation;
using SystemColors = System.Windows.SystemColors;

namespace SwAgent.Bridge.Tray;

internal sealed class ReleaseInputNotification : Window
{
    private readonly Func<Task<bool>> _release;
    private readonly Button _button;
    private readonly Button _stopButton;
    private readonly Func<Task<string?>> _stop;
    private bool _dismissing;
    private readonly TextBlock _countdown;
    private DateTimeOffset _deadline;
    private TimeSpan? _pausedRemaining;

    internal ReleaseInputNotification(string title, DateTimeOffset deadline, Func<Task<bool>> release, Func<Task<string?>> stop)
    {
        _deadline = deadline;
        _release = release;
        _stop = stop;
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
        panel.Children.Add(new TextBlock
        {
            Text = "Click SolidWorks, then press Esc twice, or click Release input.",
            TextWrapping = TextWrapping.Wrap,
        });
        _countdown = new TextBlock { Margin = new Thickness(0, 8, 0, 12) };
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
        var stopProblem = new TextBlock { TextWrapping = TextWrapping.Wrap };
        _stopButton.Click += (_, _) => _ = RequestStopAsync(stopProblem);
        buttons.Children.Add(_stopButton);
        panel.Children.Add(buttons);
        panel.Children.Add(stopProblem);
        Content = panel;

        UpdateCountdown();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => UpdateCountdown();
        Closed += (_, _) => timer.Stop();
        ContentRendered += (_, _) =>
        {
            var work = SystemParameters.WorkArea;
            Left = work.Right - ActualWidth - 16;
            Top = work.Bottom - ActualHeight - 16;
        };
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 16;
        Top = area.Bottom - 200;
        timer.Start();
    }

    internal void UpdateClock(DateTimeOffset deadline, TimeSpan? pausedRemaining)
    {
        _deadline = deadline;
        _pausedRemaining = pausedRemaining;
        UpdateCountdown();
    }

    private void UpdateCountdown()
    {
        var remaining = _pausedRemaining ?? _deadline - DateTimeOffset.UtcNow;
        _countdown.Text = string.Format(CultureInfo.CurrentCulture, _pausedRemaining is null
            ? "Input hold time remaining: {0} s"
            : "Input hold paused. Time remaining: {0} s", Math.Max(0, Math.Ceiling(remaining.TotalSeconds)));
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
        _ = RequestReleaseAsync();
    }

    private async Task RequestStopAsync(TextBlock problem)
    {
        if (!_stopButton.IsEnabled)
            return;
        _stopButton.IsEnabled = false;
        if (await _stop().ConfigureAwait(true) is { } why)
        {
            problem.Text = why;
            _stopButton.IsEnabled = true;
        }
    }

    private async Task RequestReleaseAsync()
    {
        if (!_button.IsEnabled)
            return;
        _button.IsEnabled = false;
        if (!await _release().ConfigureAwait(true))
            _button.IsEnabled = true;
    }
}
