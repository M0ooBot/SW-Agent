using System.Runtime.InteropServices;
using SwAgent.Core;
using SwAgent.Core.Journal;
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

    [Fact]
    public void Visibility_an_earlier_worker_left_off_is_outstanding_from_the_start()
    {
        var store = new JournalStore(new DataRoot(_root).JournalPath);
        store.Save(JournalDocument.Empty
            .WithEntry(42, Start, new DocumentVisibleEntry("left-1", Start, 1, true))
            .WithEntry(42, Start, new DocumentVisibleEntry("left-1b", Start, 1, true))
            .WithEntry(42, Start, new HiddenOpenEntry("open", Start, @"C:\a.SLDASM", [])));
        var log = new TestLog();

        var state = new InstanceStateProvider(new DataRoot(_root), log, TimeProvider.System, (_, _) => true)
            .For(new AttachedInstance(42, Start, "34.0.0", new object()));

        Assert.Equal("left-1", state.Unrestored.For(1)?.Id);
        Assert.Null(state.Unrestored.For(2));
        Assert.True(log.Has("journal.visibilityOutstanding"));
        Assert.Equal(["left-1", "left-1b"], state.Unrestored.Remove(state.Unrestored.For(1)!).Select(e => e.Id)); // both leave the journal when set back
    }

    [Fact]
    public void Visibility_an_earlier_worker_left_off_is_given_back_at_attach()
    {
        SeedVisibilityLeftOff();
        var log = new TestLog();
        var set = new List<(bool Visible, int Type)>();

        var state = Provider(log, (visible, type) => set.Add((visible, type))).Attached(Instance());

        Assert.Equal([(true, 1), (true, 2)], set);
        Assert.False(state.Unrestored.Any);
        Assert.True(log.Has("attach.visibilityRestored"));
        var reopened = Provider(new TestLog(), (_, _) => { }).For(Instance()); // what the journal on disk holds now
        Assert.Equal(["open"], reopened.Journal.Entries.Select(e => e.Id));
    }

    [Fact]
    public void Visibility_not_given_back_at_attach_is_logged_and_stays_outstanding_for_the_next_read()
    {
        SeedVisibilityLeftOff();
        var log = new TestLog();

        var state = Provider(log, (_, type) =>
        {
            if (type == 1)
                throw new InvalidCastException("not a COM failure");
        }).Attached(Instance());

        Assert.Equal("left-1", state.Unrestored.For(1)?.Id); // still outstanding: the next hidden read tries first
        Assert.Null(state.Unrestored.For(2)); // the failure for type 1 did not stop type 2
        Assert.True(log.Has("attach.visibilityNotRestored"));
        Assert.Equal(["left-1", "left-1b", "open"], state.Journal.Entries.Select(e => e.Id).Order());
    }

    [Fact]
    public void A_solidworks_that_goes_away_at_attach_is_not_reported_as_visibility_still_off()
    {
        // Review leftover: a disconnect is not the loud "STILL OFF" warning.
        SeedVisibilityLeftOff();
        var log = new TestLog();

        var state = Provider(log, (_, _) => throw Marshal.GetExceptionForHR(unchecked((int)0x80010108))!).Attached(Instance());

        Assert.True(log.Has("attach.visibilityRestoreLost"));
        Assert.False(log.Has("attach.visibilityNotRestored"));
        Assert.True(state.Unrestored.Any); // kept on record: the journal's rules decide when it goes
    }

    [Fact]
    public void An_attach_with_nothing_outstanding_sets_nothing()
    {
        var set = 0;

        Provider(new TestLog(), (_, _) => set++).Attached(Instance());

        Assert.Equal(0, set);
    }

    private static AttachedInstance Instance() => new(42, Start, "34.0.0", new object());

    private InstanceStateProvider Provider(TestLog log, Action<bool, int> setVisible) =>
        new(new DataRoot(_root), log, TimeProvider.System, (_, _) => true, _ => setVisible);

    private void SeedVisibilityLeftOff() =>
        new JournalStore(new DataRoot(_root).JournalPath).Save(JournalDocument.Empty
            .WithEntry(42, Start, new DocumentVisibleEntry("left-1", Start, 1, true))
            .WithEntry(42, Start, new DocumentVisibleEntry("left-1b", Start, 1, true))
            .WithEntry(42, Start, new DocumentVisibleEntry("left-2", Start, 2, true))
            .WithEntry(42, Start, new HiddenOpenEntry("open", Start, @"C:\a.SLDASM", [])));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
