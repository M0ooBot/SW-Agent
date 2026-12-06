using System.Runtime.InteropServices;
using System.Windows.Automation;
using SwAgent.Win32.Windows;

namespace SwAgent.Bridge.Watchdog;

/// <summary>
/// Reads a dialog's controls and presses one of its buttons (SPEC/11 §14), for <see cref="DialogAcknowledger"/>; runs on
/// the acknowledger's thread only. Tests give a fake.
/// </summary>
internal interface IDialogInspector
{
    /// <summary>What the dialog shows now: caption, text, buttons and other controls.</summary>
    /// <param name="hwnd">The dialog.</param>
    /// <returns>Its controls; null when it is gone or could not be read.</returns>
    DialogControls? Inspect(nint hwnd);

    /// <summary>
    /// Presses one button of the dialog, only while the dialog still shows what was decided on and the button is its only
    /// shown, enabled push button, of the dialog's own process.
    /// </summary>
    /// <param name="hwnd">The dialog.</param>
    /// <param name="decided">What the dialog showed when the press was decided.</param>
    /// <param name="button">The button's label, as <see cref="KnownDialogs.NormalizeButton"/> gives it.</param>
    /// <returns>True when the press was delivered.</returns>
    bool Press(nint hwnd, DialogControls decided, string button);

    /// <summary>Whether the dialog is still up (a window, shown).</summary>
    /// <param name="hwnd">The dialog.</param>
    /// <returns>True while it is.</returns>
    bool IsOpen(nint hwnd);

    /// <summary>The process that owns the window.</summary>
    /// <param name="hwnd">The window.</param>
    /// <returns>Its process id, or null when it is gone.</returns>
    int? ProcessOf(nint hwnd);
}

/// <summary>
/// The real <see cref="IDialogInspector"/> (SPEC/11 §14, DESIGN.md §7.3). It reads the dialog through UI Automation, whose
/// client asks the window's own provider (<c>WM_GETOBJECT</c>): its text as <see cref="Win32DialogTextReader"/> reads it,
/// and every element of its control view outside the title bar, menu bar and scroll bars; buttons (UI Automation buttons,
/// and the push buttons of a task dialog, which its DirectUI provider shows as <c>CCPushButton</c> panes) with their
/// enabled state, and any control a person could change or follow (edit, combo box, check box, radio button, list, link...).
/// Elements off screen count as shown (a hidden Cancel is still a Cancel), and a dialog whose tree is deeper or larger than
/// the walk reads is not read at all (null: left alone). It reads the dialog's Win32 child windows too: a push button,
/// shown or hidden, that UI Automation did not show is added, and a check box, radio button or owner-drawn button is an
/// input. It presses by posting the dialog the click its button would send it, never through UI Automation's Invoke and
/// never with SendInput, SetFocus or SetForegroundWindow: <c>TDM_CLICK_BUTTON</c> for a task dialog (SolidWorks 2026's
/// toolbar message and journal box), <c>WM_COMMAND</c>/<c>BN_CLICKED</c> for a classic dialog or message box (SolidWorks
/// 2024's journal box). Right before the press it reads the dialog again and presses only when the read equals the decided
/// one and shows no input, the dialog's shown, enabled Win32 buttons of any kind are exactly the one push button asked for,
/// and that button belongs to the dialog's own process.
/// </summary>
internal sealed class Win32DialogInspector : IDialogInspector
{
    private const int MaxElements = 200;
    private const int MaxDepth = 10;

    /// <inheritdoc/>
    public DialogControls? Inspect(nint hwnd)
    {
        if (!IsOpen(hwnd))
            return null;
        var text = new Win32DialogTextReader().Read(hwnd);
        if (text is null)
            return null;
        var buttons = new List<DialogButton>();
        var inputs = new List<string>();
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            var count = 0;
            if (!Walk(TreeWalker.ControlViewWalker, root, buttons, inputs, 0, ref count))
                return null; // larger or deeper than a message box: not read, so never answered
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or COMException or TimeoutException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
        foreach (var child in ChildButtons(hwnd))
        {
            if (child.Kind == ButtonKind.Push)
            {
                var name = KnownDialogs.NormalizeButton(child.Text);
                if (!buttons.Exists(b => string.Equals(KnownDialogs.NormalizeButton(b.Name), name, StringComparison.OrdinalIgnoreCase)))
                    buttons.Add(new DialogButton(child.Text, child.Enabled));
            }
            else if ((child.Kind == ButtonKind.Check ? "check box" : child.Kind == ButtonKind.Radio ? "radio button" : "owner-drawn or other button") is var input && !inputs.Contains(input))
                inputs.Add(input);
        }
        return new DialogControls(WindowSnapshot.Caption(hwnd), text, buttons, inputs);
    }

