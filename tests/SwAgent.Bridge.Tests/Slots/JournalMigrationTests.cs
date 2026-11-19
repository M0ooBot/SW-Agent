using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Core;
using SwAgent.Core.Journal;
using Xunit;

namespace SwAgent.Bridge.Tests.Slots;

/// <summary>Phase A's journal.json merged into journal\user.json at bridge start (SPEC/02 §7.1).</summary>
public sealed class JournalMigrationTests : IDisposable
{
    private static readonly DateTimeOffset Started = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
    private readonly TempFolder _temp = new();
    private readonly MemoryLog _log = new();

    private DataRoot Root => new(_temp.Path);

    private JournalStore Legacy => new(Root.LegacyJournalPath);

    private JournalStore User => new(Root.JournalPath(SlotId.User));

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Only_an_old_journal_becomes_the_user_slots_and_is_renamed()
    {
        Legacy.Save(JournalDocument.Empty.WithEntry(42, Started, new DocumentVisibleEntry("a", Started, 1, true)));

        Assert.True(JournalMigration.Run(Root, _log));

        Assert.Equal(["a"], User.Load()!.EntriesFor(42, Started).Select(e => e.Id));
        Assert.False(File.Exists(Root.LegacyJournalPath));
        Assert.True(File.Exists(Root.LegacyJournalPath + ".migrated"));
        Assert.True(_log.Has("journal.migrated"));
        Assert.False(JournalMigration.Run(Root, _log)); // done once
    }

    [Fact]
    public void Only_a_new_journal_is_left_as_it_is()
    {
        User.Save(JournalDocument.Empty.WithEntry(42, Started, new CommandInProgressEntry("c", Started, false)));

        Assert.False(JournalMigration.Run(Root, _log));

        Assert.Equal(["c"], User.Load()!.EntriesFor(42, Started).Select(e => e.Id));
        Assert.False(_log.Has("journal.migrated"));
    }

    [Fact]
    public void Both_are_a_union_and_an_instance_in_both_keeps_both_lists_old_first()
    {
        Legacy.Save(JournalDocument.Empty
            .WithEntry(42, Started, new DocumentVisibleEntry("old1", Started, 1, true))
            .WithEntry(7, Started, new HiddenOpenEntry("old2", Started, @"C:\a.SLDASM", [])));
        User.Save(JournalDocument.Empty
            .WithEntry(42, Started, new CommandInProgressEntry("new1", Started, false), swMajor: 34)
            .WithEntry(9, Started, new CommandInProgressEntry("new2", Started, false)));

        Assert.True(JournalMigration.Run(Root, _log));

        var merged = User.Load()!;
        Assert.Equal(["old1", "new1"], merged.EntriesFor(42, Started).Select(e => e.Id));
        Assert.Equal(34, merged.Find(42, Started)!.SwMajor);
        Assert.Equal(["old2"], merged.EntriesFor(7, Started).Select(e => e.Id));
        Assert.Equal(["new2"], merged.EntriesFor(9, Started).Select(e => e.Id));
    }

    [Fact]
    public void A_merge_done_again_after_a_crash_before_the_rename_does_not_double_entries()
    {
        var old = JournalDocument.Empty.WithEntry(42, Started, new DocumentVisibleEntry("a", Started, 1, true));
        Legacy.Save(old);
        User.Save(old); // the merge was written, the rename never happened

        Assert.True(JournalMigration.Run(Root, _log));

        Assert.Equal(["a"], User.Load()!.EntriesFor(42, Started).Select(e => e.Id));
    }

    [Fact]
    public void An_old_journal_that_cannot_be_read_stays_and_is_logged()
    {
        File.WriteAllText(Root.LegacyJournalPath, "not json");

        Assert.False(JournalMigration.Run(Root, _log));

        Assert.True(File.Exists(Root.LegacyJournalPath));
        Assert.True(_log.Has("journal.migrateFailed"));
    }
}
