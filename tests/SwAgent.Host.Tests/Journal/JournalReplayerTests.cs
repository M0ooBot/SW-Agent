using System.Runtime.InteropServices;
using SwAgent.Core;
using SwAgent.Core.Journal;
using SwAgent.Host.Connection;
using SwAgent.Host.Journal;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Journal;

/// <summary>
/// The journal's replay (SPEC/01 §6, DESIGN.md §7.5) against a stand-in SolidWorks that matches
/// names as loosely as SolidWorks and records any unsaved work a close throws away: what a killed
/// hidden open leaves (spike 1: the document loaded invisible, <c>DocumentVisible</c> off for every
/// type) is undone, the user's documents are never touched, and the entries leave the journal on
/// disk once undone.
/// </summary>
public sealed class JournalReplayerTests : IDisposable
{
    private const string User = @"C:\Work\user.SLDPRT";
    private const string Assembly = @"C:\Work\fixture.SLDASM";
    private const string Part = @"C:\Work\part.SLDPRT";
    private static readonly DateTimeOffset Start = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
    private static readonly AttachedInstance Instance = new(42, Start, "34.0.0", new object());
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SwAgent.Host.Tests", Guid.NewGuid().ToString("N"));
    private readonly List<string> _events = [];
    private readonly TestLog _log = new();
    private readonly FakeHiddenDocHost _host;

    public JournalReplayerTests()
    {
        _host = new FakeHiddenDocHost(_events);
        _host.AddUserDocument(new FakeDoc(User) { Dirty = true });
    }

    private JournalStore Store => new(new DataRoot(_root).JournalPath);

    [Fact]
    public void What_a_hidden_open_killed_inside_left_is_undone_and_the_journal_emptied()
    {
        LeaveAKilledHiddenOpen();

        var pass = Replayer().Replay(Instance);

        Assert.Equal(ReplayOutcome.Done, pass.Outcome);
        Assert.Equal([User], _host.Documents.Select(d => d.Path)); // the assembly and its part closed, the user's untouched
        Assert.All(_host.Visible.Values, Assert.True);
        Assert.DoesNotContain(_events, e => e.StartsWith("LOST UNSAVED WORK", StringComparison.Ordinal));
        Assert.Empty(Store.Load()?.EntriesFor(42, Start) ?? []);
        Assert.True(_log.Has("attach.visibilityRestored"));
    }

    [Fact]
    public void Visibility_comes_back_before_anything_is_closed()
    {
        LeaveAKilledHiddenOpen();

        Replayer().Replay(Instance);

        var firstQuit = _events.FindIndex(e => e.StartsWith("quit", StringComparison.Ordinal));
        var lastSet = _events.FindLastIndex(e => e.StartsWith("setVisible", StringComparison.Ordinal));
        Assert.True(lastSet < firstQuit, string.Join("\n", _events));
    }

    [Fact]
    public void Documents_the_user_has_are_never_closed()
    {
        // Open before the hidden open (by file name, even invisible now), opened by the user since
        // (visible), and a document a visible document holds: all the user's.
        _host.AddDocument(new FakeDoc(@"C:\Other\before.SLDPRT") { Dirty = true });
        _host.AddUserDocument(new FakeDoc(@"C:\Work\shown-since.SLDPRT") { Dirty = true });
        _host.AddUserDocument(new FakeDoc(@"C:\Work\holder.SLDASM"));
        _host.AddDocument(new FakeDoc(@"C:\Work\held.SLDPRT") { Dirty = true });
        _host.Holds[@"C:\Work\holder.SLDASM"] = [@"C:\Work\held.SLDPRT"];
        LeaveAKilledHiddenOpen(openBefore: [User, @"C:\Elsewhere\before.SLDPRT"]);

        var pass = Replayer().Replay(Instance);

        Assert.Equal(ReplayOutcome.Done, pass.Outcome);
        Assert.Equal(
            [User, @"C:\Other\before.SLDPRT", @"C:\Work\shown-since.SLDPRT", @"C:\Work\holder.SLDASM", @"C:\Work\held.SLDPRT"],
            _host.Documents.Select(d => d.Path));
        Assert.DoesNotContain(_events, e => e.StartsWith("LOST UNSAVED WORK", StringComparison.Ordinal));
    }

    [Fact]
    public void A_document_that_will_not_close_keeps_its_entry_and_is_the_workers_own_until_it_closes()
    {
        LeaveAKilledHiddenOpen();
        _host.Documents.Single(d => d.Path == Part).Stuck = true;
        var provider = Provider();
        var replayer = Replayer(provider);

        var first = replayer.Replay(Instance);

        Assert.Equal(ReplayOutcome.Incomplete, first.Outcome);
        Assert.Contains(Part, first.Summary, StringComparison.Ordinal);
        Assert.Single(Store.Load()!.EntriesFor(42, Start).OfType<HiddenOpenEntry>());
        Assert.Contains(Part, provider.For(Instance).Leftovers.Paths); // never taken for the user's by a later read

        _host.Documents.Single(d => d.Path == Part).Stuck = false;
        var second = replayer.Replay(Instance);

        Assert.Equal(ReplayOutcome.Done, second.Outcome);
        Assert.Empty(Store.Load()!.EntriesFor(42, Start));
        Assert.False(provider.For(Instance).Leftovers.Any);
        Assert.Equal([User], _host.Documents.Select(d => d.Path));
    }

