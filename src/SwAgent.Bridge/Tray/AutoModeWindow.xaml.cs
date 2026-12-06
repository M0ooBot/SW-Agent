using System.Windows;
using SwAgent.Bridge.Safety;
using System.Windows.Threading;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace SwAgent.Bridge.Tray;

/// <summary>
/// The window shown the first time the user chooses Auto, and again whenever a build makes Auto skip more (SPEC/11 §5.1 item
/// 5, <see cref="SafetyModePolicy.AutoPolicyVersion"/>): what Auto skips in this build (or, while it skips nothing, what later
/// updates add) and the hard floor that never relaxes. Like the write confirmation (DESIGN.md §12.4) it has no default button, Enter and Space do not confirm,
/// and the confirm button arms only after <see cref="WriteApprovalWindow.ArmDelay"/>, so a click or key meant for something
/// else cannot turn Auto on.
/// </summary>
internal partial class AutoModeWindow : Window
{
    /// <summary>The introduction: what Auto does in this build.</summary>
    internal static string IntroductionText => SafetyModePolicy.AutoSkips.Count == 0
        ? "This version records Auto on every change while it is on, but skips no checks yet. The tray icon shows a yellow triangle while Auto is on."
        : "Auto lets agent work go ahead without some of SW-Agent's checks. Every skipped check is recorded, on the change or on the observed read, and the tray icon shows a yellow triangle while Auto is on.";

    /// <summary>The list's heading: what Auto skips now, or what later updates add while it skips nothing.</summary>
    internal static string SkipsHeadingText => SafetyModePolicy.AutoSkips.Count == 0 ? "What later updates add to Auto" : "What Auto skips";

    /// <summary>The list under it.</summary>
    internal static IReadOnlyList<string> SkipsText => SafetyModePolicy.AutoSkips.Count == 0 ? SafetyModePolicy.AutoLater : SafetyModePolicy.AutoSkips;

    /// <summary>What later updates add, listed after what Auto skips now; empty while Auto skips nothing (the first list holds it then).</summary>
    internal static IReadOnlyList<string> LaterText => SafetyModePolicy.AutoSkips.Count == 0 ? [] : SafetyModePolicy.AutoLater;

    /// <summary>The hard floor (SPEC/11 §3), for the user: what SW-Agent's checked routes keep, and what an unrestricted snippet does not.</summary>
    internal static readonly string[] FloorText =
    [
        "In SW-Agent's checked routes, nothing writes into SW-Agent's own data or backups.",
        "In SW-Agent's checked routes, a file is replaced only when the agent declared it, after archiving the original.",
        "In SW-Agent's checked routes, documents another SolidWorks holds and hidden documents SW-Agent did not open are never written.",
        "In SW-Agent's checked routes, your other unsaved documents are never saved, and same-named or aliased files are never mixed up.",
        "Work that would discard your unsaved changes always asks you first.",
        "Unrestricted snippets get raw SolidWorks access. SW-Agent checks their declared targets at admission, refuses saves of your other " +
            "unsaved documents and takes copies first, but it cannot prevent everything raw code does.",
    ];

    private readonly DispatcherTimer _arming;

    public AutoModeWindow()
    {
        InitializeComponent();
        Introduction.Text = IntroductionText;
        SkipsHeading.Text = SkipsHeadingText;
        Skips.ItemsSource = SkipsText;
        Later.ItemsSource = LaterText;
        LaterHeading.Visibility = Later.Visibility = LaterText.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Floor.ItemsSource = FloorText;
        _arming = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = WriteApprovalWindow.ArmDelay };
        _arming.Tick += (_, _) =>
        {
            _arming.Stop();
            ConfirmButton.IsEnabled = true;
        };
    }

    /// <summary>Whether the user turned Auto on.</summary>
    public bool Confirmed { get; private set; }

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
        ArgumentNullException.ThrowIfNull(e);
        if (WriteApprovalWindow.BlocksApprovalKey(e.Key) && !CancelButton.IsKeyboardFocused)
        {
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    private void ConfirmClick(object sender, RoutedEventArgs e) => TryConfirm();

    internal bool TryConfirm()
    {
        if (!ConfirmButton.IsEnabled)
            return false;
        Confirmed = true;
        Close();
        return true;
    }

    private void CancelClick(object sender, RoutedEventArgs e) => Close();
}
