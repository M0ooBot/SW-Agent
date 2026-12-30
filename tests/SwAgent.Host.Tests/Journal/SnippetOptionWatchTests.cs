using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Journal;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Jobs;
using SwAgent.Host.Journal;
using SwAgent.Host.Query;
using SwAgent.Host.Sta;
using SwAgent.Host.Tests.Query;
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

    private void Set(PreferenceType type, int id, JsonElement value) => _settings.SetPreference(type, id, value);

    private static Exception Rejected() => Marshal.GetExceptionForHR(unchecked((int)0x80010001))!;

    private static AttachedInstance Attached() => new(42, Start, "34.0.0", StandIn.Create<ISldWorks>());

    private InstanceState State(AttachedInstance _) => new(_journal, new(), new());

    private void RetryNow() => PreferenceRestore.Retry(State, Attached(), _ => _settings);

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

        RetryNow();
        Assert.Single(_journal.Entries);

        _settings.Sticky.Clear();
        RetryNow();

        Assert.True(DimensionPrompt);
        Assert.Empty(_journal.Entries);
    }

    [Fact]
    public void The_entries_of_a_snippet_that_succeeded_are_gone_before_anything_is_told()
    {
        var left = -1;
        using var watch = SnippetOptionWatch.Begin(() => _settings, () => _journal, _ => left = _journal.Entries.Count);

        SnippetOptionWatch.Around(TurnOff, TestContext.Current.CancellationToken);

        Assert.Equal(0, left);
    }

    // A snippet that succeeded, whose entries cannot be removed: the journal refuses the write.
    private void SucceedWithoutRemoval()
    {
        var file = new DataRoot(_root).JournalPath(SlotId.User);
        Run(() =>
        {
            TurnOff();
            File.SetAttributes(file, FileAttributes.ReadOnly);
        });
        Assert.NotEmpty(_journal.Entries);
        File.SetAttributes(file, FileAttributes.Normal);
    }

    [Fact]
    public void Entries_that_could_not_be_removed_are_removed_later_and_never_set_back()
    {
        SucceedWithoutRemoval();

        RetryNow();

        Assert.False(DimensionPrompt);
        Assert.Empty(_journal.Entries);
    }

    [Fact]
    public void A_replay_removes_finished_entries_without_setting_the_option()
    {
        SucceedWithoutRemoval();
        var states = new InstanceStateProvider(new DataRoot(_root), _log, TimeProvider.System, (_, _) => true);
        var replayer = new JournalReplayer<FakeDoc>(states, _ => new FakeHiddenDocHost([]), _log, TimeProvider.System,
            settingsFor: _ => _settings);
        var attached = new AttachedInstance(42, Start, "34.0.0", new object());

        var pass = replayer.Replay(attached);

        Assert.Equal(ReplayOutcome.Done, pass.Outcome);
        Assert.False(DimensionPrompt);
        Assert.Empty(states.For(attached).Journal.Entries);
    }

    [Fact]
    public void A_kit_scope_whose_restore_is_rejected_owes_it_and_the_retry_sets_it_back()
    {
        var preferences = new JournaledPreferences(_settings, _journal);

        Assert.ThrowsAny<Exception>(() => preferences.With(PreferenceType.Toggle, Dimension, PreferenceEntry.ToJson(false),
            () => _settings.ThrowNext = Rejected(), TestContext.Current.CancellationToken));
        var owed = Assert.IsType<PreferenceEntry>(Assert.Single(_journal.Entries));
        Assert.True(owed.Owed);
        Assert.False(owed.Left!.Value.GetBoolean());

        RetryNow();

        Assert.True(DimensionPrompt);
        Assert.Empty(_journal.Entries);
    }

    [Fact]
    public void An_option_chosen_since_SwAgent_left_it_is_not_set_back()
    {
        const int step = 77;
        var entry = _journal.BeforePreference(PreferenceType.IntegerValue, step, PreferenceEntry.ToJson(1), PreferenceEntry.ToJson(2));
        PreferenceRestore.Owe(_journal, [entry.Id]);
        Set(PreferenceType.IntegerValue, step, PreferenceEntry.ToJson(3));

        RetryNow();

        Assert.Equal(3, _settings.GetPreference(PreferenceType.IntegerValue, step).GetInt32());
        Assert.Empty(_journal.Entries);
    }

    [Fact]
    public void A_rejected_call_ends_the_retry()
    {
        foreach (var id in new[] { 77, 78 })
        {
            Set(PreferenceType.IntegerValue, id, PreferenceEntry.ToJson(2));
            var entry = _journal.BeforePreference(PreferenceType.IntegerValue, id, PreferenceEntry.ToJson(1));
            PreferenceRestore.Owe(_journal, [entry.Id]);
        }
        _settings.ThrowNext = Rejected();

        RetryNow();

        Assert.Equal(2, _journal.Entries.Count); // the second was not asked, although it would have been taken
    }

    [Fact]
    public void A_snippet_entry_of_a_closed_SolidWorks_is_reported_and_never_set()
    {
        const int gone = 41;
        var data = new DataRoot(_root);
        new JournalStore(data.JournalPath(SlotId.User)).Save(JournalDocument.Empty.WithEntry(gone, Start,
            new PreferenceEntry("w", Start, PreferenceType.Toggle, Dimension, PreferenceEntry.ToJson(true), Watch: true), swMajor: 34));
        TurnOff(); // what the user chose since
        var states = new InstanceStateProvider(data, _log, TimeProvider.System, (pid, _) => pid != gone);
        var replayer = new JournalReplayer<FakeDoc>(states, _ => new FakeHiddenDocHost([]), _log, TimeProvider.System,
            settingsFor: _ => _settings);
        var attached = new AttachedInstance(42, Start, "34.0.0", new object());

        var pass = replayer.Replay(attached);

        Assert.False(DimensionPrompt);
        Assert.Contains(pass.Report!, line => line.Contains("has since closed", StringComparison.Ordinal));
        Assert.Empty(states.For(attached).Journal.Entries);
    }

    [Fact]
    public void A_script_is_run_between_the_two_readings()
    {
        using var cache = new QueryCache(Queries.Compiler);
        var cancel = TestContext.Current.CancellationToken;
        using var script = cache.GetOrCompileScript(
            "ctx.Sw.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false);", cancel);
        Assert.True(script.Succeeded, script.Error?.Message);
        var app = StandIn.Create<ISldWorks>(("SetUserPreferenceToggle", _ =>
        {
            TurnOff();
            return null;
        }));
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var watch = SnippetOptionWatch.Begin(() => _settings, () => _journal, _findings.Add);
                script.Query.ExecuteScript(new FakeKitRuntime(cancel: cancel), ScriptContractTests.Context(cancel, sw: app));
            }
