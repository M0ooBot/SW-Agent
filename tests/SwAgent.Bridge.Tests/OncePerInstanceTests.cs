using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Bridge.Tests;

public sealed class OncePerInstanceTests
{
    [Fact]
    public void A_line_is_said_once_for_each_SolidWorks_session()
    {
        var notice = new OncePerInstance();
        var first = new InstanceRef(42, new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.Zero));
        var restarted = first with { Start = first.Start.AddHours(1) };

        Assert.True(notice.First(first));
        Assert.False(notice.First(first with { }));
        Assert.True(notice.First(restarted));
        Assert.True(notice.First(null));
        Assert.False(notice.First(null));
    }
}
