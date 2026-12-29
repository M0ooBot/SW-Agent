using System.Globalization;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// SPEC/12 "clean documents": what the rule answers for each document at a later session read, in shadow beside the full read
/// that still runs, and on, where the answer decides whether that read is made. Every condition of the rule has its fallback here.
/// </summary>
public sealed class CleanDocumentsTests : IDisposable
{
    public interface IShadowApp : ISldWorks, DSldWorksEvents_Event;
    public interface IShadowPart : ModelDoc2, PartDoc, DPartDocEvents_Event;

    private readonly string _directory = Directory.CreateTempSubdirectory().FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public Task An_untouched_clean_document_would_be_skipped_and_an_unsaved_one_is_read() => OnSta(() =>
    {
        var line = Run(static _ => { });

        Assert.Contains("documents=2 clean=1 later_reads=2 would_skip=1 fell_back=1(unsaved-at-start=1) disagreements=0 ", line,
            StringComparison.Ordinal);
        Assert.DoesNotContain("Part1", line, StringComparison.Ordinal);
        Assert.DoesNotContain("Other", line, StringComparison.Ordinal);
    });

    [Theory]
    [InlineData("save-flag", "save-flag")]
    [InlineData("stamp", "stamp")]
    [InlineData("configuration", "configuration")]
    [InlineData("visibility", "visibility")]
    [InlineData("selection", "selection")]
    [InlineData("path", "path")]
    [InlineData("modified", "notice")]
    [InlineData("reload", "notice")]
    [InlineData("reload-coming", "notice")]
    [InlineData("destroyed", "notice")]
    [InlineData("property-added", "notice")]
    // A change of units leaves flag and stamp as they were; a property linked to the mass reads differently after it.
    [InlineData("units", "notice")]
    [InlineData("notice-during-the-cheap-reads", "notice")]
    [InlineData("delivery-failed", "delivery-failed")]
    [InlineData("overflow", "overflow")]
    [InlineData("input-released", "input-released")]
    [InlineData("input-released-mid-read", "input-released")]
    [InlineData("active-document", "active-document")]
    [InlineData("opened-by-someone", "open-set")]
    [InlineData("closed-by-someone", "open-set")]
    [InlineData("cheap-read-fails", "cheap-read-failed")]
    [InlineData("expected-to-change", "expected-to-change")]
    public Task Any_sign_of_a_change_means_the_full_read(string change, string reason) => OnSta(() =>
    {
        // The same sign through the same rule in both modes; on, the read it refuses to leave out is made.
        foreach (var mode in new[] { CleanDocumentMode.Shadow, CleanDocumentMode.On })
        {
            var line = Run(mode, out var reads, session =>
            {
                var part = session.Parts[0];
                switch (change)
                {
                    case "save-flag": part.Dirty = true; break;
                    case "stamp": part.Stamp++; break;
                    case "configuration": part.Configuration = "Other"; break;
                    case "visibility": part.Visible = false; break;
                    case "selection": part.Picks = 1; break;
                    case "path": part.Path = @"C:\Work\renamed.sldprt"; break;
                    case "modified": part.Raise("ModifyNotify"); break;
                    case "reload": part.Raise("FileReloadNotify"); break;
                    case "reload-coming": part.Raise("FileReloadPreNotify"); break;
                    case "destroyed": part.Raise("DestroyNotify2", 0); break;
                    case "property-added": part.Raise("AddCustomPropertyNotify", "Name", "", "Value", 30); break;
                    case "units": part.Raise("UnitsChangeNotify"); break;
                    case "notice-during-the-cheap-reads": part.OnPathRead = () => part.Raise("ModifyNotify"); break;
                    // A failure that belongs to no document moves no document's count.
                    case "delivery-failed": session.Shadow!.Notices!.Lost(null, new InvalidOperationException("undecodable")); break;
                    case "overflow":
                        // On a document the rule does not watch, so that only the overflow speaks of the clean one.
                        session.Shadow!.Notices!.Track(session.App, (ModelDoc2)session.Parts[1].Model,
                            new UiDocument(@"C:\Work\other.sldprt", "Other", Guid.NewGuid()), trackPartUi: false);
                        for (var index = 0; index <= 512; index++)
                            session.Parts[1].Raise("FileSavePostNotify", 1, index.ToString(CultureInfo.InvariantCulture));
                        break;
                    case "input-released": session.Hold.Released = true; break;
                    // While the other document is read, which is after this one was asked about.
                    case "input-released-mid-read": session.Parts[1].OnContentRead = () => session.Hold.Released = true; break;
                    case "active-document": session.Active = 1; break;
                    case "opened-by-someone": session.Add("Third"); break;
                    case "closed-by-someone": session.Parts.RemoveAt(1); break;
                    case "cheap-read-fails": part.FailSaveFlagOnce = true; break;
                    default: session.Shadow!.Exclude(session.Ui.Identify(part.Model).Identity); break;
                }
            });

            Assert.Contains(" would_skip=0 ", line, StringComparison.Ordinal);
            Assert.Contains(reason + "=", line, StringComparison.Ordinal);
            Assert.Contains("disagreements=0 ", line, StringComparison.Ordinal);
            Assert.Equal(2, reads);
        }
    });

