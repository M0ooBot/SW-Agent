using System.Runtime.InteropServices;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Journal;
using SwAgent.Host.Connection;
using SwAgent.Host.Journal;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Journal;

/// <summary>
/// Replay of the entries SPEC/02 §7.2 adds, each against a stand-in: <c>commandInProgress</c>,
/// <c>preference</c> (read back), <c>graphics</c> (only on a document still open), in that order and
/// before <c>documentVisible</c> and the hidden-open sweep; several entries for one setting go back to
/// the oldest one's value.
/// </summary>
public sealed class JournalReplayerSettingsTests : IDisposable
{
    private const string Part = @"C:\Work\part.SLDPRT";
    private static readonly DateTimeOffset Start = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
    private static readonly AttachedInstance Instance = new(42, Start, "34.0.0", new object());
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SwAgent.Host.Tests", Guid.NewGuid().ToString("N"));
    private readonly List<string> _events = [];
    private readonly TestLog _log = new();
    private readonly FakeHiddenDocHost _host;
    private readonly FakeSettings _settings;

    public JournalReplayerSettingsTests()
    {
        _host = new FakeHiddenDocHost(_events);
        _settings = new FakeSettings(_events);
    }

    private JournalStore Store => new(new DataRoot(_root).JournalPath(SlotId.User));

    [Fact]
    public void Settings_go_back_before_visibility_in_the_specified_order_and_the_journal_empties()
    {
        _settings.OpenDocument(Part, views: 2);
        _settings.SetGraphics(Part, GraphicsTarget.View, [false]);
        _settings.CommandInProgress = true;
        _host.Visible[1] = false;
        _events.Clear();
        Seed(
            new GraphicsEntry("g", Start, Part, GraphicsTarget.View, [true, false]),
            new DocumentVisibleEntry("v", Start, 1, true),
            new PreferenceEntry("p", Start, PreferenceType.IntegerValue, 77, PreferenceEntry.ToJson(3)),
            new CommandInProgressEntry("c", Start, false));

        var pass = Replayer().Replay(Instance);

        Assert.Equal(ReplayOutcome.Done, pass.Outcome);
        Assert.Equal(["commandInProgress False", "preference 77 3", "graphics part.SLDPRT View [True,False]", "setVisible 1 True"], _events);
        Assert.Empty(Store.Load()?.EntriesFor(42, Start) ?? []);
        Assert.True(_log.Has("replay.preference"));
    }

    [Fact]
    public void A_created_part_toggle_is_replayed_after_the_scope_cannot_restore_it()
    {
        const PreferenceType type = PreferenceType.Toggle;
        const int id = (int)swUserPreferenceToggle_e.swInputDimValOnCreate;
        var journal = WorkerJournal.Open(Store, Instance.Pid, Start, (_, _) => true, _log,
            TimeProvider.System, swMajor: 34);
        var preference = new JournaledPreferences(_settings, journal);

        Assert.Throws<InvalidOperationException>(() => preference.With(type, id, PreferenceEntry.ToJson(false), () =>
        {
            Assert.False(_settings.GetPreference(type, id).GetBoolean());
            var durable = Assert.IsType<PreferenceEntry>(Assert.Single(Store.Load()!.EntriesFor(Instance.Pid, Start)));
            Assert.Equal(id, durable.Preference);
            Assert.True(durable.Old.GetBoolean());
            _settings.Sticky.Add(id);
        }, TestContext.Current.CancellationToken));

        Assert.False(_settings.GetPreference(type, id).GetBoolean());
        _settings.Sticky.Clear();
        Assert.Equal(ReplayOutcome.Done, Replayer().Replay(Instance).Outcome);
        Assert.True(_settings.GetPreference(type, id).GetBoolean());
        Assert.Empty(Store.Load()!.EntriesFor(Instance.Pid, Start));
    }

