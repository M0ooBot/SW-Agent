using System.Runtime.InteropServices;
using SwAgent.Core.Journal;
using SwAgent.Host.Jobs;
using SwAgent.Host.Journal;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Journal;

public sealed class JobCommandScopeTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("swagent-command-").FullName;
    private readonly FakeSettings _settings = new([]);
    private readonly WorkerJournal _journal;

    public JobCommandScopeTests() =>
        _journal = WorkerJournal.Open(new JournalStore(Path.Combine(_directory, "journal.json")), 42,
            DateTimeOffset.UnixEpoch, (_, _) => true, new TestLog(), TimeProvider.System, swMajor: 34);

    [Theory]
    [InlineData((int)CommandInProgressMode.Off, false, false)]
    [InlineData((int)CommandInProgressMode.Reads, true, false)]
    [InlineData((int)CommandInProgressMode.ReadsAndSnippet, true, true)]
    public void Each_mode_holds_the_flag_over_its_own_part_and_leaves_it_off(int mode, bool reads, bool snippet)
    {
        using (var command = Scope((CommandInProgressMode)mode))
        {
            Assert.False(_settings.CommandInProgress);
            command.HoldReads();
            Assert.Equal(reads, _settings.CommandInProgress);
            command.RunSnippet(() =>
            {
                Assert.Equal(snippet, _settings.CommandInProgress);
                Assert.Equal(snippet ? 1 : 0, _journal.Entries.Count);
            });
            Assert.Equal(reads, _settings.CommandInProgress);
        }

        Assert.False(_settings.CommandInProgress);
        Assert.Empty(_journal.Entries);
    }

    [Fact]
    public void A_flag_that_was_already_on_stays_on()
    {
        _settings.CommandInProgress = true;
        using (var command = Scope(CommandInProgressMode.ReadsAndSnippet))
        {
            command.HoldReads();
            command.RunSnippet(() => Assert.True(_settings.CommandInProgress));
        }

        Assert.True(_settings.CommandInProgress);
        Assert.Empty(_journal.Entries);
    }

    [Theory]
    [InlineData((int)CommandInProgressMode.Reads)]
    [InlineData((int)CommandInProgressMode.ReadsAndSnippet)]
    public void A_snippet_that_sets_the_flag_and_leaves_it_on_does_not_outlive_the_job(int mode)
    {
        using (var command = Scope((CommandInProgressMode)mode))
        {
            command.HoldReads();
            command.RunSnippet(() =>
            {
                _settings.CommandInProgress = false;
                _settings.CommandInProgress = true;
            });
        }

        Assert.False(_settings.CommandInProgress);
        Assert.Empty(_journal.Entries);
    }

    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(OperationCanceledException))]
    [InlineData(typeof(COMException))]
    public void A_snippet_that_fails_is_rethrown_and_the_flag_is_off_after_the_job(Type type)
    {
        var failure = (Exception)Activator.CreateInstance(type)!;
        var thrown = Record.Exception(() =>
        {
            using var command = Scope(CommandInProgressMode.ReadsAndSnippet);
            command.HoldReads();
            command.RunSnippet(() => throw failure);
        });

        Assert.Same(failure, thrown);
        Assert.False(_settings.CommandInProgress);
        Assert.Empty(_journal.Entries);
    }

    [Theory]
    [InlineData((int)CommandInProgressMode.Reads)]
    [InlineData((int)CommandInProgressMode.ReadsAndSnippet)]
    public void A_part_batch_nests_in_the_job_and_the_snippet(int mode)
    {
        using (var command = Scope((CommandInProgressMode)mode))
        {
            command.HoldReads();
            command.RunSnippet(() =>
            {
                using var batch = Batch();
                Assert.True(_settings.CommandInProgress);
                Assert.Single(_journal.Entries);
            });
            using (Batch())
                Assert.True(_settings.CommandInProgress);
            Assert.True(_settings.CommandInProgress);
        }

        Assert.False(_settings.CommandInProgress);
        Assert.Empty(_journal.Entries);
    }

    [Fact]
    public void A_worker_killed_inside_the_snippet_leaves_the_entry_that_replays_the_old_value()
    {
        var command = Scope(CommandInProgressMode.ReadsAndSnippet);
        command.HoldReads();
        command.RunSnippet(() => Assert.False(Assert.IsType<CommandInProgressEntry>(Assert.Single(_journal.Entries)).Old));
    }

    [Fact]
    public void Our_own_reads_inside_the_snippet_hold_the_flag_unless_the_mode_is_off()
    {
        foreach (var mode in new[] { CommandInProgressMode.Off, CommandInProgressMode.Reads })
        {
            using var command = Scope(mode);
            command.HoldReads();
            command.RunSnippet(() =>
            {
                using (command.OwnReads())
                    Assert.Equal(mode != CommandInProgressMode.Off, _settings.CommandInProgress);
                Assert.False(_settings.CommandInProgress);
            });
        }
    }

    [Theory]
    [InlineData(null, (int)CommandInProgressMode.Reads)]
    [InlineData("off\n", (int)CommandInProgressMode.Off)]
    [InlineData("reads", (int)CommandInProgressMode.Reads)]
    [InlineData("reads+snippet", (int)CommandInProgressMode.ReadsAndSnippet)]
    [InlineData("on", (int)CommandInProgressMode.Reads)]
    public void The_setting_is_read_from_the_data_root_and_anything_else_is_the_default(string? content, int expected)
    {
        if (content is not null)
            File.WriteAllText(Path.Combine(_directory, CommandInProgressSetting.FileName), content);

        Assert.Equal((CommandInProgressMode)expected, CommandInProgressSetting.Read(_directory, (_, _) => { }));
    }

    private JobCommandScope Scope(CommandInProgressMode mode) => new(_settings, _journal, mode);

    private JournaledPartBatch Batch() => JournaledPartBatch.Begin(_settings, _journal, "Part1", () => [], () => true, () => { },
        _ => { }, TestContext.Current.CancellationToken, suppressGraphics: false);

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
