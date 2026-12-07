using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Safety;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using SystemColors = System.Windows.SystemColors;

namespace SwAgent.Bridge.Tray;

/// <summary>
/// Ask mode's override review (SPEC/11 §8.1): one window per change or read. What it does (for a write, the write review's purpose,
/// risk and recovery), the checks it skips by id, the targets, the recovery and verification and the start of the code come first,
/// visible without scrolling; each waiver (summary, id, the specific message on demand) and the write's evidence follow. It has the
/// write dialog's safety properties (DESIGN §12.4): topmost without taking focus, no default button, Enter and Space never answer it,
/// and closing it in any other way declines. The verb arms only once <see cref="WriteApprovalWindow.ArmDelay"/> has passed and the
/// whole review has been in view, and again after the session checkbox is ticked for unrestricted snippets.
/// </summary>
internal partial class OverrideReviewWindow : Window
{
    /// <summary>The targets shown before the rest fold into "Show more".</summary>
    internal const int VisibleTargets = 6;

    private readonly DispatcherTimer _arming;
    private readonly OverrideReview _review;
    private bool _armed;
    private bool _seenEnd;
    private bool _shown;

    public OverrideReviewWindow(OverrideReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        _review = review;
        InitializeComponent();
        Heading.Text = HeadingText(review);
        AutomationProperties.SetName(Heading, Heading.Text);
        OwnerLine.Text = OwnerText(review);
        Purpose.Text = review.Write?.Purpose ?? review.Purpose;
        if (review.Write?.QualificationNotice is { } notice)
        {
            QualificationNotice.Text = notice;
            QualificationNotice.Visibility = Visibility.Visible;
        }
        SkipsLine.Text = SkipsText(review);
        Targets.Text = string.Join(Environment.NewLine, review.Targets.Take(VisibleTargets));
        if (review.Targets.Length > VisibleTargets)
        {
            MoreTargets.Header = string.Create(CultureInfo.InvariantCulture, $"Show {review.Targets.Length - VisibleTargets} more");
            MoreTargetsText.Text = string.Join(Environment.NewLine, review.Targets.Skip(VisibleTargets));
            MoreTargets.Visibility = Visibility.Visible;
        }
        Recovery.Text = "Recovery · " + review.RecoveryLevel;
        Verification.Text = "Verification · " + review.VerificationLevel;
        if (review.Code is { } code)
            Code.Text = code;
        else
            CodePanel.Visibility = Visibility.Collapsed;
        WaiversHeading.Text = review.Waivers.Length == 1 ? "The safety check it skips" : $"The {review.Waivers.Length} safety checks it skips";
        foreach (var waiver in review.Waivers)
            Waivers.Children.Add(WaiverRow(waiver, showMessage: review.Kind == OverrideReviewKind.Write));
        if (review.Write is { } write)
        {
            WriteDetails.Text = WriteEvidence(write);
            WritePanel.Visibility = Visibility.Visible;
        }
        if (review.AllowableRules.IsEmpty)
            AllowancePanel.Visibility = Visibility.Collapsed;
        AllowanceRules.Text = AllowanceText(review);
        if (review.AllowsUnrestricted)
        {
            UnrestrictedText.Text = UnrestrictedWarningText;
            UnrestrictedWarning.Visibility = Visibility.Visible;
        }
        // The window fits its content, up to most of the screen it opens on; the details scroll beyond that.
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height * 0.92);
        _arming = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = WriteApprovalWindow.ArmDelay };
        _arming.Tick += (_, _) =>
        {
            _arming.Stop();
            _armed = true;
            UpdateAllow();
        };
    }

    /// <summary>The user's answer once the window closed: declined unless the armed verb was pressed.</summary>
    public OverrideAnswer Answer { get; private set; } = OverrideAnswer.Declined;

    /// <summary>The plain-words warning shown when <c>mode.unrestricted</c> is among the rules the checkbox would allow (SPEC/11 §8.3).</summary>
    internal const string UnrestrictedWarningText =
        "Allowing these rules for the session includes mode.unrestricted: this agent session could then run unrestricted snippets, " +
        "with full SolidWorks access, without asking you, as in Auto mode, until the allowance ends.";

    /// <summary>The heading: what the user is asked to allow.</summary>
    /// <param name="review">The review.</param>
    /// <returns>The heading.</returns>
    internal static string HeadingText(OverrideReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        var checks = review.Waivers.Length == 1 ? "1 safety check" : string.Create(CultureInfo.InvariantCulture, $"{review.Waivers.Length} safety checks");
        return review.Kind switch
        {
            OverrideReviewKind.Unrestricted => "Run an unrestricted snippet with full SolidWorks access?",
            OverrideReviewKind.ObservedRead => "Run a read without SW-Agent's verification?",
            _ when review.Write is { } write => $"{WriteApprovalWindow.Question(write)}, skipping {checks}?",
            _ => $"Allow this change to skip {checks}?",
        };
    }

    /// <summary>Who asks, from where, and the change or read it is.</summary>
    /// <param name="review">The review.</param>
    /// <returns>The line.</returns>
    internal static string OwnerText(OverrideReview review) =>
        $"Requested by {review.Owner} ({review.Caller}) · {(review.Kind == OverrideReviewKind.ObservedRead ? "Read" : "Change")} {review.Id}";

    /// <summary>The checks it skips by id, near the top, so their number and names are seen before the details below.</summary>
    /// <param name="review">The review.</param>
    /// <returns>The line.</returns>
    internal static string SkipsText(OverrideReview review) =>
        (review.Waivers.Length == 1 ? "Skips this check (details below): " : "Skips these checks (details below): ") +
        string.Join(", ", review.Waivers.Select(waiver => waiver.RuleId));

    /// <summary>The rules the checkbox allows.</summary>
    /// <param name="review">The review.</param>
    /// <returns>The line.</returns>
    internal static string AllowanceText(OverrideReview review) => "Rules: " + string.Join(", ", review.AllowableRules);

    /// <summary>
    /// The write review's evidence that the sections above do not already show: effect, output and backup folders, the change, each
    /// file's hash before the change and the plan hash the answer binds to.
    /// </summary>
    /// <param name="write">The write review.</param>
    /// <returns>The lines.</returns>
    internal static string WriteEvidence(WriteApproval write)
    {
        ArgumentNullException.ThrowIfNull(write);
        var text = new StringBuilder();
        text.Append("Effect · ").AppendLine(write.Effect);
        if (!string.IsNullOrEmpty(write.OutputFolder) && !string.Equals(write.OutputFolder, write.BackupDirectory, StringComparison.OrdinalIgnoreCase))
            text.Append("Output folder · ").AppendLine(write.OutputFolder);
        text.Append("Backup · ").AppendLine(write.BackupDirectory);
        var evidence = new HashSet<(string Path, string Digest)>();
        foreach (var path in write.Paths)
            if (path.BeforeSha256 is { } hash && evidence.Add((path.Path, hash)))
                text.Append(path.Path).Append(" SHA-256 · ").AppendLine(hash);
        if (write.LiveSourceToken is { } token)
            text.Append("Open source approval ID · ").AppendLine(token);
        text.Append("Plan SHA-256 · ").Append(write.PlanSha256);
        return text.ToString();
    }

    // A waiver: its summary, the specific message folded to one line (opened on demand) for a write, and its id.
    private static Border WaiverRow(OverrideWaiver waiver, bool showMessage)
    {
        var detail = waiver.RuleId + (waiver.CarriedFrom is { } prior ? $" · found while change {prior} ran, carried with priorChangeId" : "");
        var row = new StackPanel();
        row.Children.Add(new TextBlock { Text = waiver.Summary, TextWrapping = TextWrapping.Wrap });
        if (showMessage && !string.Equals(waiver.Message, waiver.Summary, StringComparison.Ordinal))
        {
            var header = new TextBlock { Text = waiver.Message, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
            var message = new Expander
            {
                Header = header,
                Content = new TextBlock { Text = waiver.Message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) },
                Margin = new Thickness(0, 3, 0, 0),
                Focusable = false,
            };
            // The folded line names the message; opened, the whole message replaces it.
            message.Expanded += (_, _) => header.Visibility = Visibility.Collapsed;
            message.Collapsed += (_, _) => header.Visibility = Visibility.Visible;
            AutomationProperties.SetName(message, waiver.Message);
            row.Children.Add(message);
        }
        var id = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 3, 0, 0) };
        id.SetResourceReference(TextBlock.ForegroundProperty, SystemColors.GrayTextBrushKey);
        row.Children.Add(id);
        var border = new Border { BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(10, 2, 0, 2), Margin = new Thickness(0, 4, 0, 6), Child = row };
        border.SetResourceReference(Border.BorderBrushProperty, SystemColors.HighlightBrushKey);
        border.ToolTip = waiver.Message;
        AutomationProperties.SetName(border, waiver.Summary + " " + waiver.RuleId);
        return border;
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        BeginArming();
    }

    internal void BeginArming()
    {
        // Scroll positions count only from here on: the layout passes before the window is shown can report an empty extent.
        _shown = true;
        if (!_armed)
            _arming.Start();
        UpdateSeenEnd();
    }

    protected override void OnClosed(EventArgs e)
    {
        _arming.Stop();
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

    private void DetailsScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (_shown)
            UpdateSeenEnd();
    }

    // The whole review has been in view once the details reached their end (or fit without scrolling).
    private void UpdateSeenEnd()
    {
        if (!_seenEnd && Details.ScrollableHeight - Details.VerticalOffset <= 1)
            _seenEnd = true;
        UpdateAllow();
    }

    private void UpdateAllow()
    {
        AllowButton.IsEnabled = _armed && _seenEnd;
        ReadToEnd.Visibility = _seenEnd ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ForSessionChanged(object sender, RoutedEventArgs e)
    {
        AllowButton.Content = ForSession.IsChecked == true ? "Allow for this session" : "Allow once";
        // Allowing unrestricted snippets for the session is a bigger answer: the verb arms again before it can be given.
        if (_review.AllowsUnrestricted)
        {
            _armed = false;
            UpdateAllow();
            _arming.Stop();
            _arming.Start();
        }
    }

    private void AllowClick(object sender, RoutedEventArgs e) => TryAllow(ForSession.IsChecked == true);

    /// <summary>Answers Allow (once, or for the session) when the verb is armed.</summary>
    /// <param name="forSession">Whether the rules are allowed for the session too.</param>
    /// <returns>Whether it answered.</returns>
    internal bool TryAllow(bool forSession)
    {
        if (!AllowButton.IsEnabled)
            return false;
        Answer = forSession && !_review.AllowableRules.IsEmpty ? OverrideAnswer.AllowForSession : OverrideAnswer.AllowOnce;
        Close();
        return true;
    }

    private void CancelClick(object sender, RoutedEventArgs e) => Close();

    /// <summary>Scrolls the details to their end, as a reader does before answering.</summary>
    internal void ScrollToEnd()
    {
        Details.ScrollToEnd();
        Details.UpdateLayout();
        UpdateSeenEnd();
    }

#if DEBUG
    internal bool IsRenderedForTest => IsVisible && AllowButton.IsEnabled;

    /// <summary>Ticks or clears the checkbox as a click would, for the Debug driver.</summary>
    internal void SetForSessionForTest(bool value)
    {
        if (ForSession.IsChecked == value)
            return;
        ForSession.IsChecked = value;
        ForSessionChanged(ForSession, new RoutedEventArgs());
    }

    internal string OwnerLineForTest() => OwnerLine.Text;
#endif

    /// <summary>The review this window shows.</summary>
    internal OverrideReview Review => _review;
}
