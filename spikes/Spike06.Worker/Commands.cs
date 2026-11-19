using System.Text.Json.Nodes;

namespace SwAgent.Spikes.Spike06.Worker;

/// <summary>
/// The worker's commands (one JSON object per line from the parent, see <see cref="ChildProtocol"/>):
/// <list type="bullet">
/// <item><c>holdOff {mechanism: window|window-unowned|hook|hook-process|product, seconds}</c>: puts the hold-off in place and
/// answers at once with what was made; <c>holdOff.ended</c> follows when it ends, whatever ends it.</item>
/// <item><c>release</c>: ends the hold-off now and answers with how it ended.</item>
/// <item><c>commandInProgress {on}</c>: attaches to the spike's SolidWorks (once) and sets
/// <c>ISldWorks.CommandInProgress</c>; answers with the value read back.</item>
/// </list>
/// One hold-off at a time.
/// </summary>
internal sealed class Commands(JsonLog log, int swPid, IntPtr frame, bool dpiAware)
{
    private HoldOff? _active;
    private Sta? _sta;
    private SwSession? _session;

    public async Task<object?> Handle(string name, JsonObject cmd)
    {
        switch (name)
        {
            case "holdOff":
            {
                if (_active is { Ended.IsCompleted: false }) throw new InvalidOperationException("A hold-off is already on.");
                string mechanism = cmd["mechanism"]?.GetValue<string>() ?? throw new ArgumentException("holdOff needs a mechanism.");
                int seconds = cmd["seconds"]?.GetValue<int>() ?? 30;
                if (!dpiAware)
                {
                    // Without per-monitor DPI awareness, coordinates are scaled: a window would not lie exactly over the
                    // frame (covering something else, or leaving part of it open), and a hook's points would not match
                    // the windows under them (holding off the wrong window). Every mechanism is refused.
                    throw new InvalidOperationException("This worker is not per-monitor DPI aware, so it refuses every hold-off mechanism.");
                }
                HoldOff hold = mechanism switch
                {
                    "window" => new BlockingWindow(log, swPid, frame, seconds, ownedByFrame: true),
                    "window-unowned" => new BlockingWindow(log, swPid, frame, seconds, ownedByFrame: false),
                    "hook" => new InputHook(log, swPid, frame, seconds, processScope: false),
                    "hook-process" => new InputHook(log, swPid, frame, seconds, processScope: true),
                    "product" => new ProductHoldOff(log, swPid, frame, seconds),
                    _ => throw new ArgumentException($"Unknown mechanism {mechanism}."),
                };
                var foregroundBefore = Win32Windows.Foreground();
                _active?.Dispose();
                try { hold.Start(); }
                catch
                {
                    hold.Dispose();
                    throw;
                }
                _active = hold;
                return new
                {
                    mechanism,
                    seconds = hold.Duration.TotalSeconds,
                    hwnd = (hold as BlockingWindow)?.Hwnd,
                    details = hold.Details,
                    hotKeysRefused = hold.HotKeysRefused,
                    // Per key: the hooks see both combinations themselves; a window hold-off has only its registered hot keys.
                    releaseKeys = new
                    {
                        ctrlAltBreak = hold is InputHook || hold.BreakKeyRegistered,
                        ctrlAltPause = hold is InputHook || hold.PauseKeyRegistered,
                    },
                    foregroundBefore,
                    foregroundAfter = Win32Windows.Foreground(),
                };
            }
            case "release":
            {
                if (_active is null) return new { active = false };
                _active.Release("command");
                return await _active.Ended.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            case "commandInProgress":
            {
                bool on = cmd["on"]?.GetValue<bool>() ?? throw new ArgumentException("commandInProgress needs on.");
                var session = await Session().ConfigureAwait(false);
                return await session.Run(app =>
                {
                    bool before = app.CommandInProgress;
                    app.CommandInProgress = on;
                    return new { before, set = on, readBack = app.CommandInProgress };
                }).WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            }
            default:
                throw new ArgumentException($"Unknown command {name}.");
        }
    }

    /// <summary>Ends any hold-off (stdin closed, Ctrl+C, the end of the program) and waits briefly for it to end.</summary>
    public async Task Shutdown(string reason)
    {
        var hold = _active;
        if (hold is not null && !hold.Ended.IsCompleted)
        {
            hold.Release(reason);
            try { await hold.Ended.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (TimeoutException) { log.Event("holdOff.shutdownTimedOut", new { reason }); }
        }
        hold?.Dispose();
        if (_session is not null) await _session.Detach().ConfigureAwait(false);
        _sta?.Dispose();
    }

    /// <summary>For Ctrl+C and process exit, from any thread: release without waiting.</summary>
    public void ReleaseNow(string reason) => _active?.Release(reason);

    private async Task<SwSession> Session()
    {
        if (_session is not null) return _session;
        _sta ??= new Sta("spike06-worker-sta", log, TimeSpan.FromSeconds(10));
        _session = await SwSession.Attach(_sta, log, swPid, TimeSpan.FromMinutes(1)).ConfigureAwait(false);
        return _session;
    }
}
