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
        var journal = JournalDocument.Empty.WithEntry(4242, Start, visible).WithEntry(4242, Start, open);

        store.Save(journal);
        var loaded = store.Load()!;

        Assert.Equal(JournalDocument.CurrentVersion, loaded.Version);
        var section = Assert.Single(loaded.Instances);
        Assert.Equal(4242, section.SwPid);
        Assert.Equal(Start, section.SwStart);
        Assert.Equal(visible, section.Entries[0]);
        var loadedOpen = Assert.IsType<HiddenOpenEntry>(section.Entries[1]);
        Assert.Equal(open.Path, loadedOpen.Path);
        Assert.Equal(open.OpenBefore, loadedOpen.OpenBefore);
        Assert.False(File.Exists(JournalPath + ".tmp"));
    }

    [Fact]
    public void Wire_format_names_entries_by_kind()
    {
        var store = new JournalStore(JournalPath);
        store.Save(JournalDocument.Empty
            .WithEntry(1, Start, new DocumentVisibleEntry("a", Start, 1, false))
            .WithEntry(1, Start, new HiddenOpenEntry("b", Start, @"C:\x.sldprt", [])));

        var json = JsonNode.Parse(File.ReadAllText(JournalPath))!;
        Assert.Equal(2, (int)json["version"]!);
        var section = json["instances"]![0]!;
        Assert.Equal(1, (int)section["swPid"]!);
        Assert.Equal("documentVisible", (string?)section["entries"]![0]!["kind"]);
        Assert.Equal(1, (int)section["entries"]![0]!["type"]!);
        Assert.False((bool)section["entries"]![0]!["old"]!);
        Assert.Equal("hiddenOpen", (string?)section["entries"]![1]!["kind"]);
        Assert.Equal(@"C:\x.sldprt", (string?)section["entries"]![1]!["path"]);
        Assert.Empty(section["entries"]![1]!["openBefore"]!.AsArray());
    }

    [Fact]
    public void A_section_records_its_solidworks_major_and_a_phase_a_section_without_one_still_reads()
    {
        var store = new JournalStore(JournalPath);
        store.Save(JournalDocument.Empty
            .WithEntry(1, Start, new DocumentVisibleEntry("a", Start, 1, false), swMajor: 34)
            .WithEntry(1, Start, new DocumentVisibleEntry("b", Start, 2, false)));
        var json = JsonNode.Parse(File.ReadAllText(JournalPath))!;
        Assert.Equal(34, (int)json["instances"]![0]!["swMajor"]!);
        Assert.Equal(34, store.Load()!.Find(1, Start)!.SwMajor);

        // Phase A wrote no major: it reads as unknown, is written without one, and gets one with its next entry.
        File.WriteAllText(JournalPath, """{"version":2,"instances":[{"swPid":7,"swStart":"2026-11-18T07:59:01+00:00","entries":[{"kind":"documentVisible","id":"v","at":"2026-11-18T07:59:01+00:00","type":1,"old":true}]}]}""");
        var phaseA = store.Load()!;
        Assert.Null(Assert.Single(phaseA.Instances).SwMajor);
        store.Save(phaseA);
        Assert.Null(JsonNode.Parse(File.ReadAllText(JournalPath))!["instances"]![0]!["swMajor"]);
        var started = phaseA.Instances[0].SwStart;
        Assert.Equal(32, phaseA.WithEntry(7, started, new DocumentVisibleEntry("w", started, 2, true), swMajor: 32).Find(7, started)!.SwMajor);
    }

    [Fact]
    public void Save_replaces_the_previous_journal()
    {
        var store = new JournalStore(JournalPath);
        var entry = new DocumentVisibleEntry("a", Start, 1, true);
        store.Save(JournalDocument.Empty.WithEntry(1, Start, entry));
        store.Save(store.Load()!.WithoutEntries(1, Start, ["a"]));
        Assert.Empty(store.Load()!.Instances); // a section left empty goes
    }

    [Fact]
    public void Entries_of_two_instances_coexist_and_only_a_gone_instance_is_dropped()
    {
        var journal = JournalDocument.Empty
            .WithEntry(1, Start, new DocumentVisibleEntry("a", Start, 1, true))
            .WithEntry(2, Start, new DocumentVisibleEntry("b", Start, 1, true))
            .WithEntry(1, Start, new DocumentVisibleEntry("c", Start, 2, true));

        Assert.Equal(["a", "c"], journal.EntriesFor(1, Start).Select(e => e.Id));
        Assert.Equal(["b"], journal.EntriesFor(2, Start).Select(e => e.Id));
        Assert.Empty(journal.EntriesFor(1, Start.AddTicks(1))); // the same id with another start time is another process

        var pruned = journal.WithoutInstances(i => i.SwPid == 2);
        Assert.Equal(["a", "c"], pruned.EntriesFor(1, Start).Select(e => e.Id));
        Assert.Empty(pruned.EntriesFor(2, Start));
        Assert.Same(journal, journal.WithoutInstances(_ => false));
        Assert.Same(journal, journal.WithoutEntries(2, Start, ["a"])); // another instance's id is not touched
    }

    [Fact]
    public void Duplicate_entry_ids_are_refused()
    {
        var journal = JournalDocument.Empty.WithEntry(1, Start, new DocumentVisibleEntry("a", Start, 1, true));
        Assert.Throws<ArgumentException>(() => journal.WithEntry(1, Start, new DocumentVisibleEntry("a", Start, 2, true)));
        Assert.Throws<ArgumentException>(() => journal.WithEntry(2, Start, new DocumentVisibleEntry("a", Start, 2, true)));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("""{"version":2,"instances":[{"swPid":1,"swStart":"2026-11-18T07:59:01+01:00","entries":[{"kind":"teleport","id":"a","at":"2026-11-18T07:59:01+01:00"}]}]}""")]
    [InlineData("""{"version":2,"instances":[{"swPid":1,"entries":[]}]}""")]
    [InlineData("""{"version":2}""")]
    public void Unreadable_journal_is_reported_not_guessed(string content)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(JournalPath, content);
        Assert.Throws<JournalCorruptException>(() => new JournalStore(JournalPath).Load());
    }

    [Theory]
    [InlineData("""{"version":1,"swPid":1,"swStart":"2026-11-18T07:59:01+01:00","entries":[]}""", 1)]
    [InlineData("""{"version":3,"instances":[]}""", 3)]
    public void Another_schema_version_is_told_apart_from_damage(string content, int version)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(JournalPath, content);
        var ex = Assert.Throws<JournalVersionException>(() => new JournalStore(JournalPath).Load());
        Assert.Equal(version, ex.Version);
    }

    [Fact]
    public async Task Save_waits_out_a_reader_that_shares_everything()
    {
        var store = new JournalStore(JournalPath);
        store.Save(Marked(1));
        using var reader = new FileStream(JournalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Assert.Equal(1, store.Load()!.Instances[0].SwPid); // a second reader opens beside the first
        var release = Task.Run(async () =>
        {
            await Task.Delay(150, TestContext.Current.CancellationToken);
            await reader.DisposeAsync();
        }, TestContext.Current.CancellationToken);

        store.Save(Marked(2)); // replacing an open file is refused until it closes
        await release;
        Assert.Equal(2, store.Load()!.Instances[0].SwPid);
    }

    [Fact]
    public void Load_works_while_the_journal_is_open_for_writing_elsewhere()
    {
        var store = new JournalStore(JournalPath);
        store.Save(Marked(3));
        using var writer = new FileStream(JournalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        Assert.Equal(3, store.Load()!.Instances[0].SwPid);
    }

    [Fact]
    public async Task Save_waits_out_a_brief_lock_without_delete_sharing()
    {
        var store = new JournalStore(JournalPath);
        store.Save(Marked(1));
        using var holder = new FileStream(JournalPath, FileMode.Open, FileAccess.Read, FileShare.Read); // a scanner's handle
        var release = Task.Run(async () =>
        {
            await Task.Delay(150, TestContext.Current.CancellationToken);
            await holder.DisposeAsync();
        }, TestContext.Current.CancellationToken);

        store.Save(Marked(4));
        await release;
        Assert.Equal(4, store.Load()!.Instances[0].SwPid);
    }

    [Fact]
    public void Save_gives_up_on_a_lock_that_stays()
    {
        var store = new JournalStore(JournalPath);
        store.Save(Marked(1));
        using var holder = new FileStream(JournalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var ex = Record.Exception(() => store.Save(Marked(5)));
        Assert.True(ex is IOException or UnauthorizedAccessException, $"unexpected {ex?.GetType().Name ?? "success"}");
        Assert.Equal(1, store.Load()!.Instances[0].SwPid);
    }

    [Fact]
    public void Access_denied_while_writing_is_an_io_exception()
    {
        // A folder where the temporary file goes: opening it for writing is refused (access denied).
        Directory.CreateDirectory(JournalPath + ".tmp");
        var ex = Assert.Throws<IOException>(() => new JournalStore(JournalPath).Save(Marked(1)));
        Assert.IsType<UnauthorizedAccessException>(ex.InnerException);
    }

    [Fact]
    public void Delete_removes_the_journal()
    {
        var store = new JournalStore(JournalPath);
        store.Save(Marked(1));
        store.Delete();
        Assert.Null(store.Load());
    }

    // A journal whose one instance section names pid; the store tests use it as a marker.
    private static JournalDocument Marked(int pid) => JournalDocument.Empty.WithEntry(pid, Start, new DocumentVisibleEntry("m" + pid, Start, 1, true));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }
}