    [Fact]
    public void Nested_changes_go_back_to_the_oldest_value()
    {
        Seed(
            new PreferenceEntry("first", Start, PreferenceType.Toggle, 9, PreferenceEntry.ToJson(true)),
            new PreferenceEntry("second", Start.AddSeconds(1), PreferenceType.Toggle, 9, PreferenceEntry.ToJson(false)),
            new CommandInProgressEntry("c1", Start, false),
            new CommandInProgressEntry("c2", Start.AddSeconds(1), true));
        _settings.CommandInProgress = true;
        _events.Clear();

        Assert.Equal(ReplayOutcome.Done, Replayer().Replay(Instance).Outcome);
        Assert.Equal(["commandInProgress False", "preference 9 true"], _events);
        Assert.Empty(Store.Load()?.EntriesFor(42, Start) ?? []);
    }

    [Fact]
    public void A_preference_that_does_not_take_stays_in_the_journal_until_a_later_pass_sets_it()
    {
        _settings.Preferences[(PreferenceType.DoubleValue, 5)] = PreferenceEntry.ToJson(0.75);
        _settings.Sticky.Add(5);
        Seed(new PreferenceEntry("p", Start, PreferenceType.DoubleValue, 5, PreferenceEntry.ToJson(0.25)));
        var replayer = Replayer();

        var pass = replayer.Replay(Instance);

        Assert.Equal(ReplayOutcome.Incomplete, pass.Outcome);
        Assert.Contains("user preference 5 reads 0.75, not 0.25", pass.Summary, StringComparison.Ordinal);
        Assert.Single(Store.Load()!.EntriesFor(42, Start));
        Assert.True(_log.Has("replay.preferenceNotTaken"));

        _settings.Sticky.Clear();
        Assert.Equal(ReplayOutcome.Done, replayer.Replay(Instance).Outcome);
        Assert.Empty(Store.Load()?.EntriesFor(42, Start) ?? []);
    }

    [Fact]
    public void A_command_setting_that_does_not_take_is_retained_until_readback_succeeds()
    {
        _settings.CommandInProgress = true;
        _settings.RejectSets = 1;
        Seed(new CommandInProgressEntry("c", Start, false));
        var replayer = Replayer();

        var pass = replayer.Replay(Instance);

        Assert.Equal(ReplayOutcome.Incomplete, pass.Outcome);
        Assert.Contains("CommandInProgress not set back", pass.Summary, StringComparison.Ordinal);
        Assert.IsType<CommandInProgressEntry>(Assert.Single(Store.Load()!.EntriesFor(42, Start)));

        Assert.Equal(ReplayOutcome.Done, replayer.Replay(Instance).Outcome);
        Assert.False(_settings.CommandInProgress);
        Assert.Empty(Store.Load()!.EntriesFor(42, Start));
    }

    [Fact]
    public void A_closed_document_needs_nothing_and_its_entry_goes()
    {
        Seed(new GraphicsEntry("g", Start, @"C:\Work\closed.SLDPRT", GraphicsTarget.FeatureTree, [true]));

        Assert.Equal(ReplayOutcome.Done, Replayer().Replay(Instance).Outcome);
        Assert.Empty(_events);
        Assert.Empty(Store.Load()?.EntriesFor(42, Start) ?? []);
        Assert.True(_log.Has("replay.graphics"));
    }

    [Fact]
    public void A_solidworks_that_goes_away_ends_the_pass_and_a_failed_call_leaves_its_entry()
    {
        Seed(new CommandInProgressEntry("c", Start, false));
        _settings.ThrowNext = Marshal.GetExceptionForHR(unchecked((int)0x800706BA));
        Assert.Equal(ReplayOutcome.SolidWorksLost, Replayer().Replay(Instance).Outcome);

        _settings.ThrowNext = Marshal.GetExceptionForHR(unchecked((int)0x80004005));
        var pass = Replayer().Replay(Instance);
        Assert.Equal(ReplayOutcome.Incomplete, pass.Outcome);
        Assert.Contains("CommandInProgress not set back", pass.Summary, StringComparison.Ordinal);
        Assert.Single(Store.Load()!.EntriesFor(42, Start));
    }