    [Fact]
    public Task A_document_the_write_opened_or_closed_leaves_the_others_as_they_were() => OnSta(() =>
    {
        var line = Run(session =>
        {
            session.Shadow!.Opened(session.Ui.Identify(session.Add("Third").Model).Identity);
            session.Shadow.Closed(session.Ui.Identify(session.Parts[1].Model).Identity);
            session.Parts.RemoveAt(1);
        });

        Assert.Contains(" would_skip=1 ", line, StringComparison.Ordinal);
    });

    [Fact]
    public Task A_document_opened_during_the_write_is_asked_about_from_its_own_first_read() => OnSta(() =>
    {
        var session = new Session();
        using var shadow = session.Enter();
        session.Capture();
        shadow.Opened(session.Ui.Identify(session.Add("Third").Model).Identity);
        session.Capture();
        session.Capture();
        shadow.Dispose();

        Assert.Contains("documents=3 clean=2 later_reads=5 would_skip=3 ", Assert.Single(session.Lines), StringComparison.Ordinal);
    });

    // The full read sees what no cheap read and no notice told: the rule would have been wrong, and says so.
    [Fact]
    public Task A_change_only_the_full_read_sees_is_reported_as_a_disagreement() => OnSta(() =>
    {
        var line = Run(static session => session.Parts[0].Property = "changed");

        Assert.StartsWith("DISAGREEMENT ", line, StringComparison.Ordinal);
        Assert.Contains("disagreements=1(content=1)", line, StringComparison.Ordinal);
    });

    [Fact]
    public Task A_disagreement_already_found_survives_a_later_failure_of_the_shadow() => OnSta(() =>
    {
        var session = new Session();
        using var shadow = session.Enter();
        session.Capture();
        session.Parts[0].Property = "changed";
        session.Capture();
        // A document seen for the first time whose flag the shadow cannot read.
        session.Add("Third").FailSaveFlagOnce = true;
        session.Capture();
        shadow.Dispose();

        var line = Assert.Single(session.Lines);
        Assert.StartsWith("DISAGREEMENT ", line, StringComparison.Ordinal);
        Assert.Contains("disagreements=1(content=1)", line, StringComparison.Ordinal);
        Assert.EndsWith(" failed=InvalidOperationException", line, StringComparison.Ordinal);
    });

    [Fact]
    public Task A_full_read_that_fails_where_the_rule_would_have_skipped_it_is_a_disagreement() => OnSta(() =>
    {
        var session = new Session();
        using var shadow = session.Enter();
        session.Capture();
        session.Parts[0].OnContentRead = () => throw new InvalidOperationException("unreadable");
        Assert.ThrowsAny<Exception>(() => session.Capture());
        shadow.Dispose();

        Assert.Contains("would_skip=1 fell_back=0 disagreements=1(read-failed=1)", Assert.Single(session.Lines),
            StringComparison.Ordinal);
    });

    // A cancel is no evidence against the rule: the read it would have skipped was stopped, not failed.
    [Fact]
    public Task A_read_left_unfinished_by_a_cancel_is_no_disagreement() => OnSta(() =>
    {
        var session = new Session();
        using var cancel = new CancellationTokenSource();
        using var shadow = session.Enter();
        session.Capture();
        session.Parts[0].OnContentRead = () =>
        {
            cancel.Cancel();
            throw new OperationCanceledException(cancel.Token);
        };
        Assert.ThrowsAny<OperationCanceledException>(() => session.CaptureUntil(cancel.Token));
        shadow.Dispose();

        var line = Assert.Single(session.Lines);
        Assert.Contains("would_skip=0 fell_back=1(cancelled=1) disagreements=0 ", line, StringComparison.Ordinal);
    });

