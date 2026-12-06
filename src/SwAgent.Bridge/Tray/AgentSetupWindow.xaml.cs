using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Documents;
using SwAgent.Bridge.Safety;
using SwAgent.Core.Safety;
using CheckBox = System.Windows.Controls.CheckBox;
using GroupBox = System.Windows.Controls.GroupBox;
using Orientation = System.Windows.Controls.Orientation;
using RadioButton = System.Windows.Controls.RadioButton;
using StackPanel = System.Windows.Controls.StackPanel;
using TextBlock = System.Windows.Controls.TextBlock;

namespace SwAgent.Bridge.Tray;

internal sealed partial class AgentSetupWindow : Window
{
    private readonly AgentSetup _setup;
    private readonly List<(CheckBox CheckBox, AgentSetupTarget Target)> _targets = [];
    private readonly Dictionary<AgentSetupTarget, AgentSetupResult> _results = [];
    private AgentSetupTarget[] _retryTargets = [];
    private string? _retryAction;
    private string[] _discoveryIssues = [];
    private bool _busy;
    private bool _applying;
    private readonly string _setupIntroduction;
    private readonly Func<SafetyMode, bool> _chooseSafetyMode;
    private bool _showingSafetyMode;
    private SafetyMode _safetyMode;

    /// <summary>The setup window.</summary>
    /// <param name="instance">The test instance, or null.</param>
    /// <param name="firstRun">Opened by the first start: the introduction says where to find the window again.</param>
    /// <param name="remove">Opened to remove the plugin.</param>
    /// <param name="safetyMode">The safety mode now, selected in the window's Safety mode group (SPEC/11 §5.1 item 6).</param>
    /// <param name="chooseSafetyMode">The tray's handler for another choice; false leaves the mode as it was.</param>
    public AgentSetupWindow(string? instance, bool firstRun, bool remove, SafetyMode safetyMode, Func<SafetyMode, bool> chooseSafetyMode)
    {
        _setup = new AgentSetup(instance);
        _chooseSafetyMode = chooseSafetyMode ?? throw new ArgumentNullException(nameof(chooseSafetyMode));
        InitializeComponent();
        // Never taller than the screen's working area (1366 × 768 at 125 % leaves about 580 px).
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        MinHeight = Math.Min(MinHeight, Height);
        foreach (var mode in SafetyModeText.All)
        {
            var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
            text.Inlines.Add(new Run(SafetyModeText.Name(mode)) { FontWeight = FontWeights.SemiBold });
            text.Inlines.Add(new Run(" · " + SafetyModeText.Description(mode)));
            var radio = new RadioButton { Content = text, GroupName = "SafetyMode", Tag = mode, Margin = new Thickness(0, 0, 0, 6) };
            System.Windows.Automation.AutomationProperties.SetName(radio, SafetyModeText.Name(mode) + " safety mode");
            radio.Checked += SafetyModeChecked;
            SafetyModes.Children.Add(radio);
        }
        ShowSafetyMode(safetyMode);
        if (instance is not null)
        {
            Title = $"SW-Agent setup ({instance})";
            Introduction.Text = $"Select the clients and platforms to change in the isolated {instance} test configuration.";
        }
        else if (firstRun)
        {
            Introduction.Text = "Choose where to add the SW-Agent plugin. You can return to Agent setup from the tray.";
        }
        _setupIntroduction = Introduction.Text;
        SetRemovalMode(remove);
        Loaded += DiscoverOnLoad;
    }

    /// <summary>Selects the mode the bridge holds (after a change from the tray, or a choice that did not happen).</summary>
    /// <param name="mode">The mode.</param>
    internal void ShowSafetyMode(SafetyMode mode)
    {
        _safetyMode = mode;
        _showingSafetyMode = true;
        try
        {
            foreach (var radio in SafetyModes.Children.OfType<RadioButton>())
                radio.IsChecked = radio.Tag is SafetyMode choice && choice == mode;
        }
        finally
        {
            _showingSafetyMode = false;
        }
    }

    // The user picked a mode: the tray decides (Auto's first-time window, a save that can fail); the group then shows the outcome.
    private void SafetyModeChecked(object sender, RoutedEventArgs e)
    {
        if (_showingSafetyMode || sender is not RadioButton { Tag: SafetyMode mode })
            return;
        if (!_chooseSafetyMode(mode))
            ShowSafetyMode(_safetyMode);
    }

    internal void SetRemovalMode(bool remove)
    {
        Introduction.Text = remove
            ? "Choose the client installations, then select Remove to remove the SW-Agent plugin."
            : _setupIntroduction;
        Setup.Visibility = Refresh.Visibility = SafetyGroup.Visibility = remove ? Visibility.Collapsed : Visibility.Visible;
        UpdateActions();
    }

    private async void DiscoverOnLoad(object sender, RoutedEventArgs e)
    {
        Loaded -= DiscoverOnLoad;
        await DiscoverAsync();
    }

    private async void DiscoverClicked(object sender, RoutedEventArgs e) => await DiscoverAsync();

