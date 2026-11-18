using SwAgent.Core;
using SwAgent.Host.Connection;
using SwAgent.Host.Journal;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Journal;

/// <summary>The attached instance's state is the instance's (process id and start time), not the attach's.</summary>
public sealed class InstanceStateProviderTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SwAgent.Host.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void A_reattach_to_the_same_process_keeps_its_state_and_another_process_gets_its_own()
    {
        var provider = new InstanceStateProvider(new DataRoot(_root), new TestLog(), TimeProvider.System, (_, _) => true);
        var first = provider.For(new AttachedInstance(42, Start, "34.0.0", new object()));
        first.Leftovers.Add("entry", [@"C:\Work\stuck.SLDPRT"]);

        Assert.Same(first, provider.For(new AttachedInstance(42, Start, "34.0.0", new object())));
        var other = provider.For(new AttachedInstance(42, Start.AddMinutes(5), "34.0.0", new object())); // the id reused
        Assert.NotSame(first, other);
        Assert.False(other.Leftovers.Any);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
