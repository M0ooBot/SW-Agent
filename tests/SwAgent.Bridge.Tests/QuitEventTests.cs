using SwAgent.Bridge.Tests.Support;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Bridge.Tests;

/// <summary>The quit event (SPEC/02 §11.3): setting it quits the bridge as tray Quit does.</summary>
public sealed class QuitEventTests
{
    [Fact]
    public async Task Setting_the_event_quits_once()
    {
        var name = Endpoints.BridgeQuitEventName(CurrentUser.Sid(), FakeWorkers.NewInstance());
        var log = new MemoryLog();
        var quits = 0;
        using (QuitEvent.Listen(name, () => Interlocked.Increment(ref quits), log))
        {
            Assert.True(EventWaitHandle.TryOpenExisting(name, out var opened));
            using (opened)
                opened!.Set();
            await FakeWorkers.Until(() => Volatile.Read(ref quits) == 1, TimeSpan.FromSeconds(10), "the quit");
            Assert.True(log.Has("bridge.quit"));
        }
        // Stopped listening: the event is gone with the bridge's handle.
        Assert.False(EventWaitHandle.TryOpenExisting(name, out _));
        Assert.Equal(1, quits);
    }

    [Fact]
    public void Disposing_without_a_set_never_quits()
    {
        var quits = 0;
        using (QuitEvent.Listen(Endpoints.BridgeQuitEventName(CurrentUser.Sid(), FakeWorkers.NewInstance()), () => quits++, new MemoryLog()))
        {
        }
        Assert.Equal(0, quits);
    }
}
