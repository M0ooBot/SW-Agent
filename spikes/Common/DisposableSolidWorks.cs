using System.Collections.Concurrent;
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
        Watched[pid] = new OtherWatch(pid, new DateTime(startTicksUtc, DateTimeKind.Utc));
    }

    // ---- SOLIDWORKS CAM's temporary icons ------------------------------------------------------
    // It writes each toolbar icon to a new swt*.tmp (a BMP or a PNG) in the user's temporary folder and leaves it there.
    // There are 65,535 such names; with all of them taken, SolidWorks never finishes starting.

    private const int TempLimit = 50_000;
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly ConcurrentDictionary<int, OtherWatch> Watched = new();

    /// <summary>Refuses a start when the names are running out: it would loop for ever while loading.</summary>
    public static void RefuseWhenTempIsFull()
    {
        string temp = Path.GetTempPath();
        int count = Directory.EnumerateFiles(temp, "swt*.tmp").Count();
        if (count > TempLimit)
            throw new InvalidOperationException($"{count} swt*.tmp files are in {temp}. SOLIDWORKS CAM writes its toolbar icons there at " +
                "every start and never deletes them; once all 65,535 names are used, every start loops for ever. Nothing is " +
                "started: the old files have to be deleted first, which is the owner's decision.");
    }

    /// <summary>
    /// To be called once a SolidWorks a run started has ended: takes back the swt*.tmp files made between its start and now,
    /// if no other SolidWorks ran meanwhile, and says what was done. Anything else is left.
    /// </summary>
    public static string Ended(int pid)
    {
        if (!Watched.TryRemove(pid, out var watch))
            return "the swt*.tmp files stay: this SolidWorks was not watched from its start";
        using (watch)
        {
            if (watch.SawAnother())
                return "the swt*.tmp files stay: another SolidWorks ran meanwhile, so whose they are is not known";
            try
            {
                var (deleted, kept) = SweepTemp(Path.GetTempPath(), watch.FromUtc, DateTime.UtcNow);
                return string.Create(CultureInfo.InvariantCulture, $"swt*.tmp files of this run: {deleted} deleted, {kept} left");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return $"the swt*.tmp files stay: {ex.Message}";
            }
        }
    }

    internal static (int Deleted, int Kept) SweepTemp(string folder, DateTime fromUtc, DateTime toUtc)
    {
        int deleted = 0, kept = 0;
        foreach (var path in Directory.GetFiles(folder, "swt*.tmp"))
        {
            var name = Path.GetFileName(path);
            if (!name.StartsWith("swt", StringComparison.OrdinalIgnoreCase) || !name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                var created = File.GetCreationTimeUtc(path);
                if (created < fromUtc || created > toUtc) continue;
                var head = new byte[8];
                int read;
                using (var stream = File.OpenRead(path))
                    read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
                bool image = (read >= 2 && head[0] == (byte)'B' && head[1] == (byte)'M') || (read == 8 && head.AsSpan().SequenceEqual(Png));
                if (!image)
                {
                    kept++;
                    continue;
                }
                File.Delete(path);
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                kept++;
            }
        }
        return (deleted, kept);
    }

    /// <summary>Whether any SolidWorks but the run's own is seen while it runs.</summary>
    private sealed class OtherWatch : IDisposable
    {
        private readonly int _pid;
        private readonly Timer _timer;
        private volatile bool _seen;

        public OtherWatch(int pid, DateTime fromUtc)
        {
            _pid = pid;
            FromUtc = fromUtc;
            _timer = new Timer(_ => Look(), null, TimeSpan.Zero, TimeSpan.FromSeconds(5));
        }

        public DateTime FromUtc { get; }

        private void Look()
        {
            foreach (var process in Process.GetProcessesByName("SLDWORKS"))
            {
                using (process)
                    if (process.Id != _pid) _seen = true;
            }
        }

        public bool SawAnother()
        {
            Look();
            return _seen;
        }

        public void Dispose() => _timer.Dispose();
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

    /// <summary>
    /// Idle without a break for the settling time: what the caller saw, and little processor time between one look and the
    /// next (a SolidWorks still loading in a loop takes a whole core).
    /// </summary>
    internal sealed class IdleClock
    {
        private const double BusyShare = 0.2;
        private DateTime? _since;
        private DateTime _looked;
        private TimeSpan _used;

        public bool Look(Process process, bool idle)
        {
            ArgumentNullException.ThrowIfNull(process);
            process.Refresh();
            var now = DateTime.UtcNow;
            var used = process.TotalProcessorTime;
            bool busy = _looked != default && used - _used > (now - _looked) * BusyShare;
            _used = used;
            _looked = now;
            _since = idle && !busy ? _since ?? now : null;
            return _since is { } since && now - since >= Settle;
        }
    }

    /// <summary>
    /// A visible dialog (#32770) of the process with a button, owned or not. SolidWorks' panels about an assembly being
    /// updated are progress, not questions: one reading "Components Updating", or "Components" or "Components Update" with a
    /// Close button.
    /// </summary>
    private static bool Asks(int pid)
    {
        bool asking = false;
        _ = EnumWindows((window, state) =>
        {
            _ = GetWindowThreadProcessId(window, out uint owner);
            if (owner != pid || !IsWindowVisible(window) || ClassOf(window) != "#32770") return true;
            bool button = false, close = false, updating = false, components = false;
            _ = EnumChildWindows(window, (child, other) =>
            {
                if (!IsWindowVisible(child)) return true;
                var buffer = new char[2048];
                var text = new string(buffer, 0, GetWindowText(child, buffer, buffer.Length));
                if (ClassOf(child) == "Button")
                {
                    button = true;
                    if (text.Replace("&", string.Empty, StringComparison.Ordinal) == "Close") close = true;
                }
                if (text.Contains("Components Updating", StringComparison.Ordinal)) updating = true;
                if (text.Split('\n').Any(line => line.Trim() is "Components" or "Components Update")) components = true;
                return true;
            }, 0);
            if (button && !updating && !(components && close)) asking = true;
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
