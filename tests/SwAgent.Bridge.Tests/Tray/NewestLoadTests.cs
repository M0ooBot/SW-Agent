using SwAgent.Bridge.Tray;
using Xunit;

namespace SwAgent.Bridge.Tests.Tray;

public sealed class NewestLoadTests
{
    [Fact]
    public async Task A_replaced_load_ends_only_once_the_newest_has_applied()
    {
        var loads = new NewestLoad();
        var shown = new List<string>();
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();
        var third = new TaskCompletionSource();

        var asked = loads.Start(newest => ApplyAfter(first.Task, "first", newest));
        _ = loads.Start(newest => ApplyAfter(second.Task, "second", newest));
        first.SetResult();
        await Task.Yield();
        Assert.False(asked.IsCompleted);
        _ = loads.Start(newest => ApplyAfter(third.Task, "third", newest));
        second.SetResult();
        await Task.Yield();
        Assert.False(asked.IsCompleted);
        third.SetResult();
        await asked.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(["third"], shown);

        async Task ApplyAfter(Task read, string value, Func<bool> newest)
        {
            await read;
            if (newest())
                shown.Add(value);
        }
    }

    [Fact]
    public async Task A_load_replaced_without_loading_ends_with_its_own_read()
    {
        var loads = new NewestLoad();
        var read = new TaskCompletionSource();
        var applied = false;

        var asked = loads.Start(async newest =>
        {
            await read.Task;
            applied = newest();
        });
        loads.Replace();
        read.SetResult();
        await asked.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.False(applied);
    }
}