    /// <inheritdoc/>
    public bool Press(nint hwnd, DialogControls decided, string button)
    {
        ArgumentNullException.ThrowIfNull(decided);
        ArgumentNullException.ThrowIfNull(button);
        if (decided.Inputs.Count > 0 || !IsOpen(hwnd) || !decided.SameAs(Inspect(hwnd)))
            return false;
        // Every shown, enabled Win32 button of any kind (a command link, an owner-drawn or a split button too) must be
        // the one push button asked for.
        var shown = ChildButtons(hwnd).Where(b => b.Visible && b.Enabled).ToList();
        if (shown is not [{ Kind: ButtonKind.Push } target] || !string.Equals(KnownDialogs.NormalizeButton(target.Text), button, StringComparison.OrdinalIgnoreCase)
            || ProcessOf(target.Hwnd) is not { } buttonProcess || ProcessOf(hwnd) != buttonProcess)
            return false;
        return PostClick(hwnd, target.Hwnd, button);
    }

    /// <inheritdoc/>
    public bool IsOpen(nint hwnd) => InspectorNative.IsWindow(hwnd) && InspectorNative.IsWindowVisible(hwnd);

    /// <inheritdoc/>
    public int? ProcessOf(nint hwnd) => InspectorNative.GetWindowThreadProcessId(hwnd, out var pid) == 0 ? null : (int)pid;

    // The click the dialog itself would get from its button, posted to the dialog: for a task dialog (its buttons live in a
    // DirectUIHWND, each a Win32 Button in a CtrlNotifySink), TDM_CLICK_BUTTON with the common button's id, the documented
    // way to click a task dialog's button; for a classic dialog or message box, WM_COMMAND with BN_CLICKED from the button's
    // own control id, what the button sends its dialog when it is clicked. Neither needs the dialog to be active, the focus
    // or the foreground, and neither synthesizes input. (UI Automation's Invoke on a Win32 button does not do this: its
    // client-side proxy, WindowsButton.Invoke, first calls Misc.SetFocus, which calls SetForegroundWindow and, when that
    // is refused, registers a hotkey and sends it with SendInput, then sends BM_CLICK, which Windows documents can fail
    // on a dialog that is not active.)
    private static bool PostClick(nint dialog, nint button, string label)
    {
        var sink = InspectorNative.GetParent(button);
        if (sink == dialog)
        {
            var control = InspectorNative.GetDlgCtrlID(button);
            return control > 0 && InspectorNative.PostMessageW(dialog, InspectorNative.WmCommand, control & 0xFFFF, button); // BN_CLICKED is 0
        }
        var host = InspectorNative.GetParent(sink);
        if (ClassOf(sink) != "CtrlNotifySink" || ClassOf(host) != "DirectUIHWND" || InspectorNative.GetParent(host) != dialog)
            return false; // a button nested elsewhere: not a dialog button this knows how to click
        return TaskDialogButtonId(dialog, label) is { } id && InspectorNative.PostMessageW(dialog, InspectorNative.TdmClickButton, id, 0);
    }