    // The session read itself looks at both again after the last document, and refuses.
    [Theory]
    [InlineData("active-document", "active-document")]
    [InlineData("opened", "open-set")]
    public Task A_change_of_window_or_documents_while_they_are_read_means_the_full_read(string change, string reason) => OnSta(() =>
    {
        var session = new Session();
        using var shadow = session.Enter();
        session.Capture();
        session.Parts[0].OnContentRead = () =>
        {
            session.Parts[0].OnContentRead = null;
            if (change == "opened")
                session.Add("Third");
            else
                session.Active = 1;
        };
        Assert.ThrowsAny<IOException>(() => session.Capture());
        shadow.Dispose();

        var line = Assert.Single(session.Lines);
        Assert.Contains(" would_skip=0 ", line, StringComparison.Ordinal);
        Assert.Contains(reason + "=", line, StringComparison.Ordinal);
    });

    [Fact]
    public Task Each_subscribed_document_is_held_until_its_subscriptions_have_ended() => OnSta(() =>
    {
        var session = new Session();
        var held = new List<object>();
        var subscribedAtRelease = new List<int>();
        using var shadow = session.Enter(model =>
        {
            held.Add(model);
            return new Releasing(() => subscribedAtRelease.Add(session.Subscriptions));
        });
        session.Capture();

        Assert.Equal([session.Parts[0].Model], held);
        Assert.Empty(subscribedAtRelease);
        shadow.Dispose();
        Assert.Equal([0], subscribedAtRelease);
    });

    // A real COM object: the session read releases its own reference right after the read.
    [Fact]
    public Task A_held_wrapper_outlives_the_release_by_the_read() => OnSta(() =>
    {
        var model = Activator.CreateInstance(Type.GetTypeFromProgID("Scripting.Dictionary", throwOnError: true)!)!;
        var held = CleanDocuments.Retain(model);

        System.Runtime.InteropServices.Marshal.ReleaseComObject(model);
        Assert.Equal(0, Count());

        held.Dispose();
        Assert.Throws<System.Runtime.InteropServices.InvalidComObjectException>(() => Count());

        object? Count() => model.GetType().InvokeMember("Count", System.Reflection.BindingFlags.GetProperty, null, model, null,
            CultureInfo.InvariantCulture);
    });

    [Fact]
    public Task A_log_that_throws_fails_nothing() => OnSta(() =>
    {
        var session = new Session();
        using var shadow = CleanDocuments.Enter(session.App, session.Hold, _ => throw new IOException("The log is full."));
        session.Capture();

        shadow.Dispose();

        Assert.Equal(0, session.Subscriptions);
    });

