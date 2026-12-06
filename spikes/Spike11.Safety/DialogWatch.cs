using System.Runtime.InteropServices;
using SwAgent.Spikes;

namespace SwAgent.Spikes.Spike11;

/// <summary>A visible top-level window of the spike's SolidWorks that is not its main frame, as first seen.</summary>
public sealed record SeenWindow(int Sequence, string At, long Hwnd, string ClassName, string Title, long Owner,
    IReadOnlyList<string> Texts, string? Action);

/// <summary>
/// Watches the spike's own SolidWorks (the PID this process launched, read from the harness's owned-instance record
/// before COM is up, then pinned) for new visible top-level windows, every 100 ms, and logs each one with its texts.
/// The S0b probes use it to prove that a veto showed no modal message. It answers two boxes by itself: the
/// "journal file could not be created" warning a second SolidWorks session raises at startup, which the spike's
/// own instance shows because other SolidWorks sessions run beside it; and the SOLIDWORKS CAM add-in's error on a
/// lightweight open, which otherwise holds OpenDoc6 until someone answers it (S0d). Every other dialog is only logged, unless a
/// probe asks for it to be closed (<see cref="CloseUnexpected"/>), so a probe never hangs on a box behind an API call.
/// </summary>
public sealed class DialogWatch : IDisposable
{
    private const string CamLightweight = "SOLIDWORKS CAM data cannot be restored because loading of lightweight parts has been detected.";
    private const string Journal = "A journal file could not be created. Auto recover will not work. Another session of SOLIDWORKS may already be running on this machine.";
    private readonly JsonLog _log;
    private readonly Thread _thread;
    private readonly HashSet<long> _known = [];
    private readonly List<SeenWindow> _seen = [];
    private readonly object _gate = new();
    private readonly Dictionary<long, DateTime> _closeAt = [];
    private readonly Dictionary<long, DateTime> _pending = [];
    private volatile bool _stop;
    private int _pid;
    private long _frame;

    public DialogWatch(JsonLog log)
    {
        _log = log;
        _thread = new Thread(Loop) { IsBackground = true, Name = "spike11-dialogs" };
        _thread.Start();
    }

    /// <summary>Closes (Cancel, else WM_CLOSE) any unexpected dialog after it has been visible this long. Off when null.</summary>
    public TimeSpan? CloseUnexpected { get; set; }

    public IReadOnlyList<SeenWindow> Seen
    {
        get { lock (_gate) return [.. _seen]; }
    }

    public int Count
    {
        get { lock (_gate) return _seen.Count; }
    }

    public IReadOnlyList<SeenWindow> Since(int count)
    {
        lock (_gate) return [.. _seen.Skip(count)];
    }

    public void Pin(int pid) => _pid = pid;

    private void Loop()
    {
        while (!_stop)
        {
            try { Scan(); }
            catch (Exception ex) { _log.Event("dialogs.scanFailed", new { error = ex.Message }); }
            Thread.Sleep(100);
        }
    }

    private void Scan()
    {
        int pid = _pid;
        if (pid == 0)
        {
            var mine = OwnedInstances.Live().Where(i => i.HarnessPid == Environment.ProcessId).ToList();
            if (mine.Count != 1) return;
            pid = mine[0].Pid;
        }
        foreach (var w in Win32Windows.TopLevelOf(pid, visibleOnly: true))
        {
            if (w.ClassName != "#32770")
            {
                if (_frame == 0 && w.Owner == 0) _frame = w.Hwnd;
                if (w.Hwnd == _frame || _known.Contains(w.Hwnd)) continue;
            }
            if (_known.Contains(w.Hwnd))
            {
                MaybeClose(w);
                continue;
            }
            // Let a box finish laying out before its texts are read (2026 task dialogs fill in late).
            if (!_pending.TryGetValue(w.Hwnd, out var firstSeen))
            {
                _pending[w.Hwnd] = DateTime.UtcNow;
                continue;
            }
            if (DateTime.UtcNow - firstSeen < TimeSpan.FromMilliseconds(500)) continue;
            _pending.Remove(w.Hwnd);
            _known.Add(w.Hwnd);
            var controls = Win32Windows.ControlsOf(new IntPtr(w.Hwnd));
            var texts = controls.Where(c => c.Text.Length > 0).Select(c => $"{c.ClassName}#{c.Id}: {c.Text}").ToList();
            var names = w.ClassName == "#32770" ? UiaText.NamesUnder(w.Hwnd) ?? [] : [];
            texts.AddRange(names.Select(n => "uia: " + n));
            string? action = null;
            string flat = string.Join(" ", string.Join(" ", controls.Where(c => c.ClassName is "Static" or "SysLink").Select(c => c.Text).Concat(names))
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            var buttons = controls.Where(c => c.ClassName == "Button").ToList();
            if (w.ClassName == "#32770" && flat.Contains(Journal, StringComparison.Ordinal) && buttons.Count == 1 && buttons[0].Text == "OK")
            {
                bool posted = Native.PostMessage(new IntPtr(w.Hwnd), Native.WM_COMMAND, new IntPtr(buttons[0].Id), new IntPtr(buttons[0].Hwnd));
                action = posted ? "acknowledged the second-session journal warning" : "journal warning: PostMessage failed";
            }
            else if (w.ClassName == "#32770" && w.Title == "SOLIDWORKS CAM Error" && flat.Contains(CamLightweight, StringComparison.Ordinal) &&
                     buttons.Count == 1 && buttons[0].Text == "OK")
            {
                // The CAM add-in's box on every lightweight open (S0d): it blocks OpenDoc6 until answered.
                bool posted = Native.PostMessage(new IntPtr(w.Hwnd), Native.WM_COMMAND, new IntPtr(buttons[0].Id), new IntPtr(buttons[0].Hwnd));
                action = posted ? "acknowledged the CAM add-in's lightweight-load error" : "CAM error: PostMessage failed";
            }
            else if (w.ClassName == "#32770")
            {
                _closeAt[w.Hwnd] = DateTime.UtcNow;
            }
            SeenWindow seen;
            lock (_gate)
            {
                seen = new SeenWindow(_seen.Count + 1, JsonLog.Now(), w.Hwnd, w.ClassName, w.Title, w.Owner, texts, action);
                _seen.Add(seen);
            }
            _log.Event("dialogs.seen", seen);
        }
    }

    private void MaybeClose(WindowInfo w)
    {
        if (CloseUnexpected is not { } after || !_closeAt.TryGetValue(w.Hwnd, out var since) || DateTime.UtcNow - since < after)
            return;
        _closeAt.Remove(w.Hwnd);
        var cancel = Win32Windows.ControlsOf(new IntPtr(w.Hwnd)).FirstOrDefault(c => c.ClassName == "Button" && c.Id == 2);
        bool posted = cancel is not null
            ? Native.PostMessage(new IntPtr(w.Hwnd), Native.WM_COMMAND, new IntPtr(2), new IntPtr(cancel.Hwnd))
            : Native.PostMessage(new IntPtr(w.Hwnd), Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        _log.Event("dialogs.closedBySpike", new { w.Hwnd, w.Title, how = cancel is not null ? "Cancel" : "WM_CLOSE", posted });
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join(TimeSpan.FromSeconds(2));
    }
}

internal static class Native
{
    public const uint WM_COMMAND = 0x0111;
    public const uint WM_CLOSE = 0x0010;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
