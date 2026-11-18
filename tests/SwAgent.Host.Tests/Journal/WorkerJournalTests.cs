using SwAgent.Core.Journal;
using SwAgent.Host.Journal;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Journal;

/// <summary>The worker's journal over journal.json: write-ahead, per instance, never destroyed when unreadable.</summary>
public sealed class WorkerJournalTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 18, 7, 59, 1, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SwAgent.Host.Tests", Guid.NewGuid().ToString("N"));
    private readonly TestLog _log = new();

    private string JournalPath => Path.Combine(_dir, "journal.json");

    private JournalStore Store => new(JournalPath);

    [Fact]
    public void Entries_are_on_disk_when_append_returns_and_gone_when_remove_returns()
    {
        var journal = WorkerJournal.Open(Store, 10, Start, _log, TimeProvider.System);
        Assert.False(File.Exists(JournalPath)); // nothing is written until there is something to record

        var visible = new DocumentVisibleEntry("v1", Start, 1, true);
        var open = new HiddenOpenEntry("o1", Start, @"C:\a.sldasm", []);
        journal.Append([visible, open]);
        Assert.Equal([visible.Id, open.Id], Store.Load()!.Entries.Select(e => e.Id));

        journal.Remove(["o1", "not-there"]);
        Assert.Equal(["v1"], Store.Load()!.Entries.Select(e => e.Id));
        journal.Remove(["v1"]);
        Assert.Empty(Store.Load()!.Entries);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void Entries_an_earlier_worker_left_for_the_same_instance_are_kept_and_logged()
    {
        Store.Save(JournalDocument.Empty(10, Start).WithEntry(new DocumentVisibleEntry("left", Start, 2, true)));

        var journal = WorkerJournal.Open(Store, 10, Start, _log, TimeProvider.System);
        journal.Append([new DocumentVisibleEntry("new", Start, 1, true)]);

        Assert.Equal(["left", "new"], Store.Load()!.Entries.Select(e => e.Id));
        Assert.True(_log.Has("journal.pending"));
    }

    [Fact]
    public void Entries_for_another_instance_are_dropped()
    {
        Store.Save(JournalDocument.Empty(10, Start).WithEntry(new DocumentVisibleEntry("old", Start, 2, true)));

        var journal = WorkerJournal.Open(Store, 11, Start, _log, TimeProvider.System);
        Assert.Empty(journal.Entries);
        journal.Append([new DocumentVisibleEntry("new", Start, 1, true)]);

        var saved = Store.Load()!;
        Assert.Equal(11, saved.SwPid);
        Assert.Equal(["new"], saved.Entries.Select(e => e.Id));
        Assert.True(_log.Has("journal.dropped"));
    }

    [Fact]
    public void An_unreadable_journal_is_set_aside_not_destroyed()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(JournalPath, "{ not json");

        var journal = WorkerJournal.Open(Store, 10, Start, _log, TimeProvider.System);

        Assert.Empty(journal.Entries);
        var aside = Assert.Single(Directory.GetFiles(_dir, "journal.corrupt-*.json"));
        Assert.Equal("{ not json", File.ReadAllText(aside));
        Assert.False(File.Exists(JournalPath));
        Assert.True(_log.Has("journal.corrupt"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }
}
