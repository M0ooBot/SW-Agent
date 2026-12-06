using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Host.Documents;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Documents;

/// <summary>
/// HiddenDoc (SPEC/01 §4, §6): every DocumentVisible toggle and the open are journaled before they
/// happen and removed once undone; a document is closed only when it is provably the call's own
/// (it appeared during the call, is invisible, and no visible document references it), by its own
/// path or title, never by a name the user's documents could answer to. The fake matches names as
/// loosely as SolidWorks does and records any unsaved work a close throws away.
/// </summary>
public sealed class HiddenDocTests
{
    private const string Assembly = @"C:\Work\a.SLDASM";
    private const string User = @"C:\Work\user.SLDPRT";
    private readonly List<string> _events = [];
    private readonly FakeHiddenDocHost _host;
    private readonly RecordingJournal _journal;
    private readonly LeftoverDocuments _leftovers = new();
    private readonly UnrestoredVisibility _unrestored = new();
    private readonly TestLog _log = new();
    private Action? _onOpening;

    public HiddenDocTests()
    {
        _host = new FakeHiddenDocHost(_events);
        _journal = new RecordingJournal(_events);
        _host.AddUserDocument(new FakeDoc(User) { Dirty = true });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Retained_hidden_dependencies_stay_owned_by_the_user(bool unexpected)
    {
        const string component = @"C:\Work\component.SLDPRT";
        _host.AddDocument(new FakeDoc(component) { Visible = false, Dirty = true });
        _host.Holds[User] = [component];
        _host.Deps[Assembly] = unexpected ? [component, @"C:\Work\unexpected.SLDPRT"] : [component];
        var approved = new HashSet<string>([component], StringComparer.OrdinalIgnoreCase);
        var hidden = HiddenDoc();
        int Open() => hidden.With(Assembly, _ => 1, CancellationToken.None, retainedDependencies: approved);
        if (unexpected)
            Assert.Throws<SwHiddenOpen.HiddenOpenBusyException>(() => Open());
        else
            Assert.Equal(1, Open());
        Assert.DoesNotContain(_host.Documents, document => document.Path == Assembly);
        Assert.Contains(_host.Documents, document => document.Path == component && !document.Visible && document.Dirty);
        Assert.DoesNotContain("quit " + component, _events);
    }

    [Fact]
    public void An_observed_read_retains_whatever_dependencies_are_already_loaded()
    {
        // SPEC/11 §6.1 item 3: a closed target whose dependencies are already loaded, hidden or visible, opens beside them and
        // leaves them as their owners left them; the plain read refuses the hidden one, as it always has.
        const string hiddenPart = @"C:\Work\component.SLDPRT";
        const string visiblePart = @"C:\Work\shown.SLDPRT";
        _host.AddDocument(new FakeDoc(hiddenPart) { Visible = false, Dirty = true });
        _host.AddDocument(new FakeDoc(visiblePart) { Visible = true });
        _host.Deps[Assembly] = [hiddenPart, visiblePart, @"C:\Work\closed.SLDPRT"];
        var hidden = HiddenDoc();
        var busy = Assert.Throws<SwHiddenOpen.HiddenOpenBusyException>(() => hidden.With(Assembly, _ => 1, CancellationToken.None));
        Assert.True(busy.LoadedInvisibly);

        Assert.Equal(1, hidden.With(Assembly, _ => 1, CancellationToken.None, retainLoadedDependencies: true));
        Assert.DoesNotContain(_host.Documents, document => document.Path == Assembly);
        Assert.Contains(_host.Documents, document => document.Path == hiddenPart && !document.Visible && document.Dirty);
        Assert.Contains(_host.Documents, document => document.Path == visiblePart && document.Visible);
        Assert.DoesNotContain("quit " + hiddenPart, _events);
        Assert.Throws<ArgumentException>(() => hidden.With(Assembly, _ => 1, CancellationToken.None,
            retainedDependencies: new HashSet<string>([hiddenPart]), retainLoadedDependencies: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_dependency_held_lightweight_refuses_the_observed_open_before_it_happens(bool target)
    {
        // SPEC/11 S0d: opening a file an open assembly holds lightweight resolves that component, and it stays resolved.
        const string part = @"C:\Work\light.SLDPRT";
        _host.Deps[Assembly] = [part];
        _host.Lightweight[target ? Assembly : part] = @"C:\Work\holder.SLDASM";
        var hidden = HiddenDoc();
        var error = Assert.Throws<LightweightComponentException>(() =>
            hidden.With(Assembly, _ => 1, CancellationToken.None, retainLoadedDependencies: true, refuseLightweightDependencies: true));
        Assert.Contains("holder.SLDASM", error.Message, StringComparison.Ordinal);
        Assert.Equal(!target, error.Message.Contains("depends on", StringComparison.Ordinal));
        Assert.DoesNotContain(_events, entry => entry.StartsWith("open ", StringComparison.Ordinal));
        Assert.DoesNotContain(_host.Documents, document => document.Path == Assembly);
        // Without the option the open goes ahead, as other hidden opens always have.
        Assert.Equal(1, hidden.With(Assembly, _ => 1, CancellationToken.None));
    }

    [Theory]
    [InlineData(32, 32, true)]
    [InlineData(0, 32, false)]
    [InlineData(32, 64, false)]
    [InlineData(32, 96, false)]
    [InlineData(32, 0, true)]
    public void Strict_open_warning_policy_preserves_cleanup_for_newly_opened_documents(int allowed, int warning, bool expectedWork)
    {
        _host.OpenWarnings[Assembly] = warning;
        var hidden = HiddenDoc();
        var called = false;
        int? recorded = null;
        int Open() => hidden.With(Assembly, _ =>
        {
            called = true;
            return 1;
        }, CancellationToken.None, allowed, observeOpenWarnings: observed => recorded = observed);
        if (expectedWork)
            Assert.Equal(1, Open());
        else
            Assert.Throws<IOException>(() => Open());
        Assert.Equal(expectedWork, called);
        Assert.Equal(expectedWork ? warning : (int?)null, recorded);
        Assert.DoesNotContain(_host.Documents, doc => doc.Path == Assembly);
        Assert.Contains(_host.Documents, doc => doc.Path == User && doc.Dirty);
    }

    [Fact]
    public void Immediate_outside_scope_documents_are_shown_after_cleanup_and_later_ones_are_reported_only()
    {
        const string immediate = @"C:\Work\immediate.SLDPRT";
        const string late = @"C:\Work\late.SLDPRT";
        _host.Drags[Assembly] = [new FakeDoc(immediate)];
        _host.Deps[Assembly] = [];
        var presentation = new FakePresentation(path =>
        {
            Assert.Equal(immediate, path);
            Assert.DoesNotContain(_host.Documents, doc => doc.Path == Assembly);
            return [new("shownForUser", path, "Shown.")];
        });
        _host.PreparePresentation = paths =>
        {
            Assert.Equal([immediate], paths);
            return presentation;
        };
        var findings = new List<JobFinding>();

        HiddenDoc(findings.Add).With(Assembly, _ =>
        {
            _host.AddDocument(new FakeDoc(late) { Visible = false });
            return 0;
        }, CancellationToken.None);

        Assert.Equal(["lateOutsideScope", "shownForUser"], findings.Select(finding => finding.Kind));
        Assert.Equal([late, immediate], findings.Select(finding => finding.Path));
        Assert.True(presentation.Disposed);
        Assert.DoesNotContain(_events, e => e == "quit " + immediate || e == "quit " + late);
    }

    [Theory]
    [InlineData("madeWritable")]
    [InlineData("leftReadOnly")]
    public void A_taken_over_document_is_relinquished_even_if_it_is_hidden_again(string kind)
    {
        var findings = new List<JobFinding>();
        _host.WritableHandoff = path =>
        {
            var record = Assert.IsType<ScopedHiddenOpenEntry>(Assert.Single(_journal.Entries));
            Assert.Empty(record.OwnedPaths!);
            _host.Documents.Single(doc => doc.Path == path).Visible = false;
            return new(kind, path, "Observed state after writable handoff.");
        };

        HiddenDoc(findings.Add).With(Assembly, document =>
        {
            document.Visible = true;
            return 0;
        }, CancellationToken.None);

        Assert.Equal(kind, Assert.Single(findings).Kind);
        Assert.Contains(_host.Documents, doc => doc.Path == Assembly);
        Assert.DoesNotContain(_events, e => e.StartsWith("quit ", StringComparison.Ordinal));
        Assert.Empty(_journal.Entries);
    }

    private sealed class FakePresentation(Func<string, IReadOnlyList<JobFinding>> show) : IHiddenOpenPresentation
    {
        public bool Disposed { get; private set; }
        public void Show(string path, Action<JobFinding> report)
        {
            foreach (var finding in show(path))
                report(finding);
        }
        public void Dispose() => Disposed = true;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Immediate_target_takeover_is_handed_off_after_durable_close_exclusion(bool visible)
    {
        var findings = new List<JobFinding>();
        _host.AfterOpen = document =>
        {
            if (visible)
                document.Visible = true;
            else
                _host.Holds[User] = [document.Path];
        };
        _host.WritableHandoff = path =>
        {
            var entry = Assert.IsType<ScopedHiddenOpenEntry>(Assert.Single(_journal.Entries));
            Assert.Empty(entry.OwnedPaths!);
            return new("madeWritable", path, "Writable.");
        };

        Assert.Throws<SwHiddenOpen.HiddenOpenBusyException>(() => HiddenDoc(findings.Add)
            .With<int>(Assembly, _ => throw new InvalidOperationException("The callback must not consume user ownership."), CancellationToken.None));

        Assert.Equal("madeWritable", Assert.Single(findings).Kind);
        Assert.DoesNotContain(_events, line => line.StartsWith("quit ", StringComparison.Ordinal));
        Assert.Empty(_journal.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Immediate_dependency_takeover_is_handed_off_without_claiming_its_close(bool visible)
    {
        var dependency = new FakeDoc(@"C:\Work\immediate-dependency.SLDPRT");
        _host.Drags[Assembly] = [dependency];
        _host.AfterOpen = _ =>
        {
            if (visible)
                dependency.Visible = true;
            else
                _host.Holds[User] = [dependency.Path];
        };
        _host.WritableHandoff = _ => throw new InvalidOperationException("An unproven dependency must not be made writable.");
        var findings = new List<JobFinding>();

        HiddenDoc(findings.Add).With(Assembly, _ =>
        {
            Assert.Equal([Assembly], Assert.IsType<ScopedHiddenOpenEntry>(Assert.Single(_journal.Entries)).OwnedPaths);
            return 42;
        }, CancellationToken.None);

        var finding = Assert.Single(findings);
        Assert.Equal("writableHandoffUnconfirmed", finding.Kind);
        Assert.Equal(dependency.Path, finding.Path);
        Assert.Contains(dependency, _host.Documents);
        Assert.DoesNotContain("quit " + dependency.Path, _events);
    }

    [Fact]
    public void A_held_immediate_outside_document_released_during_work_is_neither_shown_nor_late()
    {
        const string outside = @"C:\Work\held.SLDPRT";
        _host.Drags[Assembly] = [new FakeDoc(outside)];
        _host.Deps[Assembly] = [];
        _host.Holds[User] = [outside];
        _host.PreparePresentation = _ => new FakePresentation(_ => throw new InvalidOperationException("Formerly held window must not be shown."));
        var findings = new List<JobFinding>();

        HiddenDoc(findings.Add).With(Assembly, _ =>
        {
            _host.Holds.Remove(User);
            return 0;
        }, CancellationToken.None);

        Assert.Empty(findings);
        Assert.Contains(_host.Documents, doc => doc.Path == outside);
    }

    [Fact]
    public void A_peer_claim_created_after_capture_prevents_showing_the_document()
    {
        const string outside = @"C:\Work\claimed.SLDPRT";
        var identity = (Environment.ProcessId, DateTimeOffset.UtcNow);
        _host.SessionIdentity = identity;
        _host.Drags[Assembly] = [new FakeDoc(outside)];
        _host.Deps[Assembly] = [];
        var attempted = false;
        _host.PreparePresentation = _ => new FakePresentation(_ =>
        {
            attempted = true;
            return [];
        });
        var findings = new List<JobFinding>();
        using var peer = new SwHiddenOpen.HiddenOpenClaim();

        HiddenDoc(findings.Add).With(Assembly, _ =>
        {
            using var gate = SwHiddenOpen.HiddenOpenLock.Enter(identity, _ => { }, TestContext.Current.CancellationToken);
            peer.Acquire(gate, [outside]);
            return 0;
        }, CancellationToken.None);

        Assert.False(attempted);
        Assert.Equal("outsideScopeUncertain", Assert.Single(findings).Kind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Partial_replay_keeps_a_takeover_exclusion_when_the_retained_document_goes_hidden(bool failJournal)
    {
        const string taken = @"C:\Work\taken.SLDPRT";
        var scoped = new ScopedHiddenOpenEntry("scope", DateTimeOffset.UtcNow, Assembly, [User], [Assembly, taken], [Assembly, taken]);
        _journal.Append([scoped]);
        var userModel = new FakeDoc(taken) { Visible = true };
        _host.AddDocument(userModel);
        _host.AddDocument(new FakeDoc(Assembly) { Stuck = true });
        var scope = new HashSet<string>(scoped.OwnedPaths!, StringComparer.OrdinalIgnoreCase);
        _journal.FailReplacement = failJournal;
        if (failJournal)
            Assert.Throws<IOException>(() => HiddenDoc().Replay(scoped, scope));
        else
            Assert.Equal([Assembly], HiddenDoc().Replay(scoped, scope));

        userModel.Visible = false;
        _journal.FailReplacement = false;
        var recorded = Assert.IsType<ScopedHiddenOpenEntry>(Assert.Single(_journal.Entries));
        var afterRestart = HiddenDoc(leftovers: new LeftoverDocuments());
        Assert.Equal([Assembly], afterRestart.Replay(recorded,
            new HashSet<string>(recorded.OwnedPaths!, StringComparer.OrdinalIgnoreCase)));
        Assert.Contains(_host.Documents, doc => doc.Path == taken);
        Assert.DoesNotContain("quit " + taken, _events);
        Assert.Equal([Assembly], Assert.IsType<ScopedHiddenOpenEntry>(Assert.Single(_journal.Entries)).OwnedPaths);
    }

    [Fact]
    public void Replay_never_closes_a_reopened_path_after_confirming_the_first_load_absent()
    {
        var old = new FakeDoc(@"C:\Work\closed-first.SLDPRT");
        var later = new FakeDoc(@"C:\Work\stuck-later.SLDPRT") { Stuck = true };
        var replacement = new FakeDoc(old.Path);
        var scoped = new ScopedHiddenOpenEntry("scope", DateTimeOffset.UtcNow, Assembly, [User],
            [Assembly, old.Path, later.Path], [Assembly, old.Path, later.Path]);
        _journal.Append([scoped]);
        _host.AddDocument(new FakeDoc(Assembly));
        _host.AddDocument(later);
        _host.AddDocument(old);
        _host.OnQuit = name =>
        {
            if (name == later.Path && !_host.Documents.Contains(replacement))
                _host.AddDocument(replacement);
        };

        var left = HiddenDoc().Replay(scoped, new HashSet<string>(scoped.OwnedPaths!, StringComparer.OrdinalIgnoreCase));

        Assert.Equal([later.Path], left);
        Assert.Contains(replacement, _host.Documents);
        Assert.Single(_events, "quit " + old.Path);
        Assert.Equal([later.Path], Assert.IsType<ScopedHiddenOpenEntry>(Assert.Single(_journal.Entries)).OwnedPaths);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Partial_leftover_retry_persists_a_takeover_before_trying_another_doc(bool failJournal)
    {
        const string other = @"C:\Work\other.SLDPRT";
        var taken = new FakeDoc(@"C:\Work\taken.SLDPRT") { Stuck = true };
        var blocked = new FakeDoc(@"C:\Work\retained.SLDPRT") { Stuck = true };
        _host.Drags[Assembly] = [taken, blocked];
        Assert.Throws<HiddenDocumentsLeftOpenException>(() => HiddenDoc().With(Assembly, _ => 0, CancellationToken.None));
        var id = Assert.Single(_journal.Entries).Id;
        taken.Visible = true;
        _journal.FailReplacement = failJournal;
        if (failJournal)
            Assert.Throws<IOException>(() => HiddenDoc().With(other, _ => 0, CancellationToken.None));
        else
            HiddenDoc().With(other, _ => 0, CancellationToken.None);

        taken.Visible = false;
        taken.Stuck = false;
        _journal.FailReplacement = false;
        _events.Clear();
        HiddenDoc().With(@"C:\Work\next.SLDPRT", _ => 0, CancellationToken.None);

        Assert.Contains(_host.Documents, doc => doc.Path == taken.Path);
        Assert.DoesNotContain("quit " + taken.Path, _events);
        Assert.Equal([blocked.Path], Assert.IsType<ScopedHiddenOpenEntry>(_journal.FindHiddenOpen(id)).OwnedPaths);
    }

    [Fact]
    public void A_blocking_window_is_named_before_hidden_open_changes_the_session()
    {
        _host.HiddenOpenBusy = () => "Measure - user.SLDPRT";

        var failure = Assert.Throws<UserBusyException>(() => HiddenDoc().With(Assembly, _ => 0, CancellationToken.None));

        Assert.Contains("Measure - user.SLDPRT", failure.Message, StringComparison.Ordinal);
        Assert.Empty(_events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Reopen_timing_precedes_the_final_hold_and_busy_checks(bool releaseHold)
    {
        var timingStarted = false;
        var openJournaled = false;
        var released = new IOException("SolidWorks input was released.");
        var timing = new StageTiming(started: (_, callSite) =>
        {
            if (callSite != "reopen")
                return;
            openJournaled = _journal.Entries.OfType<ScopedHiddenOpenEntry>().Any();
            timingStarted = true;
        });
        _host.HiddenOpenBusy = () => timingStarted && !releaseHold ? "Open" : null;

        var failure = Record.Exception(() => HiddenDoc().With(Assembly, _ => 0, CancellationToken.None,
            timing: timing, beforeOpen: () =>
            {
                if (timingStarted && releaseHold)
                    throw released;
            }));

        if (releaseHold)
            Assert.Same(released, failure);
        else
            Assert.IsType<UserBusyException>(failure);
        Assert.True(openJournaled);
        Assert.DoesNotContain(_events, entry => entry.StartsWith("open ", StringComparison.Ordinal));
        Assert.Empty(_journal.Entries);
        AssertSessionAsFound();
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(0, false)]
    [InlineData(2, true)]
    public void An_empty_open_with_zero_error_only_uses_positive_dialog_evidence(int error, bool blocking)
    {
        _host.OpenErrors[Assembly] = error;
        _host.ExternalReferencePreference = 1;
        var probes = 0;
        _host.HiddenOpenBusy = () => ++probes == 3 && blocking ? "Open" : null;

        var failure = Record.Exception(() => HiddenDoc().With(Assembly, _ => 0, CancellationToken.None));

        if (error == 0 && blocking)
            Assert.IsType<UserBusyException>(failure);
        else
            Assert.Equal(error, Assert.IsType<DocumentOpenException>(failure).LoadError);
        Assert.Equal(error == 0 ? 3 : 2, probes);
        Assert.True(_log.Has("hidden.externalReferences"));
        AssertSessionAsFound();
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
            "dependencies a.SLDASM",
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
            "setVisible 1 True", // the window closes as soon as the open returns
            "setVisible 2 True",
            "setVisible 3 True",
            "journal.remove visible 1 old=True",
            "journal.remove visible 2 old=True",
            "journal.remove visible 3 old=True",
            "journal.replace open a.SLDASM before=[user.SLDPRT]",
            "work a.SLDASM",
            "release a.SLDASM",
            @"quit C:\Work\p.SLDPRT",
            "journal.replace open a.SLDASM before=[user.SLDPRT]",
            @"quit C:\Work\a.SLDASM",
            "journal.replace open a.SLDASM before=[user.SLDPRT]",
            "journal.remove open a.SLDASM before=[user.SLDPRT]",
        ], _events);
        AssertSessionAsFound();
    }

    [Fact]
    public void Another_file_with_the_same_name_open_is_refused_before_anything_changes()
    {
        // The reviewer's case: the user has C:\A\bolt.SLDPRT open with unsaved work, the agent reads
        // C:\B\bolt.SLDPRT. SolidWorks holds one document per file name, so an open would hand back
        // the user's document and a close by that name would throw their work away.
        _host.AddUserDocument(new FakeDoc(@"C:\A\bolt.SLDPRT") { Dirty = true });

        var ex = Assert.Throws<DocumentNameConflictException>(() => HiddenDoc().With(@"C:\B\bolt.SLDPRT", _ => 0, CancellationToken.None));

        Assert.Contains(@"C:\A\bolt.SLDPRT", ex.Message, StringComparison.Ordinal);
        Assert.Empty(_events); // nothing journaled, toggled, opened or closed
        Assert.Contains(_host.Documents, d => d.Path == @"C:\A\bolt.SLDPRT");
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

        Assert.Equal(["dependencies a.SLDASM", "journal.append failed"], _events);
        AssertSessionAsFound();
    }

    [Fact]
    public void A_failed_open_closes_nothing_and_undoes_everything()
    {
        _host.OpenErrors[Assembly] = 2; // swFileNotFoundError
        var ex = Assert.Throws<DocumentOpenException>(() => HiddenDoc().With(Assembly, _ => 0, CancellationToken.None));

        Assert.Contains("file not found", ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, ex.LoadError);
        Assert.DoesNotContain(_events, e => e.StartsWith("quit", StringComparison.Ordinal) || e.StartsWith("work", StringComparison.Ordinal));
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
    public void A_document_the_user_opens_during_the_read_is_left_open()
    {
        // Visible: the user's, whenever it came.
        _host.Drags[Assembly] = [];
        HiddenDoc().With(Assembly, _ =>
        {
            _host.AddUserDocument(new FakeDoc(@"C:\Work\new.SLDPRT") { Dirty = true });
            return 0;
        }, CancellationToken.None);

        Assert.DoesNotContain(_events, e => e.Contains("new.SLDPRT", StringComparison.Ordinal) && e.StartsWith("quit", StringComparison.Ordinal));
        Assert.Contains(_host.Documents, d => d.Path == @"C:\Work\new.SLDPRT");
        Assert.Empty(_journal.Entries);
    }

    [Fact]
    public void A_document_a_visible_document_holds_is_the_users_left_open_and_not_counted()
    {
        // It appeared during the call, but the user's visible document has it loaded: it belongs to
        // that document's lifecycle. Logged with both paths, not closed, not the worker's leftover.
        _host.Drags[Assembly] = [new FakeDoc(@"C:\Work\shared.SLDPRT")];
        _host.Holds[User] = [@"C:\Work\shared.SLDPRT"];

        HiddenDoc().With(Assembly, _ => 0, CancellationToken.None);

        Assert.DoesNotContain(@"quit C:\Work\shared.SLDPRT", _events);
        Assert.Contains(_host.Documents, d => d.Path == @"C:\Work\shared.SLDPRT");
        Assert.Contains(_log.Lines, l => l.StartsWith("hidden.heldByVisible", StringComparison.Ordinal)
            && l.Contains(@"C:\Work\shared.SLDPRT", StringComparison.Ordinal) && l.Contains(User, StringComparison.Ordinal));
        Assert.Empty(_journal.Entries);
        Assert.False(_leftovers.Any);
    }

    [Fact]
    public void A_reference_written_in_a_file_but_not_loaded_holds_nothing_open()
    {
        // The user's document names stray.SLDPRT, but has nothing of it loaded (suppressed, or a
        // file-level reference): the stray is the call's own and is closed.
        _host.Drags[Assembly] = [new FakeDoc(@"C:\Work\stray.SLDPRT")];
        _host.Holds[User] = [@"C:\Elsewhere\other.SLDPRT"];

        HiddenDoc().With(Assembly, _ => 0, CancellationToken.None);

        AssertSessionAsFound();
    }

    [Fact]
    public void A_document_the_user_opens_during_the_read_is_protected_from_every_close()
    {
        // The read dragged in C:\Lib\gear.SLDPRT, which answers only to its title "gear"; meanwhile
        // the user opened C:\Proj\gear.SLDASM, which answers to "gear" too. The names protected
        // are read again for every close, so "gear" is never asked for.
        _host.Drags[Assembly] = [new FakeDoc(@"C:\Lib\gear.SLDPRT", "gear") { TitleOnly = true }];

        Assert.Throws<HiddenDocumentsLeftOpenException>(() => HiddenDoc().With(Assembly, _ =>
        {
            _host.AddUserDocument(new FakeDoc(@"C:\Proj\gear.SLDASM") { Dirty = true });
            return 0;
        }, CancellationToken.None));

        Assert.DoesNotContain("quit gear", _events);
        Assert.DoesNotContain(_events, e => e.StartsWith("LOST", StringComparison.Ordinal));
        Assert.Contains(_host.Documents, d => d.Path == @"C:\Proj\gear.SLDASM");
    }

    [Fact]
    public void A_document_that_becomes_visible_while_being_closed_is_the_users_and_is_not_closed()
    {
        // The user brings x.SLDPRT up in a window just as the worker asks to close it by path: the
        // worker reads the listing again, sees it visible, and stops; no close by title follows.
        var x = new FakeDoc(@"C:\Work\x.SLDPRT") { Stuck = true };
        _host.Drags[Assembly] = [x];
        _host.OnQuit = name =>
        {
            if (name == x.Path)
                x.Visible = true;
        };

        HiddenDoc().With(Assembly, _ => 0, CancellationToken.None);

        Assert.DoesNotContain("quit x.SLDPRT", _events);
        Assert.True(_log.Has("hidden.takenByUser"));
        Assert.False(_leftovers.Any); // the user's now, not the worker's leftover
        Assert.Empty(_journal.Entries);
    }

    [Fact]
    public void A_document_being_closed_that_the_user_shows_meanwhile_keeps_its_names_protected()
    {
        // Both bolt files are the call's own and are closed in one pass, drawing first. Asked to close,
        // the drawing (title "bolt - Sheet1", name without extension "bolt") is shown by the user and
        // stays open; then the part, which answers only to its title "bolt", must not be closed by that
        // name, which the drawing, the user's now, answers to as well.
        var drawing = new FakeDoc(@"C:\Lib\bolt.SLDDRW", "bolt - Sheet1") { Stuck = true };
        _host.Drags[Assembly] = [new FakeDoc(@"C:\Lib\bolt.SLDPRT", "bolt") { TitleOnly = true }, drawing];
        _host.OnQuit = name =>
        {
            if (name == drawing.Path)
                drawing.Visible = true;
        };

        var ex = Assert.Throws<HiddenDocumentsLeftOpenException>(() => HiddenDoc().With(Assembly, _ => 0, CancellationToken.None));

        Assert.DoesNotContain("quit bolt", _events);
        Assert.Equal([@"C:\Lib\bolt.SLDPRT"], ex.LeftOpen); // the drawing is the user's, not a leftover
        Assert.Contains("would not close", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Visibility_that_could_not_be_set_back_fails_the_read_and_is_set_back_by_the_next()
    {
        _host.RestoreFailures[1] = 1;
        var findings = new List<JobFinding>();

        var ex = Assert.Throws<VisibilityNotRestoredException>(() => HiddenDoc(findings.Add).With(Assembly, _ => 0, CancellationToken.None));

        Assert.Contains("could not be set back", ex.Message, StringComparison.Ordinal);
        Assert.Equal(Assembly, Assert.Single(findings, finding => finding.Kind == "visibilityNotRestored").Path);
        Assert.False(_host.Visible[1]);
        var kept = Assert.IsType<DocumentVisibleEntry>(Assert.Single(_journal.Entries));
        Assert.Equal(1, kept.Type);

        HiddenDoc().With(@"C:\Work\b.SLDPRT", _ => 0, CancellationToken.None);

        Assert.True(_host.Visible[1]);
        AssertSessionAsFound();
        Assert.False(_unrestored.Any);
    }

    [Fact]
    public void A_visibility_restore_failure_does_not_replace_cancellation()
    {
        using var cancel = new CancellationTokenSource();
        _host.RestoreFailures[1] = 1;
        _onOpening = () =>
        {
            cancel.Cancel();
            cancel.Token.ThrowIfCancellationRequested();
        };
        var findings = new List<JobFinding>();

        Assert.Throws<OperationCanceledException>(() => HiddenDoc(findings.Add).With(Assembly, _ => 0, cancel.Token));

        Assert.Equal("visibilityNotRestored", Assert.Single(findings).Kind);
        Assert.False(_host.Visible[1]);
    }

    [Fact]
    public void A_prior_owned_leftover_has_its_own_finding_on_cleanup_retry()
    {
        var dependency = new FakeDoc(@"C:\Work\dependency") { Stuck = true };
        _host.Drags[Assembly] = [dependency];
        Assert.Throws<HiddenDocumentsLeftOpenException>(() => HiddenDoc().With(Assembly, _ => 0, CancellationToken.None));

        _host.Drags.Remove(Assembly);
        var findings = new List<JobFinding>();
        HiddenDoc(findings.Add).With(Assembly, _ => 0, CancellationToken.None);

        var finding = Assert.Single(findings);
        Assert.Equal("priorOwnedDocumentLeftOpen", finding.Kind);
        Assert.Equal(dependency.Path, finding.Path);
    }

    [Fact]
    public void A_hidden_open_waits_for_outstanding_visibility_to_be_restored()
    {
        _host.RestoreFailures[1] = 2;
        Assert.Throws<VisibilityNotRestoredException>(() => HiddenDoc().With(Assembly, _ => 0, CancellationToken.None));

        _events.Clear();
        Assert.Throws<VisibilityNotRestoredException>(() => HiddenDoc().With(@"C:\Work\b.SLDPRT", _ => 0, CancellationToken.None));
        Assert.DoesNotContain(_events, e => e.StartsWith("open ", StringComparison.Ordinal));
        Assert.False(_host.Visible[1]);

        HiddenDoc().With(@"C:\Work\b.SLDPRT", _ => 0, CancellationToken.None);
        Assert.True(_host.Visible[1]);
        AssertSessionAsFound();
    }

    [Fact]
    public void A_journal_that_fails_on_the_opens_removal_does_not_hide_the_reads_own_failure()
    {
        _journal.FailOpenEntryRemoval = true;
        var findings = new List<JobFinding>();
        Assert.Throws<FormatException>(() => HiddenDoc(findings.Add).With<int>(Assembly, _ => throw new FormatException("query"), CancellationToken.None));
        Assert.True(_log.Has("hidden.closeFailed"));
        Assert.Equal(Assembly, Assert.Single(findings, finding => finding.Kind == "hiddenCleanupUncertain").Path);

        _events.Clear();
        Assert.Throws<IOException>(() => HiddenDoc().With(@"C:\Work\b.SLDPRT", _ => 0, CancellationToken.None));
    }

    [Fact]
    public void A_leftover_a_visible_document_has_come_to_hold_is_the_users_and_protects_its_names()
    {
        // Two leftovers of an earlier read: C:\Lib\bolt.SLDASM and C:\Lib\bolt.SLDPRT, the part
        // answering only to its title "bolt". The user then opens an assembly that loads bolt.SLDASM.
        // The next read must leave bolt.SLDASM to that assembly, and must not close the part by
        // "bolt", which bolt.SLDASM, the user's now, answers to as well.
        var boltAsm = new FakeDoc(@"C:\Lib\bolt.SLDASM") { Stuck = true };
        var boltPart = new FakeDoc(@"C:\Lib\bolt.SLDPRT", "bolt") { TitleOnly = true, Stuck = true };
        _host.Drags[Assembly] = [boltAsm, boltPart];
        Assert.Throws<HiddenDocumentsLeftOpenException>(() => HiddenDoc().With(Assembly, _ => 0, CancellationToken.None));
        Assert.Equal(2, _leftovers.Paths.Count);

        _host.AddUserDocument(new FakeDoc(@"C:\Proj\top.SLDASM") { Dirty = true });
        _host.Holds[@"C:\Proj\top.SLDASM"] = [boltAsm.Path];
        _events.Clear();

        HiddenDoc().With(@"C:\Work\b.SLDPRT", _ => 0, CancellationToken.None);

        Assert.DoesNotContain("quit bolt", _events);
        Assert.DoesNotContain(@"quit C:\Lib\bolt.SLDASM", _events);
        Assert.Equal([boltPart.Path], _leftovers.Paths); // bolt.SLDASM is the assembly's now
        Assert.Contains(_log.Lines, l => l.StartsWith("hidden.heldByVisible", StringComparison.Ordinal) && l.Contains("top.SLDASM", StringComparison.Ordinal));
    }

    [Fact]
    public void Nothing_thrown_between_the_open_and_the_cleanup_skips_the_cleanup()
    {
        _host.Drags[Assembly] = [new FakeDoc(@"C:\Work\p.SLDPRT")];
        _host.RestoreThrows[1] = new InvalidCastException("not a COM failure");

        var ex = Assert.Throws<VisibilityNotRestoredException>(() => HiddenDoc().With(Assembly, _ => 0, CancellationToken.None));

        Assert.IsType<InvalidCastException>(ex.InnerException);
        Assert.Equal([User], _host.Documents.Select(d => d.Path)); // the cleanup ran: nothing left hidden
        Assert.DoesNotContain(_journal.Entries, e => e is HiddenOpenEntry);
        // Every type is back or outstanding: the failure for one did not stop the others.
        Assert.True(_host.Visible[2]);
        Assert.True(_host.Visible[3]);
        Assert.False(_host.Visible[1]);
        Assert.Equal(1, _unrestored.For(1)?.Type);
        Assert.Equal([1], _journal.Entries.OfType<DocumentVisibleEntry>().Select(e => e.Type));
    }

    [Fact]
    public void Visibility_left_off_by_any_failure_is_set_back_by_the_next_reads()
    {
        _host.RestoreThrows[1] = new InvalidCastException("not a COM failure");
        _host.RestoreThrows[2] = new InvalidCastException("not a COM failure");
        Assert.Throws<VisibilityNotRestoredException>(() => HiddenDoc().With(Assembly, _ => 0, CancellationToken.None));
        Assert.NotNull(_unrestored.For(1));
        Assert.NotNull(_unrestored.For(2));

        // The next read sets back first what it can; type 1 failing again does not stop type 2.
        _host.RestoreThrows.Remove(2);
        Assert.Throws<VisibilityNotRestoredException>(() => HiddenDoc().With(@"C:\Work\b.SLDPRT", _ => 0, CancellationToken.None));
        Assert.True(_host.Visible[2]);
        Assert.Null(_unrestored.For(2));
        Assert.Equal([1], _journal.Entries.OfType<DocumentVisibleEntry>().Select(e => e.Type).Distinct());

        _host.RestoreThrows.Clear();
        HiddenDoc().With(@"C:\Work\c.SLDPRT", _ => 0, CancellationToken.None);

        Assert.False(_unrestored.Any);
        AssertSessionAsFound();
    }

    [Fact]
    public void Visible_holders_are_checked_before_each_close()
    {
        _host.AddUserDocument(new FakeDoc(@"C:\Work\user.SLDASM"));
        _host.Drags[Assembly] = [.. Enumerable.Range(0, 50).Select(i => new FakeDoc($@"C:\Work\p{i}.SLDPRT"))];

        HiddenDoc().With(Assembly, _ => 0, CancellationToken.None);

        Assert.Equal([User, @"C:\Work\user.SLDASM"], _host.Documents.Select(d => d.Path));
        Assert.True(_host.HolderReads >= 51);
    }

    [Fact]
    public void Visible_holders_are_checked_for_leftover_cleanup()
    {
        _host.Drags[Assembly] = [.. Enumerable.Range(0, 20).Select(i => new FakeDoc($@"C:\Work\stuck{i}.SLDPRT") { Stuck = true })];
        Assert.Throws<HiddenDocumentsLeftOpenException>(() => HiddenDoc().With(Assembly, _ => 0, CancellationToken.None));
        Assert.Equal(20, _leftovers.Paths.Count);
        var before = _host.HolderReads;

        HiddenDoc().With(@"C:\Work\b.SLDPRT", _ => 0, CancellationToken.None);

        Assert.True(_host.HolderReads - before >= 20);
    }

    [Fact]
    public void What_visible_documents_hold_is_read_again_when_the_visible_documents_change()
    {
        // Mid-sweep the user opens an assembly that loads one of the call's parts: the next close
        // sees another set of visible documents, reads the holders again, and leaves that part alone.
        _host.Drags[Assembly] = [new FakeDoc(@"C:\Work\p1.SLDPRT"), new FakeDoc(@"C:\Work\p2.SLDPRT")];
        var opened = false;
        _host.OnQuit = _ =>
        {
            if (opened)
                return;
            opened = true;
            _host.Holds[@"C:\Work\theirs.SLDASM"] = [@"C:\Work\p1.SLDPRT"];
            _host.AddUserDocument(new FakeDoc(@"C:\Work\theirs.SLDASM"));
        };

        HiddenDoc().With(Assembly, _ => 0, CancellationToken.None);

        Assert.Contains(_host.Documents, d => d.Path == @"C:\Work\p1.SLDPRT");
        Assert.True(_log.Has("hidden.heldByVisible"));
        Assert.True(_host.HolderReads >= 3);
        Assert.DoesNotContain(_events, e => e.StartsWith("LOST", StringComparison.Ordinal));
    }

    [Fact]
    public void A_journal_store_refusing_access_does_not_fail_a_read_whose_visibility_is_back()
    {
        _journal.VisibleEntryRemovalThrows = new UnauthorizedAccessException("access denied (test)");

        Assert.Equal(7, HiddenDoc().With(Assembly, _ => 7, CancellationToken.None));

        Assert.All(_host.Visible.Values, Assert.True);
        Assert.True(_log.Has("hidden.journalRemoveFailed"));
        Assert.Equal([User], _host.Documents.Select(d => d.Path));
    }

    [Fact]
    public void Visibility_is_back_while_the_work_runs()
    {
        HiddenDoc().With(Assembly, _ =>
        {
            Assert.All(_host.Visible.Values, Assert.True);
            Assert.DoesNotContain(_journal.Entries, e => e is DocumentVisibleEntry);
            return 0;
        }, CancellationToken.None);
        AssertSessionAsFound();
    }

    [Fact]
    public void Leftovers_are_recorded_also_when_the_work_failed()
    {
        _host.Drags[Assembly] = [new FakeDoc(@"C:\Work\stuck.SLDPRT") { Stuck = true }];

        Assert.Throws<FormatException>(() => HiddenDoc().With<int>(Assembly, _ => throw new FormatException("query"), CancellationToken.None));

        Assert.Equal([@"C:\Work\stuck.SLDPRT"], _leftovers.Paths);
        Assert.IsType<ScopedHiddenOpenEntry>(Assert.Single(_journal.Entries));
    }

    [Fact]
    public void A_sweep_that_fails_still_records_what_is_left()
    {
        _host.Drags[Assembly] = [new FakeDoc(@"C:\Work\broken.SLDPRT") { CloseThrows = true }];

        Assert.Throws<System.Runtime.InteropServices.COMException>(() => HiddenDoc().With(Assembly, _ => 0, CancellationToken.None));

        Assert.Contains(@"C:\Work\broken.SLDPRT", _leftovers.Paths);
        Assert.IsType<ScopedHiddenOpenEntry>(Assert.Single(_journal.Entries));
        Assert.All(_host.Visible.Values, Assert.True);
    }

    [Fact]
    public void A_document_the_open_hands_back_already_open_is_never_closed()
    {
        // A race: the user opens the very file between the check and the open, spelled otherwise, so
        // SolidWorks hands back their document under a path that is not the one asked for. Opened
        // while the visibility defaults are off, it is invisible like a document of the call's own.
        _onOpening = () =>
        {
            var users = new FakeDoc(@"C:\Work\..\Work\A.sldasm") { Dirty = true };
            _host.AddUserDocument(users);
            users.Visible = false;
        };

        Assert.Throws<SwHiddenOpen.HiddenOpenBusyException>(() => HiddenDoc().With<int>(Assembly,
            _ => throw new InvalidOperationException("Unowned document reached the callback."), CancellationToken.None));

        Assert.DoesNotContain(_events, e => e.StartsWith("quit", StringComparison.Ordinal));
        Assert.DoesNotContain(_events, e => e.StartsWith("LOST", StringComparison.Ordinal));
        Assert.False(_log.Has("hidden.leftOpen"));
    }

    [Fact]
    public void No_close_uses_a_name_a_users_document_answers_to()
    {
        // The user has bolt.SLDDRW open (title "bolt - Sheet1", name without extension "bolt"). The
        // worker's own stray answers only to its title "bolt": closing by it could reach the drawing.
        _host.AddUserDocument(new FakeDoc(@"C:\Work\bolt.SLDDRW", "bolt - Sheet1") { Dirty = true });
        _host.Drags[Assembly] = [new FakeDoc(@"C:\Other\bolt.SLDPRT", "bolt") { Stuck = true }];

        Assert.Throws<HiddenDocumentsLeftOpenException>(() => HiddenDoc().With(Assembly, _ => 0, CancellationToken.None));

        Assert.DoesNotContain("quit bolt", _events);
        Assert.Contains(@"quit C:\Other\bolt.SLDPRT", _events); // by its own path only
        Assert.DoesNotContain(_events, e => e.StartsWith("LOST", StringComparison.Ordinal));
    }

    [Fact]
    public void Leftovers_fail_the_read_stay_on_record_and_are_closed_by_the_next_read()
    {
        var stuck = new FakeDoc(@"C:\Work\stuck.SLDPRT") { Stuck = true };
        _host.Drags[Assembly] = [stuck];

        var ex = Assert.Throws<HiddenDocumentsLeftOpenException>(() => HiddenDoc().With(Assembly, _ => 0, CancellationToken.None));

        Assert.Equal([@"C:\Work\stuck.SLDPRT"], ex.LeftOpen);
        Assert.Single(_events, "collect");
        var kept = Assert.IsType<ScopedHiddenOpenEntry>(Assert.Single(_journal.Entries));
        Assert.Equal([@"C:\Work\stuck.SLDPRT"], _leftovers.Paths);
        Assert.All(_host.Visible.Values, Assert.True); // visibility is restored all the same

        // The next read: the leftover is the worker's own, not the user's; it is retried and closes.
        stuck.Stuck = false;
        _events.Clear();
        HiddenDoc().With(@"C:\Work\b.SLDPRT", _ => 0, CancellationToken.None);

        Assert.Equal(@"quit C:\Work\stuck.SLDPRT", _events[0]);
        Assert.Contains($"journal.remove open a.SLDASM before=[user.SLDPRT]", _events);
        Assert.False(_leftovers.Any);
        AssertSessionAsFound();
    }

    [Fact]
    public void A_leftover_that_still_will_not_close_is_not_counted_among_the_users_documents()
    {
        _host.Drags[Assembly] = [new FakeDoc(@"C:\Work\stuck.SLDPRT") { Stuck = true }];
        Assert.Throws<HiddenDocumentsLeftOpenException>(() => HiddenDoc().With(Assembly, _ => 0, CancellationToken.None));

        HiddenDoc().With(@"C:\Work\b.SLDPRT", _ => 0, CancellationToken.None);

        var second = _journal.Entries.OfType<HiddenOpenEntry>().Any(e => e.Path.EndsWith("b.SLDPRT", StringComparison.Ordinal));
        Assert.False(second); // b's open closed cleanly and lost its entry
        Assert.Contains("journal.append open b.SLDPRT before=[user.SLDPRT,stuck.SLDPRT]", _events);
    }

    [Fact]
    public void What_is_left_after_the_last_pass_is_read_afresh_not_taken_from_the_passs_start()
    {
        // Review leftover: a document the user shows while the last pass tries to close another one
        // is the user's; the leftovers come from a fresh listing, not from the pass's first one.
        var first = new FakeDoc(@"C:Workirst.SLDPRT") { Stuck = true };
        var second = new FakeDoc(@"C:Worksecond.SLDPRT") { Stuck = true };
        _host.Drags[Assembly] = [first, second];
        _host.OnQuit = name =>
        {
            if (name == first.Path && _events.Contains("collect"))
                second.Visible = true; // second was tried first this pass (newest first), then shown by the user
        };

        var ex = Assert.Throws<HiddenDocumentsLeftOpenException>(() => HiddenDoc().With(Assembly, _ => 0, CancellationToken.None));

        Assert.Equal([first.Path], ex.LeftOpen);
        Assert.Equal([first.Path], _leftovers.Paths);
        Assert.DoesNotContain(_events, e => e.StartsWith("LOST", StringComparison.Ordinal));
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
        Assert.ThrowsAny<ArgumentException>(() => HiddenDoc().With(@"C:\Work\notes.txt", _ => 0, CancellationToken.None));
        Assert.Empty(_events);
    }

    private HiddenDoc<FakeDoc> HiddenDoc(Action<JobFinding>? onFinding = null, LeftoverDocuments? leftovers = null) =>
        new(_host, _journal, leftovers ?? _leftovers, _unrestored, _log, TimeProvider.System, new HiddenDocOptions(opening =>
        {
            _events.Add(opening ? "phase opening" : "phase running");
            if (opening)
                _onOpening?.Invoke();
        }, OnFinding: onFinding));

    private void AssertSessionAsFound()
    {
        Assert.Equal([User], _host.Documents.Select(d => d.Path));
        Assert.All(_host.Visible.Values, Assert.True);
        Assert.Empty(_journal.Entries);
        Assert.DoesNotContain(_events, e => e.StartsWith("LOST", StringComparison.Ordinal));
    }
}
