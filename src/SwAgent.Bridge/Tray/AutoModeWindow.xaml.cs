using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace SwAgent.Bridge.Tray;

/// <summary>
/// The window shown the first time the user chooses Auto (SPEC/11 §5.1 item 5): what Auto skips and the hard floor that
/// never relaxes. Like the write confirmation (DESIGN.md §12.4) it has no default button, Enter and Space do not confirm,
/// and the confirm button arms only after <see cref="WriteApprovalWindow.ArmDelay"/>, so a click or key meant for something
/// else cannot turn Auto on.
/// </summary>
internal partial class AutoModeWindow : Window
{
    /// <summary>What Auto skips, for the user.</summary>
    internal static readonly string[] SkipsText =
    [
        "Checks that only guard against uncertainty (ownership or reference evidence SW-Agent cannot establish, content a route was not tested with) become warnings, and the work runs.",
        "Confirmations in the tray before agent file changes are skipped.",
        "Backups are best effort: when a verified checkpoint cannot be taken, the change runs with a weaker one, and the result says which.",
        "Agents can run unrestricted snippets with full SolidWorks access inside SW-Agent, instead of raw COM.",
    ];

    /// <summary>The hard floor (SPEC/11 §3), for the user.</summary>
    internal static readonly string[] FloorText =
    [
        "Nothing writes into SW-Agent's own data or backups.",
        "An existing file is replaced only when the agent declared it, and the original is archived first.",
        "Documents another SolidWorks holds, and hidden documents SW-Agent did not open, are never written.",
        "Your documents outside the job are never saved or closed by it, and same-named or aliased files are never mixed up.",
        "Work that would discard your unsaved changes always asks you first.",
    ];

    private readonly DispatcherTimer _arming;

    public AutoModeWindow()
    {
        InitializeComponent();
        Skips.ItemsSource = SkipsText;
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
