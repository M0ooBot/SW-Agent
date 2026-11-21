using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using static SwAgent.Spikes.Spike06.Worker.NativeMethods;

namespace SwAgent.Spikes.Spike06.Worker;

/// <summary>How a hold-off ended and what it saw; logged as <c>holdOff.ended</c>.</summary>
internal sealed record HoldOffEnd(string Mechanism, string Reason, double Seconds, bool Removed, string? RemoveError, object Stats);

/// <summary>
/// One input hold-off on its own thread with its own message loop (DESIGN.md §8.4), with every guard SPEC/00 spike 6
/// asks for: a maximum duration enforced by the thread itself (never more than <see cref="HardCapSeconds"/>), the
/// release key Ctrl+Alt+Break (<c>RegisterHotKey</c>, so it works whatever has the focus), <see cref="Release"/> from
/// any thread (the parent's command, end of stdin, Ctrl+C, process exit), and process death, which removes low-level
/// hooks and destroys windows. Nothing is logged from the hold-off thread while it holds input off (a low-level hook
/// that answers late is skipped and then removed by Windows): a thread-pool timer logs counts once a second.
/// </summary>
internal abstract class HoldOff : IDisposable
{
    public const int HardCapSeconds = 60;
    private const uint WM_RELEASE = WM_APP + 1;
    private const int HotKeyCancel = 1;
    private const int HotKeyPause = 2;

    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<HoldOffEnd> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentQueue<object> _samples = new();
    private readonly List<string> _hotKeysRefused = [];
    private readonly TimeSpan _duration;
    private readonly Stopwatch _clock = new();
    private Thread? _thread;
    private uint _threadId;
    private string? _reason;
    private int _sampleCount;
    private Timer? _ticker;
    private volatile bool _finishing;

    protected HoldOff(string mechanism, JsonLog log, int swPid, IntPtr frame, int seconds)
    {
        Mechanism = mechanism;
        Log = log;
        SwPid = swPid;
        Frame = frame;
        _duration = TimeSpan.FromSeconds(Math.Clamp(seconds, 1, HardCapSeconds));
    }

    public string Mechanism { get; }

    public TimeSpan Duration => _duration;

