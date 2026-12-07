using System.Text;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Threading;
using SwAgent.Bridge.Jobs;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace SwAgent.Bridge.Tray;

internal partial class WriteApprovalWindow : Window
{
    internal static readonly TimeSpan ArmDelay = TimeSpan.FromMilliseconds(1500);
    private readonly DispatcherTimer _arming;
    private readonly WriteApproval _approval;

    private void ToggleJobData(object sender, RoutedEventArgs e)
    {
        bool expanded = ViewJobData.IsChecked == true;
        Code.Text = expanded ? _approval.ExtensionJobData : _approval.Code;
        CodeLabel.Text = expanded ? "Job data (JSON)" : "Extension job";
        ViewJobData.Content = expanded ? "View summary" : "View job data";
        AutomationProperties.SetName(ViewJobData, (string)ViewJobData.Content);
        AutomationProperties.SetName(Code, CodeLabel.Text);
        Code.ScrollToHome();
    }

    public WriteApprovalWindow(WriteApproval approval)
    {
        _approval = approval;
        InitializeComponent();
        if (approval.ExtensionJobData is not null)
        {
            CodeLabel.Text = "Extension job";
            ViewJobData.Visibility = Visibility.Visible;
            AutomationProperties.SetName(Code, CodeLabel.Text);
        }
        if (approval.QualificationNotice is { } qualificationNotice)
        {
            QualificationNotice.Text = qualificationNotice;
            QualificationNotice.Visibility = Visibility.Visible;
        }
        var configurations = approval.Action is "Split configurations" or "Withdraw configurations" or "Restore configurations";
        var pairedParts = approval.Action is "Edit open parts" or "Restore open parts" or
            "Recover first open part" or "Restore first open part";
        var capture = approval.Action == "Capture study copy";
        var firstSaveSet = approval.FirstSaveDocumentCount > 1;
        Heading.Text = Question(approval) + "?";
        Heading.ToolTip = approval.Destination;
        AutomationProperties.SetName(Heading, Heading.Text + " " + approval.Destination);
        if (approval.Code is { } code)
            Code.Text = code;
        else
            CodePanel.Visibility = Visibility.Collapsed;
        Scope.Text = Describe(approval);
        ConfirmButton.Content = firstSaveSet ? "Save documents" : approval.CloseDocumentCount > 1 ? approval.Action + " documents" : configurations || pairedParts || capture ? approval.Action : approval.Action + (approval.UntitledDocumentKind is { } kind
            ? $" {kind}"
            : approval.PartCount > 1
            ? " parts"
            : approval.Action is "Close" or "Recover" ||
                string.Equals(Path.GetExtension(approval.Destination), ".sldprt", StringComparison.OrdinalIgnoreCase) ? " part" : " STEP");
        _arming = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = ArmDelay };
        _arming.Tick += (_, _) =>
        {
            _arming.Stop();
            ConfirmButton.IsEnabled = true;
        };
    }

    public bool Approved { get; private set; }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        BeginArming();
    }

    internal void BeginArming()
    {
        if (!ConfirmButton.IsEnabled)
            _arming.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        _arming.Stop();
        base.OnClosed(e);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (BlocksApprovalKey(e.Key))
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

    internal static bool BlocksApprovalKey(Key key) => key is Key.Enter or Key.Space;

    private void ConfirmClick(object sender, RoutedEventArgs e) => TryApprove();

    internal bool TryApprove()
    {
        if (!ConfirmButton.IsEnabled)
            return false;
        Approved = true;
        Close();
        return true;
    }

    private void CancelClick(object sender, RoutedEventArgs e) => Close();

#if DEBUG
    internal bool IsRenderedForTest => IsVisible && ConfirmButton.IsEnabled;

    internal string OwnerLineForTest() => Scope.Text.Split('\n')
        .First(line => line.StartsWith("Requested by ", StringComparison.Ordinal)).TrimEnd('\r');
#endif

    /// <summary>What the review asks, without its question mark: the action and its file or parts.</summary>
    /// <param name="approval">The review.</param>
    /// <returns>The question.</returns>
    internal static string Question(WriteApproval approval)
    {
        var configurations = approval.Action is "Split configurations" or "Withdraw configurations" or "Restore configurations";
        var pairedParts = approval.Action is "Edit open parts" or "Restore open parts" or
            "Recover first open part" or "Restore first open part";
        return approval.FirstSaveDocumentCount > 1
            ? FormattableString.Invariant($"First save of {approval.FirstSaveDocumentCount} documents")
            : approval.CloseDocumentCount > 1
            ? FormattableString.Invariant($"{approval.Action} {approval.CloseDocumentCount} documents")
            : pairedParts ? approval.Action : configurations
            ? FormattableString.Invariant($"{approval.Action} ({approval.PartCount} part files)")
            : approval.PartCount > 1
            ? FormattableString.Invariant($"{approval.Action} {approval.PartCount} {PartsWord(approval)}")
            : approval.Action + " " + Path.GetFileName(approval.Destination);
    }

    // "loaded parts" or "closed parts", or "parts" for a batch that may mix them.
    private static string PartsWord(WriteApproval approval) =>
        (approval.PartsKind ?? (approval.LoadedParts ? "loaded" : "closed")) is { Length: > 0 } kind ? kind + " parts" : "parts";

    /// <summary>The review's scope, backup, evidence and plan hash, as the scope box shows them.</summary>
    /// <param name="approval">The review.</param>
    /// <returns>The text.</returns>
    internal static string Describe(WriteApproval approval)
    {
        var text = new StringBuilder();
        foreach (var path in approval.Paths.OrderBy(path => path.Path != approval.Destination))
            text.AppendLine(path.Role + " · " + path.Path);
        text.AppendLine().AppendLine("Purpose · " + approval.Purpose.Replace("\n", "\n  ", StringComparison.Ordinal))
            .AppendLine("Requested by " + approval.Owner + " (" + approval.Caller + ")")
            .AppendLine("Effect · " + approval.Effect);
        if (!string.IsNullOrEmpty(approval.OutputFolder) &&
            !string.Equals(approval.OutputFolder, approval.BackupDirectory, StringComparison.OrdinalIgnoreCase))
            text.AppendLine("Output folder · " + approval.OutputFolder);
        text.AppendLine("Backup · " + approval.BackupDirectory)
            .AppendLine("Change " + approval.ChangeId)
            .AppendLine();
        var evidence = new HashSet<(string Path, string Digest)>();
        foreach (var path in approval.Paths)
            if (path.BeforeSha256 is { } hash && evidence.Add((path.Path, hash)))
                text.AppendLine(path.Path + " SHA-256 · " + hash);
        if (approval.LiveSourceToken is { } liveSourceToken)
            text.AppendLine("Open source approval ID · " + liveSourceToken);
        text.AppendLine("Plan SHA-256 · " + approval.PlanSha256);
        return text.ToString();
    }
}
