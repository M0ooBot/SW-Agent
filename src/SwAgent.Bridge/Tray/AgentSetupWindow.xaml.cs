using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using CheckBox = System.Windows.Controls.CheckBox;
using GroupBox = System.Windows.Controls.GroupBox;
using Orientation = System.Windows.Controls.Orientation;
using StackPanel = System.Windows.Controls.StackPanel;

namespace SwAgent.Bridge.Tray;

internal partial class AgentSetupWindow : Window
{
    private readonly AgentSetup _setup;
    private readonly List<(CheckBox CheckBox, AgentSetupTarget Target)> _targets = [];
    private bool _busy;

    public AgentSetupWindow(string? instance)
    {
        _setup = new AgentSetup(instance);
        InitializeComponent();
        if (instance is not null)
        {
            Title = $"SW-Agent setup ({instance})";
            Introduction.Text = $"Select the clients and platforms to change in the isolated {instance} test configuration.";
        }
        Loaded += Discover;
    }

    private async void Discover(object sender, RoutedEventArgs e)
    {
        Loaded -= Discover;
        SetBusy(true);
        AddPlatform(null);
        try
        {
            var discovery = await _setup.DiscoverAsync();
            foreach (var distro in discovery.Distros)
                AddPlatform(distro);
            Status.Text = "Choose an action for the selected targets.";
        }
        catch (Exception ex) when (IsSetupError(ex))
        {
            Status.Text = "WSL discovery failed. Windows targets are available.";
            Results.Text = ex.Message;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void AddPlatform(string? distro)
    {
        var platform = distro is null ? "Windows" : $"WSL · {distro}";
        var clients = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 5, 4, 5) };
        foreach (var (client, label) in new[] { ("Claude", "Claude Code"), ("Codex", "Codex") })
        {
            var box = new CheckBox { Content = label, Margin = new Thickness(4, 0, 18, 0) };
            System.Windows.Automation.AutomationProperties.SetName(box, $"{label} on {platform}");
            box.Checked += (_, _) => UpdateActions();
            box.Unchecked += (_, _) => UpdateActions();
            clients.Children.Add(box);
            _targets.Add((box, new AgentSetupTarget(client, distro)));
        }
        Platforms.Children.Add(new GroupBox { Header = platform, Content = clients, Margin = new Thickness(0, 0, 0, 8) });
    }

    private async void SetupClicked(object sender, RoutedEventArgs e) => await ApplyAsync("Setup", "Setting up the selected targets…");
    private async void RefreshClicked(object sender, RoutedEventArgs e) => await ApplyAsync("Refresh", "Refreshing the selected targets…");
    private async void RemoveClicked(object sender, RoutedEventArgs e) => await ApplyAsync("Remove", "Removing the plugin from the selected targets…");
    private void CloseClicked(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = _busy;
        base.OnClosing(e);
    }

    private async Task ApplyAsync(string action, string progress)
    {
        var targets = _targets.Where(item => item.CheckBox.IsChecked == true).Select(item => item.Target).ToArray();
        if (_busy || targets.Length == 0)
            return;
        SetBusy(true);
        Status.Text = progress;
        Results.Clear();
        try
        {
            var results = await _setup.ApplyAsync(action, targets);
            var succeeded = results.Count(result => result.Succeeded);
            Status.Text = $"{succeeded} of {targets.Length} targets succeeded.";
            Results.Text = string.Join(Environment.NewLine + Environment.NewLine, results.Select(result =>
                $"{(result.Client == "Claude" ? "Claude Code" : "Codex")} on {result.Distro ?? "Windows"} — " +
                $"{(result.Succeeded ? "Succeeded" : "Failed")}{Environment.NewLine}{result.Detail}"));
        }
        catch (Exception ex) when (IsSetupError(ex))
        {
            Status.Text = "Agent setup could not finish.";
            Results.Text = ex.Message;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        Platforms.IsEnabled = !busy;
        CloseButton.IsEnabled = !busy;
        UpdateActions();
    }

    private void UpdateActions()
    {
        Setup.IsEnabled = Refresh.IsEnabled = Remove.IsEnabled =
            !_busy && _targets.Any(item => item.CheckBox.IsChecked == true);
    }

    private static bool IsSetupError(Exception ex) => ex is IOException or Win32Exception or JsonException or TimeoutException;
}
