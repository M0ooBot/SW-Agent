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
    private bool _dismissing;

    internal ReleaseInputNotification(string title, DateTimeOffset deadline, Func<Task<bool>> release)
    {
        _release = release;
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
        var countdown = new TextBlock { Margin = new Thickness(0, 8, 0, 12) };
        panel.Children.Add(countdown);
        _button = new Button
        {
            Content = "Release input",
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Padding = new Thickness(12, 5, 12, 5),
        };
        _button.Click += (_, _) => _ = RequestReleaseAsync();
        panel.Children.Add(_button);
        Content = panel;

        void UpdateCountdown() => countdown.Text = string.Format(CultureInfo.CurrentCulture,
            "Input hold time remaining: {0} s", Math.Max(0, Math.Ceiling((deadline - DateTimeOffset.UtcNow).TotalSeconds)));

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

    private async Task RequestReleaseAsync()
    {
        if (!_button.IsEnabled)
            return;
        _button.IsEnabled = false;
        if (!await _release().ConfigureAwait(true))
            _button.IsEnabled = true;
    }
}