    [Fact]
    public void Without_a_settings_host_such_entries_are_kept()
    {
        Seed(new CommandInProgressEntry("c", Start, false));
        var pass = new JournalReplayer<FakeDoc>(Provider(), _ => _host, _log, TimeProvider.System).Replay(Instance);
        Assert.Equal(ReplayOutcome.Incomplete, pass.Outcome);
        Assert.Single(Store.Load()!.EntriesFor(42, Start));
    }

    [Fact]
    public void A_preference_entry_of_a_solidworks_that_has_gone_is_replayed_on_the_next_one_attached()
    {
        // SPEC/02 §7.2 (B1 review #9): preferences are the Windows user's, so a change a dead worker and its
        // dead SolidWorks left in the registry is set back on whichever SolidWorks the slot attaches next.
        var gone = new DateTimeOffset(2026, 11, 18, 6, 0, 0, TimeSpan.Zero);
        Store.Save(JournalDocument.Empty
            .WithEntry(41, gone, new PreferenceEntry("p", gone, PreferenceType.Toggle, 9, PreferenceEntry.ToJson(true)), swMajor: 34)
            .WithEntry(41, gone, new CommandInProgressEntry("c", gone, false)));
        _settings.Preferences[(PreferenceType.Toggle, 9)] = PreferenceEntry.ToJson(false); // the change outlived its SolidWorks
        var provider = new InstanceStateProvider(new DataRoot(_root), _log, TimeProvider.System, (pid, _) => pid == 42);
        var replayer = new JournalReplayer<FakeDoc>(provider, _ => _host, _log, TimeProvider.System, settingsFor: _ => _settings);

        Assert.True(replayer.HasEntries(Instance));
        Assert.Equal(ReplayOutcome.Done, replayer.Replay(Instance).Outcome);
        Assert.Equal(["preference 9 true"], _events); // the gone SolidWorks's CommandInProgress went with it
        Assert.Empty(Store.Load()!.Instances);
        Assert.True(_log.Has("journal.preferencesAdopted"));
    }

    [Fact]
    public void A_preference_entry_of_a_gone_solidworks_of_another_major_is_never_replayed_on_this_one()
    {
        // SPEC/02 §7.2: each major keeps its own preferences; a 2024 entry waits for a 2024 SolidWorks.
        var gone = new DateTimeOffset(2026, 11, 18, 6, 0, 0, TimeSpan.Zero);
        Store.Save(JournalDocument.Empty
            .WithEntry(41, gone, new PreferenceEntry("p", gone, PreferenceType.Toggle, 9, PreferenceEntry.ToJson(true)), swMajor: 32));
        _settings.Preferences[(PreferenceType.Toggle, 9)] = PreferenceEntry.ToJson(false); // the 2026 value is the user's own
        var provider = new InstanceStateProvider(new DataRoot(_root), _log, TimeProvider.System, (pid, _) => pid == 42);
        var replayer = new JournalReplayer<FakeDoc>(provider, _ => _host, _log, TimeProvider.System, settingsFor: _ => _settings);

        Assert.False(replayer.HasEntries(Instance)); // Instance is 34.0.0 (2026)
        Assert.Equal(ReplayOutcome.Done, replayer.Replay(Instance).Outcome);
        Assert.Empty(_events);
        Assert.Equal(["p"], Store.Load()!.EntriesFor(41, gone).Select(e => e.Id));
        Assert.True(_log.Has("journal.preferencesWaiting"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private void Seed(params JournalEntry[] entries)
    {
        var journal = JournalDocument.Empty;
        foreach (var entry in entries)
            journal = journal.WithEntry(42, Start, entry);
        Store.Save(journal);
    }

    private InstanceStateProvider Provider() => new(new DataRoot(_root), _log, TimeProvider.System, (_, _) => true);

    private JournalReplayer<FakeDoc> Replayer() => new(Provider(), _ => _host, _log, TimeProvider.System, settingsFor: _ => _settings);
}