#pragma warning disable CA1031 // Carried to the test's thread.
            catch (Exception error)
#pragma warning restore CA1031
            {
                failure = error;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(failure);
        Assert.Equal(JobFinding.UserOptionChanged, Assert.Single(_findings).Kind);
    }

    [Fact]
    public async Task A_tool_job_retries_what_is_owed_watches_its_snippet_and_carries_the_finding()
    {
        var cancel = TestContext.Current.CancellationToken;
        var owed = _journal.BeforePreference(PreferenceType.IntegerValue, 77, PreferenceEntry.ToJson(1));
        PreferenceRestore.Owe(_journal, [owed.Id]);
        Set(PreferenceType.IntegerValue, 77, PreferenceEntry.ToJson(2));
        using var sta = new StaRunner("option STA", new ComMessageFilter());
        var finder = new FakeFinder();
        finder.Next(new AttachedInstance(42, Start, "34.0.0", StandIn.Create<ISldWorks>()));
        var connection = new SolidWorksConnection(sta, finder, null, _log, (_, _) => null);
        await sta.RunAsync(connection.TryAttach).WaitAsync(cancel);
        var states = new InstanceStateProvider(new DataRoot(_root), _log, TimeProvider.System, (_, _) => true);
        var tools = new Dictionary<string, IToolHandler> { ["option"] = new SnippetTool(TurnOff) };
        var runner = new JobRunner(new JobRunnerServices(sta, connection, states.For, tools, _log, TimeProvider.System,
            new DataRoot(_root), _ => { })
        {
            SettingsFor = _ => _settings,
        });

        var result = await runner.RunAsync(new RunMessage(JobId.New(), JobKind.Tool, JsonSerializer.SerializeToElement(new { }),
            CallerInfo.Windows, new JobDeadlines(30_000, 600_000), "option"), cancel).WaitAsync(cancel);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(1, _settings.GetPreference(PreferenceType.IntegerValue, 77).GetInt32());
        Assert.Contains(result.Findings ?? [], finding => finding.Kind == JobFinding.UserOptionChanged);
    }

    private sealed class SnippetTool(Action snippet) : IToolHandler
    {
        public string Name => "option";

        public bool NeedsSolidWorks => true;

        public JsonObject Run(JsonElement payload, ToolContext context)
        {
            SnippetOptionWatch.Around(snippet, context.Cancel);
            return new JsonObject { ["summary"] = "ran" };
        }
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
