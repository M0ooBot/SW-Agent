using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SwAgent.Spikes.Spike05;

/// <summary>
/// Holds <c>ISldWorks.DocumentVisible(false)</c> for every document type in the spike's SolidWorks, and always gives
/// the old values back: on dispose (<c>await using</c>, so also on an exception or the first Ctrl+C), and, through
/// <see cref="RestoreActiveBlocking"/>, from the second Ctrl+C and at process exit. A SolidWorks busy behind a dialog
/// (the user's File > Open box, say) can reject the call; the restore keeps trying for up to ten minutes, telling the
/// user, and says plainly if it could not. No other spike call runs on the STA while the window is open, so nothing
/// queues ahead of the restore.
/// </summary>
internal sealed class VisibilityWindow : IAsyncDisposable
{
    private static VisibilityWindow? _active;

    private readonly SwSession _session;
    private readonly JsonLog _log;
    private readonly IReadOnlyDictionary<int, bool> _before;
    private readonly Lock _gate = new();
    private Task? _restore;

    private VisibilityWindow(SwSession session, JsonLog log, IReadOnlyDictionary<int, bool> before)
    {
        _session = session;
        _log = log;
        _before = before;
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
        catch
        {
            await window.Restore().ConfigureAwait(false);
            throw;
        }
        log.Event("visibility.hidden", new { pid = session.Pid, before = Named(before) });
        return window;
    }

    /// <summary>Restores the values read at Begin. Idempotent; safe from any thread.</summary>
    public Task Restore()
    {
        lock (_gate) return _restore ??= RestoreCore();
    }

    public async ValueTask DisposeAsync() => await Restore().ConfigureAwait(false);

    /// <summary>For the second Ctrl+C and process exit: restores an open window, waiting at most
    /// <paramref name="limit"/>.</summary>
    public static void RestoreActiveBlocking(TimeSpan limit)
    {
        var window = Volatile.Read(ref _active);
        if (window is null) return;
        try { window.Restore().Wait(limit); }
        catch (AggregateException) { /* logged by RestoreCore */ }
    }

    private async Task RestoreCore()
    {
        var clock = Stopwatch.StartNew();
        bool told = false;
        Exception? last = null;
        while (clock.Elapsed < TimeSpan.FromMinutes(10))
        {
            try
            {
                var readBack = await _session.Run(app =>
                {
                    foreach (var (type, visible) in _before) app.DocumentVisible(visible, type);
                    return Snap.DocTypes.ToDictionary(t => t.Name, t => app.GetDocumentVisible(t.Type));
                }).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                _log.Event("visibility.restored", new { pid = _session.Pid, restoredTo = Named(_before), readBack, seconds = Math.Round(clock.Elapsed.TotalSeconds, 2) });
                Interlocked.CompareExchange(ref _active, null, this);
                return;
            }
            catch (Exception ex) when (ex is COMException or TimeoutException or InvalidComObjectException)
            {
                last = ex;
                if (_session.HasExited) break;
                if (!told)
                {
                    told = true;
                    Console.Error.WriteLine("SolidWorks is busy (a dialog open?); the spike keeps trying to make new documents visible again.");
                }
                _log.Event("visibility.restoreRetry", new { pid = _session.Pid, error = ex.Message, seconds = Math.Round(clock.Elapsed.TotalSeconds, 1) });
                await Task.Delay(1000).ConfigureAwait(false);
            }
        }
        _log.Event("visibility.restoreFailed", new { pid = _session.Pid, error = last?.Message, exited = _session.HasExited });
        if (!_session.HasExited)
        {
            Console.Error.WriteLine(
                $"The spike could NOT make new documents visible again in its SolidWorks (PID {_session.Pid}): files opened in it " +
                "may stay invisible. Please save anything of yours in it and close that SolidWorks.");
        }
    }

    private static Dictionary<string, bool> Named(IReadOnlyDictionary<int, bool> values) =>
        Snap.DocTypes.ToDictionary(t => t.Name, t => values.TryGetValue(t.Type, out bool v) && v);
}
