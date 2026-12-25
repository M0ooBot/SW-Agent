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

        Retry(journal, idleLimit: TimeSpan.FromHours(1)); // still refused
        Assert.Equal(1, _settings.Holds);
        Retry(journal, idleLimit: TimeSpan.FromHours(1));

        Assert.Equal(0, _settings.Holds);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void A_reset_refused_for_good_ends_the_idle_retries_but_not_the_jobs_and_keeps_its_entry()
    {
        var journal = Open();
        var scope = CommandInProgressScope.Enter(_settings, journal)!;
        _settings.RejectSets = int.MaxValue;
        scope.Dispose();
        var left = _settings.RejectSets;

        Retry(journal, idleLimit: TimeSpan.Zero);
        Assert.Equal(left, _settings.RejectSets); // nothing asked any more while idle
        Retry(journal, idleLimit: null);

        Assert.Equal(left - 1, _settings.RejectSets);
        Assert.True(CommandInProgressScope.HasAbandoned(journal));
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

    private void Retry(WorkerJournal journal, TimeSpan? idleLimit) =>
        CommandInProgressScope.RetryAbandoned(_ => new InstanceState(journal, null!, null!),
            new AttachedInstance(42, Started, "34.0.0", StandIn.Create<ISldWorks>()), _ => _settings, idleLimit);

    private WorkerJournal Open() => WorkerJournal.Open(new JournalStore(Path.Combine(_root, Guid.NewGuid().ToString("N") + ".json")),
        42, Started, (_, _) => true, _log, TimeProvider.System, swMajor: 34);

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
