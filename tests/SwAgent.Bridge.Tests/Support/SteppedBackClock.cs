using Microsoft.Extensions.Time.Testing;

namespace SwAgent.Bridge.Tests.Support;

/// <summary>A fake clock whose wall time can be set back, as Windows sets the real one: timers and timestamps go on.</summary>
internal sealed class SteppedBackClock(DateTimeOffset start) : FakeTimeProvider(start)
{
    public TimeSpan SetBack { get; set; }

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() - SetBack;

    // The base reads the time through GetUtcNow, which would set the timestamps back too.
    public override long GetTimestamp() => base.GetUtcNow().Ticks;
}
