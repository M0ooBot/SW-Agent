using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace SwAgent.Spikes;

/// <summary>
/// What the spikes and Smoke (which compiles this file too) share about a SolidWorks they start: the record that one was
/// started by a run, and when one may be ended (DESIGN.md §7.3 and "Ending a disposable SolidWorks"). The live scripts use
/// the same record and the same rule (tools/s11-s2-acceptance.py).
/// </summary>
internal static partial class DisposableSolidWorks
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

    /// <summary>The names that are CAM's: "swt" and up to four hexadecimal digits.</summary>
    [GeneratedRegex(@"^swt[0-9A-F]{1,4}\.tmp$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TempName();

    private static IEnumerable<string> TempFiles(string folder) =>
        Directory.EnumerateFiles(folder, "swt*").Where(path => TempName().IsMatch(Path.GetFileName(path)));

    /// <summary>Refuses an executable whose file version is not the asked one: the folder names do not say the year.</summary>
    public static void RefuseWrongVersion(string executable, int major)
    {
        int found = FileVersionInfo.GetVersionInfo(executable).FileMajorPart;
        if (found != major)
            throw new InvalidOperationException($"{executable} is file version {found}, not the {major} asked for. Nothing is started.");
    }

    /// <summary>Refuses a start when the names are running out: it would loop for ever while loading.</summary>
    public static void RefuseWhenTempIsFull() => RefuseWhenTempIsFull(Path.GetTempPath(), TempLimit);

    internal static void RefuseWhenTempIsFull(string temp, int limit)
    {
        int count = TempFiles(temp).Count();
        if (count > limit)
            throw new InvalidOperationException($"{count} swt*.tmp files are in {temp}. SOLIDWORKS CAM writes its toolbar icons there at " +
                "every start and never deletes them; once all 65,535 names are used, every start loops for ever. Nothing is " +
                "started: the old files have to be deleted first, which is the owner's decision.");
    }

    /// <summary>
    /// To be called once a SolidWorks a run started has ended: takes back the swt*.tmp files made between its start and now,
    /// if the run ended it (not where it ended by itself) and no other SolidWorks ran meanwhile, and says what was done.
    /// Anything else is left.
    /// </summary>
    public static string Ended(int pid, bool endedByRun)
    {
        if (!Watched.TryRemove(pid, out var watch))
            return "the swt*.tmp files stay: this SolidWorks was not watched from its start";
        using (watch)
        {
            if (!endedByRun)
                return "the swt*.tmp files stay: the run did not see its SolidWorks end";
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
        foreach (var path in TempFiles(folder).ToList())
        {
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

        /// <summary>On a timer thread, where an exception would end the program: what cannot be looked at counts as seen.</summary>
        private void Look()
        {
#pragma warning disable CA1031 // Whatever fails here, the answer is the careful one.
            try
            {
                foreach (var process in Process.GetProcessesByName("SLDWORKS"))
                {
                    using (process)
                        if (process.Id != _pid) _seen = true;
                }
            }
            catch (Exception)
            {
                _seen = true;
            }
#pragma warning restore CA1031
        }

        public bool SawAnother()
        {
            Look();
            return _seen;
        }

        public void Dispose() => _timer.Dispose();
    }

    // ---- a temporary folder of the run's own ---------------------------------------------------
    // As the live scripts do (tools/s11-s2-acceptance.py): a disposable SolidWorks does not use the user's temporary folder,
    // whose swt*.tmp names may all be taken. It gets a new empty folder, which goes once that SolidWorks has ended. The
    // user's folder is never written to or cleaned on its behalf.

    public const string TempRoot = @"C:\SwAgentBuild\temp";

    /// <summary>A new empty folder no run has had.</summary>
    public static string NewTempFolder()
    {
        var folder = Path.Combine(TempRoot, string.Create(CultureInfo.InvariantCulture,
            $"{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..6]}"));
        Directory.CreateDirectory(folder);
        if (Directory.EnumerateFileSystemEntries(folder).Any())
            throw new InvalidOperationException($"The run's temporary folder {folder} is not empty. Nothing is started.");
        return folder;
    }

    /// <summary>
    /// The environment block of a normal start of the current user, with only TEMP and TMP replaced, for CreateProcess with
    /// CREATE_UNICODE_ENVIRONMENT. Nothing of the user's environment is changed.
    /// </summary>
    public static char[] EnvironmentWithTemp(string temp)
    {
        using var user = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (!CreateEnvironmentBlock(out var block, user.Token, false))
            throw new System.ComponentModel.Win32Exception();
        try
        {
            var entries = new List<string>();
            for (var at = block; Marshal.PtrToStringUni(at) is { Length: > 0 } entry; at += (entry.Length + 1) * 2)
            {
                if (entry.StartsWith('=') || entry.StartsWith("TEMP=", StringComparison.OrdinalIgnoreCase) ||
                    entry.StartsWith("TMP=", StringComparison.OrdinalIgnoreCase))
                    continue;
                entries.Add(entry);
            }
            entries.Add("TEMP=" + temp);
            entries.Add("TMP=" + temp);
            entries.Sort(StringComparer.OrdinalIgnoreCase);
            return (string.Join('\0', entries) + "\0\0").ToCharArray();
        }
        finally { _ = DestroyEnvironmentBlock(block); }
    }

    /// <summary>
    /// Removes a run's own temporary folder, only ever one directly under <see cref="TempRoot"/>; a link inside it is removed,
    /// not followed. Only for a folder whose SolidWorks has ended. Says what was done.
    /// </summary>
    public static string RemoveTempFolder(string folder)
    {
        // The text must already be the plain full path of one folder of NewTempFolder's naming: no "..", "." or trailing
        // backslash, which would name the root or something above it.
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (!string.Equals(full, folder, StringComparison.Ordinal) ||
            !string.Equals(Path.GetDirectoryName(full), TempRoot, StringComparison.OrdinalIgnoreCase) ||
            !RunFolderName().IsMatch(Path.GetFileName(full)))
            return $"{folder} is not a run's folder under {TempRoot}: left";
        // A file of the ended SolidWorks can stay held for some seconds, by it or by a helper it started: tried again.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (new DirectoryInfo(folder).Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return $"{folder} is a link: left";
                RemoveOwn(new DirectoryInfo(folder));
                return $"{folder} removed";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 30)
                    return $"{folder} left: {ex.Message}";
                Thread.Sleep(1000);
            }
        }
    }

    [GeneratedRegex(@"^\d{8}-\d{6}-\d+-[0-9a-f]{6}$", RegexOptions.CultureInvariant)]
    private static partial Regex RunFolderName();

    private static void RemoveOwn(DirectoryInfo folder)
    {
        if (!folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            foreach (var inner in folder.GetDirectories())
                RemoveOwn(inner);
            foreach (var file in folder.GetFiles())
            {
                file.Attributes = FileAttributes.Normal;
                file.Delete();
            }
        }
        folder.Delete();
    }

    /// <summary>Stops watching a started SolidWorks without sweeping anything.</summary>
    public static void Unwatch(int pid)
    {
        if (Watched.TryRemove(pid, out var watch))
            watch.Dispose();
    }

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(out nint block, nint token, [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [DllImport("userenv.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyEnvironmentBlock(nint block);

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
    /// Idle without a break for the settling time: what the caller saw, and little processor time over the whole of it, at
    /// most a fifth of one core (12 s over 60 s; a SolidWorks still loading in a loop takes a whole core). Never judged
    /// from one look to the next, so that a look right after another says the same.
    /// </summary>
    internal sealed class IdleClock
    {
        private const double BusyShare = 0.2;
        private DateTime? _since;
        private TimeSpan _before;

        /// <summary>The processor time taken and the time passed since it has been idle, as of the last look.</summary>
        public (TimeSpan Processor, TimeSpan Over) Measured { get; private set; }

        public bool Look(Process process, bool idle)
        {
            ArgumentNullException.ThrowIfNull(process);
            process.Refresh();
            return Look(process.TotalProcessorTime, DateTime.UtcNow, idle);
        }

        internal bool Look(TimeSpan used, DateTime now, bool idle)
        {
            if (!idle)
            {
                _since = null;
                Measured = default;
                return false;
            }
            if (_since is null || used - _before > Settle * BusyShare)
            {
                _since = now;
                _before = used;
            }
            Measured = (used - _before, now - _since.Value);
            return Measured.Over >= Settle;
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
