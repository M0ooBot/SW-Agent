namespace SwAgent.Bridge;

/// <summary>
/// The bridge's quit event, <c>Local\SwAgent.Bridge.Quit.&lt;SID&gt;[-&lt;instance&gt;]</c> (SPEC/02 §11.3): when it is set,
/// the bridge quits as tray Quit does, but writes no <c>quit-by-user.json</c>, so shims bring the next
/// bridge back (an update). The dev install and tests set it instead of asking the user to quit.
/// </summary>
internal sealed class QuitEvent : IDisposable
{
    private readonly EventWaitHandle _event;
    private readonly ManualResetEvent _stop = new(false);
    private readonly Thread _watcher;

    private QuitEvent(EventWaitHandle handle, Action quit, IBridgeLog log)
    {
        _event = handle;
        _watcher = new Thread(() =>
        {
            if (WaitHandle.WaitAny([_event, _stop]) != 0)
                return;
            log.Event("bridge.quit", "the quit event was set");
            quit();
        })
        {
            IsBackground = true,
            Name = "SwAgent quit event",
        };
    }

    /// <summary>Creates (or opens) the event and starts waiting on it.</summary>
    /// <param name="name">The event name (<see cref="Core.Ipc.Endpoints.BridgeQuitEventName"/>).</param>
    /// <param name="quit">Quits the bridge; called once, on the watcher thread.</param>
    /// <param name="log">The bridge log.</param>
    /// <returns>The watcher; dispose it to stop waiting.</returns>
    public static QuitEvent Listen(string name, Action quit, IBridgeLog log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(quit);
        ArgumentNullException.ThrowIfNull(log);
        // Auto-reset and not signalled: a set left over from an earlier bridge's quit has been consumed by it.
        var handle = new EventWaitHandle(false, EventResetMode.AutoReset, name);
        handle.Reset();
        var watcher = new QuitEvent(handle, quit, log);
        watcher._watcher.Start();
        return watcher;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _stop.Set();
        _watcher.Join(TimeSpan.FromSeconds(5));
        _stop.Dispose();
        _event.Dispose();
    }
}
