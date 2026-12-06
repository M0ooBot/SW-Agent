using System.Runtime.InteropServices;
using System.Windows.Automation;
using Accessibility;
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
/// input. It presses through the accessibility interfaces, never with SendInput, SetFocus or SetForegroundWindow: UI
/// Automation's Invoke when the button offers it, else MSAA's default action on the button's own window (SolidWorks 2026's
/// task dialog OK offers no Invoke pattern; MSAA shows it as a push button whose default action is "Push"; either way the
/// button gets the click messages a mouse click would send it). Right before the press it reads the dialog again and
/// presses only when the read equals the decided one and shows no input, the dialog's shown, enabled Win32 buttons of any
/// kind are exactly the one push button asked for, and that button belongs to the dialog's own process.
/// </summary>
internal sealed class Win32DialogInspector : IDialogInspector
{
    private const int MaxElements = 200;
    private const int MaxDepth = 10;
    private const uint ObjIdClient = 0xFFFFFFFC;
    private const int RolePushButton = 43;
    private const int StateUnavailable = 0x1;
    private static readonly Guid AccessibleId = new("618736E0-3C3D-11CF-810C-00AA00389B71");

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
        try
        {
            var element = AutomationElement.FromHandle(target.Hwnd);
            if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern) && pattern is InvokePattern invoke)
            {
                invoke.Invoke();
                return true;
            }
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or COMException or TimeoutException or InvalidOperationException or ArgumentException)
        {
            // fall through to MSAA
        }
        return PressThroughMsaa(target.Hwnd, button);
    }

    /// <inheritdoc/>
    public bool IsOpen(nint hwnd) => InspectorNative.IsWindow(hwnd) && InspectorNative.IsWindowVisible(hwnd);

    /// <inheritdoc/>
    public int? ProcessOf(nint hwnd) => InspectorNative.GetWindowThreadProcessId(hwnd, out var pid) == 0 ? null : (int)pid;

    private static bool PressThroughMsaa(nint button, string name)
    {
        var id = AccessibleId;
        if (InspectorNative.AccessibleObjectFromWindow(button, ObjIdClient, ref id, out var raw) != 0 || raw is not IAccessible accessible)
            return false;
        try
        {
            const int self = 0;
            if (accessible.get_accRole(self) is not int role || role != RolePushButton
                || accessible.get_accState(self) is not int state || (state & StateUnavailable) != 0
                || !string.Equals(KnownDialogs.NormalizeButton(accessible.get_accName(self) ?? ""), name, StringComparison.OrdinalIgnoreCase))
                return false;
            accessible.accDoDefaultAction(self);
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentException)
        {
            return false;
        }
        finally
        {
            Marshal.ReleaseComObject(accessible);
        }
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

/// <summary>The Win32 and MSAA calls of <see cref="Win32DialogInspector"/>.</summary>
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

    [DllImport("oleacc.dll", ExactSpelling = true)]
    public static extern int AccessibleObjectFromWindow(nint hwnd, uint objectId, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object? accessible);
}
