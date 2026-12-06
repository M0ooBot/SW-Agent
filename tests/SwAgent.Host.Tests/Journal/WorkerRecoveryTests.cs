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
        ProbeInterval = TimeSpan.FromMilliseconds(20),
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
    private Func<int, DateTimeOffset, bool?> _isRunning = (pid, start) => pid == 42 && start == Start;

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
        Assert.Equal("Waiting,Done", Stages); // nothing in the journal and no dialog: nothing to hold for
        Assert.Equal(ConnectionState.Attached, _connection.State);
    }

    [Fact]
    public async Task A_recovering_start_with_nothing_to_replay_still_holds_while_a_dialog_is_up()
    {
        // DESIGN.md §7.4 step 3, SPEC/01 §5.4: a recovering worker waits until SolidWorks answers with no such dialog
        // up, whose dialog it is cannot be told (SPEC/02 §16 "loop with a dialog up": a box of another client's).
        _dialogs.Show("SOLIDWORKS");
        var replayer = new FakeReplayer(hasEntries: false);

        var run = RunAsync(recovering: true, replayer);
        await Until(() => Stages == "Waiting,Waiting=SOLIDWORKS", "the dialog hold");
        await Task.Delay(200, Ct);
        Assert.False(run.IsCompleted);

        _dialogs.Show(null);
        await run;
        Assert.Equal("Waiting,Waiting=SOLIDWORKS,Done", Stages);
        Assert.Equal(0, replayer.Replays);
        Assert.True(_log.Has("recovery.dialogHold"));
        Assert.True(_log.Has("recovery.dialogClosed"));
    }

    [Fact]
    public async Task A_dialog_up_for_the_whole_wait_limit_with_nothing_to_replay_ends_left_open_saying_a_dialog_stayed_up()
    {
        _dialogs.Show("Options");
        await RunAsync(recovering: true, new FakeReplayer(hasEntries: false), Fast with { WaitLimit = TimeSpan.FromMilliseconds(300) });

        Assert.Equal("Waiting,Waiting=Options,LeftOpen=Options", Stages);
        // SPEC/02 §6: the report says a dialog stayed up, not that documents may be open or settings changed, and the
        // cause tells the bridge so (its left_open text, B6).
        lock (_sent)
            Assert.Equal(LeftOpenCause.DialogStayedUp, _sent[^1].Cause);
        lock (_sent)
            Assert.StartsWith("a SolidWorks dialog stayed up after a stopped call: the SolidWorks dialog 'Options' was still up after ", _sent[^1].Report, StringComparison.Ordinal);
        var leftOpen = Assert.Single(_log.Lines, l => l.StartsWith("recovery.leftOpen", StringComparison.Ordinal));
        Assert.Contains("a SolidWorks dialog stayed up", leftOpen, StringComparison.Ordinal);
        Assert.DoesNotContain("documents open", leftOpen, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_dialog_still_up_past_the_wait_limit_with_entries_to_replay_says_documents_may_be_open()
    {
        _dialogs.Show("Save changes?"); // replay never ran: what the entries changed may still be in SolidWorks
        await RunAsync(recovering: true, new FakeReplayer(hasEntries: true, ReplayOutcome.Done), Fast with { WaitLimit = TimeSpan.FromMilliseconds(300) });

        Assert.Equal("Waiting,Waiting=Save changes?,LeftOpen", Stages);
        lock (_sent)
            Assert.Equal((null, null), (_sent[^1].Report, _sent[^1].Cause)); // unfinished: documents or settings may be left
        Assert.Contains(_log.Lines, l => l.StartsWith("recovery.leftOpen", StringComparison.Ordinal) && l.Contains("documents open or settings changed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_hold_with_nothing_to_replay_reports_each_dialog_that_takes_the_last_ones_place()
    {
        // The same hold as replay's (one helper): another dialog after the first is reported as waiting again.
        _dialogs.Show("SOLIDWORKS");
        var run = RunAsync(recovering: true, new FakeReplayer(hasEntries: false));
        await Until(() => Stages == "Waiting,Waiting=SOLIDWORKS", "the first hold");
        _dialogs.Show("Options");
        await Until(() => Stages == "Waiting,Waiting=SOLIDWORKS,Waiting=Options", "the second hold");

        _dialogs.Show(null);
        await run;
        Assert.Equal("Waiting,Waiting=SOLIDWORKS,Waiting=Options,Done", Stages);
        Assert.Single(_log.Lines, l => l.StartsWith("recovery.dialogClosed 'Options' is gone; recovery is done", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_recovering_start_that_attaches_elsewhere_after_the_awaited_solidworks_exits_does_not_hold_for_a_dialog()
    {
        // SPEC/02 §6: the dead call owns no dialog in another SolidWorks, and with nothing to replay there is nothing to race.
        var other = new AttachedInstance(42, Start.AddHours(-1), "34.0.0", new object());
        _finder.AnswerFor = _ => other;
        var asked = 0;
        _isRunning = (_, _) => Interlocked.Increment(ref asked) < 2; // runs before the bind, has exited after it
        _dialogs.Show("Options"); // the user's, in the instance attached to

        await RunAsync(recovering: true, new FakeReplayer(hasEntries: false), predecessor: (42, Start));

        Assert.Equal("Waiting,Done", Stages);
        Assert.Same(other, _connection.Instance);
        Assert.False(_log.Has("recovery.dialogHold"));
    }

    [Fact]
    public async Task A_recovering_start_that_waited_for_no_solidworks_does_not_hold_for_a_dialog_in_the_one_it_attaches_to()
    {
        _dialogs.Show("Options");

        await Recovery(new FakeReplayer(hasEntries: false), solidWorksPids: []).RunAsync(true, null, Ct).WaitAsync(Generous, Ct);

        Assert.Equal("Waiting,Done", Stages);
        Assert.Equal(ConnectionState.Attached, _connection.State);
        Assert.False(_log.Has("recovery.dialogHold"));
    }

    [Fact]
    public async Task A_recovering_start_with_nothing_to_replay_holds_when_attached_to_the_predecessor_it_names()
    {
        _dialogs.Show("Options");
        var run = RunAsync(recovering: true, new FakeReplayer(hasEntries: false), predecessor: (42, Start));
        await Until(() => Stages == "Waiting,Waiting=Options", "the dialog hold");

        _dialogs.Show(null);
        await run;
        Assert.Equal("Waiting,Waiting=Options,Done", Stages);
    }

    [Fact]
    public async Task A_plain_start_with_nothing_to_replay_does_not_hold_for_a_dialog()
    {
        _dialogs.Show("Options"); // the user's, while no call of SW-Agent's was killed: reads go on (P4-6)
        await RunAsync(recovering: false, new FakeReplayer(hasEntries: false));

        Assert.Equal("", Stages);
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
    public async Task An_attach_that_answers_only_after_recovery_gave_it_up_is_let_go()
    {
        _finder.Block = _hold;
        await RunAsync(recovering: true, new FakeReplayer(hasEntries: true), Fast with { WaitLimit = TimeSpan.FromMilliseconds(300) });
        Assert.Equal("Waiting,LeftOpen", Stages);
        Assert.Equal(ConnectionState.NoSolidWorks, _connection.State);

        _hold.Set(); // the bind answers at last, past the wait and its 1 s grace, after left_open was reported
        await Until(() => _log.Has("recovery.lateAttachLetGo"), "the late attach to be let go");

        // Let go in the same STA work item: the worker is never attached behind a recovery that said it was not.
        Assert.Equal(ConnectionState.NoSolidWorks, await _sta.RunAsync(() => _connection.State));
        Assert.Null(_connection.Instance);
        Assert.Equal("Waiting,LeftOpen", Stages);
    }

    [Fact]
    public async Task Replay_holds_while_a_dialog_is_up_and_the_hold_is_not_replay_time()
    {
        _dialogs.Show("Save changes?");
        var replayer = new FakeReplayer(hasEntries: true, ReplayOutcome.Done);

        // Room for the replay itself on a busy machine (a 200 ms limit ran out there after the dialog closed).
        var run = RunAsync(recovering: true, replayer, Fast with { ReplayLimit = TimeSpan.FromSeconds(1) });
        await Until(() => Stages == "Waiting,Waiting=Save changes?", "the dialog hold");
        await Task.Delay(3000, Ct); // three times replay's deadline: the hold does not count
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

        // The limit leaves room for several passes even when the first one is slow (a loaded machine).
        await RunAsync(recovering: false, replayer, Fast with { ReplayLimit = TimeSpan.FromMilliseconds(1500), ReplayRetry = TimeSpan.FromMilliseconds(20) });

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
        _isRunning = (_, _) => false;

        await RunAsync(recovering: true, new FakeReplayer(hasEntries: true));

        Assert.Equal("Waiting,Done", Stages);
        Assert.Equal(ConnectionState.NoSolidWorks, _connection.State);
        Assert.True(_log.Has("recovery.solidWorksGone"));
    }

    [Fact]
    public async Task A_recovering_attach_that_fails_while_solidworks_runs_keeps_probing_and_waiting_then_replays()
    {
        _finder.FailFirst = 5; // SolidWorks runs but does not answer the probe yet
        var replayer = new FakeReplayer(hasEntries: true, ReplayOutcome.Done);

        await RunAsync(recovering: true, replayer);

        Assert.Equal("Waiting,Replaying,Done", Stages); // never done before attached and replayed
        Assert.Equal(6, _order.Count(o => o == "bind"));
        Assert.Equal(1, replayer.Replays);
        Assert.Equal(ConnectionState.Attached, _connection.State);
        Assert.True(_log.Has("recovery.probing"));
    }

    [Fact]
    public async Task A_recovering_attach_that_fails_is_done_once_that_solidworks_has_gone()
    {
        _finder.Answer = null;
        var probes = 0;
        _isRunning = (_, _) => Interlocked.Increment(ref probes) < 4;

        await RunAsync(recovering: true, new FakeReplayer(hasEntries: true));

        Assert.Equal("Waiting,Done", Stages);
        Assert.Equal(3, _order.Count(o => o == "bind")); // asked before each bind: the fourth answer says it has gone
        Assert.True(_log.Has("recovery.solidWorksGone"));
    }

    [Fact]
    public async Task A_recovering_attach_that_keeps_failing_ends_left_open_never_done()
    {
        // On a clock that moves only between probes, so the count does not depend on the machine's load:
        // a bind at 0, 20, ..., 280 ms of waiting, then 300 ms is the limit.
        _finder.Answer = null;
        var clock = new ProbeClock(Start);
        _finder.Clock = clock;

        var run = RunAsync(recovering: true, new FakeReplayer(hasEntries: true), Fast with { WaitLimit = TimeSpan.FromMilliseconds(300) }, time: clock);
        await clock.AdvanceThroughProbesAsync(run, () => _finder.Returns, Ct);
        await run;

        Assert.Equal("Waiting,LeftOpen", Stages);
        Assert.Equal(15, _order.Count(o => o == "bind"));
        Assert.Contains(_log.Lines, l => l.StartsWith("recovery.leftOpen SolidWorks PID 42 still runs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_predecessor_instance_the_bridge_names_is_the_one_waited_for()
    {
        _finder.Answer = null;
        var asked = new ConcurrentQueue<int>();
        _isRunning = (pid, _) =>
        {
            asked.Enqueue(pid);
            return pid == 42;
        };

        await RunAsync(recovering: true, new FakeReplayer(hasEntries: true), predecessor: (7, Start));

        Assert.Equal("Waiting,Done", Stages); // PID 7 is gone: the SolidWorks in the table is not the one it waits for
        Assert.Equal([7], asked.Distinct());
    }

    [Fact]
    public async Task A_recovering_attach_binds_only_the_solidworks_it_waits_for()
    {
        _finder.FailFirst = 2;

        await RunAsync(recovering: true, new FakeReplayer(hasEntries: true, ReplayOutcome.Done), predecessor: (42, Start));

        Assert.Equal("Waiting,Replaying,Done", Stages);
        Assert.All(_finder.Pins, p => Assert.Equal(42, p));
    }

    [Fact]
    public async Task An_attach_to_another_solidworks_while_the_awaited_one_runs_is_let_go_and_never_done()
    {
        // Unpinned binds find another instance (a reused PID with another start time stands in for it).
        var other = new AttachedInstance(42, Start.AddHours(-1), "34.0.0", new object());
        var awaited = new AttachedInstance(42, Start, "34.0.0", new object());
        var binds = 0;
        _finder.AnswerFor = _ => Interlocked.Increment(ref binds) <= 2 ? other : awaited;
        var replayer = new FakeReplayer(hasEntries: true, ReplayOutcome.Done);

        await RunAsync(recovering: true, replayer, predecessor: (42, Start));

        Assert.Equal("Waiting,Replaying,Done", Stages);
        Assert.Equal(2, _log.Lines.Count(l => l.StartsWith("recovery.attachedElsewhere", StringComparison.Ordinal)));
        Assert.Same(awaited, _connection.Instance);
        Assert.Equal(1, replayer.Replays);
    }

    [Fact]
    public async Task An_attach_elsewhere_that_never_reaches_the_awaited_solidworks_ends_left_open_not_done()
    {
        var other = new AttachedInstance(42, Start.AddHours(-1), "34.0.0", new object());
        _finder.AnswerFor = _ => other;

        await RunAsync(recovering: true, new FakeReplayer(hasEntries: true), Fast with { WaitLimit = TimeSpan.FromMilliseconds(300) }, predecessor: (42, Start));
        await _sta.RunAsync(() => { }).WaitAsync(Generous, Ct); // an attach queued when the wait ran out has had its turn

        Assert.Equal("Waiting,LeftOpen", Stages);
        Assert.Equal(ConnectionState.NoSolidWorks, _connection.State);
    }

    [Fact]
    public async Task What_replay_reports_goes_with_done()
    {
        var replayer = new FakeReplayer(hasEntries: true, ReplayOutcome.Done) { Report = ["left open, not provably SW-Agent's: C:\\b.SLDPRT"] };

        await RunAsync(recovering: true, replayer);

        lock (_sent)
        {
            Assert.Equal("Waiting,Replaying,Done", Stages);
            Assert.Equal("left open, not provably SW-Agent's: C:\\b.SLDPRT", _sent[^1].Report);
            Assert.All(_sent.Take(_sent.Count - 1), m => Assert.Null(m.Report));
        }
    }

    [Fact]
    public async Task A_later_attach_replays_with_the_same_hold_and_reports_done()
    {
        _dialogs.Show("Save changes?");
        var replayer = new FakeReplayer(hasEntries: true, ReplayOutcome.Done);
        var recovery = Recovery(replayer);
        Assert.True(await _sta.RunAsync(_connection.TryAttach));
        var instance = _connection.Instance!;

        var run = recovery.ReplayAttachedAsync(instance, Ct).WaitAsync(Generous, Ct);
        await Until(() => Stages == "Waiting=Save changes?", "the dialog hold");
        Assert.Equal(0, replayer.Replays);
        _dialogs.Show(null);
        await run;

        Assert.Equal("Waiting=Save changes?,Replaying,Done", Stages);
        Assert.Equal(1, replayer.Replays);
        Assert.True(_log.Has("recovery.lateAttach"));
    }

    [Fact]
    public async Task A_cancelled_hold_ends_without_done()
    {
        _dialogs.Show("Save changes?");
        using var stop = new CancellationTokenSource();
        var run = Recovery(new FakeReplayer(hasEntries: true)).RunAsync(true, null, stop.Token);
        await Until(() => Stages == "Waiting,Waiting=Save changes?", "the dialog hold");

        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Generous, Ct));
        Assert.Equal("Waiting,Waiting=Save changes?", Stages);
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

    private JournalStore Store => new(new DataRoot(_root).JournalPath(SlotId.User));

    private Task RunAsync(bool recovering, IJournalReplayer replayer, RecoveryLimits? limits = null, int? pinned = null, (int, DateTimeOffset)? predecessor = null, TimeProvider? time = null) =>
        Recovery(replayer, limits, pinned, time: time).RunAsync(recovering, predecessor, Ct).WaitAsync(Generous, Ct);

    private WorkerRecovery Recovery(IJournalReplayer replayer, RecoveryLimits? limits = null, int? pinned = null, int[]? solidWorksPids = null, TimeProvider? time = null)
    {
        var dataRoot = new DataRoot(_root);
        var services = new WorkerServices(_sta, _connection, new InstanceStateProvider(dataRoot, _log, TimeProvider.System, (_, _) => true),
            new Dictionary<string, IToolHandler>(), _log, time ?? TimeProvider.System, dataRoot, "0.1.0")
        {
            PinnedPid = pinned,
            RecoveryLimits = limits ?? Fast,
            Dialogs = _dialogs,
            SolidWorksPids = () => solidWorksPids ?? [42],
            StartTimeOf = pid => pid == 42 ? Start : null,
            IsRunning = (pid, start) => _isRunning(pid, start),
        };
        return new WorkerRecovery(services, replayer, message =>
        {
            var recovery = Assert.IsType<RecoveryMessage>(message);
            _order.Enqueue(recovery.Stage.ToString().ToLowerInvariant());
            lock (_sent)
                _sent.Add(recovery);
        });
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

        /// <summary>How many binds fail before <see cref="Answer"/> is given (a SolidWorks that runs but does not answer yet).</summary>
        public int FailFirst { get; set; }

        /// <summary>When set, the answer for each pinned process id (overrides <see cref="Answer"/>).</summary>
        public Func<int?, AttachedInstance?>? AnswerFor { get; set; }

        /// <summary>The process id each bind was pinned to.</summary>
        public ConcurrentQueue<int?> Pins { get; } = new();

        /// <summary>
        /// When set, each bind returns only once the recovery has started its timed wait for it (a timer made
        /// since the last bind returned, still pending), so that wait's timer always comes before the bind's
        /// end on this clock.
        /// </summary>
        public ProbeClock? Clock { get; set; }

        /// <summary>How many binds have returned.</summary>
        public int Returns => Volatile.Read(ref _returns);

        private int _returns;

        public (AttachedInstance? Instance, string Reason) Find(int? pinnedPid, AttachedInstance? current = null)
        {
            try
            {
                return FindAnswer(pinnedPid);
            }
            finally
            {
                if (Clock is { } clock)
                {
                    SpinWait.SpinUntil(clock.WaitStartedSinceLastBind, Generous);
                    clock.BindReturned();
                }
                Interlocked.Increment(ref _returns);
            }
        }

        private (AttachedInstance? Instance, string Reason) FindAnswer(int? pinnedPid)
        {
            order.Enqueue("bind");
            Pins.Enqueue(pinnedPid);
            if (AnswerFor is { } answerFor)
                return answerFor(pinnedPid) is { } pinned ? (pinned, "scripted") : (null, "not answering (scripted)");
            Block?.Wait(Generous);
            if (FailFirst > 0)
            {
                FailFirst--;
                return (null, "not answering (scripted)");
            }
            return Answer is { } answer ? (answer, "scripted") : (null, "no SolidWorks (scripted)");
        }
    }
    /// <summary>
    /// A fake clock that tells the recovery's pause between probes from its timed wait for a bind: a timer
    /// made after a bind returned is that probe's pause (the wait's own timer came before, see
    /// <see cref="ScriptedFinder.Clock"/>), and the clock moves by exactly its due time, once per bind.
    /// </summary>
    private sealed class ProbeClock(DateTimeOffset start) : Microsoft.Extensions.Time.Testing.FakeTimeProvider(start)
    {
        private readonly Lock _gate = new();
        private readonly List<Entry> _timers = [];
        private int _createdAtLastReturn;

        /// <summary>Whether a timer made since the last bind returned is still pending: the recovery's timed wait for the bind running now.</summary>
        public bool WaitStartedSinceLastBind()
        {
            lock (_gate)
                return _timers.Skip(_createdAtLastReturn).Any(t => !t.Done);
        }

        public void BindReturned()
        {
            lock (_gate)
                _createdAtLastReturn = _timers.Count;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var entry = new Entry(dueTime);
            lock (_gate)
                _timers.Add(entry);
            return new Tracked(base.CreateTimer(s => { entry.Done = true; callback(s); }, state, dueTime, period), entry);
        }

        /// <summary>Moves the clock through each pause the recovery waits in, until it ends.</summary>
        public async Task AdvanceThroughProbesAsync(Task run, Func<int> bindsReturned, CancellationToken cancellationToken)
        {
            var advanced = 0;
            var deadline = DateTime.UtcNow + Generous;
            while (!run.IsCompleted && DateTime.UtcNow < deadline)
            {
                TimeSpan? pause = null;
                lock (_gate)
                {
                    if (bindsReturned() == advanced + 1)
                        pause = _timers.Skip(_createdAtLastReturn).FirstOrDefault(t => !t.Done)?.Due;
                }
                if (pause is { } due)
                {
                    advanced++;
                    Advance(due);
                }
                else
                {
                    await Task.Delay(1, cancellationToken);
                }
            }
        }

        private sealed class Entry(TimeSpan due)
        {
            public TimeSpan Due { get; } = due;

            public volatile bool Done;
        }

        private sealed class Tracked(ITimer inner, Entry entry) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

            public void Dispose()
            {
                entry.Done = true;
                inner.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                entry.Done = true;
                return inner.DisposeAsync();
            }
        }
    }
}
