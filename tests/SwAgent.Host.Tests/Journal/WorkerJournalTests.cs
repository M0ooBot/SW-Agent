using SwAgent.Core.Journal;
using SwAgent.Host.Journal;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Journal;

/// <summary>
/// The worker's journal over journal.json (DESIGN.md §7.5): write-ahead, entries kept per instance,
/// dropped only for an instance that no longer runs, never destroyed when unreadable.
/// </summary>
public sealed class WorkerJournalTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 18, 7, 59, 1, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SwAgent.Host.Tests", Guid.NewGuid().ToString("N"));
    private readonly TestLog _log = new();
    private readonly HashSet<int> _running = [10];
    private readonly HashSet<int> _unknown = [];

    private string JournalPath => Path.Combine(_dir, "journal.json");

    private JournalStore Store => new(JournalPath);

    [Fact]
    public void Entries_are_on_disk_when_append_returns_and_gone_when_remove_returns()
    {
        var journal = Open(10);
        Assert.False(File.Exists(JournalPath)); // nothing is written until there is something to record

        var visible = new DocumentVisibleEntry("v1", Start, 1, true);
        var open = new HiddenOpenEntry("o1", Start, @"C:\a.sldasm", []);
        journal.Append([visible, open]);
        Assert.Equal([visible.Id, open.Id], Store.Load()!.EntriesFor(10, Start).Select(e => e.Id));

        journal.Remove(["o1", "not-there"]);
        Assert.Equal(["v1"], Store.Load()!.EntriesFor(10, Start).Select(e => e.Id));
        journal.Remove(["v1"]);
        Assert.Empty(Store.Load()!.Instances);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void Entries_an_earlier_worker_left_for_the_same_instance_are_kept_and_logged()
    {
        Store.Save(JournalDocument.Empty.WithEntry(10, Start, new DocumentVisibleEntry("left", Start, 2, true)));

        var journal = Open(10);
        journal.Append([new DocumentVisibleEntry("new", Start, 1, true)]);

        Assert.Equal(["left", "new"], Store.Load()!.EntriesFor(10, Start).Select(e => e.Id));
        Assert.True(_log.Has("journal.pending"));
    }

    [Fact]
    public void Entries_of_another_instance_that_still_runs_are_kept_beside_this_ones()
    {
        _running.Add(11);
        Store.Save(JournalDocument.Empty.WithEntry(11, Start, new DocumentVisibleEntry("other", Start, 2, true)));

        var journal = Open(10);
        Assert.Empty(journal.Entries);
        journal.Append([new DocumentVisibleEntry("mine", Start, 1, true)]);

        var saved = Store.Load()!;
        Assert.Equal(["other"], saved.EntriesFor(11, Start).Select(e => e.Id));
        Assert.Equal(["mine"], saved.EntriesFor(10, Start).Select(e => e.Id));
        Assert.True(_log.Has("journal.otherInstance"));
    }

    [Fact]
    public void Entries_of_an_instance_that_no_longer_runs_are_dropped()
    {
        Store.Save(JournalDocument.Empty
            .WithEntry(12, Start, new DocumentVisibleEntry("gone", Start, 2, true))
            .WithEntry(10, Start.AddHours(-1), new DocumentVisibleEntry("reused-pid", Start, 2, true)));

        var journal = Open(10);
        journal.Append([new DocumentVisibleEntry("mine", Start, 1, true)]);

        var saved = Store.Load()!;
        Assert.Equal([(10, Start)], saved.Instances.Select(i => (i.SwPid, i.SwStart)));
        Assert.True(_log.Has("journal.dropped"));
    }

    [Fact]
    public void Preference_entries_of_an_instance_that_no_longer_runs_are_taken_over_in_time_order()
    {
        // SPEC/02 §7.2: they outlive their instance and are replayed on the next one of its major the slot attaches.
        var gone = new PreferenceEntry("gone-pref", Start.AddMinutes(1), PreferenceType.Toggle, 9, PreferenceEntry.ToJson(true));
        var before = new PreferenceEntry("mine-before", Start, PreferenceType.Toggle, 9, PreferenceEntry.ToJson(true));
        var after = new DocumentVisibleEntry("mine-after", Start.AddMinutes(2), 1, true);
        Store.Save(JournalDocument.Empty
            .WithEntry(12, Start, new DocumentVisibleEntry("gone-visible", Start, 2, true), swMajor: 34)
            .WithEntry(12, Start, gone)
            .WithEntry(10, Start, before)
            .WithEntry(10, Start, after));

        var journal = Open(10);

        Assert.Equal(["mine-before", "gone-pref", "mine-after"], journal.Entries.Select(e => e.Id));
        Assert.True(_log.Has("journal.preferencesAdopted"));
        Assert.True(_log.Has("journal.dropped")); // its DocumentVisible went with it

        journal.Remove(["mine-before", "gone-pref"]);
        var saved = Store.Load()!;
        Assert.Equal([(10, Start)], saved.Instances.Select(i => (i.SwPid, i.SwStart)));
        Assert.Equal(["mine-after"], saved.EntriesFor(10, Start).Select(e => e.Id));
        Assert.Equal(34, saved.Find(10, Start)!.SwMajor);
    }

    [Fact]
    public void Preference_entries_of_another_solidworks_major_wait_for_an_instance_of_that_major()
    {
        // Each major keeps its own preferences (HKCU\Software\SolidWorks\SOLIDWORKS <year>): a 2024 change
        // set back on 2026 would overwrite the user's 2026 value and leave the 2024 one changed.
        Store.Save(JournalDocument.Empty
            .WithEntry(12, Start, new DocumentVisibleEntry("gone-visible", Start, 2, true), swMajor: 32)
            .WithEntry(12, Start, new PreferenceEntry("pref-2024", Start, PreferenceType.Toggle, 9, PreferenceEntry.ToJson(true))));

        var on2026 = Open(10, major: 34);
        Assert.Empty(on2026.Entries);
        Assert.True(_log.Has("journal.preferencesWaiting"));
        Assert.False(_log.Has("journal.preferencesAdopted"));
        Assert.False(_log.Has("journal.otherInstance")); // it is not running: it only waits
        on2026.Append([new DocumentVisibleEntry("mine", Start, 1, true)]);
        var saved = Store.Load()!;
        Assert.Equal(["pref-2024"], saved.EntriesFor(12, Start).Select(e => e.Id)); // the rest went with its SolidWorks
        Assert.Equal(32, saved.Find(12, Start)!.SwMajor);
        Assert.Equal(34, saved.Find(10, Start)!.SwMajor);

        _running.Add(11);
        var on2024 = Open(11, major: 32);
        Assert.Equal(["pref-2024"], on2024.Entries.Select(e => e.Id));
        Assert.True(_log.Has("journal.preferencesAdopted"));
    }

    [Fact]
    public void Preference_entries_of_an_unknown_major_are_kept_not_taken_over()
    {
        // A section without a major cannot be shown to match; neither can an instance whose major is unknown.
        Store.Save(JournalDocument.Empty
            .WithEntry(12, Start, new PreferenceEntry("p-unknown", Start, PreferenceType.Toggle, 9, PreferenceEntry.ToJson(true)))
            .WithEntry(13, Start, new PreferenceEntry("p-34", Start, PreferenceType.Toggle, 9, PreferenceEntry.ToJson(true)), swMajor: 34));

        Assert.Equal(["p-34"], Open(10, major: 34).Entries.Select(e => e.Id));
        Assert.Empty(Open(10, major: null).Entries);
        Assert.Equal(["p-unknown"], Store.Load()!.EntriesFor(12, Start).Select(e => e.Id));
    }

    [Fact]
    public void Preference_entries_of_an_instance_whose_state_is_unknown_stay_with_it()
    {
        _unknown.Add(12);
        Store.Save(JournalDocument.Empty.WithEntry(12, Start, new PreferenceEntry("p", Start, PreferenceType.Toggle, 9, PreferenceEntry.ToJson(true))));

        var journal = Open(10);

        Assert.Empty(journal.Entries);
        Assert.False(_log.Has("journal.preferencesAdopted"));
    }

    [Fact]
    public void An_unreadable_journal_is_set_aside_not_destroyed()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(JournalPath, "{ not json");

        var journal = Open(10);

        Assert.Empty(journal.Entries);
        var aside = Assert.Single(Directory.GetFiles(_dir, "journal.corrupt-*.json"));
        Assert.Equal("{ not json", File.ReadAllText(aside));
        Assert.False(File.Exists(JournalPath));
        Assert.True(_log.Has("journal.corrupt"));
    }

    [Fact]
    public void An_instance_whose_start_time_cannot_be_read_is_kept_and_logged_once()
    {
        _unknown.Add(13);
        Store.Save(JournalDocument.Empty.WithEntry(13, Start, new DocumentVisibleEntry("elevated", Start, 2, true)));
        var reported = new HashSet<(int, DateTimeOffset)>();

        Open(10, reported).Append([new DocumentVisibleEntry("mine", Start, 1, true)]);
        Open(10, reported);

        Assert.Equal(["elevated"], Store.Load()!.EntriesFor(13, Start).Select(e => e.Id));
        Assert.Single(_log.Lines, l => l.StartsWith("journal.instanceUnknown", StringComparison.Ordinal));
    }

    [Fact]
    public void An_older_journal_format_is_moved_aside_as_such_not_as_damage()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(JournalPath, """{"version":1,"swPid":10,"swStart":"2026-11-18T07:59:01+00:00","entries":[]}""");

        Assert.Empty(Open(10).Entries);

        Assert.Single(Directory.GetFiles(_dir, "journal.older-*.json"));
        Assert.True(_log.Has("journal.otherFormat"));
        Assert.False(_log.Has("journal.corrupt"));
    }

    [Fact]
    public void A_process_that_is_not_running_is_gone_and_this_one_is_running()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var started = new DateTimeOffset(self.StartTime.ToUniversalTime(), TimeSpan.Zero);
        Assert.True(WorkerJournal.IsRunning(self.Id, started));
        Assert.False(WorkerJournal.IsRunning(self.Id, started.AddSeconds(-5))); // the id reused by another process
        Assert.False(WorkerJournal.IsRunning(int.MaxValue - 1, started));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    // An instance runs when its pid is in _running and its start time is Start; one in _unknown
    // runs with a start time that cannot be read.
    private WorkerJournal Open(int pid, ISet<(int, DateTimeOffset)>? unknownReported = null, int? major = 34) =>
        WorkerJournal.Open(Store, pid, Start, (p, s) => _unknown.Contains(p) ? null : _running.Contains(p) && s == Start, _log, TimeProvider.System, unknownReported, major);
}