    [Fact]
    public void Every_hidden_open_is_replayed_newest_first()
    {
        _host.Visible[1] = _host.Visible[2] = _host.Visible[3] = false;
        _host.AddDocument(new FakeDoc(@"C:\Work\older.SLDPRT"));
        _host.AddDocument(new FakeDoc(@"C:\Work\newer.SLDPRT"));
        Store.Save(JournalDocument.Empty
            .WithEntry(42, Start, new HiddenOpenEntry("older", Start, @"C:\Work\older.SLDPRT", [User]))
            .WithEntry(42, Start, new HiddenOpenEntry("newer", Start.AddSeconds(1), @"C:\Work\newer.SLDPRT", [User])));

        Assert.Equal(ReplayOutcome.Done, Replayer().Replay(Instance).Outcome);

        Assert.Equal([User], _host.Documents.Select(d => d.Path));
        Assert.Empty(Store.Load()?.EntriesFor(42, Start) ?? []);
        Assert.Equal(["replay.openClosed", "replay.openClosed"], _log.Lines.Where(l => l.StartsWith("replay.openClosed", StringComparison.Ordinal)).Select(l => l.Split(' ')[0]));
        Assert.Contains("entry newer", _log.Lines.First(l => l.StartsWith("replay.openClosed", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public void Visibility_not_given_back_is_logged_loudly_and_stays_outstanding()
    {
        SeedVisibilityLeftOff();
        _host.RestoreThrows[1] = new InvalidCastException("not a COM failure");
        var provider = Provider();

        var pass = Replayer(provider).Replay(Instance);

        Assert.Equal(ReplayOutcome.Incomplete, pass.Outcome);
        Assert.Contains("DocumentVisible still off for types 1", pass.Summary, StringComparison.Ordinal);
        Assert.Equal("left-1", provider.For(Instance).Unrestored.For(1)?.Id); // the next hidden read tries first
        Assert.Null(provider.For(Instance).Unrestored.For(2)); // the failure for type 1 did not stop type 2
        Assert.True(_log.Has("attach.visibilityNotRestored"));
        Assert.Equal(["left-1", "left-1b"], Store.Load()!.EntriesFor(42, Start).Select(e => e.Id).Order());
    }

    [Fact]
    public void A_solidworks_that_goes_away_is_not_reported_as_visibility_still_off()
    {
        SeedVisibilityLeftOff();
        _host.RestoreThrows[1] = Marshal.GetExceptionForHR(unchecked((int)0x80010108))!; // RPC_E_DISCONNECTED

        var pass = Replayer().Replay(Instance);

        Assert.Equal(ReplayOutcome.SolidWorksLost, pass.Outcome);
        Assert.True(_log.Has("attach.visibilityRestoreLost"));
        Assert.False(_log.Has("attach.visibilityNotRestored"));
    }

    [Fact]
    public void An_instance_with_nothing_in_the_journal_has_nothing_to_replay()
    {
        var replayer = Replayer();

        Assert.False(replayer.HasEntries(Instance));
        Assert.Equal(ReplayOutcome.Done, replayer.Replay(Instance).Outcome);
        Assert.Empty(_events); // nothing set, nothing closed
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private InstanceStateProvider Provider() => new(new DataRoot(_root), _log, TimeProvider.System, (_, _) => true);

    private JournalReplayer<FakeDoc> Replayer(InstanceStateProvider? provider = null) =>
        new(provider ?? Provider(), _ => _host, _log, TimeProvider.System);

    /// <summary>
    /// What spike 1 found a hidden open killed inside it leaves: <c>DocumentVisible</c> off for every
    /// type, the document and what it pulled in loaded invisible, and both kinds of entry in the journal.
    /// </summary>
    private void LeaveAKilledHiddenOpen(IReadOnlyList<string>? openBefore = null)
    {
        _host.Visible[1] = _host.Visible[2] = _host.Visible[3] = false;
        _host.AddDocument(new FakeDoc(Assembly));
        _host.AddDocument(new FakeDoc(Part) { HeldBy = Assembly });
        var journal = JournalDocument.Empty;
        foreach (var type in new[] { 1, 2, 3 })
            journal = journal.WithEntry(42, Start, new DocumentVisibleEntry("visible-" + type, Start, type, true));
        Store.Save(journal.WithEntry(42, Start, new HiddenOpenEntry("open", Start, Assembly, openBefore ?? [User])));
    }

    private void SeedVisibilityLeftOff()
    {
        _host.Visible[1] = _host.Visible[2] = false;
        Store.Save(JournalDocument.Empty
            .WithEntry(42, Start, new DocumentVisibleEntry("left-1", Start, 1, true))
            .WithEntry(42, Start, new DocumentVisibleEntry("left-1b", Start, 1, true))
            .WithEntry(42, Start, new DocumentVisibleEntry("left-2", Start, 2, true)));
    }
}
