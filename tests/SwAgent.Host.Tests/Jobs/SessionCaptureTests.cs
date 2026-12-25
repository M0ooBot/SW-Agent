using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Host.Journal;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// The open-session capture behind every guarded write's bystander proof (#60): each check reads every open document's full
/// content, now with <c>CommandInProgress</c> held over the reads, and a change the update stamp does not show is still caught.
/// </summary>
public sealed class SessionCaptureTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SwAgentSession-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public Task An_unchanged_bystander_passes_and_its_full_content_is_read_with_the_command_flag_held() => OnSta(() =>
    {
        var journal = OpenJournal();
        var session = new FakeSession(new FakePart("Part1"), new FakePart("Part2"));
        using var ui = new UiDocumentScope();

        var baseline = ClosedStepAct.CaptureSession(session.App, ui, CancellationToken.None, journal: journal);
        ClosedStepAct.RequireSession(session.App, ui, baseline, CancellationToken.None, journal);

        Assert.Equal(2, baseline.Count);
        // Both captures walked both parts' features and read their properties, each with the flag set.
        Assert.Equal(4, session.ContentReads.Count);
        Assert.All(session.ContentReads, read => Assert.True(read.CommandInProgress));
        Assert.False(session.CommandInProgress);
        Assert.Equal(["commandInProgress True", "commandInProgress False", "commandInProgress True", "commandInProgress False"], session.Flags);
        Assert.Empty(journal.Entries);
    });

    [Fact]
    public Task A_bystander_whose_update_stamp_moved_is_caught() => OnSta(() =>
    {
        var journal = OpenJournal();
        var bystander = new FakePart("Part1");
        var session = new FakeSession(bystander);
        using var ui = new UiDocumentScope();
        var baseline = ClosedStepAct.CaptureSession(session.App, ui, CancellationToken.None, journal: journal);

        bystander.Stamp += 2;
        var changed = Assert.Throws<ClosedStepAct.SessionChangedException>(() =>
            ClosedStepAct.RequireSession(session.App, ui, baseline, CancellationToken.None, journal));

        Assert.Equal("Part1", changed.Model);
        Assert.False(session.CommandInProgress);
        Assert.Empty(journal.Entries);
    });

    // SolidWorks 2026 SP1.1 (#60 live run): a custom property added through the API and a feature renamed through the API leave the
    // update stamp and the save flag as they were (106, dirty). Only the full content comparison sees them.
    [Theory]
    [InlineData("property", true)]
    [InlineData("property", false)]
    [InlineData("rename", true)]
    [InlineData("dimension", true)]
    [InlineData("dimension", false)]
    public Task A_bystander_changed_without_a_stamp_or_save_flag_move_is_caught(string change, bool dirty) => OnSta(() =>
    {
        var journal = OpenJournal();
        var bystander = new FakePart("Part1") { Dirty = dirty };
        var session = new FakeSession(bystander, new FakePart("Part2"));
        using var ui = new UiDocumentScope();
        var baseline = ClosedStepAct.CaptureSession(session.App, ui, CancellationToken.None, journal: journal);

        switch (change)
        {
            case "property": bystander.Properties["Tamper"] = "x"; break;
            case "rename": bystander.Features[^1] = bystander.Features[^1] + "X"; break;
            default: bystander.Dimension *= 1.1; break;
        }
        var stamp = bystander.Stamp;
        var changed = Assert.Throws<ClosedStepAct.SessionChangedException>(() =>
            ClosedStepAct.RequireSession(session.App, ui, baseline, CancellationToken.None, journal));

        Assert.Equal("Part1", changed.Model);
        Assert.Equal(stamp, bystander.Stamp);
        Assert.Equal(dirty, bystander.Dirty);
        Assert.False(session.CommandInProgress);
        Assert.Empty(journal.Entries);
    });

    [Fact]
    public Task A_flag_already_set_and_a_capture_without_a_journal_leave_the_flag_alone() => OnSta(() =>
    {
        var journal = OpenJournal();
        var session = new FakeSession(new FakePart("Part1")) { CommandInProgress = true };
        using var ui = new UiDocumentScope();

        _ = ClosedStepAct.CaptureSession(session.App, ui, CancellationToken.None, journal: journal);
        Assert.True(session.CommandInProgress);
        session.CommandInProgress = false;
        session.Flags.Clear();
        _ = ClosedStepAct.CaptureSession(session.App, ui, CancellationToken.None);

        Assert.Empty(session.Flags);
        Assert.False(session.ContentReads[^1].CommandInProgress);
        Assert.Empty(journal.Entries);
    });

    [Fact]
    public void The_read_scope_journals_the_flag_before_setting_it_and_removes_the_entry_once_it_reads_back()
    {
        var store = new JournalStore(Path.Combine(_directory, "journal.json"));
        var journal = OpenJournal(store);
        var events = new List<string>();
        var settings = new FakeSettings(events) { Snapshot = () => store.Load()!.EntriesFor(42, DateTimeOffset.UnixEpoch).Count.ToString(System.Globalization.CultureInfo.InvariantCulture) };

        var scope = CommandInProgressScope.Enter(settings, journal);
        Assert.NotNull(scope);
        Assert.True(settings.CommandInProgress);
        Assert.IsType<CommandInProgressEntry>(Assert.Single(journal.Entries));
        scope.Dispose();
        scope.Dispose();

        Assert.False(settings.CommandInProgress);
        Assert.Equal(["commandInProgress True | 1", "commandInProgress False | 1"], events);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void A_flag_that_does_not_take_is_only_a_lost_speed_up_and_a_failed_restore_is_retried_once()
    {
        var journal = OpenJournal();
        var sticky = new FakeSettings([]) { StickyCommand = true };
        Assert.Null(CommandInProgressScope.Enter(sticky, journal));
        Assert.False(sticky.CommandInProgress);
        Assert.Empty(journal.Entries);

        var settings = new FakeSettings([]);
        var scope = CommandInProgressScope.Enter(settings, journal)!;
        settings.ThrowNext = new System.Runtime.InteropServices.InvalidComObjectException("SolidWorks was busy.");
        scope.Dispose();
        Assert.False(settings.CommandInProgress);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void An_entry_a_scope_could_not_restore_is_set_back_by_the_next_scope_or_part_batch_and_never_refuses_a_batch()
    {
        foreach (var next in new[] { "scope", "batch" })
        {
            var log = new TestLog();
            var journal = OpenJournal(log: log);
            var settings = new FakeSettings([]);
            var stuck = CommandInProgressScope.Enter(settings, journal)!;
            // Both restore attempts fail on the call: the flag stays as this worker set it, so it is ours and stale.
            settings.ThrowNext = new System.Runtime.InteropServices.InvalidComObjectException("SolidWorks stopped answering.");
            settings.FailCalls = 2;
            stuck.Dispose();
            Assert.True(settings.CommandInProgress);
            Assert.IsType<CommandInProgressEntry>(Assert.Single(journal.Entries));
            Assert.True(log.Has("journal.commandInProgressLeft"));

            if (next == "scope")
            {
                using (var scope = CommandInProgressScope.Enter(settings, journal))
                {
                    Assert.NotNull(scope);
                    Assert.True(settings.CommandInProgress);
                    Assert.Single(journal.Entries);
                }
                Assert.False(settings.CommandInProgress);
                Assert.Empty(journal.Entries);
            }
            var rebuilt = false;
            using (JournaledPartBatch.Begin(settings, journal, "Part1", () => [], () => rebuilt = true, () => { }, _ => { },
                TestContext.Current.CancellationToken, suppressGraphics: false))
                Assert.True(settings.CommandInProgress);
            Assert.True(rebuilt);
            Assert.False(settings.CommandInProgress);
            Assert.Empty(journal.Entries);
            Assert.True(log.Has("journal.commandInProgressRecovered"));
        }
    }

    [Fact]
    public void A_leftover_flag_that_read_back_true_and_still_does_is_released_without_touching_it()
    {
        var log = new TestLog();
        var journal = OpenJournal(log: log);
        var events = new List<string>();
        var settings = new FakeSettings(events);
        var stuck = CommandInProgressScope.Enter(settings, journal)!;
        // The setter runs but the flag reads back true: something else (an add-in, a macro) may hold it now.
        settings.StickyCommand = true;
        stuck.Dispose();
        Assert.True(log.Has("journal.commandInProgressLeft"));
        Assert.Single(journal.Entries);
        settings.StickyCommand = false;
        events.Clear();

        var rebuilt = false;
        using (JournaledPartBatch.Begin(settings, journal, "Part1", () => [], () => rebuilt = true, () => { }, _ => { },
            TestContext.Current.CancellationToken, suppressGraphics: false))
        {
        }

        // Neither the recovery nor the batch (which leaves a flag that is already true alone) set it.
        Assert.True(rebuilt);
        Assert.Empty(events);
        Assert.True(settings.CommandInProgress);
        Assert.Empty(journal.Entries);
        Assert.True(log.Has("journal.commandInProgressReleased"));
    }

    [Fact]
    public void Another_unrestored_entry_is_left_alone_and_the_reads_go_on_without_the_flag()
    {
        var journal = OpenJournal();
        var settings = new FakeSettings([]);
        var foreign = journal.BeforeCommandInProgress(false);

        Assert.Null(CommandInProgressScope.Enter(settings, journal));
        Assert.False(settings.CommandInProgress);
        Assert.Same(foreign, Assert.Single(journal.Entries));
        Assert.Throws<IOException>(() => JournaledPartBatch.Begin(settings, journal, "Part1", () => [], () => true, () => { }, _ => { },
            TestContext.Current.CancellationToken, suppressGraphics: false));
    }

    [Fact]
    public void A_failed_creation_reports_a_changed_bystander_and_keeps_the_snippet_failure()
    {
        var findings = new List<JobFinding>();
        AgentWriteAct.InspectFailedCreation(
            () => throw new IOException("A pre-existing SolidWorks document changed during the negotiated write."), () => { }, findings.Add);

        var finding = Assert.Single(findings);
        Assert.Equal("writeScopeUnreconciled", finding.Kind);
        Assert.Equal("(session)", finding.Path);
        Assert.Contains("pre-existing SolidWorks document changed", finding.Detail, StringComparison.Ordinal);
        findings.Clear();
        AgentWriteAct.InspectFailedCreation(() => { }, () => { }, findings.Add);
        Assert.Empty(findings);
    }

    private WorkerJournal OpenJournal(JournalStore? store = null, TestLog? log = null) =>
        WorkerJournal.Open(store ?? new JournalStore(Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".json")), 42,
            DateTimeOffset.UnixEpoch, (_, _) => true, log ?? new TestLog(), TimeProvider.System, swMajor: 34);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private static async Task OnSta(Action action)
    {
        var outcome = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                outcome.SetResult();
            }
            catch (Exception error) { outcome.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await outcome.Task.WaitAsync(TestContext.Current.CancellationToken);
    }

    private sealed class FakeSession
    {
        private readonly FakePart[] _parts;

        internal FakeSession(params FakePart[] parts)
        {
            _parts = parts;
            foreach (var part in parts)
                part.Session = this;
            App = StandIn.Create<ISldWorks>(
                ("get_ActiveDoc", _ => _parts[0].Model),
                ("GetDocuments", _ => _parts.Select(part => (object)part.Model).ToArray()),
                ("get_CommandInProgress", _ => CommandInProgress),
                ("set_CommandInProgress", args =>
                {
                    CommandInProgress = (bool)args[0]!;
                    Flags.Add($"commandInProgress {CommandInProgress}");
                    return null;
                }));
        }

        internal ISldWorks App { get; }
        internal bool CommandInProgress { get; set; }
        internal List<string> Flags { get; } = [];
        internal List<(string Title, bool CommandInProgress)> ContentReads { get; } = [];
    }

    private sealed class FakePart
    {
        internal FakePart(string title)
        {
            Title = title;
            Model = StandIn.Create<ModelDoc2>(
                ("GetTitle", _ => Title),
                ("GetPathName", _ => ""),
                ("GetType", _ => 1),
                ("get_Visible", _ => true),
                ("GetSaveFlag", _ => Dirty),
                ("GetUpdateStamp", _ => Stamp),
                ("get_ConfigurationManager", _ => StandIn.Create<ConfigurationManager>(
                    ("get_ActiveConfiguration", _ => StandIn.Create<Configuration>(("get_Name", _ => "Default"))))),
                ("get_SelectionManager", _ => StandIn.Create<SelectionMgr>(("GetSelectedObjectCount2", _ => 0))),
                ("get_Extension", _ => StandIn.Create<ModelDocExtension>(("get_CustomPropertyManager", args => PropertyManager((string)args[0]!)))),
                ("FirstFeature", _ =>
                {
                    Session!.ContentReads.Add((Title, Session.CommandInProgress));
                    return Feature(0);
                }));
        }

        internal string Title { get; }
        internal ModelDoc2 Model { get; }
        internal FakeSession? Session { get; set; }
        internal int Stamp { get; set; } = 106;
        internal bool Dirty { get; set; } = true;
        internal double Dimension { get; set; } = 0.01;
        internal List<string> Features { get; } = ["Origin", "Sketch1", "Boss-Extrude1"];
        internal Dictionary<string, string> Properties { get; } = new(StringComparer.Ordinal) { ["Description"] = "fixture" };

        private Feature? Feature(int index) => index >= Features.Count ? null : StandIn.Create<Feature>(
            ("get_Name", _ => Features[index]),
            ("GetFirstDisplayDimension", _ => index == Features.Count - 1 ? Display() : null),
            ("GetNextDisplayDimension", _ => null),
            ("GetFirstSubFeature", _ => null),
            ("GetNextFeature", _ => Feature(index + 1)));

        private DisplayDimension Display() => StandIn.Create<DisplayDimension>(("GetDimension", _ => StandIn.Create<Dimension>(
            ("get_FullName", _ => "D1@" + Features[^1]),
            ("GetSystemValue3", _ => new[] { Dimension }))));

        private CustomPropertyManager PropertyManager(string scope)
        {
            var rows = scope.Length == 0 ? Properties : [];
            return StandIn.Create<CustomPropertyManager>(
                ("GetNames", _ => rows.Keys.ToArray()),
                ("get_Count", _ => rows.Count),
                ("GetType2", _ => 30),
                ("Get6", args =>
                {
                    args[2] = rows[(string)args[0]!];
                    args[3] = rows[(string)args[0]!];
                    args[4] = false;
                    args[5] = false;
                    return 0;
                }));
        }
    }
}
