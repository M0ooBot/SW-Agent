using System.Runtime.InteropServices;
using Microsoft.Extensions.Time.Testing;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Journal;
using SwAgent.Host.Connection;
using SwAgent.Host.Jobs;
using SwAgent.Host.Journal;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Journal;

/// <summary>
/// SPEC/12 "The flag is counted": every <c>true</c> SW-Agent sets is given back with exactly one <c>false</c>, whatever refuses it
/// on the way, and nobody else's is taken. <see cref="FakeSettings"/> counts as SolidWorks does.
/// </summary>
public sealed class CommandFlagCountingTests : IDisposable
{
    private static readonly DateTimeOffset Started = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
    private readonly string _root = Directory.CreateTempSubdirectory("swagent-counted-").FullName;
    private readonly FakeSettings _settings = new([]);
    private readonly TestLog _log = new();

    // Seen live on SolidWorks 2026: a part batch inside the snippet's hold set true over true, and the hold's one false left it on.
    [Theory]
    [InlineData((int)CommandInProgressMode.Off)]
    [InlineData((int)CommandInProgressMode.Reads)]
    [InlineData((int)CommandInProgressMode.ReadsAndSnippet)]
    public void A_part_batch_in_a_snippet_leaves_nothing_behind_in_any_mode(int mode)
    {
        var journal = Open();
        using (JobCommandScope.Begin(_settings, journal, (CommandInProgressMode)mode))
        {
            using (JobCommandScope.Reads())
            {
            }

            JobCommandScope.Snippet(() =>
            {
                using (Batch(journal))
                    Assert.Equal(1, _settings.Holds);
                return 0;
            });
        }

        Assert.Equal(0, _settings.Holds);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void A_reset_refused_once_is_given_at_once()
    {
        var journal = Open();
        var scope = CommandInProgressScope.Enter(_settings, journal)!;
        _settings.RejectSets = 1;

        scope.Dispose();

        Assert.Equal(0, _settings.Holds);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void A_reset_refused_for_a_while_stays_owed_and_is_given_by_a_later_retry()
    {
        var journal = Open();
        var scope = CommandInProgressScope.Enter(_settings, journal)!;
        _settings.RejectSets = 3;
        scope.Dispose();
        Assert.Equal(1, _settings.Holds);
        Assert.False(Assert.IsType<CommandInProgressEntry>(Assert.Single(journal.Entries)).Old);
        Assert.True(_log.Has("journal.commandInProgressLeft"));

        Retry(journal, idle: null); // still refused
        Assert.Equal(1, _settings.Holds);
        Retry(journal, idle: null);

        Assert.Equal(0, _settings.Holds);
        Assert.Empty(journal.Entries);
    }

    // A dialog can stay up for hours and reject the give-back: the idle tick must go on, ever less often, until it is taken.
    [Fact]
    public void An_idle_worker_goes_on_retrying_with_back_off_until_the_false_is_given()
    {
        var journal = Open();
        var time = new FakeTimeProvider();
        var scope = CommandInProgressScope.Enter(_settings, journal)!;
        _settings.RejectSets = int.MaxValue;
        scope.Dispose();

        int Tries(TimeSpan later)
        {
            time.Advance(later);
            var before = _settings.RejectSets;
            Retry(journal, time);
            return before - _settings.RejectSets;
        }

        Assert.Equal(1, Tries(TimeSpan.Zero));
        Assert.Equal(0, Tries(TimeSpan.FromSeconds(4)));
        Assert.Equal(1, Tries(TimeSpan.FromSeconds(1))); // 5 s
        Assert.Equal(0, Tries(TimeSpan.FromSeconds(9)));
        Assert.Equal(1, Tries(TimeSpan.FromSeconds(1))); // 10 s
        for (var minute = 0; minute < 180; minute++)
            Assert.Equal(1, Tries(TimeSpan.FromMinutes(1))); // never more than a minute apart, and never ending
        Assert.Single(journal.Entries);

        _settings.RejectSets = 0;
        time.Advance(TimeSpan.FromMinutes(1));
        Retry(journal, time);

        Assert.Equal(0, _settings.Holds);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void A_job_tries_at_once_whatever_the_idle_back_off_says()
    {
        var journal = Open();
        var time = new FakeTimeProvider();
        var scope = CommandInProgressScope.Enter(_settings, journal)!;
        _settings.RejectSets = int.MaxValue;
        scope.Dispose();
        Retry(journal, time);
        var left = _settings.RejectSets;

        Retry(journal, idle: null);

        Assert.Equal(left - 1, _settings.RejectSets);
        Assert.Single(journal.Entries);
    }

    [Fact]
    public void A_flag_SolidWorks_reset_meanwhile_is_not_given_back_again()
    {
        var events = new List<string>();
        var settings = new FakeSettings(events);
        var journal = Open();
        var scope = CommandInProgressScope.Enter(settings, journal)!;
        settings.CommandInProgress = false; // as an open might
        events.Clear();

        scope.Dispose();

        Assert.Empty(events);
        Assert.Empty(journal.Entries);
    }

    // A Kit save lifts the hold inside a batch and takes a new one: closing the batch must still let the next one open.
    [Fact]
    public void A_second_batch_opens_after_one_with_a_write_inside()
    {
        var journal = Open();
        using (JobCommandScope.Begin(_settings, journal, CommandInProgressMode.ReadsAndSnippet))
        {
            JobCommandScope.Snippet(() =>
            {
                using (Batch(journal))
                {
                    using (JobCommandScope.Write())
                        Assert.Equal(0, _settings.Holds);
                    Assert.Throws<IOException>(() => Batch(journal));
                }

                using (Batch(journal))
                    Assert.Equal(1, _settings.Holds);
                return 0;
            });
        }

        Assert.Equal(0, _settings.Holds);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void A_false_already_given_is_not_given_again_when_only_the_journal_write_failed()
    {
        var path = Path.Combine(_root, "locked.json");
        var journal = WorkerJournal.Open(new JournalStore(path), 42, Started, (_, _) => true, _log, TimeProvider.System, swMajor: 34);
        var scope = CommandInProgressScope.Enter(_settings, journal)!;
        _settings.AddForeignHold();

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            scope.Dispose();
        Assert.Equal(1, _settings.Holds); // ours is given, theirs stays
        Assert.Single(journal.Entries);
        Assert.True(CommandInProgressScope.HasAbandoned(journal));
        Assert.False(CommandInProgressScope.OwesFalse(journal)); // only the entry is left to remove
        Retry(journal, idle: null);

        Assert.Equal(1, _settings.Holds);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void A_refused_true_owes_nothing_even_when_another_holder_comes_meanwhile()
    {
        var events = new List<string>();
        var settings = new FakeSettings(events) { RejectSets = 1 };
        settings.OnReject = settings.AddForeignHold;
        var journal = Open();

        Assert.Null(CommandInProgressScope.Enter(settings, journal));

        Assert.Equal(1, settings.Holds);
        Assert.Empty(events);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void A_batch_whose_true_was_refused_gives_nothing_back()
    {
        _settings.RejectSets = 1;
        _settings.OnReject = _settings.AddForeignHold;
        var journal = Open();

        Assert.ThrowsAny<COMException>(() => Batch(journal));

        Assert.Equal(1, _settings.Holds);
        Assert.Empty(journal.Entries);
    }

    // A normal install (mode off): a rejected give-back after Kit.Batch must not wait for a new worker.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_batch_give_back_refused_in_mode_off_is_retried_by_this_worker(bool job)
    {
        var journal = Open();
        using var scope = job ? JobCommandScope.Begin(_settings, journal, CommandInProgressMode.Off) : null;
        var batch = Batch(journal);
        _settings.RejectSets = 1;
        Assert.Throws<AggregateException>(batch.Dispose);
        Assert.Equal(1, _settings.Holds);

        Retry(journal, new FakeTimeProvider());

        Assert.Equal(0, _settings.Holds);
        Assert.Empty(journal.Entries);
    }

    [Theory]
    [InlineData(2, 1)] // the dead worker's and an add-in's: only the dead worker's goes
    [InlineData(1, 0)]
    [InlineData(0, 0)] // SolidWorks let go of it by itself (spike 6)
    public void A_new_worker_gives_back_the_one_a_killed_worker_held(int holds, int left)
    {
        var data = new DataRoot(_root);
        var instance = new AttachedInstance(42, Started, "34.0.0", new object());
        var killed = new InstanceStateProvider(data, _log, TimeProvider.System, (_, _) => true).For(instance).Journal;
        _ = killed.BeforeCommandInProgress(false); // the process died holding it
        for (var i = 0; i < holds; i++)
            _settings.CommandInProgress = true;
        var states = new InstanceStateProvider(data, _log, TimeProvider.System, (_, _) => true);
        var replayer = new JournalReplayer<FakeDoc>(states, _ => new FakeHiddenDocHost([]), _log, TimeProvider.System, settingsFor: _ => _settings);

        Assert.Equal(ReplayOutcome.Done, replayer.Replay(instance).Outcome);

        Assert.Equal(left, _settings.Holds);
        Assert.Empty(states.For(instance).Journal.Entries);
    }

    private JournaledPartBatch Batch(WorkerJournal journal) => JournaledPartBatch.Begin(_settings, journal, "Part1", () => [],
        () => true, () => { }, _ => { }, CancellationToken.None, suppressGraphics: false);

    private void Retry(WorkerJournal journal, TimeProvider? idle) =>
        CommandInProgressScope.RetryAbandoned(_ => new InstanceState(journal, null!, null!),
            new AttachedInstance(42, Started, "34.0.0", StandIn.Create<ISldWorks>()), _ => _settings, idle);

    private WorkerJournal Open() => WorkerJournal.Open(new JournalStore(Path.Combine(_root, Guid.NewGuid().ToString("N") + ".json")),
        42, Started, (_, _) => true, _log, TimeProvider.System, swMajor: 34);

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
