using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using SwAgent.Bridge.Mcp;
using SwAgent.Core.Extensions;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace SwAgent.Bridge.Tray;

internal partial class ExtensionReviewWindow : Window
{
    private readonly DispatcherTimer _timer;
    private bool _armed;

    internal ExtensionReviewWindow(PendingExtension offer)
    {
        InitializeComponent();
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 24);
        MaxWidth = Math.Max(MinWidth, SystemParameters.WorkArea.Width - 24);
        var package = offer.Package;
        var manifest = package.Manifest;
        Heading.Text = offer.Previous is null ? $"Install {manifest.Name} {manifest.Version}?" :
            $"Update {manifest.Name} from {offer.Previous.Version} to {manifest.Version}?";
        Confirm.Content = offer.Previous is null ? "Install" : "Update";
        var lines = new List<string>
        {
            package.Source is null ? "publisher unknown (installed from a file)" :
                $"Release owner {ReleaseOwner(package)} · Publisher {manifest.Publisher.Name}",
            "Unsigned package",
            package.Source ?? "Source · Local package file",
            "SHA-256 · " + package.Digest,
            "Verified SolidWorks revisions · " + (manifest.VerifiedOn.Length == 0 ? "None declared" :
                string.Join(", ", manifest.VerifiedOn)),
        };
        var newKinds = manifest.Worker.Entries.SelectMany(entry => entry.NewDocument ?? []).Distinct(StringComparer.Ordinal).ToArray();
        if (offer.Previous is { } previous)
        {
            lines.Add("");
            lines.Add("Changes in this update");
            if (previous.Manifest.Publisher.Name != manifest.Publisher.Name ||
                !string.Equals(ReleaseOwner(previous), ReleaseOwner(package), StringComparison.OrdinalIgnoreCase))
            {
                lines.Add($"• Publisher or release owner changed from {previous.Manifest.Publisher.Name} ({ReleaseOwner(previous)}) to {manifest.Publisher.Name} ({ReleaseOwner(package)}).");
                PublisherWarning.Visibility = Visibility.Visible;
            }
            lines.AddRange(package.AcceptedEffects.Except(previous.AcceptedEffects).Select(effect => "• New effect · " + Explain(effect)));
            var addedKinds = newKinds.Except(previous.Manifest.Worker.Entries.SelectMany(entry => entry.NewDocument ?? []));
            lines.AddRange(addedKinds.Select(kind => "• New document type · " + kind));
            var oldNames = offer.PreviousTools.Select(tool => tool.Name).ToArray();
            var newNames = offer.Tools.Select(tool => tool.Name).ToArray();
            lines.AddRange(newNames.Except(oldNames).Select(name => "• Added tool · " + name));
            lines.AddRange(oldNames.Except(newNames).Select(name => "• Removed tool · " + name));
        }
        lines.Add("");
        lines.Add("SolidWorks access");
        if (newKinds.Length > 0)
            lines.Add("• Create new " + string.Join(" and ", newKinds.Select(kind => kind == "assembly" ? "assemblies" : "parts")));
        lines.AddRange(package.AcceptedEffects.Select(effect => "• " + Explain(effect)));
        lines.Add("");
        lines.Add("Tools");
        lines.AddRange(offer.Tools.Select(tool => $"• {tool.Name} · {tool.Title}"));
        lines.Add("These tools can also run through extension_call. A permission rule in your agent for one tool's name does not see calls through extension_call. To use per-tool rules, deny extension_call in your agent and use opened tools.");
        lines.Add("");
        lines.Add("Front-end command");
        lines.Add(string.Join(" ", manifest.Frontend.Command.Select(argument => JsonSerializer.Serialize(argument))));
        Details.Text = string.Join(Environment.NewLine, lines);
        _timer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = WriteApprovalWindow.ArmDelay };
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            _armed = true;
            RefreshConfirm();
        };
    }

    internal bool Approved { get; private set; }

    internal async Task<bool> ShowAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Closed += (_, _) => closed.TrySetResult(Approved);
        using var registration = cancellationToken.Register(() => Dispatcher.BeginInvoke(() =>
        {
            if (!closed.Task.IsCompleted)
                Close();
        }));
        Show();
        return await closed.Task;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
            source.AddHook(PreserveForegroundOnClick);
    }

    private static IntPtr PreserveForegroundOnClick(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int mouseActivate = 0x0021;
        const int noActivate = 3;
        if (message != mouseActivate)
            return IntPtr.Zero;
        handled = true;
        return new IntPtr(noActivate);
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        BeginArming();
    }

    internal void BeginArming() => _timer.Start();

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        base.OnClosed(e);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (WriteApprovalWindow.BlocksApprovalKey(e.Key))
        {
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    private void OnWarningChanged(object sender, RoutedEventArgs e) => RefreshConfirm();
    private void RefreshConfirm() => Confirm.IsEnabled = _armed &&
        (PublisherWarning.Visibility != Visibility.Visible || PublisherWarning.IsChecked == true);

    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        if (Confirm.IsEnabled)
        {
            Approved = true;
            Close();
        }
    }

    private static string ReleaseOwner(InstalledExtension package) => package.Source is { } source &&
        Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Segments.Length > 1 ?
        uri.Segments[1].TrimEnd('/') : "unknown";

    private static string Explain(string effect) => effect switch
    {
        "read-only" => "Read SolidWorks documents and state",
        "writes-new-files" => "Write new files, including saving new documents after you approve each save",
        "modifies-models" => "Modify existing model files through the write approval",
        "edits-open-document" => "Edit documents you have open, in memory",
        _ => effect,
    };
}