    private sealed class Releasing(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    [Theory]
    [InlineData("unsaved", "unsaved-at-start")]
    [InlineData("input", "input-not-held-at-start")]
    [InlineData("subscribe", "subscribe-failed")]
    public Task A_document_that_cannot_be_watched_from_the_start_is_read(string cause, string reason) => OnSta(() =>
    {
        var session = new Session();
        if (cause == "unsaved")
            session.Parts[0].Dirty = true;
        else if (cause == "subscribe")
            session.Parts[0].FailSubscribe = true;
        using var shadow = session.Enter();
        if (cause == "input")
            session.Hold.Released = true;
        session.Capture();
        session.Hold.Released = false;
        session.Capture();
        shadow.Dispose();

        var line = Assert.Single(session.Lines);
        Assert.Contains(" would_skip=0 ", line, StringComparison.Ordinal);
        Assert.Contains(reason + "=", line, StringComparison.Ordinal);
    });

    [Fact]
    public Task A_shadow_that_cannot_work_leaves_the_session_read_as_it_was() => OnSta(() =>
    {
        var session = new Session();
        using var shadow = session.Enter(retain: _ => throw new InvalidOperationException("No subscription."));

        Assert.Equal(2, session.Capture().Count);
        Assert.Equal(2, session.Capture().Count);
        shadow.Dispose();

        var line = Assert.Single(session.Lines);
        Assert.Contains(" would_skip=0 ", line, StringComparison.Ordinal);
        Assert.Contains("subscribe-failed=", line, StringComparison.Ordinal);
    });

    [Fact]
    public Task The_subscriptions_end_with_the_write_and_without_a_shadow_there_are_none() => OnSta(() =>
    {
        var session = new Session();
        session.Capture();
        Assert.Equal(0, session.Subscriptions);

        var shadow = session.Enter();
        session.Capture();
        Assert.NotEqual(0, session.Subscriptions);
        // Its rule reads each document's own notices: nothing is advised on the application (spike 14).
        Assert.Equal(0, session.ApplicationSubscriptions);
        shadow.Dispose();

        Assert.Equal(0, session.Subscriptions);
        Assert.Null(CleanDocuments.Current);
    });

    [Fact]
    public Task On_an_untouched_clean_document_is_read_once() => OnSta(() =>
    {
        var session = new Session();
        using var rule = session.Enter(mode: CleanDocumentMode.On);
        var first = session.Capture();
        var second = session.Capture();
        var third = ClosedStepAct.CaptureSession(session.App, session.Ui, CancellationToken.None, expected: first);
        var unchanged = rule.Unchanged.ToArray();
        rule.Dispose();

        Assert.Equal(1, session.Parts[0].ContentReads);
        // Unsaved at the start: read every time.
        Assert.Equal(3, session.Parts[1].ContentReads);
        Assert.Equal(["Part1"], unchanged);
        var part = session.Ui.Identify(session.Parts[0].Model).Identity;
        Assert.Same(first.Models[part], second.Models[part]);
        Assert.Same(first.Models[part], third.Models[part]);
        var line = Assert.Single(session.Lines);
        Assert.Contains("documents=2 clean=1 later_reads=4 would_skip=2 fell_back=2(unsaved-at-start=2) disagreements=0 ", line,
            StringComparison.Ordinal);
        Assert.EndsWith(" mode=on", line, StringComparison.Ordinal);
        Assert.DoesNotContain("Part1", line, StringComparison.Ordinal);
    });

    // Left unread when it was asked about, then something that voids every document happens while the next one is read.
    [Theory]
    [InlineData("input-released", "input-released")]
    [InlineData("delivery-failed", "delivery-failed")]
    public Task On_what_was_left_unread_is_read_after_all_when_something_no_longer_holds(string change, string reason) => OnSta(() =>
    {
        var session = new Session();
        using var rule = session.Enter(mode: CleanDocumentMode.On);
        session.Capture();
        session.Parts[1].OnContentRead = () =>
        {
            session.Parts[1].OnContentRead = null;
            if (change == "input-released")
                session.Hold.Released = true;
            else
                rule.Notices!.Lost(null, new InvalidOperationException("undecodable"));
        };
        session.Capture();
        var unchanged = rule.Unchanged.Count;
        rule.Dispose();

        Assert.Equal(2, session.Parts[0].ContentReads);
        Assert.Equal(0, unchanged);
        Assert.Contains($"{reason}=1", Assert.Single(session.Lines), StringComparison.Ordinal);
        Assert.Contains("would_skip=0 ", session.Lines[0], StringComparison.Ordinal);
    });

    [Fact]
    public Task On_a_document_first_read_without_its_content_is_read_again() => OnSta(() =>
    {
        var session = new Session();
        using var rule = session.Enter(mode: CleanDocumentMode.On);
        var part = session.Ui.Identify(session.Parts[0].Model).Identity;
        _ = ClosedStepAct.CaptureSession(session.App, session.Ui, CancellationToken.None, withoutContent: part);
        session.Capture();

        Assert.Equal(1, session.Parts[0].ContentReads);
        Assert.Empty(rule.Unchanged);
    });

    // A drawing shows its model's dimensions and a derived part holds its base's: either can change with no sign of its own.
    [Theory]
    [InlineData("derived", "shows-written")]
    [InlineData("through-another", "shows-written")]
    [InlineData("drawing", "shows-written")]
    [InlineData("unreadable", "dependencies-unread")]
    [InlineData("drawing-without-model", "dependencies-unread")]
    [InlineData("drawing-while-an-untitled-document-is-written", "shows-written")]
    // A copied project's drawing can still list the folder it was copied from.
    [InlineData("same-name-elsewhere", "shows-written")]
    [InlineData("of-another", null)]
    public Task A_document_that_shows_a_written_one_is_read_in_full(string kind, string? reason) => OnSta(() =>
    {
        const string written = @"C:\Work\written.sldprt", middle = @"C:\Work\middle.sldasm";
        foreach (var mode in new[] { CleanDocumentMode.Shadow, CleanDocumentMode.On })
        {
            var session = new Session();
            var target = session.Parts[1];
            if (kind != "drawing-while-an-untitled-document-is-written")
                target.Path = written;
            var shown = session.Parts[0];
            shown.Path = @"C:\Work\shown.sldprt";
            switch (kind)
            {
                case "derived": shown.Dependencies = [written]; break;
                case "same-name-elsewhere": shown.Dependencies = [@"D:\Old\WRITTEN.SLDPRT"]; break;
                case "through-another":
                    shown.Dependencies = [middle];
                    var between = session.Add("Middle");
                    between.Path = middle;
                    between.Dependencies = [written];
                    break;
                case "drawing": shown.Type = 3; shown.Dependencies = [written]; break;
                case "unreadable": shown.FailDependencies = true; break;
                case "drawing-without-model": shown.Type = 3; break;
                case "drawing-while-an-untitled-document-is-written": shown.Type = 3; shown.Dependencies = [middle]; break;
                default: shown.Dependencies = [@"C:\Work\other.sldprt"]; break;
            }
            using var rule = session.Enter(mode: mode);
            rule.Exclude(session.Ui.Identify(target.Model).Identity);
            session.Capture();
            session.Capture();
            var named = rule.Unchanged.ToArray();
            rule.Dispose();

            var line = Assert.Single(session.Lines);
            if (reason is null)
                Assert.Contains("would_skip=1 ", line, StringComparison.Ordinal);
            else
                Assert.Contains(reason + "=", line, StringComparison.Ordinal);
            Assert.Equal(reason is null && mode == CleanDocumentMode.On, named.Contains(shown.Path));
        }
    });

    // The kept answer goes when something else is to be written.
    [Fact]
    public Task A_document_written_only_later_is_seen_by_what_shows_it() => OnSta(() =>
    {
        var session = new Session();
        session.Parts[1].Path = @"C:\Work\written.sldprt";
        session.Parts[0].Path = @"C:\Work\shown.sldprt";
        session.Parts[0].Dependencies = [session.Parts[1].Path];
        using var rule = session.Enter(mode: CleanDocumentMode.On);
        session.Capture();
        session.Capture();
        Assert.Equal([session.Parts[0].Path], rule.Unchanged);
        rule.Exclude(session.Parts[1].Path);
        session.Capture();

        Assert.Empty(rule.Unchanged);
    });

    // Left unread once, then changed: the name goes with the read that was made after all.
    [Fact]
    public Task Only_a_document_whose_last_read_was_left_out_is_named() => OnSta(() =>
    {
        var session = new Session();
        using var rule = session.Enter(mode: CleanDocumentMode.On);
        session.Capture();
        session.Capture();
        Assert.Equal(["Part1"], rule.Unchanged);
        session.Parts[0].Raise("ModifyNotify");
        session.Capture();

        Assert.Empty(rule.Unchanged);
    });

    // The protected parts' instance of the rule: the same conditions, with the sketch solve subscribed as well.
    [Theory]
    [InlineData(null, null)]
    [InlineData("UnitsChangeNotify", "notice")]
    [InlineData("SketchSolveNotify", "notice")]
    [InlineData("ModifyNotify", "notice")]
    [InlineData("FileReloadNotify", "notice")]
    [InlineData("save-flag", "save-flag")]
    [InlineData("stamp", "stamp")]
    [InlineData("unsaved-at-start", "unsaved-at-start")]
    [InlineData("not-watched", "no-first-read")]
    [InlineData("input-released", "input-released")]
    public Task A_protected_part_is_left_unread_only_without_any_sign_of_a_change(string? change, string? reason) => OnSta(() =>
    {
        var session = new Session();
        var part = session.Parts[0];
        using var rule = CleanDocuments.ForParts(session.App, session.Hold, session.Lines.Add, CleanDocumentMode.On);
        if (change == "unsaved-at-start")
            part.Dirty = true;
        rule.WatchPart(session.Ui, change == "not-watched" ? session.Parts[1].Model : part.Model);
        switch (change)
        {
            case "save-flag": part.Dirty = true; break;
            case "stamp": part.Stamp++; break;
            case "input-released": session.Hold.Released = true; break;
            case "SketchSolveNotify": part.Raise(change, "Sketch1"); break;
            case "UnitsChangeNotify" or "ModifyNotify" or "FileReloadNotify": part.Raise(change); break;
        }

        var question = rule.AskPart(session.Ui, part.Model);

        Assert.Equal(reason, question!.Reason);
        Assert.Equal(reason is null, rule.Skip(question));
        Assert.Null(CleanDocuments.Current);
    });

    [Theory]
    [InlineData(null, "Off", false)]
    [InlineData("off", "Off", false)]
    [InlineData(" Shadow\r\n", "Shadow", false)]
    [InlineData("ON", "On", false)]
    [InlineData("yes", "Off", true)]
    [InlineData("", "Off", true)]
    public void The_setting_is_off_unless_the_file_says_shadow_or_on(string? text, string mode, bool said)
    {
        var data = new DataRoot(_directory);
        if (text is not null)
            File.WriteAllText(Path.Combine(_directory, CleanDocumentSetting.SessionFile), text);
        var log = new List<string>();

        Assert.Equal(Enum.Parse<CleanDocumentMode>(mode), CleanDocumentSetting.Session(data, log.Add));
        Assert.Equal(said, log.Count == 1);
    }

    // One clean part and one unsaved one; the change happens between the first session read and the next.
    private static string Run(Action<Session> change) => Run(CleanDocumentMode.Shadow, out _, change);

    // reads: how often the clean part's content was read.
    private static string Run(CleanDocumentMode mode, out int reads, Action<Session> change)
    {
        var session = new Session();
        using var rule = session.Enter(mode: mode);
        session.Capture();
        var clean = session.Parts[0];
        change(session);
        session.Capture();
        rule.Dispose();
        reads = clean.ContentReads;
        return Assert.Single(session.Lines);
    }

    private static async Task OnSta(Action body)
    {
        using var sta = new SwAgent.Host.Sta.StaRunner("clean documents STA", new SwAgent.Host.Sta.ComMessageFilter());
        await sta.RunAsync(body);
    }

    private sealed class Holding : IWriteInputHold
    {
        internal bool Released { get; set; }
        public bool IsHolding => !Released;
        public bool WasReleasedByUser => Released;
    }

    private sealed class Session
    {
        private readonly Dictionary<string, List<Delegate>> _handlers = new(StringComparer.Ordinal);

        internal Session()
        {
            Parts = [new FakePart("Part1"), new FakePart("Other") { Dirty = true }];
            var events = Events<DSldWorksEvents_Event>(_handlers, static () => false);
            App = StandIn.Create<IShadowApp>(
            [
                ("get_ActiveDoc", _ => Parts[Active].Model),
                ("GetDocuments", _ => Parts.Select(part => (object)part.Model).ToArray()),
                ("get_CommandInProgress", _ => false),
                ("set_CommandInProgress", _ => null),
                .. events,
            ]);
        }

        internal ISldWorks App { get; }
        internal List<FakePart> Parts { get; }
        internal int Active { get; set; }
        internal Holding Hold { get; } = new();
        internal UiDocumentScope Ui { get; } = new();
        internal List<string> Lines { get; } = [];
        internal CleanDocuments? Shadow { get; private set; }
        internal int ApplicationSubscriptions => _handlers.Values.Sum(list => list.Count);
        internal int Subscriptions => ApplicationSubscriptions + Parts.Sum(part => part.Subscriptions);

        internal CleanDocuments Enter(Func<object, IDisposable>? retain = null, CleanDocumentMode mode = CleanDocumentMode.Shadow) =>
            Shadow = CleanDocuments.Enter(App, Hold, Lines.Add, retain, mode);

        internal ClosedStepAct.SessionState Capture() => CaptureUntil(CancellationToken.None);

        internal ClosedStepAct.SessionState CaptureUntil(CancellationToken cancel) => ClosedStepAct.CaptureSession(App, Ui, cancel);

        internal FakePart Add(string title)
        {
            var part = new FakePart(title);
            Parts.Add(part);
            return part;
        }

        internal void Raise(string name, params object[] args)
        {
            foreach (var handler in _handlers.GetValueOrDefault(name, []).ToArray())
                handler.DynamicInvoke(args);
        }
    }

    internal static (string, Func<object?[], object?>)[] Events<T>(Dictionary<string, List<Delegate>> handlers, Func<bool> fail) =>
        [.. typeof(T).GetEvents().SelectMany(item => new (string, Func<object?[], object?>)[]
        {
            ("add_" + item.Name, args =>
            {
                if (fail())
                    throw new InvalidOperationException("No events.");
                if (!handlers.TryGetValue(item.Name, out var list))
                    handlers.Add(item.Name, list = []);
                list.Add((Delegate)args[0]!);
                return null;
            }),
            ("remove_" + item.Name, args =>
            {
                handlers.GetValueOrDefault(item.Name)?.Remove((Delegate)args[0]!);
                return null;
            }),
        })];

    private sealed class FakePart
    {
        private readonly Dictionary<string, List<Delegate>> _handlers = new(StringComparer.Ordinal);

        internal FakePart(string title)
        {
            var entity = new object();
            var extension = StandIn.Create<ModelDocExtension>(
                ("get_CustomPropertyManager", args => PropertyManager((string)args[0]!)),
                ("GetPersistReference3", _ => new byte[] { 1 }), ("IsSamePersistentID", _ => 1),
                ("ListExternalFileReferencesCount", _ => 0),
                ("GetDependencies", _ => FailDependencies
                    ? throw new InvalidOperationException("busy")
                    : Dependencies.SelectMany(path => new[] { "name", path }).ToArray()));
            var selection = StandIn.Create<SelectionMgr>(("GetSelectedObjectCount2", _ => Picks),
                ("GetSelectedObject6", _ => entity), ("GetSelectedObjectType3", _ => 2), ("GetSelectedObjectMark", _ => 0));
            var events = Events<DPartDocEvents_Event>(_handlers, () => FailSubscribe);
            Model = StandIn.Create<IShadowPart>(
            [
                ("GetTitle", _ => title),
                ("GetPathName", _ =>
                {
                    var run = OnPathRead;
                    OnPathRead = null;
                    run?.Invoke();
                    return Path;
                }),
                ("GetType", _ => Type),
                ("get_Visible", _ => Visible),
                ("GetSaveFlag", _ =>
                {
                    if (!FailSaveFlagOnce)
                        return Dirty;
                    FailSaveFlagOnce = false;
                    throw new InvalidOperationException("busy");
                }),
                ("GetUpdateStamp", _ => Stamp),
                ("get_ConfigurationManager", _ => StandIn.Create<ConfigurationManager>(
                    ("get_ActiveConfiguration", _ => StandIn.Create<Configuration>(("get_Name", _ => Configuration))))),
                ("get_SelectionManager", _ => selection),
                ("get_Extension", _ => extension),
                ("FirstFeature", _ =>
                {
                    ContentReads++;
                    OnContentRead?.Invoke();
                    return null;
                }),
                .. events,
            ]);
        }

        internal ModelDoc2 Model { get; }
        internal string Path { get; set; } = "";
        internal int Type { get; set; } = 1;
        internal string[] Dependencies { get; set; } = [];
        internal bool FailDependencies { get; set; }
        internal string Configuration { get; set; } = "Default";
        internal string Property { get; set; } = "fixture";
        internal int Stamp { get; set; } = 106;
        internal int Picks { get; set; }
        internal bool Dirty { get; set; }
        internal bool Visible { get; set; } = true;
        internal bool FailSubscribe { get; set; }
        internal bool FailSaveFlagOnce { get; set; }
        internal Action? OnPathRead { get; set; }
        internal Action? OnContentRead { get; set; }
        internal int ContentReads { get; private set; }
        internal int Subscriptions => _handlers.Values.Sum(list => list.Count);

        internal void Raise(string name, params object[] args)
        {
            foreach (var handler in _handlers.GetValueOrDefault(name, []).ToArray())
                handler.DynamicInvoke(args);
        }

        private CustomPropertyManager PropertyManager(string scope)
        {
            string[] names = scope.Length == 0 ? ["Description"] : [];
            return StandIn.Create<CustomPropertyManager>(
                ("GetNames", _ => names),
                ("get_Count", _ => names.Length),
                ("GetType2", _ => 30),
                ("Get6", args =>
                {
                    args[2] = args[3] = Property;
                    args[4] = args[5] = false;
                    return 0;
                }));
        }
    }
}
