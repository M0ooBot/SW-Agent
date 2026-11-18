using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SwAgent.Spikes.Spike05;

/// <summary>
/// Holds <c>ISldWorks.DocumentVisible(false)</c> for every document type in the spike's SolidWorks, and always gives
/// the old values back: on dispose (<c>await using</c>, so also on an exception or the first Ctrl+C), and, through
/// <see cref="RestoreActiveBlocking"/>, from the second Ctrl+C and at process exit. A SolidWorks busy behind a dialog
/// (the user's File > Open box, say) can reject the call; the restore keeps trying for up to ten minutes, telling the
/// user, and when it cannot finish says so loudly (<see cref="WarnNotRestored"/>). No other spike call runs on the STA
/// while the window is open, so nothing queues ahead of the restore.
/// </summary>
internal sealed class VisibilityWindow : IAsyncDisposable
{
    private static readonly TimeSpan RetryBudget = TimeSpan.FromMinutes(10);
    private static VisibilityWindow? _active;
    private static HiddenOpenMark? _hiddenOpen;
    private static int _unrestoredPid;
    private static int _warned;

    private readonly SwSession _session;
    private readonly JsonLog _log;
    private readonly IReadOnlyDictionary<int, bool> _before;
    private readonly Lock _gate = new();
    private Task<bool>? _restore;

    private VisibilityWindow(SwSession session, JsonLog log, IReadOnlyDictionary<int, bool> before)
    {
        _session = session;
        _log = log;
        _before = before;
    }

    /// <summary>True while a window is open (hidden, or not yet given back), or a hidden open is in progress.</summary>
    public static bool IsActive => Volatile.Read(ref _active) is not null || Volatile.Read(ref _hiddenOpen) is not null;

    /// <summary>
    /// A hidden open in progress: one STA call that hides every document type, opens, and gives visibility back. While
    /// it is marked, <see cref="RestoreActiveBlocking"/> waits for it, so a second Ctrl+C during the open never ends
    /// the process with SolidWorks still opening everything hidden without saying so. The work that does the open
    /// calls <see cref="Finish"/> when it has truly ended (not when an await on it was abandoned).
    /// </summary>
    public sealed class HiddenOpenMark
    {
        private readonly TaskCompletionSource<bool> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal HiddenOpenMark(int pid) => Pid = pid;

        public int Pid { get; }

        internal Task<bool> Done => _done.Task;

        /// <summary>The open has ended; <paramref name="visibilityBack"/> says whether every type is visible again.</summary>
        public void Finish(bool visibilityBack)
        {
            if (!visibilityBack) Volatile.Write(ref _unrestoredPid, Pid);
            Interlocked.CompareExchange(ref _hiddenOpen, null, this);
            _done.TrySetResult(visibilityBack);
        }
    }

    /// <summary>Marks a hidden open in instance <paramref name="pid"/> as in progress until its
    /// <see cref="HiddenOpenMark.Finish"/>.</summary>
    public static HiddenOpenMark MarkHiddenOpen(int pid)
    {
        var mark = new HiddenOpenMark(pid);
        Volatile.Write(ref _hiddenOpen, mark);
        return mark;
    }

