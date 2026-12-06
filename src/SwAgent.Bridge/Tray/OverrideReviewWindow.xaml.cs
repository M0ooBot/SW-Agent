using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SwAgent.Bridge.Safety;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using SystemColors = System.Windows.SystemColors;

namespace SwAgent.Bridge.Tray;

/// <summary>
/// Ask mode's override review (SPEC/11 §8.1): one window per change or read, listing each safety check it would skip with the rule's
/// summary, id and specific message, the targets, the recovery and verification it will have, the code, and for a write that also
/// needs today's confirmation, that write review. It has the write dialog's safety properties (DESIGN §12.4): topmost without
/// taking focus, no default button, Enter and Space never answer it, the verb arms after <see cref="WriteApprovalWindow.ArmDelay"/>,
/// and closing it in any other way declines.
/// </summary>
internal partial class OverrideReviewWindow : Window
{
    private readonly DispatcherTimer _arming;
    private readonly OverrideReview _review;

    public OverrideReviewWindow(OverrideReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        _review = review;
        InitializeComponent();
        Heading.Text = HeadingText(review);
        AutomationProperties.SetName(Heading, Heading.Text);
        OwnerLine.Text = OwnerText(review);
        Purpose.Text = review.Purpose;
        WaiversHeading.Text = review.Waivers.Length == 1 ? "The safety check it skips" : $"The {review.Waivers.Length} safety checks it skips";
        foreach (var waiver in review.Waivers)
            Waivers.Children.Add(WaiverRow(waiver));
        Targets.Text = string.Join(Environment.NewLine, review.Targets);
        Recovery.Text = "Recovery · " + review.RecoveryLevel;
        Verification.Text = "Verification · " + review.VerificationLevel;
        if (review.Write is { } write)
        {
            WritePanel.Visibility = Visibility.Visible;
            WriteHeading.Text = "File change to confirm · " + WriteApprovalWindow.Question(write);
            WriteScope.Text = WriteApprovalWindow.Describe(write).TrimEnd();
            if (write.QualificationNotice is { } notice)
            {
                QualificationNotice.Text = notice;
                QualificationNotice.Visibility = Visibility.Visible;
            }
        }
        if (review.Code is { } code)
            Code.Text = code;
        else
            CodePanel.Visibility = Visibility.Collapsed;
        if (review.AllowableRules.IsEmpty)
            AllowancePanel.Visibility = Visibility.Hidden;
        AllowanceRules.Text = AllowanceText(review);
        // The window fits its content, up to most of the screen it opens on; the details scroll beyond that.
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height * 0.92);
        if (review.AllowsUnrestricted)
        {
            UnrestrictedText.Text = UnrestrictedWarningText;
            UnrestrictedWarning.Visibility = Visibility.Visible;
        }
        _arming = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = WriteApprovalWindow.ArmDelay };
        _arming.Tick += (_, _) =>
        {
            _arming.Stop();
            AllowButton.IsEnabled = true;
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

    /// <summary>The rules the checkbox allows, and for how long.</summary>
    /// <param name="review">The review.</param>
    /// <returns>The line.</returns>
    internal static string AllowanceText(OverrideReview review) => "Rules: " + string.Join(", ", review.AllowableRules);

    private static Border WaiverRow(OverrideWaiver waiver)
    {
        var detail = waiver.RuleId + (waiver.CarriedFrom is { } prior ? $" · found while change {prior} ran, carried with priorChangeId" : "");
        var row = new StackPanel();
        row.Children.Add(new TextBlock { Text = waiver.Summary, TextWrapping = TextWrapping.Wrap });
        if (!string.Equals(waiver.Message, waiver.Summary, StringComparison.Ordinal))
            row.Children.Add(new TextBlock { Text = waiver.Message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
        var id = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 3, 0, 0) };
        id.SetResourceReference(TextBlock.ForegroundProperty, SystemColors.GrayTextBrushKey);
        row.Children.Add(id);
        var border = new Border { BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(10, 2, 0, 2), Margin = new Thickness(0, 4, 0, 6), Child = row };
        border.SetResourceReference(Border.BorderBrushProperty, SystemColors.HighlightBrushKey);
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
        if (!AllowButton.IsEnabled)
            _arming.Start();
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

    private void ForSessionChanged(object sender, RoutedEventArgs e) =>
        AllowButton.Content = ForSession.IsChecked == true ? "Allow for this session" : "Allow once";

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

#if DEBUG
    internal bool IsRenderedForTest => IsVisible && AllowButton.IsEnabled;

    /// <summary>Ticks or clears the checkbox as a click would, for the Debug driver.</summary>
    internal void SetForSessionForTest(bool value)
    {
        ForSession.IsChecked = value;
        ForSessionChanged(ForSession, new RoutedEventArgs());
    }

    internal string OwnerLineForTest() => OwnerLine.Text;
#endif

    /// <summary>The review this window shows.</summary>
    internal OverrideReview Review => _review;
}
