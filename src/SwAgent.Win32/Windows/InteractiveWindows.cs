using System.Runtime.InteropServices;
using static SwAgent.Win32.NativeMethods;

namespace SwAgent.Win32.Windows;

/// <summary>Window-only part of the SolidWorks interactive precheck from DESIGN §8.4.</summary>
public static class InteractiveWindows
{
    /// <summary>Names a dialog or Measure window, and optionally a menu or in-place edit.</summary>
    public static string? FindBusy(int pid, nint frame, bool hiddenOpen, bool includeMeasure = true)
    {
        var windows = WindowSnapshot.TopLevel();
        var root = windows.Find(window => window.Hwnd == frame && window.Pid == pid);
        if (root.Hwnd == 0)
            throw new InvalidOperationException("The SolidWorks frame cannot be observed.");
        foreach (var window in windows)
        {
            if (!window.Visible || window.Owner != frame)
                continue;
            var title = WindowSnapshot.Caption(window.Hwnd);
            if (title.Length == 0)
                continue;
            if (!root.Enabled || window.Pid == pid && (window.ClassName == "#32770" || includeMeasure && IsMeasure(window)))
                return title;
        }
        if (!root.Enabled)
            return "disabled SolidWorks frame";
        if (hiddenOpen)
            return null;

        var threadId = GetWindowThreadProcessId(frame, out _);
        var gui = new InteractiveNative.GuiThreadInfo { Size = Marshal.SizeOf<InteractiveNative.GuiThreadInfo>() };
        if (threadId == 0 || !InteractiveNative.GetGUIThreadInfo(threadId, ref gui))
            throw new InvalidOperationException("The SolidWorks frame's input state cannot be observed.");
        if (gui.Capture != 0 && GetWindowThreadProcessId(gui.Capture, out var owner) != 0 && owner == (uint)pid)
            return "mouse capture in SolidWorks";
        if (gui.Focus != 0 && gui.Caret != 0 && WindowSnapshot.Text(gui.Focus, GetClassName) == "Edit")
            return "in-place text edit in SolidWorks";
        return null;
    }

    private static bool IsMeasure(TopWindow window)
    {
        const long captionAndSystemMenu = 0x00C80000;
        const long popup = 0x80000000;
        const long toolWindow = 0x80;
        if (!window.ClassName.StartsWith("Afx:", StringComparison.Ordinal))
            return false;
        var style = InteractiveNative.GetWindowLongPtr(window.Hwnd, -16).ToInt64();
        var exStyle = InteractiveNative.GetWindowLongPtr(window.Hwnd, -20).ToInt64();
        return (style & captionAndSystemMenu) == captionAndSystemMenu && (style & popup) == 0 && (exStyle & toolWindow) == 0;
    }
}

internal static partial class InteractiveNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct GuiThreadInfo
    {
        public int Size;
        public uint Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    internal static partial nint GetWindowLongPtr(nint hwnd, int index);
}