    /// <summary>Reads the current values, registers the window (so Ctrl+C can restore it), then hides.</summary>
    public static async Task<VisibilityWindow> Begin(SwSession session, JsonLog log, TimeSpan callTimeout)
    {
        ArgumentNullException.ThrowIfNull(session);
        var before = await session.Run(app => Snap.DocTypes.ToDictionary(t => t.Type, t =>
        {
            try { return app.GetDocumentVisible(t.Type); }
            catch (COMException) { return true; } // SolidWorks' default
        })).WaitAsync(callTimeout).ConfigureAwait(false);

        var window = new VisibilityWindow(session, log, before);
        Volatile.Write(ref _active, window);
        try
        {
            await session.Run(app =>
            {
                foreach (var (_, type) in Snap.DocTypes) app.DocumentVisible(false, type);
            }).WaitAsync(callTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Hiding failed part way: give back what was taken, and say so if even that failed (the original error kept
            // as the inner one).
            if (!await window.Restore().ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    $"Hiding new documents failed, and document visibility could not be given back in SolidWorks PID {session.Pid}.", ex);
            }
            throw;
        }
        log.Event("visibility.hidden", new { pid = session.Pid, before = Named(before) });
        return window;
    }

    /// <summary>Restores the values read at Begin; true once they are back. Idempotent; safe from any thread.</summary>
    public Task<bool> Restore()
    {
        lock (_gate) return _restore ??= RestoreCore();
    }

    /// <summary>Restores (for <c>await using</c>). The outcome cannot be returned here: a caller that goes on afterwards
    /// must check <c>await Restore()</c>, which hands back the same, cached outcome.</summary>
    public async ValueTask DisposeAsync() => await Restore().ConfigureAwait(false);

    /// <summary>For the second Ctrl+C and process exit: waits for a hidden open in progress to end, then restores an
    /// open window, all within <paramref name="limit"/>. True when visibility is back (or was never taken); false
    /// otherwise, also when a hidden open did not end in time (the caller then warns the user,
    /// <see cref="WarnNotRestored"/>).</summary>
    public static bool RestoreActiveBlocking(TimeSpan limit)
    {
        var clock = Stopwatch.StartNew();
        TimeSpan Left() => limit > clock.Elapsed ? limit - clock.Elapsed : TimeSpan.Zero;

        var open = Volatile.Read(ref _hiddenOpen);
        if (open is not null && !(open.Done.Wait(Left()) && open.Done.Result))
        {
            Volatile.Write(ref _unrestoredPid, open.Pid);
            return false;
        }

        var window = Volatile.Read(ref _active);
        if (window is null) return Volatile.Read(ref _unrestoredPid) == 0;
        try
        {
            var restore = window.Restore();
            return restore.Wait(Left()) && restore.Result;
        }
        catch (AggregateException) { return false; /* logged by RestoreWithRetry */ }
    }

    /// <summary>The loud warning, once per process, when visibility could not be given back.</summary>
    public static void WarnNotRestored()
    {
        if (Interlocked.Exchange(ref _warned, 1) == 1) return;
        int pid = Volatile.Read(ref _unrestoredPid);
        if (pid == 0) pid = Volatile.Read(ref _active)?._session.Pid ?? 0;
        Console.Error.WriteLine();
        Console.Error.WriteLine("*** WARNING ***");
        Console.Error.WriteLine(
            $"The spike could NOT give document visibility back in its SolidWorks{(pid != 0 ? $" (PID {pid})" : "")}: files opened " +
            "in it may open INVISIBLY. Save your work in that SolidWorks and close it.");
    }

    /// <summary>
    /// Sets DocumentVisible back to <paramref name="values"/> (type → visible), retrying while SolidWorks rejects the
    /// call or is busy, for up to ten minutes. True once set; false (logged, and the user warned) if it could not be.
    /// Also used by a hidden open whose own restore failed.
    /// </summary>
    public static async Task<bool> RestoreWithRetry(SwSession session, JsonLog log, IReadOnlyDictionary<int, bool> values)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(log);
        var clock = Stopwatch.StartNew();
        bool told = false;
        Exception? last = null;
        while (clock.Elapsed < RetryBudget)
        {
            try
            {
                var readBack = await session.Run(app =>
                {
                    foreach (var (type, visible) in values) app.DocumentVisible(visible, type);
                    return Snap.DocTypes.ToDictionary(t => t.Name, t => app.GetDocumentVisible(t.Type));
                }).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                log.Event("visibility.restored", new { pid = session.Pid, restoredTo = Named(values), readBack, seconds = Math.Round(clock.Elapsed.TotalSeconds, 2) });
                return true;
            }
            catch (Exception ex) when (ex is COMException or TimeoutException or InvalidComObjectException)
            {
                last = ex;
                if (session.HasExited) break;
                if (!told)
                {
                    told = true;
                    Console.Error.WriteLine("SolidWorks is busy (a dialog open?); the spike keeps trying to make new documents visible again.");
                }
                log.Event("visibility.restoreRetry", new { pid = session.Pid, error = ex.Message, seconds = Math.Round(clock.Elapsed.TotalSeconds, 1) });
                await Task.Delay(1000).ConfigureAwait(false);
            }
        }
        log.Event("visibility.restoreFailed", new { pid = session.Pid, error = last?.Message, exited = session.HasExited });
        if (session.HasExited) return true; // nothing left that could open documents hidden
        Volatile.Write(ref _unrestoredPid, session.Pid);
        WarnNotRestored();
        return false;
    }

    private async Task<bool> RestoreCore()
    {
        bool restored = await RestoreWithRetry(_session, _log, _before).ConfigureAwait(false);
        Interlocked.CompareExchange(ref _active, null, this);
        return restored;
    }

    private static Dictionary<string, bool> Named(IReadOnlyDictionary<int, bool> values) =>
        Snap.DocTypes.ToDictionary(t => t.Name, t => values.TryGetValue(t.Type, out bool v) && v);
}
