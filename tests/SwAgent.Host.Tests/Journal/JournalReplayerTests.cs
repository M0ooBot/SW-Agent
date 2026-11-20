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
    private readonly FixedClock _clock = new(Start.AddHours(1));

    public JournalReplayerTests()
    {
        _host = new FakeHiddenDocHost(_events);
        _host.AddUserDocument(new FakeDoc(User) { Dirty = true });
    }

    private JournalStore Store => new(new DataRoot(_root).JournalPath(SlotId.User));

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
    public void A_local_visibility_journal_without_a_shared_record_is_replayed_before_closing_documents()
    {
        LeaveAKilledHiddenOpen();
        var identity = (Instance.Pid, Instance.Started);
        _host.SessionIdentity = identity;
        Assert.False(SwHiddenOpen.HiddenOpenLock.NeedsRepair(identity));

        Replayer().Replay(Instance);

        var firstQuit = _events.FindIndex(e => e.StartsWith("quit", StringComparison.Ordinal));
        var lastSet = _events.FindLastIndex(e => e.StartsWith("setVisible", StringComparison.Ordinal));
        Assert.True(lastSet < firstQuit, string.Join("\n", _events));
    }

    [Theory]
    [InlineData(Assembly)]
    [InlineData(Part)]
    public void Replay_never_claims_a_crash_window_newcomer_using_a_matching_visibility_record(string userOpened)
    {
        var (instance, identity) = LeaveScopedVisibilityRecord(owned: null);
        // The earlier worker died before its OpenDoc6 call. The user's own open is hidden
        // by the lingering defaults and is indistinguishable from an interrupted worker load.
        _host.AddDocument(new FakeDoc(userOpened) { Visible = false });

        var pass = Replayer().Replay(instance);

        Assert.Equal(ReplayOutcome.Incomplete, pass.Outcome);
        Assert.Contains(userOpened, pass.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(_host.Documents, doc => doc.Path == userOpened);
        Assert.DoesNotContain(_events, e => e.StartsWith("quit", StringComparison.Ordinal));
        Assert.Null(Assert.IsType<ScopedHiddenOpenEntry>(Assert.Single(Store.Load()!.EntriesFor(instance.Pid, instance.Started))).OwnedPaths);
        Assert.All(_host.Visible.Values, Assert.True);
        Assert.False(SwHiddenOpen.HiddenOpenLock.NeedsRepair(identity));
    }

    [Fact]
    public void Replay_closes_only_durably_observed_owned_documents()
    {
        var (instance, identity) = LeaveScopedVisibilityRecord(owned: [Assembly]);
        _host.AddDocument(new FakeDoc(Assembly) { Visible = false });
        _host.AddDocument(new FakeDoc(Part) { Visible = false });

        var pass = Replayer().Replay(instance);

        Assert.Equal(ReplayOutcome.Done, pass.Outcome);
        Assert.Equal([User, Part], _host.Documents.Select(d => d.Path));
        Assert.All(_host.Visible.Values, Assert.True);
        Assert.False(SwHiddenOpen.HiddenOpenLock.NeedsRepair(identity));
    }

    private (AttachedInstance Instance, (int Pid, DateTimeOffset Started) Identity) LeaveScopedVisibilityRecord(IReadOnlyList<string>? owned)
    {
        var instance = Instance with { Pid = Environment.ProcessId, Started = DateTimeOffset.UtcNow };
        var identity = (instance.Pid, instance.Started);
        _host.SessionIdentity = identity;
        var entry = new ScopedHiddenOpenEntry(JournalEntry.NewId(), _clock.Now, Assembly, [User], [Assembly, Part], owned);
        Store.Save(JournalDocument.Empty.WithEntry(instance.Pid, instance.Started, entry));
        using (var gate = SwHiddenOpen.HiddenOpenLock.Enter(identity, _ => { }, TestContext.Current.CancellationToken))
            gate.Record(_ => true, entry.Id);
        _host.Visible[1] = false;
        return (instance, identity);
    }

    [Fact]
    public void Replay_preserves_and_names_residual_documents_when_pending_ownership_is_unproven()
    {
        var pending = new ScopedHiddenOpenEntry(JournalEntry.NewId(), _clock.Now, Assembly, [User], [Assembly, Part]);
        Store.Save(JournalDocument.Empty.WithEntry(Instance.Pid, Instance.Started, pending));
        _host.AddDocument(new FakeDoc(Assembly) { Visible = false });

        var pass = Replayer().Replay(Instance);

        Assert.Equal(ReplayOutcome.Incomplete, pass.Outcome);
        Assert.Contains(Assembly, pass.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Single(Store.Load()!.EntriesFor(Instance.Pid, Instance.Started));
        Assert.DoesNotContain(_events, e => e.StartsWith("quit", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, "", false)]
    [InlineData("import-test", "", false)]
    [InlineData("unrelated-unsaved", "", true)]
    [InlineData("unexpected-save", User, true)]
    public void Interrupted_neutral_import_never_closes_or_claims_a_possible_residual(string? title, string path, bool visible)
    {
        var entry = new PendingNeutralImportEntry(JournalEntry.NewId(), _clock.Now.AddDays(-2),
            @"C:\Spikes\input.step", "import-test");
        Store.Save(JournalDocument.Empty.WithEntry(Instance.Pid, Instance.Started, entry));
        var host = new FakeHiddenDocHost(_events);
        if (title is not null)
            host.AddDocument(new FakeDoc(path, title) { Visible = visible, Dirty = true });

        var pass = new JournalReplayer<FakeDoc>(Provider(), _ => host, _log, _clock).Replay(Instance);

        Assert.Equal(title is null ? ReplayOutcome.Done : ReplayOutcome.Incomplete, pass.Outcome);
        Assert.DoesNotContain(_events, item => item.StartsWith("quit", StringComparison.Ordinal));
        var remaining = Store.Load()!.EntriesFor(Instance.Pid, Instance.Started);
        if (title is null)
        {
            Assert.Empty(remaining);
        }
        else
        {
            Assert.Contains(path.Length == 0 ? title : path, pass.Summary, StringComparison.Ordinal);
            Assert.Equal(entry, Assert.Single(remaining));
            Assert.Contains(host.Documents, document => document.Title == title && document.Dirty);
        }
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
        _host.Deps[Assembly] = [Part, @"C:\Other\before.SLDPRT", @"C:\Work\shown-since.SLDPRT", @"C:\Work\holder.SLDASM", @"C:\Work\held.SLDPRT"]; // all within the open's reach

        var pass = Replayer().Replay(Instance);

        Assert.Equal(ReplayOutcome.Done, pass.Outcome);
        Assert.Equal(
            [User, @"C:\Other\before.SLDPRT", @"C:\Work\shown-since.SLDPRT", @"C:\Work\holder.SLDASM", @"C:\Work\held.SLDPRT"],
            _host.Documents.Select(d => d.Path));
        Assert.DoesNotContain(_events, e => e.StartsWith("LOST UNSAVED WORK", StringComparison.Ordinal));
    }

    [Fact]
    public void Only_the_opens_own_documents_are_closed_and_other_strays_are_reported()
    {
        // Invisible, not open before, held by nothing, but neither the opened file nor one of its
        // dependencies: not provably the open's.
        _host.AddDocument(new FakeDoc(@"C:\Work\stray.SLDPRT") { Dirty = true });
        LeaveAKilledHiddenOpen();

        var pass = Replayer().Replay(Instance);

        Assert.Equal(ReplayOutcome.Done, pass.Outcome);
        Assert.Equal([User, @"C:\Work\stray.SLDPRT"], _host.Documents.Select(d => d.Path));
        var report = Assert.Single(pass.Report!);
        Assert.Contains(@"C:\Work\stray.SLDPRT", report, StringComparison.Ordinal);
        Assert.True(_log.Has("replay.strays"));
        Assert.Contains("dependencies fixture.SLDASM", _events);
    }

    [Fact]
    public void A_document_another_entry_accounts_for_is_not_reported_as_a_stray_even_when_it_stays_open()
    {
        // Two opens; the newer one's document will not close. It is still the older entry's
        // replay's business, never a stray of the other.
        _host.Visible[1] = _host.Visible[2] = _host.Visible[3] = false;
        _host.AddDocument(new FakeDoc(@"C:\Work\older.SLDPRT"));
        _host.AddDocument(new FakeDoc(@"C:\Work\newer.SLDPRT") { Stuck = true });
        Store.Save(JournalDocument.Empty
            .WithEntry(42, Start, new HiddenOpenEntry("older", Start, @"C:\Work\older.SLDPRT", [User]))
            .WithEntry(42, Start, new HiddenOpenEntry("newer", Start.AddSeconds(1), @"C:\Work\newer.SLDPRT", [User])));

        var pass = Replayer().Replay(Instance);

        Assert.Equal(ReplayOutcome.Incomplete, pass.Outcome);
        Assert.Empty(pass.Report!);
        Assert.False(_log.Has("replay.strays"));
    }

    [Fact]
    public void Each_entrys_dependencies_are_read_once_across_passes()
    {
        LeaveAKilledHiddenOpen();
        _host.Documents.Single(d => d.Path == Part).Stuck = true;
        var replayer = Replayer();

        replayer.Replay(Instance);
        replayer.Replay(Instance);
        _host.Documents.Single(d => d.Path == Part).Stuck = false;
        Assert.Equal(ReplayOutcome.Done, replayer.Replay(Instance).Outcome);

        Assert.Single(_events, e => e == "dependencies fixture.SLDASM");
    }

    [Fact]
    public void Dependencies_that_cannot_be_read_limit_the_close_to_the_opened_document()
    {
        LeaveAKilledHiddenOpen();
        _host.DependenciesThrow = Marshal.GetExceptionForHR(unchecked((int)0x80010001))!; // RPC_E_CALL_REJECTED

        var pass = Replayer().Replay(Instance);

        Assert.Equal([User, Part], _host.Documents.Select(d => d.Path));
        Assert.Contains(Part, Assert.Single(pass.Report!), StringComparison.Ordinal);
        Assert.True(_log.Has("replay.dependenciesUnread"));
    }

    [Fact]
    public void An_entry_older_than_a_day_is_reported_and_dropped_not_swept()
    {
        LeaveAKilledHiddenOpen();
        _clock.Now = Start.AddHours(25);

        var pass = Replayer().Replay(Instance);

        Assert.Equal(ReplayOutcome.Done, pass.Outcome);
        Assert.Equal([User, Assembly, Part], _host.Documents.Select(d => d.Path)); // nothing closed
        Assert.All(_host.Visible.Values, Assert.True); // visibility is still given back: it is the user's setting
        Assert.Equal(2, pass.Report!.Count);
        Assert.Contains("older than 24 h", pass.Report[0], StringComparison.Ordinal);
        Assert.Contains(Assembly, pass.Report[1], StringComparison.Ordinal); // what it may have left: reported with the strays
        Assert.Contains(Part, pass.Report[1], StringComparison.Ordinal);
        Assert.DoesNotContain("dependencies fixture.SLDASM", _events); // not read for an entry that is not swept
        Assert.Empty(Store.Load()?.EntriesFor(42, Start) ?? []);
        Assert.True(_log.Has("replay.tooOld"));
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

        var pass = Replayer().Replay(Instance);

        Assert.Equal(ReplayOutcome.Done, pass.Outcome);
        Assert.Empty(pass.Report!); // neither open's document is reported as the other's stray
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
        new(provider ?? Provider(), _ => _host, _log, _clock);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>
    /// What spike 1 found a hidden open killed inside it leaves: <c>DocumentVisible</c> off for every
    /// type, the document and what it pulled in loaded invisible, and both kinds of entry in the journal.
    /// </summary>
    private void LeaveAKilledHiddenOpen(IReadOnlyList<string>? openBefore = null)
    {
        _host.Visible[1] = _host.Visible[2] = _host.Visible[3] = false;
        _host.AddDocument(new FakeDoc(Assembly));
        _host.AddDocument(new FakeDoc(Part) { HeldBy = Assembly });
        _host.Deps[Assembly] = [Part];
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