    private async Task DiscoverAsync()
    {
        using var discovery = new CancellationTokenSource();
        void CancelDiscovery(object? sender, EventArgs args) => discovery.Cancel();
        Closed += CancelDiscovery;
        SetBusy(true);
        Status.Text = "Checking for Claude Code and Codex…";
        try
        {
            var found = await _setup.DiscoverAsync(discovery.Token);
            discovery.Token.ThrowIfCancellationRequested();
            var selected = SelectedTargets();
            _targets.Clear();
            Platforms.Children.Clear();
            foreach (var platform in found.Targets.GroupBy(target => target.Distro))
                AddPlatform(platform.Key, platform, selected);

            _discoveryIssues = found.Issues;
            Status.Text = _targets.Count > 0
                ? "Select the client installations you want to change."
                : "No Claude Code or Codex installations found. Install a client, then select Check again.";
            ShowResults();
        }
        catch (OperationCanceledException) when (discovery.IsCancellationRequested) { }
        catch (Exception ex) when (IsSetupError(ex))
        {
            Status.Text = "Agent discovery could not finish. Select Check again to retry.";
            _discoveryIssues = [ex.Message];
            ShowResults();
        }
        finally
        {
            Closed -= CancelDiscovery;
            SetBusy(false);
        }
    }

    private void AddPlatform(string? distro, IEnumerable<AgentSetupTarget> targets, AgentSetupTarget[] selected)
    {
        var platform = distro is null ? "Windows" : $"WSL · {distro}";
        var clients = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 5, 4, 5) };
        foreach (var target in targets)
        {
            var label = ClientLabel(target.Client);
            var box = new CheckBox { Content = label, Margin = new Thickness(4, 0, 18, 0), IsChecked = selected.Contains(target) };
            System.Windows.Automation.AutomationProperties.SetName(box, $"{label} on {platform}");
            box.Checked += (_, _) => UpdateActions();
            box.Unchecked += (_, _) => UpdateActions();
            clients.Children.Add(box);
            _targets.Add((box, target));
        }
        Platforms.Children.Add(new GroupBox { Header = platform, Content = clients, Margin = new Thickness(0, 0, 0, 8) });
    }

    private async void SetupClicked(object sender, RoutedEventArgs e) => await ApplyAsync("Setup", SelectedTargets());
    private async void RefreshClicked(object sender, RoutedEventArgs e) => await ApplyAsync("Refresh", SelectedTargets());
    private async void RemoveClicked(object sender, RoutedEventArgs e) => await ApplyAsync("Remove", SelectedTargets());
    private async void RetryClicked(object sender, RoutedEventArgs e)
    {
        if (_retryAction is { } action)
            await ApplyAsync(action, _retryTargets);
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = _applying;
        base.OnClosing(e);
    }

    private AgentSetupTarget[] SelectedTargets() =>
        _targets.Where(item => item.CheckBox.IsChecked == true).Select(item => item.Target).ToArray();

    private async Task ApplyAsync(string action, AgentSetupTarget[] targets)
    {
        if (_busy || targets.Length == 0)
            return;
        _applying = true;
        SetBusy(true);
        Status.Text = action switch
        {
            "Refresh" => "Refreshing the selected targets…",
            "Remove" => "Removing the plugin from the selected targets…",
            _ => "Setting up the selected targets…",
        };
        _retryAction = action;
        _retryTargets = targets;
        try
        {
            var results = await _setup.ApplyAsync(action, targets);
            var outcomes = results.ToDictionary(result => new AgentSetupTarget(result.Client, result.Distro));
            var failures = new List<AgentSetupTarget>();
            foreach (var target in targets)
            {
                var result = outcomes.GetValueOrDefault(target) ??
                    new AgentSetupResult(target.Client, target.Distro, false, "Agent setup did not return a result for this target.");
                _results[target] = result;
                if (!result.Succeeded)
                    failures.Add(target);
            }
            _retryTargets = failures.ToArray();
            Status.Text = $"{targets.Length - failures.Count} of {targets.Length} targets succeeded.";
        }
        catch (Exception ex) when (IsSetupError(ex))
        {
            Status.Text = "Agent setup could not finish.";
            foreach (var target in targets)
                _results[target] = new AgentSetupResult(target.Client, target.Distro, false, ex.Message);
        }
        finally
        {
            ShowResults();
            _applying = false;
            SetBusy(false);
        }
    }

    private void ShowResults() =>
        Results.Text = string.Join(Environment.NewLine + Environment.NewLine, _discoveryIssues.Concat(_results.Values.Select(result =>
            $"{ClientLabel(result.Client)} on {result.Distro ?? "Windows"} — " +
            $"{(result.Succeeded ? "Succeeded" : "Failed")}{Environment.NewLine}{result.Detail}")));

    private void SetBusy(bool busy)
    {
        _busy = busy;
        Platforms.IsEnabled = !busy;
        DiscoverAgain.IsEnabled = !busy;
        CloseButton.IsEnabled = !_applying;
        UpdateActions();
    }

    private void UpdateActions()
    {
        Setup.IsEnabled = Refresh.IsEnabled = Remove.IsEnabled =
            !_busy && _targets.Any(item => item.CheckBox.IsChecked == true);
        RetryFailed.Visibility = _retryTargets.Length > 0 && (Setup.Visibility == Visibility.Visible || _retryAction == "Remove")
            ? Visibility.Visible : Visibility.Collapsed;
        RetryFailed.IsEnabled = !_busy;
    }

    private static string ClientLabel(string client) => client == "Claude" ? "Claude Code" : "Codex";

    private static bool IsSetupError(Exception ex) => ex is IOException or Win32Exception or JsonException or TimeoutException;
}