    /// <summary>Time left on the hold-off thread's own monotonic timer.</summary>
    public TimeSpan Remaining
    {
        get
        {
            var remaining = _duration - _clock.Elapsed;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    public Task<HoldOffEnd> Ended => _ended.Task;

    /// <summary>The release-key registrations Windows refused (another program holds the combination), read after
    /// <see cref="Start"/>. The hook mechanisms see the key themselves; the window ones then end only by time or
    /// command.</summary>
    public IReadOnlyList<string> HotKeysRefused => _hotKeysRefused;

    /// <summary>Whether Ctrl+Alt+Break (VK_CANCEL) is registered as this hold-off's hot key; read after Start.</summary>
    public bool BreakKeyRegistered { get; private set; }

    /// <summary>Whether Ctrl+Alt+Pause (VK_PAUSE) is registered as this hold-off's hot key; read after Start.</summary>
    public bool PauseKeyRegistered { get; private set; }

    /// <summary>What <see cref="Setup"/> made (handles, bounds), for the command's answer: Setup logs nothing.</summary>
    public object? Details { get; protected set; }

    protected JsonLog Log { get; }

    /// <summary>Whether this hold-off registers the Ctrl+Alt+Break / Ctrl+Alt+Pause release hot keys (the spike's first
    /// mechanisms). The product's mechanism (P6-2) has none: its way out is click SolidWorks, then Esc twice.</summary>
    protected virtual bool UsesReleaseHotKeys => true;

    protected int SwPid { get; }

    protected IntPtr Frame { get; }

    /// <summary>Starts the thread and waits until the hold-off is in place (or throws why it could not be).</summary>
    public void Start()
    {
        var thread = new Thread(ThreadMain) { IsBackground = true, Name = $"holdoff-{Mechanism}" };
        thread.Start();
        _thread = thread;
        _ready.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        _ticker = new Timer(_ => LogTick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        if (_finishing) Interlocked.Exchange(ref _ticker, null)?.Dispose(); // it ended already (released at once)
    }

    /// <summary>Waits for the owning thread to leave Windows, which frees its windows and hooks.</summary>
    public bool WaitForThreadExit(TimeSpan timeout) => _thread?.Join(timeout) ?? true;

    /// <summary>Ends the hold-off from any thread; the first reason given is the one recorded. Idempotent.</summary>
    public void Release(string reason)
    {
        Interlocked.CompareExchange(ref _reason, reason, null);
        uint id = Volatile.Read(ref _threadId);
        if (id != 0 && !_ended.Task.IsCompleted) PostThreadMessage(id, WM_RELEASE, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Releases the hold-off (if still on) and stops the once-a-second log.</summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing) return;
        Release("disposed");
        Interlocked.Exchange(ref _ticker, null)?.Dispose();
    }

    /// <summary>On the hold-off thread: put the mechanism in place; throw if it cannot be.</summary>
    protected abstract void Setup();

    /// <summary>On the hold-off thread, every 100 ms while it holds.</summary>
    protected virtual void Tick() { }

    /// <summary>On the hold-off thread: remove the mechanism; null when it is gone, else why not.</summary>
    protected abstract string? Teardown();

    /// <summary>Counts so far (read from the thread pool: use Interlocked or volatile fields).</summary>
    protected abstract object Stats();

    /// <summary>Keeps one sample decision (at most 100 per hold-off) for the once-a-second log; no I/O here.</summary>
    protected void Sample(object sample)
    {
        if (Interlocked.Increment(ref _sampleCount) <= 100) _samples.Enqueue(sample);
    }

    /// <summary>Called by a mechanism that sees it must stop (the frame went away, the release key in a hook).</summary>
    protected void ReleaseFromThread(string reason)
    {
        Interlocked.CompareExchange(ref _reason, reason, null);
        PostThreadMessage(GetCurrentThreadId(), WM_RELEASE, IntPtr.Zero, IntPtr.Zero);
    }

    protected double Elapsed => _clock.Elapsed.TotalSeconds;

    private void ThreadMain()
    {
        UIntPtr timer = UIntPtr.Zero;
        var hotKeys = new List<int>();
        try
        {
            Volatile.Write(ref _threadId, GetCurrentThreadId());
            _clock.Start();
            // The guards first, then the mechanism last: nothing is logged once a hook may be waiting on this thread.
            // Ctrl+Break arrives as VK_CANCEL; some keyboards send Pause. Either with Ctrl+Alt ends the hold-off.
            var releaseKeys = UsesReleaseHotKeys
                ? new[] { (HotKeyCancel, VK_CANCEL, "Ctrl+Alt+Break (VK_CANCEL)"), (HotKeyPause, VK_PAUSE, "Ctrl+Alt+Pause (VK_PAUSE)") }
                : [];
            foreach (var (id, vk, name) in releaseKeys)
            {
                if (RegisterHotKey(IntPtr.Zero, id, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)vk)) hotKeys.Add(id);
                else _hotKeysRefused.Add($"{name}: Win32 error {Marshal.GetLastWin32Error()}");
                if (id == HotKeyCancel) BreakKeyRegistered = hotKeys.Contains(id);
                else PauseKeyRegistered = hotKeys.Contains(id);
            }
            if (_hotKeysRefused.Count > 0) Log.Event("holdOff.hotKeyRefused", new { refused = _hotKeysRefused });
            timer = SetTimer(IntPtr.Zero, UIntPtr.Zero, 100, IntPtr.Zero);
            if (timer == UIntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "SetTimer failed: the hold-off could not bound its own duration.");
            Setup();
        }
        catch (Exception ex)
        {
            Finish(timer, hotKeys, "setupFailed");
            _ready.TrySetException(ex);
            return;
        }
        _ready.TrySetResult();

        try
        {
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.hwnd == IntPtr.Zero)
                {
                    if (msg.message == WM_RELEASE) break;
                    if (msg.message == WM_HOTKEY)
                    {
                        Interlocked.CompareExchange(ref _reason, "releaseKey", null);
                        break;
                    }
                    if (msg.message == WM_TIMER)
                    {
                        // A Release that came before the thread id was published posted nothing: honoured here.
                        if (Volatile.Read(ref _reason) is not null) break;
                        if (_clock.Elapsed >= _duration)
                        {
                            Interlocked.CompareExchange(ref _reason, "maxDuration", null);
                            break;
                        }
                        Tick();
                        continue;
                    }
                }
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref _reason, $"failed: {ex.GetType().Name}: {ex.Message}", null);
        }
        finally
        {
            Finish(timer, hotKeys, "loopEnded");
        }
    }

    private void Finish(UIntPtr timer, List<int> hotKeys, string fallbackReason)
    {
        _finishing = true;
        if (timer != UIntPtr.Zero) KillTimer(IntPtr.Zero, timer);
        foreach (int id in hotKeys) UnregisterHotKey(IntPtr.Zero, id);
        string? removeError;
        try { removeError = Teardown(); }
        catch (Exception ex) { removeError = $"{ex.GetType().Name}: {ex.Message}"; }
        Interlocked.Exchange(ref _ticker, null)?.Dispose();
        LogTick();
        var end = new HoldOffEnd(Mechanism, Volatile.Read(ref _reason) ?? fallbackReason, Math.Round(_clock.Elapsed.TotalSeconds, 2),
            removeError is null, removeError, Stats());
        Log.Event("holdOff.ended", end);
        _ended.TrySetResult(end);
    }

    private void LogTick()
    {
        var samples = new List<object>();
        while (_samples.TryDequeue(out var s)) samples.Add(s);
        Log.Event("holdOff.tick", new { mechanism = Mechanism, seconds = Math.Round(_clock.Elapsed.TotalSeconds, 1), stats = Stats(), samples });
    }
}
