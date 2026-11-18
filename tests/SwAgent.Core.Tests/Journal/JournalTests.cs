using System.Text.Json.Nodes;
using SwAgent.Core.Journal;
using Xunit;

namespace SwAgent.Core.Tests.Journal;

/// <summary>The Phase A journal subset (SPEC/01 §6) and its write-by-replace store.</summary>
public sealed class JournalTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 18, 7, 59, 1, 234, TimeSpan.FromHours(1));
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SwAgent.Tests", Guid.NewGuid().ToString("N"));

    private string JournalPath => Path.Combine(_dir, "journal.json");

    [Fact]
    public void Missing_journal_loads_as_null() =>
        Assert.Null(new JournalStore(JournalPath).Load());

    [Fact]
    public void Journal_round_trips_through_the_store()
    {
        var store = new JournalStore(JournalPath);
        var visible = new DocumentVisibleEntry(JournalEntry.NewId(), Start.AddSeconds(5), 2, true);
        var open = new HiddenOpenEntry(JournalEntry.NewId(), Start.AddSeconds(6), @"C:\Work\a.SLDASM", [@"C:\Work\open.SLDPRT"]);
        var journal = JournalDocument.Empty(4242, Start).WithEntry(visible).WithEntry(open);

        store.Save(journal);
        var loaded = store.Load()!;

        Assert.Equal(JournalDocument.CurrentVersion, loaded.Version);
        Assert.Equal(4242, loaded.SwPid);
        Assert.Equal(Start, loaded.SwStart);
        Assert.Equal(visible, loaded.Entries[0]);
        var loadedOpen = Assert.IsType<HiddenOpenEntry>(loaded.Entries[1]);
        Assert.Equal(open.Path, loadedOpen.Path);
        Assert.Equal(open.OpenBefore, loadedOpen.OpenBefore);
        Assert.False(File.Exists(JournalPath + ".tmp"));
    }

    [Fact]
    public void Wire_format_names_entries_by_kind()
    {
        var store = new JournalStore(JournalPath);
        store.Save(JournalDocument.Empty(1, Start)
            .WithEntry(new DocumentVisibleEntry("a", Start, 1, false))
            .WithEntry(new HiddenOpenEntry("b", Start, @"C:\x.sldprt", [])));

        var json = JsonNode.Parse(File.ReadAllText(JournalPath))!;
        Assert.Equal(1, (int)json["version"]!);
        Assert.Equal(1, (int)json["swPid"]!);
        Assert.Equal("documentVisible", (string?)json["entries"]![0]!["kind"]);
        Assert.Equal(1, (int)json["entries"]![0]!["type"]!);
        Assert.False((bool)json["entries"]![0]!["old"]!);
        Assert.Equal("hiddenOpen", (string?)json["entries"]![1]!["kind"]);
        Assert.Equal(@"C:\x.sldprt", (string?)json["entries"]![1]!["path"]);
        Assert.Empty(json["entries"]![1]!["openBefore"]!.AsArray());
    }

    [Fact]
    public void Save_replaces_the_previous_journal()
    {
        var store = new JournalStore(JournalPath);
        var entry = new DocumentVisibleEntry("a", Start, 1, true);
        store.Save(JournalDocument.Empty(1, Start).WithEntry(entry));
        store.Save(store.Load()!.WithoutEntry("a"));
        Assert.Empty(store.Load()!.Entries);
    }

    [Fact]
    public void Entries_for_another_instance_are_dropped()
    {
        var journal = JournalDocument.Empty(1, Start).WithEntry(new DocumentVisibleEntry("a", Start, 1, true));
        Assert.Same(journal, journal.ForInstance(1, Start));
        Assert.Empty(journal.ForInstance(2, Start).Entries);
        Assert.Empty(journal.ForInstance(1, Start.AddTicks(1)).Entries);
        Assert.Equal(2, journal.ForInstance(2, Start).SwPid);
    }

    [Fact]
    public void Duplicate_entry_ids_are_refused()
    {
        var journal = JournalDocument.Empty(1, Start).WithEntry(new DocumentVisibleEntry("a", Start, 1, true));
        Assert.Throws<ArgumentException>(() => journal.WithEntry(new DocumentVisibleEntry("a", Start, 2, true)));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("""{"version":2,"swPid":1,"swStart":"2026-11-18T07:59:01+01:00","entries":[]}""")]
    [InlineData("""{"version":1,"swPid":1,"swStart":"2026-11-18T07:59:01+01:00","entries":[{"kind":"teleport","id":"a","at":"2026-11-18T07:59:01+01:00"}]}""")]
    [InlineData("""{"version":1,"swPid":1,"entries":[]}""")]
    public void Unreadable_journal_is_reported_not_guessed(string content)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(JournalPath, content);
        Assert.Throws<JournalCorruptException>(() => new JournalStore(JournalPath).Load());
    }

    [Fact]
    public async Task Save_waits_out_a_reader_that_shares_everything()
    {
        var store = new JournalStore(JournalPath);
        store.Save(JournalDocument.Empty(1, Start));
        using var reader = new FileStream(JournalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Assert.Equal(1, store.Load()!.SwPid); // a second reader opens beside the first
        var release = Task.Run(async () =>
        {
            await Task.Delay(150, TestContext.Current.CancellationToken);
            await reader.DisposeAsync();
        }, TestContext.Current.CancellationToken);

        store.Save(JournalDocument.Empty(2, Start)); // replacing an open file is refused until it closes
        await release;
        Assert.Equal(2, store.Load()!.SwPid);
    }

    [Fact]
    public void Load_works_while_the_journal_is_open_for_writing_elsewhere()
    {
        var store = new JournalStore(JournalPath);
        store.Save(JournalDocument.Empty(3, Start));
        using var writer = new FileStream(JournalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        Assert.Equal(3, store.Load()!.SwPid);
    }

    [Fact]
    public async Task Save_waits_out_a_brief_lock_without_delete_sharing()
    {
        var store = new JournalStore(JournalPath);
        store.Save(JournalDocument.Empty(1, Start));
        using var holder = new FileStream(JournalPath, FileMode.Open, FileAccess.Read, FileShare.Read); // a scanner's handle
        var release = Task.Run(async () =>
        {
            await Task.Delay(150, TestContext.Current.CancellationToken);
            await holder.DisposeAsync();
        }, TestContext.Current.CancellationToken);

        store.Save(JournalDocument.Empty(4, Start));
        await release;
        Assert.Equal(4, store.Load()!.SwPid);
    }

    [Fact]
    public void Save_gives_up_on_a_lock_that_stays()
    {
        var store = new JournalStore(JournalPath);
        store.Save(JournalDocument.Empty(1, Start));
        using var holder = new FileStream(JournalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var ex = Record.Exception(() => store.Save(JournalDocument.Empty(5, Start)));
        Assert.True(ex is IOException or UnauthorizedAccessException, $"unexpected {ex?.GetType().Name ?? "success"}");
        Assert.Equal(1, store.Load()!.SwPid);
    }

    [Fact]
    public void Delete_removes_the_journal()
    {
        var store = new JournalStore(JournalPath);
        store.Save(JournalDocument.Empty(1, Start));
        store.Delete();
        Assert.Null(store.Load());
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }
}
