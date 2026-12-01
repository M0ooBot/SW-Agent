using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Mcp;
using SwAgent.Core.Extensions;
using MessageBox = System.Windows.MessageBox;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace SwAgent.Bridge.Tray;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The WPF close lifecycle disposes the cancellation source.")]
internal partial class ExtensionsWindow : Window
{
    private readonly ExtensionManagement _management;
    private CancellationTokenSource? _closed = new();
    private bool _busy;
    private string? _selection;

    internal ExtensionsWindow(ExtensionManagement management)
    {
        _management = management;
        InitializeComponent();
        _management.Changed += OnRegistryChanged;
        Refresh();
    }

    private InstalledExtension? Selected => (Installed.SelectedItem as Row)?.Package;

    protected override void OnClosed(EventArgs e)
    {
        _management.Changed -= OnRegistryChanged;
        var closed = _closed;
        _closed = null;
        closed?.Cancel();
        closed?.Dispose();
        base.OnClosed(e);
    }

    private void OnRegistryChanged() => Dispatcher.BeginInvoke(Refresh);

    internal void Refresh()
    {
        if (_closed is null)
            return;
        try
        {
            var registry = _management.Read();
            var selection = _selection ?? Selected?.Id;
            var rows = registry.Extensions.OrderBy(item => item.Manifest.Name, StringComparer.OrdinalIgnoreCase)
                .Select(item => new Row(item)).ToArray();
            Installed.ItemsSource = rows;
            Installed.SelectedItem = rows.FirstOrDefault(item => item.Package.Id == selection) ?? rows.FirstOrDefault();
            OnSelection(this, null!);
        }
        catch (Exception error) when (IsExpected(error))
        {
            Status.Text = error.Message;
        }
    }

    private void OnSelection(object sender, SelectionChangedEventArgs e)
    {
        var item = Selected;
        if (item?.Id != _selection)
            RemoveData.IsChecked = false;
        _selection = item?.Id;
        PackageControls.IsEnabled = item is not null && !_busy;
        Description.Text = item?.Manifest.Description ?? "";
        if (item is null)
            return;
        var reason = _management.Reason(item);
        PackageState.Text = reason ?? "Enabled";
        if (_management.LastSolidWorksFault(item.Id) is { } fault)
            PackageState.Text += $"\nLast SolidWorks failure · {fault.ToLocalTime():g}";
        EnabledSwitch.IsChecked = reason is null;
        Update.IsEnabled = item.Source is not null;
        Rollback.IsEnabled = _management.Read().Previous?.Any(package => package.Id == item.Id) == true;
    }

    private async void OnUrl(object sender, RoutedEventArgs e) => await ReviewAsync(ReleaseUrl.Text, false, null);

    private async void OnFile(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Choose an extension package", Filter = "Extension packages (*.swext.zip)|*.swext.zip" };
        if (dialog.ShowDialog(this) == true)
            await ReviewAsync(dialog.FileName, true, null);
    }

    private async void OnUpdate(object sender, RoutedEventArgs e)
    {
        if (Selected is { Source: { } source } item)
            await ReviewAsync(source, false, item.Id);
    }

    private Task ReviewAsync(string source, bool fromFile, string? update) => RunAsync("Verifying package…", async cancel =>
    {
        using var offer = await _management.PrepareAsync(source, fromFile, update, cancel);
        if (offer is null)
            return update is null ? "No extension package was found in that release." : "No newer release was found.";
        var review = new ExtensionReviewWindow(offer);
        if (!await review.ShowAsync(cancel))
            return "Confirmation declined.";
        Status.Text = update is null ? "Installing extension…" : "Waiting for the extension to become idle…";
        await _management.ApplyAsync(offer, cancel);
        _selection = offer.Package.Id;
        return update is null ? "Extension installed." : "Extension updated.";
    });

    private async void OnEnable(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } item)
            return;
        var enabled = EnabledSwitch.IsChecked == true;
        await RunAsync(enabled ? "Enabling extension…" : "Disabling extension…", async cancel =>
        {
            var warning = await _management.SetEnabledAsync(item.Id, enabled, cancel);
            return enabled ? "Extension enabled." : warning is null ? "Extension disabled." : $"Extension disabled. {warning}";
        });
    }

    private async void OnRollback(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } item)
            return;
        await RunAsync("Waiting for the extension to become idle…", async cancel =>
        {
            await _management.RollbackAsync(item.Id, cancel);
            return "Previous extension version restored.";
        });
    }

    private async void OnRemove(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } item)
            return;
        var deleteData = RemoveData.IsChecked == true;
        var question = deleteData ? $"Remove {item.Manifest.Name} and delete its data?" : $"Remove {item.Manifest.Name}?";
        if (MessageBox.Show(this, question, "SW-Agent · Remove extension", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await RunAsync("Removing extension after the worker finishes…", async cancel =>
        {
            await _management.RemoveAsync(item.Id, deleteData, cancel);
            return "Extension removed.";
        });
    }

    private async Task RunAsync(string status, Func<CancellationToken, Task<string>> action)
    {
        if (_busy || _closed is null)
            return;
        _busy = true;
        InstallControls.IsEnabled = PackageControls.IsEnabled = Installed.IsEnabled = false;
        Status.Text = status;
        var cancel = _closed.Token;
        try { Status.Text = await action(cancel); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception error) when (IsExpected(error)) { Status.Text = error.Message; }
        finally
        {
            _busy = false;
            if (!cancel.IsCancellationRequested)
            {
                InstallControls.IsEnabled = Installed.IsEnabled = true;
                Refresh();
            }
        }
    }

    private static bool IsExpected(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or
        HttpRequestException or JsonException or ArgumentException or InvalidOperationException or OperationCanceledException or
        KnowledgePackageException or KnowledgeRefusedException;

    private sealed record Row(InstalledExtension Package)
    {
        public string Label => $"{Package.Manifest.Name} {Package.Version}";
    }
}
