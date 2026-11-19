using System.Runtime.InteropServices;

namespace SwAgent.Bridge;

/// <summary>The Win32 calls of the bridge's start (SPEC/02 §11.3, §11.5) and of its tray icon's check (<see cref="Tray.TrayPresence"/>; the tray's tests ask whether there is a notification area).</summary>
internal static partial class BridgeNative
{
    /// <summary>RESTART_NO_PATCH: no restart after an installer update.</summary>
    public const uint RestartNoPatch = 4;

    /// <summary>RESTART_NO_REBOOT: no restart after a reboot for an update.</summary>
    public const uint RestartNoReboot = 8;

    private const int StdInputHandle = -10;

    /// <summary>
    /// Whether the process was started with a standard input (SPEC/02 §11.3): <c>GetStdHandle(STD_INPUT_HANDLE)</c>
    /// is neither 0 nor <c>INVALID_HANDLE_VALUE</c>. A bridge started by the task has none, and in a WinExe
    /// <c>Console.OpenStandardInput()</c> is then <c>Stream.Null</c>, which reads as an immediate end.
    /// </summary>
    /// <returns>True when there is one.</returns>
    public static bool HasStandardInput()
    {
        var handle = GetStdHandle(StdInputHandle);
        return handle != 0 && handle != -1;
    }

    /// <summary>Registers the process with Windows Error Reporting to be restarted after a crash.</summary>
    /// <param name="commandLine">The arguments to restart it with (not the executable).</param>
    /// <param name="flags">RESTART_* flags.</param>
    /// <returns>The HRESULT (0 on success).</returns>
    public static int RegisterRestart(string commandLine, uint flags) => RegisterApplicationRestart(commandLine, flags);

    /// <summary><c>Shell_NotifyIconGetRect</c>: where the notification area shows an icon (the ^ when it is among the hidden icons).</summary>
    /// <param name="window">The window the icon was added with.</param>
    /// <param name="id">Its id.</param>
    /// <returns>The HRESULT: 0 when the notification area has the icon.</returns>
    public static int NotifyIconRect(nint window, uint id)
    {
        var identifier = new NotifyIconIdentifier { Size = (uint)Marshal.SizeOf<NotifyIconIdentifier>(), Window = window, Id = id };
        return Shell_NotifyIconGetRect(in identifier, out _);
    }

    /// <summary>
    /// Whether this desktop has a notification area now: the taskbar's window (<c>Shell_TrayWnd</c>) with its
    /// notification area (<c>TrayNotifyWnd</c>) in it. False in a service session, or before Explorer has started.
    /// </summary>
    /// <returns>True when there is one.</returns>
    public static bool HasNotificationArea()
    {
        var taskbar = FindWindow("Shell_TrayWnd", null);
        return taskbar != 0 && FindWindowEx(taskbar, 0, "TrayNotifyWnd", null) != 0;
    }

    /// <summary>A known folder's path (<c>SHGetKnownFolderPath</c>), or null.</summary>
    /// <param name="folder">The known folder id.</param>
    /// <returns>The path.</returns>
    public static string? KnownFolderPath(Guid folder)
    {
        if (SHGetKnownFolderPath(in folder, 0, 0, out var path) != 0)
        {
            Marshal.FreeCoTaskMem(path);
            return null;
        }
        try
        {
            return Marshal.PtrToStringUni(path);
        }
        finally
        {
            Marshal.FreeCoTaskMem(path);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconIdentifier
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public Guid Item;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [LibraryImport("shell32.dll")]
    private static partial int Shell_NotifyIconGetRect(in NotifyIconIdentifier identifier, out Rect iconLocation);

    [LibraryImport("user32.dll", EntryPoint = "FindWindowW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindow(string? className, string? windowName);

    [LibraryImport("user32.dll", EntryPoint = "FindWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowEx(nint parent, nint childAfter, string? className, string? windowName);

    [LibraryImport("shell32.dll")]
    private static partial int SHGetKnownFolderPath(in Guid folder, uint flags, nint token, out nint path);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GetStdHandle(int stdHandle);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegisterApplicationRestart(string commandLine, uint flags);
}
