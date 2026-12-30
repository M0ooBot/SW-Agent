using Microsoft.Extensions.Time.Testing;

namespace SwAgent.Bridge.Tests.Support;

/// <summary>
/// A fake clock whose timers call back on the thread pool, as the real clock's do. The plain fake runs them on whichever
/// thread moves it (or reads it), which can then hold the bridge's locks or never get back to move it again.
/// </summary>
internal sealed class PooledFakeClock(DateTimeOffset start) : FakeTimeProvider(start)
{
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        base.CreateTimer(value => ThreadPool.QueueUserWorkItem(_ => callback(value)), state, dueTime, period);
}
