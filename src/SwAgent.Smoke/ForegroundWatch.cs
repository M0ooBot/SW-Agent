using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SwAgent.Smoke;

/// <summary>A window of Smoke's SolidWorks seen holding the foreground.</summary>
/// <param name="After">How long after the launch it was first seen there.</param>
/// <param name="Title">Its caption.</param>
/// <param name="ClassName">Its window class.</param>
internal sealed record ForegroundSighting(TimeSpan After, string Title, string ClassName);

/// <summary>
/// Watches, through Win32 only (no COM), whether Smoke's own SolidWorks holds the foreground while
/// the run lasts, sampling every 250 ms. SPEC/01 §2 starts it without activation, so the user's
/// typing stays where it was; started as Smoke's own child, SolidWorks 2026 held the foreground for
/// most of each run (splash, frame, welcome screen; 2026-11-18), which is why Smoke starts it
/// through WMI. Smoke reports what it saw (which windows, from
/// when, how often); it neither answers nor closes any of them.
/// </summary>
internal sealed partial class ForegroundWatch : IDisposable
{
    private const int MaxListed = 8;
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);
    private readonly Lock _gate = new();
    private readonly int _pid;
    private readonly Stopwatch _clock;
    private readonly string _before;
    private readonly List<ForegroundSighting> _windows = [];
    private readonly Timer _timer;
    private int _samples;
    private int _held;

    /// <summary>Starts watching for <paramref name="pid"/>'s windows in the foreground.</summary>
    /// <param name="pid">The SolidWorks process.</param>
    /// <param name="sinceLaunch">Started at the launch, so sightings are timed from it.</param>
    /// <param name="before">What held the foreground just before the launch.</param>
    public ForegroundWatch(int pid, Stopwatch sinceLaunch, string before)
    {
        _pid = pid;
        _clock = sinceLaunch;
        _before = before;
        _timer = new Timer(_ => Look(), null, TimeSpan.Zero, Interval);
    }

    /// <summary>The window holding the foreground now, described with its process, for the report.</summary>
    public static string DescribeCurrent()
    {
        var window = GetForegroundWindow();
        if (window == 0)
            return "no window";
        _ = GetWindowThreadProcessId(window, out var owner);
        string name;
        try
        {
            using var process = Process.GetProcessById((int)owner);
            name = process.ProcessName;
        }
        catch (ArgumentException)
        {
            name = "an exited process";
        }
        return $"{name} (PID {owner}) \"{Text(window, GetWindowText)}\"";
    }

    /// <summary>The windows of SolidWorks seen in the foreground, one per window class, in the order first seen.</summary>
    public IReadOnlyList<ForegroundSighting> Windows
    {
        get
        {
            lock (_gate)
                return [.. _windows];
        }
    }

    /// <summary>What the watch saw, as one line for the report.</summary>
    public string Describe()
    {
        lock (_gate)
        {
            var seen = _windows.Count == 0
                ? $"SolidWorks never held it (0 of {_samples} samples)"
                : $"SolidWorks held it in {_held} of {_samples} samples, with "
                  + string.Join(", ", _windows.Take(MaxListed).Select(w => $"\"{w.Title}\" ({w.ClassName}) from {w.After.TotalSeconds:0.0} s"))
                  + (_windows.Count > MaxListed ? $" and {_windows.Count - MaxListed} more windows" : string.Empty);
            return $"before the launch the foreground was {_before}; {seen}";
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _timer.Dispose();

    private void Look()
    {
        var window = GetForegroundWindow();
        var ours = window != 0 && GetWindowThreadProcessId(window, out var owner) != 0 && owner == (uint)_pid;
        var sighting = ours ? new ForegroundSighting(_clock.Elapsed, Text(window, GetWindowText), Text(window, GetClassName)) : null;
        lock (_gate)
        {
            _samples++;
            if (sighting is null)
                return;
            _held++;
            if (!_windows.Exists(w => w.ClassName == sighting.ClassName)) // the frame's title changes with every document
                _windows.Add(sighting);
        }
    }

    private static string Text(nint window, Func<nint, char[], int, int> read)
    {
        var buffer = new char[256];
        var length = read(window, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, Math.Min(length, buffer.Length)) : string.Empty;
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint processId);

    // For another process's window this reads the caption Windows keeps, without sending it a message.
    [LibraryImport("user32.dll", EntryPoint = "GetWindowTextW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetWindowText(nint window, [Out] char[] text, int maxCount);

    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetClassName(nint window, [Out] char[] className, int maxCount);
}