    // The id a task dialog gave its button labelled so: its UI Automation provider names each button's element
    // CommandButton_<id> (SolidWorks 2026's OK: CommandButton_1, IDOK). Null unless exactly one such button has that label.
    private static int? TaskDialogButtonId(nint dialog, string label)
    {
        try
        {
            var found = AutomationElement.FromHandle(dialog).FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ClassNameProperty, "CCPushButton"));
            var ids = new List<int>();
            foreach (AutomationElement element in found)
            {
                var current = element.Current;
                if (string.Equals(KnownDialogs.NormalizeButton(current.Name ?? ""), label, StringComparison.OrdinalIgnoreCase)
                    && current.AutomationId is { } automationId && automationId.StartsWith(TaskDialogButtonPrefix, StringComparison.Ordinal)
                    && int.TryParse(automationId.AsSpan(TaskDialogButtonPrefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0)
                    ids.Add(id);
            }
            return ids is [var only] ? only : null;
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or COMException or TimeoutException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private const string TaskDialogButtonPrefix = "CommandButton_";

    private static string ClassOf(nint hwnd)
    {
        var name = new char[64];
        var length = WatchdogNative.GetClassName(hwnd, name, name.Length);
        return length > 0 ? new string(name, 0, length) : "";
    }

    // False when the tree is deeper or larger than a message box's: the read is not trusted then.
    private static bool Walk(TreeWalker walker, AutomationElement parent, List<DialogButton> buttons, List<string> inputs, int depth, ref int count)
    {
        if (depth > MaxDepth)
            return false;
        for (var child = walker.GetFirstChild(parent); child is not null; child = walker.GetNextSibling(child))
        {
            if (++count > MaxElements)
                return false;
            var current = child.Current;
            var type = current.ControlType;
            if (type == ControlType.TitleBar || type == ControlType.MenuBar || type == ControlType.ScrollBar)
                continue;
            if (type == ControlType.Button || type == ControlType.SplitButton || current.ClassName is "CCPushButton" or "CCCommandLink")
            {
                buttons.Add(new DialogButton(current.Name ?? "", current.IsEnabled));
                continue;
            }
            if (InputName(type) is { } input)
            {
                if (!inputs.Contains(input))
                    inputs.Add(input);
                continue;
            }
            if (!Walk(walker, child, buttons, inputs, depth + 1, ref count))
                return false;
        }
        return true;
    }

    private static string? InputName(ControlType type) =>
        type == ControlType.Edit ? "edit box"
        : type == ControlType.ComboBox ? "combo box"
        : type == ControlType.CheckBox ? "check box"
        : type == ControlType.RadioButton ? "radio button"
        : type == ControlType.List || type == ControlType.DataGrid || type == ControlType.Table ? "list"
        : type == ControlType.Tree ? "tree"
        : type == ControlType.Document ? "document"
        : type == ControlType.Spinner || type == ControlType.Slider ? "value control"
        : type == ControlType.Hyperlink ? "link"
        : type == ControlType.Tab ? "tab"
        : type == ControlType.Menu || type == ControlType.MenuItem ? "menu"
        : null;

    private static unsafe List<ChildButton> ChildButtons(nint hwnd)
    {
        var children = new List<nint>();
        var handle = GCHandle.Alloc(children);
        try
        {
            InspectorNative.EnumChildWindows(hwnd, &Collect, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }
        var buttons = new List<ChildButton>();
        var className = new char[64];
        foreach (var child in children)
        {
            var length = WatchdogNative.GetClassName(child, className, className.Length);
            if (length <= 0 || !new string(className, 0, length).Equals("Button", StringComparison.OrdinalIgnoreCase))
                continue; // hidden ones too: they count as present
            var style = InspectorNative.GetWindowLongPtr(child, InspectorNative.GwlStyle).ToInt64();
            var kind = (style & 0xF) switch
            {
                0x0 or 0x1 => ButtonKind.Push, // BS_PUSHBUTTON, BS_DEFPUSHBUTTON
                0x2 or 0x3 or 0x5 or 0x6 => ButtonKind.Check, // BS_CHECKBOX, BS_AUTOCHECKBOX, BS_3STATE, BS_AUTO3STATE
                0x4 or 0x9 => ButtonKind.Radio, // BS_RADIOBUTTON, BS_AUTORADIOBUTTON
                0x7 => ButtonKind.Group, // BS_GROUPBOX: a frame, not a control
                _ => ButtonKind.Other, // split buttons, command links, owner-drawn
            };
            if (kind != ButtonKind.Group)
                buttons.Add(new ChildButton(child, kind, WindowSnapshot.Caption(child), WatchdogNative.IsWindowVisible(child), InspectorNative.IsWindowEnabled(child)));
        }
        return buttons;
    }

    [UnmanagedCallersOnly]
    private static int Collect(nint hwnd, nint state)
    {
        ((List<nint>)GCHandle.FromIntPtr(state).Target!).Add(hwnd);
        return 1;
    }

    private enum ButtonKind
    {
        Push,
        Check,
        Radio,
        Group,
        Other,
    }

    private sealed record ChildButton(nint Hwnd, ButtonKind Kind, string Text, bool Visible, bool Enabled);
}

/// <summary>The Win32 calls of <see cref="Win32DialogInspector"/>.</summary>
internal static partial class InspectorNative
{
    /// <summary>GWL_STYLE.</summary>
    public const int GwlStyle = -16;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindowVisible(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindowEnabled(nint hwnd);

    [LibraryImport("user32.dll")]
    public static partial uint GetWindowThreadProcessId(nint hwnd, out uint pid);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    public static partial nint GetWindowLongPtr(nint hwnd, int index);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool EnumChildWindows(nint parent, delegate* unmanaged<nint, nint, int> callback, nint state);

    /// <summary>WM_COMMAND.</summary>
    public const uint WmCommand = 0x0111;

    /// <summary>TDM_CLICK_BUTTON (WM_USER + 102): click a task dialog's button by its id.</summary>
    public const uint TdmClickButton = 0x0400 + 102;

    [LibraryImport("user32.dll")]
    public static partial nint GetParent(nint hwnd);

    [LibraryImport("user32.dll")]
    public static partial int GetDlgCtrlID(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool PostMessageW(nint hwnd, uint message, nint wParam, nint lParam);
}
