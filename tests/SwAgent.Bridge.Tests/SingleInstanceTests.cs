using SwAgent.Bridge.Tests.Support;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Bridge.Tests;

/// <summary>One bridge per user and instance (SPEC/01 §5.1).</summary>
public sealed class SingleInstanceTests
{
    [Fact]
    public async Task A_second_bridge_finds_the_mutex_taken_until_the_first_lets_go()
    {
        var name = Endpoints.BridgeMutexName(CurrentUser.Sid(), FakeWorkers.NewInstance());
        // A mutex belongs to a thread (one that ends abandons it), so the first "bridge" holds it on
        // a thread of its own until told to let go.
        using var release = new ManualResetEventSlim();
        var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = new Thread(() =>
        {
            using var first = SingleInstance.TryAcquire(name);
            held.SetResult(first is not null);
            release.Wait();
        }) { IsBackground = true };
        holder.Start();
        Assert.True(await held.Task);

        Assert.Null(await OnOwnThread(() => SingleInstance.TryAcquire(name)));

        release.Set();
        holder.Join();
        Assert.True(await OnOwnThread(() =>
        {
            using var after = SingleInstance.TryAcquire(name);
            return after is not null;
        }));
    }

    [Fact]
    public void A_released_mutex_can_be_taken_again()
    {
        var name = Endpoints.BridgeMutexName(CurrentUser.Sid(), FakeWorkers.NewInstance());
        using (var first = SingleInstance.TryAcquire(name))
            Assert.NotNull(first);
        using var again = SingleInstance.TryAcquire(name);
        Assert.NotNull(again);
    }

    [Fact]
    public void Instances_have_their_own_mutex()
    {
        using var a = SingleInstance.TryAcquire(Endpoints.BridgeMutexName(CurrentUser.Sid(), FakeWorkers.NewInstance()));
        using var b = SingleInstance.TryAcquire(Endpoints.BridgeMutexName(CurrentUser.Sid(), FakeWorkers.NewInstance()));
        Assert.NotNull(a);
        Assert.NotNull(b);
    }

    private static Task<T> OnOwnThread<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => done.SetResult(work())) { IsBackground = true };
        thread.Start();
        return done.Task;
    }
}
