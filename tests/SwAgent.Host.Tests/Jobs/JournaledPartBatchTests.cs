using SwAgent.Core.Journal;
using SwAgent.Host.Jobs;
using SwAgent.Host.Journal;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class JournaledPartBatchTests : IDisposable
{
    private const string Doc = @"C:\Private\detached-part";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SwAgentBatch-" + Guid.NewGuid().ToString("N"));
    private static readonly RebuildIssue Old = new("Old", "Cut", 45, Warning: false);
    private static readonly RebuildIssue Warning = new("Warning", "Extrusion", 23, Warning: true);

    [Fact]
    public void A_batch_journals_all_settings_rebuilds_once_and_reports_only_new_diagnostics()
    {
        var store = new JournalStore(Path.Combine(_directory, "journal.json"));
        var journal = Open(store);
        var commands = new List<string>();
        var settings = new FakeSettings(commands) { Snapshot = () => store.Load()!.Instances.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        settings.OpenDocument(Doc);
        var originalViews = settings.Documents[Doc][GraphicsTarget.View];
        originalViews[1] = false;
        var rebuilds = 0;
        RebuildIssue[]? findings = null;
        var batch = JournaledPartBatch.Begin(settings, journal, Doc,
            () => rebuilds == 0 ? [Old] : [Old, Warning], () => { rebuilds++; return false; }, () => { },
            reported => findings = reported, TestContext.Current.CancellationToken);
        Assert.True(settings.CommandInProgress);
        Assert.Equal([false, false], settings.GetGraphics(Doc, GraphicsTarget.View));
        Assert.Equal(4, journal.Entries.Count);
        batch.Dispose();
        batch.Dispose();
        Assert.Equal(1, rebuilds);
        Assert.NotNull(findings);
        Assert.Equal([Warning], findings);
        Assert.False(settings.CommandInProgress);
        Assert.Equal([true, false], settings.GetGraphics(Doc, GraphicsTarget.View));
        Assert.Equal([true], settings.GetGraphics(Doc, GraphicsTarget.FeatureTree));
        Assert.Equal([true], settings.GetGraphics(Doc, GraphicsTarget.FeatureTreeWindow));
        Assert.All(commands, command => Assert.EndsWith(" | 1", command, StringComparison.Ordinal));
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void An_untitled_batch_changes_only_the_journaled_command_flag()
    {
        var store = new JournalStore(Path.Combine(_directory, "journal.json"));
        var journal = Open(store);
        var commands = new List<string>();
        // Unlike a saved part, the untitled study needs no path or title lookup for graphics.
        var settings = new FakeSettings(commands) { Snapshot = () => Assert.IsType<CommandInProgressEntry>(
            Assert.Single(store.Load()!.EntriesFor(42, DateTimeOffset.UnixEpoch))).Old.ToString() };
        var rebuilt = false;
        var completed = false;
        using (JournaledPartBatch.Begin(settings, journal, "Part1", () => [], () => rebuilt = true, () => { },
            _ => completed = true, TestContext.Current.CancellationToken, suppressGraphics: false))
        {
            Assert.True(settings.CommandInProgress);
            Assert.False(rebuilt);
        }

        Assert.True(rebuilt);
        Assert.True(completed);
        Assert.False(settings.CommandInProgress);
        Assert.Equal(["commandInProgress True | False", "commandInProgress False | False"], commands);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void A_created_part_batch_refuses_to_inherit_an_unrestored_command_flag()
    {
        var store = new JournalStore(Path.Combine(_directory, "journal.json"));
        var journal = Open(store);
        var settings = new FakeSettings([]);
        var batch = JournaledPartBatch.Begin(settings, journal, "Part1", () => [], () => true, () => { },
            _ => { }, TestContext.Current.CancellationToken, suppressGraphics: false);
        settings.RejectSets = 2; // the batch's own give-back, and the retry the next batch makes
        var primary = new IOException("The script failed.");
        var failure = Assert.Throws<AggregateException>(() => batch.Abort(primary));
        Assert.Same(primary, failure.InnerExceptions[0]);
        Assert.True(settings.CommandInProgress);
        var obligation = Assert.IsType<CommandInProgressEntry>(Assert.Single(journal.Entries));
        Assert.False(obligation.Old);

        var refusal = Assert.Throws<IOException>(() =>
            JournaledPartBatch.Begin(settings, journal, "Part2",
                () => throw new Xunit.Sdk.XunitException("The new batch must not read a baseline."),
                () => throw new Xunit.Sdk.XunitException("The new batch must not rebuild."),
                () => { }, _ => { }, TestContext.Current.CancellationToken, suppressGraphics: false));

        Assert.Contains("still needs to be restored", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(obligation, Assert.Single(journal.Entries));
        Assert.Equal(obligation, Assert.Single(store.Load()!.EntriesFor(42, DateTimeOffset.UnixEpoch)));
    }

    [Fact]
    public void A_hidden_part_leaves_the_inapplicable_tree_window_alone()
    {
        var journal = Open(new JournalStore(Path.Combine(_directory, "journal.json")));
        var settings = new FakeSettings([]);
        settings.OpenDocument(Doc);
        using (JournaledPartBatch.Begin(settings, journal, Doc, () => [], () => true, () => { }, _ => { },
            TestContext.Current.CancellationToken, hasTreeWindow: false))
        {
            Assert.Equal([true], settings.GetGraphics(Doc, GraphicsTarget.FeatureTreeWindow));
            Assert.Equal([false], settings.GetGraphics(Doc, GraphicsTarget.FeatureTree));
            Assert.Equal(3, journal.Entries.Count);
        }
        Assert.False(settings.CommandInProgress);
        Assert.Equal([true], settings.GetGraphics(Doc, GraphicsTarget.FeatureTree));
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void A_new_error_stops_completion_even_when_it_matches_an_existing_error_and_restores_every_setting()
    {
        var journal = Open(new JournalStore(Path.Combine(_directory, "journal.json")));
        var settings = new FakeSettings([]);
        settings.OpenDocument(Doc);
        var rebuilt = false;
        var batch = JournaledPartBatch.Begin(settings, journal, Doc,
            () => rebuilt ? [Old, Old] : [Old], () => { rebuilt = true; return true; }, () => { },
            _ => throw new Xunit.Sdk.XunitException("A new rebuild error must not authorize saving."), TestContext.Current.CancellationToken);
        var error = Assert.Throws<IOException>(batch.Dispose);
        Assert.Contains("added an error on feature 'Old'", error.Message, StringComparison.Ordinal);
        Assert.False(settings.CommandInProgress);
        Assert.Equal([true, true], settings.GetGraphics(Doc, GraphicsTarget.View));
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void An_unexplained_unsuccessful_rebuild_refuses_save_and_restores_settings()
    {
        var journal = Open(new JournalStore(Path.Combine(_directory, "journal.json")));
        var settings = new FakeSettings([]);
        settings.OpenDocument(Doc);
        var batch = JournaledPartBatch.Begin(settings, journal, Doc, () => [], () => false, () => { },
            _ => throw new Xunit.Sdk.XunitException("An uncertain rebuild must not authorize saving."), TestContext.Current.CancellationToken);
        var failure = Assert.Throws<IOException>(batch.Dispose);
        Assert.Contains("did not confirm the rebuild", failure.Message, StringComparison.Ordinal);
        Assert.False(settings.CommandInProgress);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void A_restore_failure_leaves_only_its_entry_and_restores_other_settings()
    {
        var journal = Open(new JournalStore(Path.Combine(_directory, "journal.json")));
        var settings = new FakeSettings([]);
        settings.OpenDocument(Doc);
        var batch = JournaledPartBatch.Begin(settings, journal, Doc, () => [], () =>
        {
            settings.ThrowNext = new IOException("Feature tree window restoration failed.");
            return true;
        }, () => { }, _ => throw new Xunit.Sdk.XunitException("An incomplete restore must not authorize saving."),
            TestContext.Current.CancellationToken);
        var failure = Assert.Throws<AggregateException>(batch.Dispose);
        Assert.Contains("Feature tree window restoration failed.", Assert.Single(failure.InnerExceptions).Message, StringComparison.Ordinal);
        Assert.False(settings.CommandInProgress);
        Assert.Equal([true], settings.GetGraphics(Doc, GraphicsTarget.FeatureTree));
        Assert.Equal(GraphicsTarget.FeatureTreeWindow, Assert.IsType<GraphicsEntry>(Assert.Single(journal.Entries)).Target);
    }

    [Fact]
    public void A_command_only_batch_leaves_graphics_alone_and_restores_command_when_rebuild_is_refused()
    {
        var journal = Open(new JournalStore(Path.Combine(_directory, "journal.json")));
        var settings = new FakeSettings([]);
        settings.OpenDocument(Doc);
        var batch = JournaledPartBatch.Begin(settings, journal, Doc, () => [],
            () => throw new IOException("Input hold released."), () => { },
            _ => throw new Xunit.Sdk.XunitException("A refused rebuild must not complete."),
            TestContext.Current.CancellationToken, suppressGraphics: false);

        Assert.True(settings.CommandInProgress);
        Assert.IsType<CommandInProgressEntry>(Assert.Single(journal.Entries));
        Assert.Equal([true, true], settings.GetGraphics(Doc, GraphicsTarget.View));
        Assert.Equal("Input hold released.", Assert.Throws<IOException>(batch.Dispose).Message);
        Assert.False(settings.CommandInProgress);
        Assert.Empty(journal.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Aborting_an_escaped_batch_skips_rebuild_and_preserves_script_and_restore_failures(bool restoreFails)
    {
        var journal = Open(new JournalStore(Path.Combine(_directory, "journal.json")));
        var settings = new FakeSettings([]);
        var batch = JournaledPartBatch.Begin(settings, journal, Doc, () => [],
            () => throw new Xunit.Sdk.XunitException("An escaped scope must not rebuild."), () => { },
            _ => throw new Xunit.Sdk.XunitException("An escaped scope must not complete."),
            TestContext.Current.CancellationToken, suppressGraphics: false);
        var primary = new IOException("Script failed.");

        if (restoreFails)
        {
            var cleanup = new IOException("CommandInProgress restoration failed.");
            settings.ThrowNext = cleanup;
            Assert.Equal([primary, cleanup], Assert.Throws<AggregateException>(() => batch.Abort(primary)).InnerExceptions);
            Assert.IsType<CommandInProgressEntry>(Assert.Single(journal.Entries));
        }
        else
        {
            Assert.Same(primary, Assert.Throws<IOException>(() => batch.Abort(primary)));
            Assert.False(settings.CommandInProgress);
            Assert.Empty(journal.Entries);
        }

        batch.Dispose();
    }

    private static WorkerJournal Open(JournalStore store) => WorkerJournal.Open(store, 42, DateTimeOffset.UnixEpoch,
        (_, _) => true, new TestLog(), TimeProvider.System, swMajor: 34);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
