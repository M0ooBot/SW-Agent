using static SwAgent.Spikes.NativeMethods;

namespace SwAgent.Spikes;

/// <summary>A window as Win32 sees it; handles as numbers so they serialise.</summary>
public sealed record WindowInfo(
    long Hwnd,
    string ClassName,
    string Title,
    long Owner,
    bool Visible,
    bool Enabled,
    bool Iconic,
    int Left,
    int Top,
    int Width,
    int Height);

/// <summary>A child control of a window: class, control id and text.</summary>
public sealed record ControlInfo(long Hwnd, string ClassName, int Id, string Text);

/// <summary>Who has the foreground: read only, never changed (SPEC/00: a spike never changes focus).</summary>
public sealed record ForegroundInfo(long Hwnd, int Pid, string Title);

/// <summary>
/// Read-only Win32 window enumeration. Works while the target's COM is blocked, because it never calls into the
/// target except <c>WM_GETTEXT</c> to a child control, which is sent with a timeout and abort-if-hung.
/// </summary>
public static class Win32Windows
{
    /// <summary>The top-level windows (owned ones included) of process <paramref name="pid"/>.</summary>
    public static IReadOnlyList<WindowInfo> TopLevelOf(int pid, bool visibleOnly)
    {
        var found = new List<WindowInfo>();
        EnumWindows((hwnd, lParam) =>
        {
            _ = GetWindowThreadProcessId(hwnd, out uint owner);
            if (owner == (uint)pid && (!visibleOnly || IsWindowVisible(hwnd))) found.Add(Describe(hwnd));
            return true;
        }, IntPtr.Zero);
        return found;
    }

    public static WindowInfo Describe(IntPtr hwnd)
    {
        GetWindowRect(hwnd, out var r);
        return new WindowInfo(
            hwnd.ToInt64(),
            ClassOf(hwnd),
            TitleOf(hwnd),
            GetWindow(hwnd, GW_OWNER).ToInt64(),
            IsWindowVisible(hwnd),
            IsWindowEnabled(hwnd),
            IsIconic(hwnd),
            r.Left,
            r.Top,
            r.Right - r.Left,
            r.Bottom - r.Top);
    }

    /// <summary>The direct and nested child controls of <paramref name="hwnd"/>, with their text.</summary>
    public static IReadOnlyList<ControlInfo> ControlsOf(IntPtr hwnd)
    {
        var controls = new List<ControlInfo>();
        EnumChildWindows(hwnd, (child, _) =>
        {
            controls.Add(new ControlInfo(child.ToInt64(), ClassOf(child), GetDlgCtrlID(child), ControlText(child)));
            return true;
        }, IntPtr.Zero);
        return controls;
    }

    public static ForegroundInfo Foreground()
    {
        IntPtr hwnd = GetForegroundWindow();
        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        return new ForegroundInfo(hwnd.ToInt64(), (int)pid, hwnd == IntPtr.Zero ? "" : TitleOf(hwnd));
    }

    public static bool Exists(long hwnd) => IsWindow(new IntPtr(hwnd));

    /// <summary>Whether Windows counts the window's thread as not answering (no message taken for 5 s).</summary>
    public static bool IsHung(long hwnd) => IsHungAppWindow(new IntPtr(hwnd));

    /// <summary>A top-level window's caption. For another process's window this reads the caption Windows keeps,
    /// without sending it a message.</summary>
    public static string TitleOf(IntPtr hwnd)
    {
        var buffer = new char[512];
        int length = GetWindowText(hwnd, buffer, buffer.Length);
        return new string(buffer, 0, Math.Max(0, length));
    }

    public static string ClassOf(IntPtr hwnd)
    {
        var buffer = new char[256];
        int length = GetClassName(hwnd, buffer, buffer.Length);
        return new string(buffer, 0, Math.Max(0, length));
    }

    /// <summary>A control's text: GetWindowText cannot read another process's controls, so WM_GETTEXT is sent,
    /// with a one-second timeout so a hung target cannot hang the harness.</summary>
    private static string ControlText(IntPtr hwnd)
    {
        var buffer = new char[2048];
        IntPtr ok = SendMessageTimeout(hwnd, WM_GETTEXT, new IntPtr(buffer.Length), buffer, SMTO_ABORTIFHUNG, 1000, out IntPtr copied);
        return ok == IntPtr.Zero ? "" : new string(buffer, 0, (int)Math.Clamp(copied.ToInt64(), 0, buffer.Length));
    }
}
