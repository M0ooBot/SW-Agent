using System.Collections.Concurrent;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Host.Connection;
using SwAgent.Host.Jobs;
using SwAgent.Host.Journal;
using SwAgent.Host.Sta;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Journal;

/// <summary>
/// A starting worker's attach and recovery (SPEC/01 §5.4, §6; DESIGN.md §7.4 steps 3 and 4) with a
/// stand-in Running Object Table, finder, replay and dialog check: a recovering worker reports
/// <c>waiting</c> before it binds, a plain start reports nothing, replay holds while a dialog is up
/// (not counted against its 60 s, bounded by the 30 minutes), retries within its deadline, and ends
/// <c>left_open</c> past either bound.
/// </summary>
public sealed class WorkerRecoveryTests : IDisposable
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);
    private static readonly DateTimeOffset Start = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
    private static readonly RecoveryLimits Fast = new()
    {
        WaitLimit = TimeSpan.FromSeconds(30),
        ReplayLimit = TimeSpan.FromSeconds(5),
        DialogPoll = TimeSpan.FromMilliseconds(20),
        ReplayRetry = TimeSpan.FromMilliseconds(10),
    };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "SwAgent.Host.Tests", Guid.NewGuid().ToString("N"));
    private readonly StaRunner _sta = new("test STA", new ComMessageFilter());
    private readonly ConcurrentQueue<string> _order = new();
    private readonly ScriptedFinder _finder;
    private readonly TestLog _log = new();
    private readonly SolidWorksConnection _connection;
    private readonly FakeDialogs _dialogs = new();
    private readonly List<RecoveryMessage> _sent = [];
    private readonly ManualResetEventSlim _hold = new(false);

    public WorkerRecoveryTests()
    {
        _finder = new ScriptedFinder(_order) { Answer = new AttachedInstance(42, Start, "34.0.0", new object()) };
        _connection = new SolidWorksConnection(_sta, _finder, null, _log, (_, _) => null);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Stages
    {
        get
        {
            lock (_sent)
                return string.Join(",", _sent.Select(m => m.Stage.ToString() + (m.Dialog is { } d ? "=" + d : "")));
        }
    }

    [Fact]
    public async Task A_plain_start_reports_nothing_and_attaches()
    {
        var replayer = new FakeReplayer(hasEntries: false);

        await RunAsync(recovering: false, replayer);

        Assert.Equal("", Stages);
        Assert.Equal(ConnectionState.Attached, _connection.State);
        Assert.Equal(0, replayer.Replays);
    }

    [Fact]
    public async Task A_worker_the_bridge_says_is_recovering_reports_waiting_before_it_binds()
    {
        _finder.Block = _hold;

        var run = RunAsync(recovering: true, new FakeReplayer(hasEntries: false));
        await Until(() => _order.Contains("bind"), "the bind");
        Assert.Equal(["waiting", "bind"], _order); // the bind waits for a dead call: that wait is waiting (spike 1: 24 s)
        Assert.Equal("Waiting", Stages);

        _hold.Set();
        await run;
        Assert.Equal("Waiting,Done", Stages); // nothing in the journal: nothing to replay, nothing to hold for
        Assert.Equal(ConnectionState.Attached, _connection.State);
    }

    [Fact]
    public async Task Journal_entries_for_a_solidworks_in_the_running_object_table_make_a_start_recovering()
    {
        Store.Save(JournalDocument.Empty.WithEntry(42, Start, new HiddenOpenEntry("open", Start, @"C:\a.SLDASM", [])));
        var replayer = new FakeReplayer(hasEntries: true, ReplayOutcome.Done);

        await RunAsync(recovering: false, replayer);

        Assert.Equal("waiting", _order.First());
        Assert.Equal("Waiting,Replaying,Done", Stages);
        Assert.Equal(1, replayer.Replays);
        Assert.True(_log.Has("recovery.waiting"));
    }

    [Theory]
    [InlineData(-1, null)] // the process id reused by a later process: another start time
    [InlineData(0, 7)] // --sw-pid names another process: the worker attaches to no other
    public async Task Entries_for_another_process_do_not_make_a_start_recovering(int hoursEarlier, int? pinned)
    {
        Store.Save(JournalDocument.Empty.WithEntry(42, Start.AddHours(hoursEarlier), new HiddenOpenEntry("open", Start, @"C:\a.SLDASM", [])));

        await RunAsync(recovering: false, new FakeReplayer(hasEntries: false), pinned: pinned);

        Assert.Equal("", Stages);
        Assert.Equal("bind", _order.First());
    }

    [Fact]
    public async Task Entries_found_only_at_attach_are_replayed_before_ready()
    {
        var replayer = new FakeReplayer(hasEntries: true, ReplayOutcome.Done);

        await RunAsync(recovering: false, replayer);

        Assert.Equal("Replaying,Done", Stages);
        Assert.Equal(1, replayer.Replays);
    }

    [Fact]
    public async Task A_bind_that_never_answers_ends_left_open_after_the_wait_limit()
    {
        _finder.Block = _hold; // released when the test ends
        await RunAsync(recovering: true, new FakeReplayer(hasEntries: true), Fast with { WaitLimit = TimeSpan.FromMilliseconds(300) });

        Assert.Equal("Waiting,LeftOpen", Stages);
        Assert.True(_log.Has("recovery.leftOpen"));
    }

    [Fact]
    public async Task Replay_holds_while_a_dialog_is_up_and_the_hold_is_not_replay_time()
    {
        _dialogs.Show("Save changes?");
        var replayer = new FakeReplayer(hasEntries: true, ReplayOutcome.Done);

        var run = RunAsync(recovering: true, replayer, Fast with { ReplayLimit = TimeSpan.FromMilliseconds(200) });
        await Until(() => Stages == "Waiting,Waiting=Save changes?", "the dialog hold");
        await Task.Delay(600, Ct); // three times replay's deadline: the hold does not count
        Assert.Equal(0, replayer.Replays);

        _dialogs.Show(null);
        await run;
        Assert.Equal("Waiting,Waiting=Save changes?,Replaying,Done", Stages);
        Assert.Equal(1, replayer.Replays);
        Assert.True(_log.Has("recovery.dialogHold"));
    }

    [Fact]
    public async Task A_dialog_still_up_after_the_wait_limit_ends_left_open_without_replaying()
    {
        _dialogs.Show("SOLIDWORKS");
        var replayer = new FakeReplayer(hasEntries: true, ReplayOutcome.Done);

        await RunAsync(recovering: true, replayer, Fast with { WaitLimit = TimeSpan.FromMilliseconds(300) });

        Assert.Equal("Waiting,Waiting=SOLIDWORKS,LeftOpen", Stages);
        Assert.Equal(0, replayer.Replays);
    }

    [Fact]
    public async Task A_pass_that_leaves_something_open_is_retried_within_the_deadline()
    {
        var replayer = new FakeReplayer(hasEntries: true, ReplayOutcome.Incomplete, ReplayOutcome.Incomplete, ReplayOutcome.Done);

        await RunAsync(recovering: true, replayer);

        Assert.Equal("Waiting,Replaying,Done", Stages);
        Assert.Equal(3, replayer.Replays);
    }

    [Fact]
    public async Task A_replay_that_never_finishes_ends_left_open_at_its_deadline()
    {
        var replayer = new FakeReplayer(hasEntries: true, ReplayOutcome.Incomplete);

        await RunAsync(recovering: false, replayer, Fast with { ReplayLimit = TimeSpan.FromMilliseconds(300), ReplayRetry = TimeSpan.FromMilliseconds(20) });

        Assert.Equal("Replaying,LeftOpen", Stages);
        Assert.True(replayer.Replays > 1, $"{replayer.Replays} passes");
        Assert.Contains(_log.Lines, l => l.StartsWith("recovery.leftOpen replay did not finish", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_dialog_that_comes_up_during_replay_holds_it_again()
    {
        var replayer = new FakeReplayer(hasEntries: true, ReplayOutcome.Incomplete, ReplayOutcome.Done);
        replayer.OnReplay = () =>
        {
            if (replayer.Replays == 1)
                _dialogs.Show("Rebuild?");
        };

        var run = RunAsync(recovering: false, replayer);
        await Until(() => Stages.EndsWith("Waiting=Rebuild?", StringComparison.Ordinal), "the second hold");
        _dialogs.Show(null);
        await run;

        Assert.Equal("Replaying,Waiting=Rebuild?,Replaying,Done", Stages);
    }

    [Fact]
    public async Task A_solidworks_lost_during_replay_ends_recovery_with_nothing_left_open()
    {
        await RunAsync(recovering: true, new FakeReplayer(hasEntries: true, ReplayOutcome.SolidWorksLost));
        Assert.Equal("Waiting,Replaying,Done", Stages);
    }

    [Fact]
    public async Task A_recovering_worker_that_finds_no_solidworks_is_done()
    {
        _finder.Answer = null;

        await RunAsync(recovering: true, new FakeReplayer(hasEntries: true));

        Assert.Equal("Waiting,Done", Stages);
        Assert.Equal(ConnectionState.NoSolidWorks, _connection.State);
    }

    public void Dispose()
    {
        _hold.Set();
        _connection.Dispose();
        _sta.Dispose();
        _hold.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private JournalStore Store => new(new DataRoot(_root).JournalPath);

    private Task RunAsync(bool recovering, IJournalReplayer replayer, RecoveryLimits? limits = null, int? pinned = null)
    {
        var dataRoot = new DataRoot(_root);
        var services = new WorkerServices(_sta, _connection, new InstanceStateProvider(dataRoot, _log, TimeProvider.System, (_, _) => true),
            new Dictionary<string, IToolHandler>(), _log, TimeProvider.System, dataRoot, "0.1.0")
        {
            PinnedPid = pinned,
            RecoveryLimits = limits ?? Fast,
            Dialogs = _dialogs,
            SolidWorksPids = () => [42],
            StartTimeOf = pid => pid == 42 ? Start : null,
        };
        return new WorkerRecovery(services, replayer, message =>
        {
            var recovery = Assert.IsType<RecoveryMessage>(message);
            _order.Enqueue(recovery.Stage.ToString().ToLowerInvariant());
            lock (_sent)
                _sent.Add(recovery);
        }).RunAsync(recovering, Ct).WaitAsync(Generous, Ct);
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Generous;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Timed out waiting for: " + what);
            await Task.Delay(10, Ct);
        }
    }

    /// <summary>A finder that answers what the test says, records each bind, and can hold it (a SolidWorks busy with a dead call).</summary>
    private sealed class ScriptedFinder(ConcurrentQueue<string> order) : ISolidWorksFinder
    {
        public AttachedInstance? Answer { get; set; }

        public ManualResetEventSlim? Block { get; set; }

        public (AttachedInstance? Instance, string Reason) Find(int? pinnedPid)
        {
            order.Enqueue("bind");
            Block?.Wait(Generous);
            return Answer is { } answer ? (answer, "scripted") : (null, "no SolidWorks (scripted)");
        }
    }
}
