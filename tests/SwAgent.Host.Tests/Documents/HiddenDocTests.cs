using SwAgent.Host.Documents;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Documents;

/// <summary>
/// HiddenDoc's order of work with the journal (SPEC/01 §6): every DocumentVisible toggle and the open
/// are journaled before they happen and removed once undone; the document is released before it is
/// closed; what the open dragged in is swept newest first; nothing the user had open is touched.
/// </summary>
public sealed class HiddenDocTests
{
    private const string Assembly = @"C:\Work\a.SLDASM";
    private const string User = @"C:\Work\user.SLDPRT";
    private readonly List<string> _events = [];
    private readonly FakeHiddenDocHost _host;
    private readonly RecordingJournal _journal;
    private readonly TestLog _log = new();

    public HiddenDocTests()
    {
        _host = new FakeHiddenDocHost(_events);
        _journal = new RecordingJournal(_events);
        _host.AddUserDocument(new FakeDoc(User));
    }

    [Fact]
    public void Each_change_is_journaled_before_it_happens_and_removed_after_it_is_undone()
    {
        _host.Drags[Assembly] = [new FakeDoc(@"C:\Work\p.SLDPRT")];

        var result = HiddenDoc().With(Assembly, doc =>
        {
            _events.Add("work " + doc.Title);
            return 42;
        }, CancellationToken.None);

        Assert.Equal(42, result);
        Assert.Equal(
        [
            "journal.append visible 1 old=True",
            "journal.append visible 2 old=True",
            "journal.append visible 3 old=True",
            "setVisible 1 False",
            "setVisible 2 False",
            "setVisible 3 False",
            "journal.append open a.SLDASM before=[user.SLDPRT]",
            "phase opening",
            "open a.SLDASM",
            "phase running",
            "work a.SLDASM",
            "release a.SLDASM",
            @"quit C:\Work\a.SLDASM",
            @"quit C:\Work\p.SLDPRT",
            "journal.remove open a.SLDASM before=[user.SLDPRT]",
            "setVisible 1 True",
            "setVisible 2 True",
            "setVisible 3 True",
            "journal.remove visible 1 old=True",
            "journal.remove visible 2 old=True",
            "journal.remove visible 3 old=True",
        ], _events);
        AssertSessionAsFound();
    }

    [Fact]
    public void A_type_already_hidden_is_neither_journaled_nor_toggled()
    {
        _host.Visible[3] = false;
        HiddenDoc().With(Assembly, _ => 0, CancellationToken.None);

        Assert.DoesNotContain(_events, e => e.Contains("visible 3", StringComparison.Ordinal) || e.StartsWith("setVisible 3", StringComparison.Ordinal));
        Assert.Contains("journal.append visible 1 old=True", _events);
        Assert.False(_host.Visible[3]);
        Assert.Empty(_journal.Entries);
    }

    [Fact]
    public void A_journal_that_cannot_be_written_changes_nothing()
    {
        _journal.FailNextAppend = true;
        Assert.Throws<IOException>(() => HiddenDoc().With(Assembly, _ => 0, CancellationToken.None));

        Assert.Equal(["journal.append failed"], _events);
        AssertSessionAsFound();
    }

    [Fact]
    public void A_failed_open_reports_the_load_error_and_undoes_everything()
    {
        _host.OpenErrors[Assembly] = 2; // swFileNotFoundError
        var ex = Assert.Throws<DocumentOpenException>(() => HiddenDoc().With(Assembly, _ => 0, CancellationToken.None));

        Assert.Contains("file not found", ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, ex.LoadError);
        Assert.DoesNotContain(_events, e => e.StartsWith("work", StringComparison.Ordinal));
        AssertSessionAsFound();
    }

    [Fact]
    public void The_works_own_exception_passes_through_and_the_cleanup_still_runs()
    {
        _host.Drags[Assembly] = [new FakeDoc(@"C:\Work\p.SLDPRT")];
        var thrown = new FormatException("the query's own failure");

        var caught = Assert.Throws<FormatException>(() => HiddenDoc().With<int>(Assembly, _ => throw thrown, CancellationToken.None));

        Assert.Same(thrown, caught);
        Assert.True(_events.IndexOf("release a.SLDASM") < _events.IndexOf(@"quit C:\Work\a.SLDASM"));
        AssertSessionAsFound();
    }

