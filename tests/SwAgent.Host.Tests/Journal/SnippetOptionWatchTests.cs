using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Host.Connection;
using SwAgent.Host.Journal;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Journal;

/// <summary>The watched per-user options around a snippet, and the retry of an option that did not go back.</summary>
public sealed class SnippetOptionWatchTests : IDisposable
{
    private const int Dimension = (int)swUserPreferenceToggle_e.swInputDimValOnCreate;
    private static readonly DateTimeOffset Start = new(2026, 12, 25, 8, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SwAgent.Host.Tests", Guid.NewGuid().ToString("N"));
    private readonly List<JobFinding> _findings = [];
    private readonly TestLog _log = new();
    private readonly FakeSettings _settings = new([]);
    private readonly WorkerJournal _journal;

    public SnippetOptionWatchTests()
    {
        _journal = WorkerJournal.Open(new JournalStore(new DataRoot(_root).JournalPath(SlotId.User)), 42, Start, (_, _) => true, _log,
            TimeProvider.System, swMajor: 34);
        foreach (var option in WatchedOptions.All)
            Set(option.Type, option.Id, option.Type == PreferenceType.Toggle ? PreferenceEntry.ToJson(true) : PreferenceEntry.ToJson(1));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private void Set(PreferenceType type, int id, System.Text.Json.JsonElement value) => _settings.SetPreference(type, id, value);

    private bool DimensionPrompt => _settings.GetPreference(PreferenceType.Toggle, Dimension).GetBoolean();

    private void Run(Action snippet) => RunCancellable(snippet, TestContext.Current.CancellationToken);

    private void RunCancellable(Action snippet, CancellationToken cancel)
    {
        using var watch = SnippetOptionWatch.Begin(() => _settings, () => _journal, _findings.Add);
        SnippetOptionWatch.Around(snippet, cancel);
    }

    private void TurnOff() => Set(PreferenceType.Toggle, Dimension, PreferenceEntry.ToJson(false));

    [Fact]
    public void A_snippet_that_changes_nothing_reports_nothing_and_leaves_no_entry()
    {
        Run(() => Assert.Equal(WatchedOptions.All.Length, _journal.Entries.OfType<PreferenceEntry>().Count(entry => entry.Watch)));

        Assert.Empty(_findings);
        Assert.Empty(_journal.Entries);
    }

    [Fact]
    public void A_raw_change_is_reported_with_both_values_and_left()
    {
        Run(TurnOff);

        var finding = Assert.Single(_findings);
        Assert.Equal(JobFinding.UserOptionChanged, finding.Kind);
        Assert.Contains("'Input dimension value' from on to off", finding.Detail, StringComparison.Ordinal);
        Assert.Contains("Tools > Options > System Options > General", finding.Detail, StringComparison.Ordinal);
        Assert.False(DimensionPrompt);
        Assert.Empty(_journal.Entries);
    }

    [Fact]
    public void A_snippet_that_throws_has_its_change_put_back()
    {
        Assert.Throws<IOException>(() => Run(() =>
        {
            TurnOff();
            throw new IOException("failed");
        }));

        Assert.True(DimensionPrompt);
        Assert.Contains("put it back to on", Assert.Single(_findings).Detail, StringComparison.Ordinal);
        Assert.Empty(_journal.Entries);
    }

    [Fact]
    public void A_cancelled_snippet_has_its_change_put_back()
    {
        using var cancel = new CancellationTokenSource();

        RunCancellable(() =>
        {
            TurnOff();
            cancel.Cancel();
        }, cancel.Token);

        Assert.True(DimensionPrompt);
        Assert.Contains("put it back", Assert.Single(_findings).Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_put_back_that_does_not_take_is_owed_and_retried_until_it_does()
    {
        Assert.Throws<IOException>(() => Run(() =>
        {
            TurnOff();
            _settings.Sticky.Add(Dimension);
            throw new IOException("failed");
        }));

        var owed = Assert.IsType<PreferenceEntry>(Assert.Single(_journal.Entries));
        Assert.True(owed.Owed);
        Assert.Contains("'Input dimension value' was on", owed.Says, StringComparison.Ordinal);

        var instance = new AttachedInstance(42, Start, "34.0.0", StandIn.Create<SolidWorks.Interop.sldworks.ISldWorks>());
        InstanceState State(AttachedInstance _) => new(_journal, new(), new());
        PreferenceRestore.Retry(State, instance, _ => _settings);
        Assert.Single(_journal.Entries);

        _settings.Sticky.Clear();
        PreferenceRestore.Retry(State, instance, _ => _settings);

        Assert.True(DimensionPrompt);
        Assert.Empty(_journal.Entries);
    }

    [Fact]
    public void A_dead_workers_snippet_option_is_put_back_by_the_replay_and_said()
    {
        _journal.BeforeSnippetOptions([(PreferenceType.Toggle, Dimension, PreferenceEntry.ToJson(true))]);
        TurnOff();
        var states = new InstanceStateProvider(new DataRoot(_root), _log, TimeProvider.System, (_, _) => true);
        var replayer = new JournalReplayer<FakeDoc>(states, _ => new FakeHiddenDocHost([]), _log, TimeProvider.System,
            settingsFor: _ => _settings);

        var pass = replayer.Replay(new AttachedInstance(42, Start, "34.0.0", new object()));

        Assert.Equal(ReplayOutcome.Done, pass.Outcome);
        Assert.True(DimensionPrompt);
        Assert.Contains(pass.Report!, line => line.Contains("'Input dimension value' was put back to on", StringComparison.Ordinal));
    }
}
