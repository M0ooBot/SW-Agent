using SolidWorks.Interop.sldworks;

namespace SwAgent.Spikes.Spike04;

/// <summary>
/// One more route: SolidWorks' own <c>CommandOpenPreNotify</c> and <c>CommandCloseNotify</c> events, received out of
/// process on the spike's STA (it pumps messages), each logged with the state the user was asked to be in. Subscribed
/// and unsubscribed on the STA. If SolidWorks will not deliver events to this client, that is logged and the spike
/// goes on without them.
/// </summary>
internal sealed class CommandEvents : IDisposable
{
    private readonly SldWorks _app;
    private readonly DSldWorksEvents_CommandOpenPreNotifyEventHandler _open;
    private readonly DSldWorksEvents_CommandCloseNotifyEventHandler _close;
    private int _count;

    private CommandEvents(SldWorks app, JsonLog log, Func<string> state)
    {
        _app = app;
        _open = (command, userCommand) =>
        {
            Interlocked.Increment(ref _count);
            log.Event("event.commandOpenPreNotify", new { command, userCommand, state = state() });
            return 0;
        };
        _close = (command, reason) =>
        {
            Interlocked.Increment(ref _count);
            log.Event("event.commandCloseNotify", new { command, reason, state = state() });
            return 0;
        };
        _app.CommandOpenPreNotify += _open;
        _app.CommandCloseNotify += _close;
    }

    /// <summary>Events received so far.</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>On the STA: subscribes, or returns null and logs why it could not.</summary>
    public static CommandEvents? TrySubscribe(ISldWorks app, JsonLog log, Func<string> state)
    {
        ArgumentNullException.ThrowIfNull(log);
        try
        {
            var events = new CommandEvents((SldWorks)app, log, state);
            log.Event("events.subscribed");
            return events;
        }
        catch (Exception ex) when (ex is InvalidCastException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            log.Event("events.unavailable", new { error = ex.Message, type = ex.GetType().Name });
            return null;
        }
    }

    /// <summary>On the STA: unsubscribes (the connection point holds a reference to this process until then).</summary>
    public void Dispose()
    {
        _app.CommandOpenPreNotify -= _open;
        _app.CommandCloseNotify -= _close;
    }
}