    [Fact]
    public void What_the_open_dragged_in_is_swept_newest_first_until_nothing_more_closes()
    {
        // p1 is held by p2 (opened after it), so only a sweep from the newest end closes both in one pass.
        _host.Drags[Assembly] = [new FakeDoc(@"C:\Work\p1.SLDPRT") { HeldBy = @"C:\Work\p2.SLDPRT" }, new FakeDoc(@"C:\Work\p2.SLDPRT")];

        HiddenDoc().With(Assembly, _ => 0, CancellationToken.None);

        var quits = _events.Where(e => e.StartsWith(@"quit C:\Work\p", StringComparison.Ordinal)).ToList();
        Assert.Equal([@"quit C:\Work\p2.SLDPRT", @"quit C:\Work\p1.SLDPRT"], quits);
        AssertSessionAsFound();
    }

    [Fact]
    public void A_document_that_will_not_close_keeps_the_opens_journal_entry()
    {
        _host.Drags[Assembly] = [new FakeDoc(@"C:\Work\stuck.SLDPRT") { Stuck = true }];

        HiddenDoc().With(Assembly, _ => 0, CancellationToken.None);

        Assert.Single(_events, "collect");
        var kept = Assert.Single(_journal.Entries);
        Assert.IsType<Core.Journal.HiddenOpenEntry>(kept);
        Assert.True(_log.Has("hidden.leftOpen"));
        Assert.All(_host.Visible.Values, Assert.True); // visibility is restored all the same
    }

    [Fact]
    public void A_leaked_wrapper_is_let_go_once_and_the_sweep_goes_on()
    {
        _host.Drags[Assembly] = [new FakeDoc(@"C:\Work\leaked.SLDPRT") { LeakedWrapper = true }];

        HiddenDoc().With(Assembly, _ => 0, CancellationToken.None);

        Assert.Single(_events, "collect");
        AssertSessionAsFound();
    }

    [Fact]
    public void A_document_already_open_is_refused_and_nothing_changes()
    {
        Assert.Throws<InvalidOperationException>(() => HiddenDoc().With(User.ToUpperInvariant(), _ => 0, CancellationToken.None));
        Assert.Empty(_events);
    }

    [Fact]
    public void A_name_a_document_open_before_answers_to_is_never_used_to_close()
    {
        // The stray answers only to a title, and that title is also the user's document's title:
        // closing by it could close the user's document, so the sweep leaves the stray instead.
        _host.Drags[Assembly] = [new FakeDoc(@"C:\Other\user.SLDPRT", "user.SLDPRT") { TitleOnly = true }];

        HiddenDoc().With(Assembly, _ => 0, CancellationToken.None);

        Assert.DoesNotContain("quit user.SLDPRT", _events);
        Assert.Contains(_host.Documents, d => d.Path == User);
        Assert.Single(_journal.Entries); // the stray is on record for replay
    }

    [Fact]
    public void Cancellation_before_the_open_changes_nothing()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => HiddenDoc().With(Assembly, _ => 0, cancelled.Token));
        Assert.Empty(_events);
    }

    [Fact]
    public void Only_solidworks_documents_are_opened()
    {
        Assert.Throws<ArgumentException>(() => HiddenDoc().With(@"C:\Work\notes.txt", _ => 0, CancellationToken.None));
        Assert.Empty(_events);
    }

    private HiddenDoc<FakeDoc> HiddenDoc() =>
        new(_host, _journal, _log, TimeProvider.System, new HiddenDocOptions(opening => _events.Add(opening ? "phase opening" : "phase running")));

    private void AssertSessionAsFound()
    {
        Assert.Equal([User], _host.Documents.Select(d => d.Path));
        Assert.All(_host.Visible.Values, Assert.True);
        Assert.Empty(_journal.Entries);
    }
}
