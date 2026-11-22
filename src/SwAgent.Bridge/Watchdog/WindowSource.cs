using System.Runtime.InteropServices;
using SwAgent.Core.Processes;
using SwAgent.Win32.Windows;

namespace SwAgent.Bridge.Watchdog;

/// <summary>
/// What the watchdog reads of the desktop (SPEC/02 §5.2): Win32 only, never COM, and no message sent to any window
/// (the window list, owners and states, captions and the hung-window test are all read without one). Any thread.
/// Tests give recorded window snapshots instead.
/// </summary>
internal interface IWindowSource
{
    /// <summary>Every top-level window, in Z order (topmost first).</summary>
    /// <returns>The windows.</returns>
    IReadOnlyList<TopWindow> TopLevel();

    /// <summary>A window's caption, read without a message (<c>InternalGetWindowText</c>).</summary>
    /// <param name="hwnd">The window.</param>
    /// <returns>The caption; empty when it has none or is gone.</returns>
    string Caption(nint hwnd);

    /// <summary>Whether Windows counts the window's thread as not answering (<c>IsHungAppWindow</c>: no message taken for 5 s).</summary>
    /// <param name="hwnd">The window.</param>
    /// <returns>True when hung.</returns>
    bool IsHung(nint hwnd);

    /// <summary>Whether the process with this id and start time still runs (a reused id is another process).</summary>
    /// <param name="pid">The process id.</param>
    /// <param name="start">Its start time.</param>
    /// <returns>True when it runs, or when that cannot be told.</returns>
    bool IsRunning(int pid, DateTimeOffset start);
}

/// <summary>The real <see cref="IWindowSource"/>.</summary>
internal sealed class Win32WindowSource(PrivateDesktop? desktop = null) : IWindowSource
{
    /// <inheritdoc/>
    public IReadOnlyList<TopWindow> TopLevel() => desktop?.Windows() ?? WindowSnapshot.TopLevel();

    /// <inheritdoc/>
    public string Caption(nint hwnd) => WindowSnapshot.Caption(hwnd);

    /// <inheritdoc/>
    public bool IsHung(nint hwnd) => WatchdogNative.IsHungAppWindow(hwnd);

    /// <inheritdoc/>
    public bool IsRunning(int pid, DateTimeOffset start) => ProcessIdentity.IsRunning(pid, start) != false;
}

/// <summary>
/// The Win32 calls of the watchdog and the dialog reader. Only the reader sends a message (<c>WM_GETTEXT</c> to a
/// dialog's static controls), always with <c>SMTO_ABORTIFHUNG</c> and at most 100 ms (SPEC/02 §5.2).
/// </summary>
internal static partial class WatchdogNative
{
    /// <summary>WM_GETTEXT.</summary>
    public const uint WmGetText = 0x000D;

    /// <summary>SMTO_ABORTIFHUNG: return at once when the window's thread is hung.</summary>
    public const uint SmtoAbortIfHung = 0x0002;

    /// <summary>SMTO_ERRORONEXIT: return when the window's thread ends.</summary>
    public const uint SmtoErrorOnExit = 0x0020;

    /// <summary>The longest wait for a control's text.</summary>
    public const uint TextTimeoutMs = 100;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsHungAppWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindowVisible(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool EnumChildWindows(nint parent, delegate* unmanaged<nint, nint, int> callback, nint state);

    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int GetClassName(nint hwnd, [Out] char[] className, int maxCount);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    public static unsafe partial nint SendMessageTimeout(nint hwnd, uint message, nint wParam, char* lParam, uint flags, uint timeoutMs, out nint result);
}
