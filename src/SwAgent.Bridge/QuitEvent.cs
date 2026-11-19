using System.IO;

namespace SwAgent.Bridge;

/// <summary>
/// The bridge's quit event, <c>Local\SwAgent.Bridge.Quit.&lt;SID&gt;[-&lt;instance&gt;]</c> (SPEC/02 §11.3): when it is set,
/// the bridge quits as tray Quit does, but writes no <c>quit-by-user.json</c>, so shims bring the next
/// bridge back (an update). The dev install and tests set it instead of asking the user to quit.
/// The bridge creates it right after taking its mutex (<see cref="Create"/>), so whoever sees the mutex finds the
/// event within moments; it starts waiting on it once the host exists (<see cref="Listen"/>). A set in between is
/// kept by the event and acted on at <see cref="Listen"/>.
/// </summary>
internal sealed class QuitEvent : IDisposable
{
    private readonly EventWaitHandle _event;
    private readonly ManualResetEvent _stop = new(false);
    private readonly IBridgeLog _log;
    private Thread? _watcher;
    private bool _disposed;

    private QuitEvent(EventWaitHandle handle, IBridgeLog log)
    {
        _event = handle;
        _log = log;
    }

    /// <summary>Creates (or opens) the event, not set.</summary>
    /// <param name="name">The event name (<see cref="Core.Ipc.Endpoints.BridgeQuitEventName"/>).</param>
    /// <param name="log">The bridge log.</param>
    /// <returns>The event; dispose it to stop waiting and close it.</returns>
    /// <exception cref="WaitHandleCannotBeOpenedException">The name is taken by another kind of object.</exception>
    /// <exception cref="UnauthorizedAccessException">An event of that name exists that this user may not open.</exception>
    /// <exception cref="IOException">Windows refused the name for another reason.</exception>
    public static QuitEvent Create(string name, IBridgeLog log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(log);
        // Auto-reset and not signalled: a set left over from an earlier bridge's quit has been consumed by it.
        var handle = new EventWaitHandle(false, EventResetMode.AutoReset, name);
        handle.Reset();
        return new QuitEvent(handle, log);
    }

    /// <summary>Whether an exception from <see cref="Create"/> is a failure to create the event (a start failure, SPEC/02 §11.6).</summary>
    /// <param name="ex">The exception.</param>
    /// <returns>True for the documented ones.</returns>
    public static bool IsCreateFailure(Exception ex) => ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or IOException;

    /// <summary>Starts waiting on the event; a set made since <see cref="Create"/> quits at once.</summary>
    /// <param name="quit">Quits the bridge; called once, on the watcher thread.</param>
    public void Listen(Action quit)
    {
        ArgumentNullException.ThrowIfNull(quit);
        if (_watcher is not null)
            throw new InvalidOperationException("The quit event is listened to already.");
        _watcher = new Thread(() =>
        {
            if (WaitHandle.WaitAny([_event, _stop]) != 0)
                return;
            _log.Event("bridge.quit", "the quit event was set");
            quit();
        })
        {
            IsBackground = true,
            Name = "SwAgent quit event",
        };
        _watcher.Start();
    }

    /// <summary>Stops waiting (the bridge is stopping); the event stays open until <see cref="Dispose"/>, so a quit sent meanwhile still finds it.</summary>
    public void StopListening()
    {
        if (_disposed)
            return;
        _stop.Set();
        _watcher?.Join(TimeSpan.FromSeconds(5));
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
            return;
        StopListening();
        _disposed = true;
        _stop.Dispose();
        _event.Dispose();
    }
}
