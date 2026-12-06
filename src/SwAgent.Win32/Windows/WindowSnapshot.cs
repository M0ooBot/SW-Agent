using System.Runtime.InteropServices;
using static SwAgent.Win32.NativeMethods;

namespace SwAgent.Win32.Windows;

/// <summary>
/// Top-level windows read without sending any of them a message: handle, process, owners, visible,
/// enabled and minimized states, class and caption (`InternalGetWindowText`), so a hung window, or
/// a process whose UI thread is blocked in a COM call, can never hang the reader. Any thread.
/// </summary>
public static class WindowSnapshot
{
    /// <summary>Every top-level window, in Z order (topmost first).</summary>
    /// <returns>The windows; one gone while it was read is left out.</returns>
    public static List<TopWindow> TopLevel() => TopLevel(0);

    internal static unsafe List<TopWindow> TopLevel(nint desktop)
    {
        var all = new List<nint>();
        var handle = GCHandle.Alloc(all);
        try
        {
            if (desktop == 0)
                EnumWindows(&Collect, GCHandle.ToIntPtr(handle));
            else if (!EnumDesktopWindows(desktop, &Collect, GCHandle.ToIntPtr(handle)) && Marshal.GetLastPInvokeError() is var error and not 0)
                throw new System.ComponentModel.Win32Exception(error, "Could not read windows on the private study desktop.");
        }
        finally
        {
            handle.Free();
        }
        var windows = new List<TopWindow>(all.Count);
        foreach (var hwnd in all)
        {
            if (GetWindowThreadProcessId(hwnd, out var pid) == 0)
                continue; // gone meanwhile
            windows.Add(new TopWindow(hwnd, (int)pid, GetWindow(hwnd, GwOwner), GetAncestor(hwnd, GaRootOwner), IsWindowVisible(hwnd), IsWindowEnabled(hwnd), IsIconic(hwnd), Text(hwnd, GetClassName),
                InteractiveNative.GetWindowLongPtr(hwnd, GwlStyle).ToInt64()));
        }
        return windows;
    }

    /// <summary>
    /// The main window's caption of each process that has one: its first shown, unowned top-level
    /// window in Z order (the frame, for SolidWorks).
    /// </summary>
    /// <param name="windows">A snapshot (<see cref="TopLevel()"/>).</param>
    /// <returns>Captions by process id; a process whose main window has no caption maps to an empty string.</returns>
    public static IReadOnlyDictionary<int, string> MainWindowTitles(IReadOnlyList<TopWindow> windows)
    {
        ArgumentNullException.ThrowIfNull(windows);
        var titles = new Dictionary<int, string>();
        foreach (var window in windows)
        {
            if (window.Owner == 0 && window.Visible && !titles.ContainsKey(window.Pid))
                titles[window.Pid] = Caption(window.Hwnd);
        }
        return titles;
    }

    /// <summary>A window's caption, read without a message.</summary>
    /// <param name="hwnd">The window.</param>
    /// <returns>The caption; empty when it has none or is gone.</returns>
    public static string Caption(nint hwnd) => Text(hwnd, InternalGetWindowText);

    [UnmanagedCallersOnly]
    private static int Collect(nint hwnd, nint state)
    {
        ((List<nint>)GCHandle.FromIntPtr(state).Target!).Add(hwnd);
        return 1;
    }

    private const int GwlStyle = -16;

    internal static string Text(nint hwnd, Func<nint, char[], int, int> read)
    {
        var buffer = new char[256];
        var length = read(hwnd, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, Math.Min(length, buffer.Length)) : string.Empty;
    }
}
