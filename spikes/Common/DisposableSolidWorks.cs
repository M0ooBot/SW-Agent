using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace SwAgent.Spikes;

/// <summary>
/// What the spikes and Smoke (which compiles this file too) share about a SolidWorks they start: the record that one was
/// started by a run, and when one may be ended (DESIGN.md §7.3 and "Ending a disposable SolidWorks"). The live scripts use
/// the same record and the same rule (tools/s11-s2-acceptance.py).
/// </summary>
internal static class DisposableSolidWorks
{
    /// <summary>One file per disposable SolidWorks, named &lt;pid&gt;-&lt;start ticks, UTC&gt;.</summary>
    private const string StartedFolder = @"C:\SwAgentSpikes\started-solidworks";

    /// <summary>How long it must have been idle without a break before it is ended.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(60);

    /// <summary>How long a start is waited for, and the end of one that never became usable.</summary>
    public static readonly TimeSpan LoadWait = TimeSpan.FromMinutes(30);

    public static void MarkStarted(int pid, long startTicksUtc)
    {
        Directory.CreateDirectory(StartedFolder);
        // The records of those that have since ended go here: nothing else needs them.
        foreach (var file in Directory.GetFiles(StartedFolder))
        {
            if (!int.TryParse(Path.GetFileName(file).Split('-')[0], NumberStyles.None, CultureInfo.InvariantCulture, out int old) || !IsMarked(old))
                File.Delete(file);
        }
        File.WriteAllText(Marker(pid, startTicksUtc), string.Empty);
    }

    /// <summary>Whether the running process is one a run started and has not seen end.</summary>
    public static bool IsMarked(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return File.Exists(Marker(pid, process.StartTime.ToUniversalTime().Ticks));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static string Marker(int pid, long startTicksUtc) =>
        Path.Combine(StartedFolder, string.Create(CultureInfo.InvariantCulture, $"{pid}-{startTicksUtc}"));

    /// <summary>
    /// Whether the process's main window is there and takes input (a modal dialog disables it) and none of its windows
    /// asks anything. The other half of idle, <c>StartupProcessCompleted</c>, is the caller's to read over COM.
    /// </summary>
    public static bool WindowsIdle(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        process.Refresh();
        var window = process.MainWindowHandle;
        return window != 0 && IsWindowEnabled(window) && !Asks(process.Id);
    }

    /// <summary>A visible dialog (#32770) of the process with a button, owned or not; "Components Updating" is progress.</summary>
    private static bool Asks(int pid)
    {
        bool asking = false;
        _ = EnumWindows((window, state) =>
        {
            _ = GetWindowThreadProcessId(window, out uint owner);
            if (owner != pid || !IsWindowVisible(window) || ClassOf(window) != "#32770") return true;
            bool button = false, progress = false;
            _ = EnumChildWindows(window, (child, other) =>
            {
                if (!IsWindowVisible(child)) return true;
                if (ClassOf(child) == "Button") button = true;
                var text = new char[2048];
                if (new string(text, 0, GetWindowText(child, text, text.Length)).Contains("Components Updating", StringComparison.Ordinal)) progress = true;
                return true;
            }, 0);
            if (button && !progress) asking = true;
            return true;
        }, 0);
        return asking;
    }

    private static string ClassOf(nint window)
    {
        var name = new char[256];
        return new string(name, 0, GetClassName(window, name, name.Length));
    }

    private delegate bool Each(nint window, nint state);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(Each each, nint state);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(nint parent, Each each, nint state);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, [Out] char[] name, int size);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, [Out] char[] text, int size);
}
