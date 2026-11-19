using SwAgent.Bridge.Tests.Support;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Bridge.Tests;

/// <summary>The quit event (SPEC/02 §11.3): setting it quits the bridge as tray Quit does.</summary>
public sealed class QuitEventTests
{
    private static string NewName() => Endpoints.BridgeQuitEventName(CurrentUser.Sid(), FakeWorkers.NewInstance());

    [Fact]
    public async Task Setting_the_event_quits_once()
    {
        var name = NewName();
        var log = new MemoryLog();
        var quits = 0;
        using (var quitEvent = QuitEvent.Create(name, log))
        {
            quitEvent.Listen(() => Interlocked.Increment(ref quits));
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
    public async Task The_event_exists_from_its_creation_and_a_set_before_listening_quits_at_once()
    {
        // The bridge creates it right after its mutex and listens only once its host exists (review B2 #5).
        var name = NewName();
        var quits = 0;
        using var quitEvent = QuitEvent.Create(name, new MemoryLog());
        Assert.True(EventWaitHandle.TryOpenExisting(name, out var opened));
        using (opened)
            opened!.Set();
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(0, Volatile.Read(ref quits));
        quitEvent.Listen(() => Interlocked.Increment(ref quits));
        await FakeWorkers.Until(() => Volatile.Read(ref quits) == 1, TimeSpan.FromSeconds(10), "the quit at Listen");
    }

    [Fact]
    public void After_stop_listening_a_set_does_not_quit_and_the_event_is_still_there()
    {
        var name = NewName();
        var quits = 0;
        using var quitEvent = QuitEvent.Create(name, new MemoryLog());
        quitEvent.Listen(() => quits++);
        quitEvent.StopListening();
        Assert.True(EventWaitHandle.TryOpenExisting(name, out var opened));
        using (opened)
            opened!.Set();
        Thread.Sleep(200);
        Assert.Equal(0, quits);
        quitEvent.Dispose();
        quitEvent.Dispose(); // twice is fine (the bridge's own using after its explicit stop)
    }

    [Fact]
    public void A_name_held_by_another_kind_of_object_is_a_create_failure()
    {
        // A squatter (review B2 #7): the bridge turns this into start-failed.json instead of crashing.
        var name = NewName();
        using var squatter = new Mutex(false, name);
        var failure = Record.Exception(() => QuitEvent.Create(name, new MemoryLog()).Dispose());
        Assert.NotNull(failure);
        Assert.True(QuitEvent.IsCreateFailure(failure), failure.ToString());
    }

    [Fact]
    public void Disposing_without_a_set_never_quits()
    {
        var quits = 0;
        using (var quitEvent = QuitEvent.Create(NewName(), new MemoryLog()))
            quitEvent.Listen(() => quits++);
        Assert.Equal(0, quits);
        using (QuitEvent.Create(NewName(), new MemoryLog()))
        {
            // never listened to: disposing is still fine
        }
    }
}
