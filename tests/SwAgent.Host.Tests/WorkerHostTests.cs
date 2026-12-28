using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Journal;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Jobs;
using SwAgent.Host.Journal;
using SwAgent.Host.Query;
using SwAgent.Host.Sta;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests;

/// <summary>
/// The worker side of the private pipe (SPEC/01 §5.1), driven the way the bridge will drive it, over
/// a real named pipe and with no SolidWorks: ready first, one job at a time, cancel, shutdown.
/// </summary>
public sealed class WorkerHostTests : IAsyncDisposable
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SwAgent.Host.Tests", Guid.NewGuid().ToString("N"));
    private readonly StaRunner _sta = new("test STA", new ComMessageFilter());
    private readonly FakeFinder _finder = new();
    private readonly TestLog _log = new();
    private readonly SolidWorksConnection _connection;
    private readonly string _pipeName = Endpoints.NewWorkerPipeName();
    private readonly NamedPipeServerStream _server;
    private readonly NamedPipeClientStream _client;
    private readonly SelectionState _selection = new();
    private readonly ManualResetEventSlim _holding = new(false);
    private readonly ManualResetEventSlim _release = new(false);
    private int _counted;
    private FramedChannel? _bridge;
    private Task<int>? _worker;

    public WorkerHostTests()
    {
        _connection = new SolidWorksConnection(_sta, _finder, null, _log, (_, _) => null);
        _server = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        _client = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A status read cut off by a closed document asks SolidWorks in the same STA turn: asked in a later one, behind other
    // work, no answer in time would pass for a lost SolidWorks.
    [Fact]
    public async Task A_status_read_that_meets_a_closed_document_keeps_the_connection_whatever_waits_for_the_sta()
    {
        var reads = 0;
        var app = StandIn.Create<SolidWorks.Interop.sldworks.ISldWorks>(("GetProcessID", _ => FakeFinder.Instance().Pid));
        _finder.Next(FakeFinder.Instance() with { App = app });
        using var behind = new ManualResetEventSlim();
        await StartAsync(configure: services => services with
        {
            ReadStatus = attached =>
            {
                if (Interlocked.Increment(ref reads) != 1)
                    return new StatusMessage(0, DateTimeOffset.UtcNow);
                Task.Run(() => { _ = _sta.RunAsync(() => { Thread.Sleep(TimeSpan.FromSeconds(7)); behind.Set(); }); }, Ct).Wait(Ct);
                throw System.Runtime.InteropServices.Marshal.GetExceptionForHR(unchecked((int)0x80010108))!;
            },
        });
        await AttachedReadyAsync();

        await Until(() => behind.IsSet && _log.Has("status.failed"), "the failed read and the work behind it");

        Assert.Equal(ConnectionState.Attached, _connection.State);
        await ShutdownAsync();
    }

    [Fact]
    public async Task An_idle_worker_retries_a_CommandInProgress_restore_that_did_not_take()
    {
        var flag = false;
        var rejecting = false;
        var app = StandIn.Create<SolidWorks.Interop.sldworks.ISldWorks>(
            ("get_CommandInProgress", _ => Volatile.Read(ref flag)),
            ("set_CommandInProgress", args =>
            {
                if (Volatile.Read(ref rejecting))
                    throw System.Runtime.InteropServices.Marshal.GetExceptionForHR(unchecked((int)0x80010001))!;
                Volatile.Write(ref flag, (bool)args[0]!);
                return null;
            }));
        var instance = FakeFinder.Instance() with { App = app };
        var states = new InstanceStateProvider(new DataRoot(_root), _log, TimeProvider.System, (_, _) => true);
        _finder.Next(instance);
        await StartAsync(states: states, configure: services => services with { ReadStatus = _ => new StatusMessage(0, DateTimeOffset.UtcNow) });
        Assert.Equal(instance.Pid, (await AttachedReadyAsync()).SwPid);

        await _sta.RunAsync(() =>
        {
            var journal = states.For(instance).Journal;
            var scope = CommandInProgressScope.Enter(new SldWorksSettings(app), journal)!;
            Volatile.Write(ref rejecting, true);
            scope.Dispose();
            Volatile.Write(ref rejecting, false);
            Assert.True(Volatile.Read(ref flag));
        }).WaitAsync(Generous, Ct);

        await Until(() => !Volatile.Read(ref flag), "the idle retry");
        await ShutdownAsync();
    }

    [Fact]
    public async Task An_idle_worker_sets_back_an_option_that_did_not_take()
    {
        var prompt = false;
        var app = StandIn.Create<SolidWorks.Interop.sldworks.ISldWorks>(
            ("GetUserPreferenceToggle", _ => Volatile.Read(ref prompt)),
            ("SetUserPreferenceToggle", args =>
            {
                Volatile.Write(ref prompt, (bool)args[1]!);
                return null;
            }));
        var instance = FakeFinder.Instance() with { App = app };
        var states = new InstanceStateProvider(new DataRoot(_root), _log, TimeProvider.System, (_, _) => true);
        _finder.Next(instance);
        await StartAsync(states: states, configure: services => services with { ReadStatus = _ => new StatusMessage(0, DateTimeOffset.UtcNow) });
        Assert.Equal(instance.Pid, (await AttachedReadyAsync()).SwPid);

        await _sta.RunAsync(() =>
        {
            var journal = states.For(instance).Journal;
            var entry = journal.BeforePreference(PreferenceType.Toggle, 10, PreferenceEntry.ToJson(true));
            PreferenceRestore.Owe(journal, [entry.Id]);
        }).WaitAsync(Generous, Ct);

        await Until(() => Volatile.Read(ref prompt), "the idle retry");
        await ShutdownAsync();
    }

    [Fact]
    public async Task Ready_comes_first_and_carries_the_kit_version_and_state()
    {
        await StartAsync();
        var ready = Assert.IsType<ReadyMessage>(await ReceiveAsync());
        Assert.Equal("0.1.0", ready.KitVersion);
        Assert.Equal(ConnectionState.NoSolidWorks, ready.State);
        await ShutdownAsync();
    }

    [Fact]
    public async Task Attached_at_start_sends_the_instance_before_ready()
    {
        var instance = FakeFinder.Instance();
        _finder.Next(instance);
        await StartAsync();

        // The state first (SPEC/02 §4.1 as built): the bridge never sees a ready, attached worker that has not said which SolidWorks.
        var state = Assert.IsType<StateMessage>(await ReceiveAsync());
        Assert.Equal(ConnectionState.Attached, Assert.IsType<ReadyMessage>(await ReceiveAsync()).State);
        Assert.Equal(instance.Pid, state.SwPid);
        Assert.Equal(instance.Started, state.SwStart);
        await ShutdownAsync();
    }

    [Fact]
    public async Task What_an_earlier_worker_left_is_replayed_at_attach_before_ready()
    {
        var instance = FakeFinder.Instance();
        var dataRoot = new DataRoot(_root);
        new JournalStore(dataRoot.JournalPath(SlotId.User)).Save(JournalDocument.Empty
            .WithEntry(instance.Pid, instance.Started, new DocumentVisibleEntry("left", instance.Started, 1, true)));
        var events = new List<string>();
        var host = new FakeHiddenDocHost(events);
        host.Visible[1] = false;
        var states = new InstanceStateProvider(dataRoot, _log, TimeProvider.System, (_, _) => true);
        _finder.Next(instance);
        await StartAsync(states: states, replayer: new JournalReplayer<FakeDoc>(states, _ => host, _log, TimeProvider.System));

        // The ROT check found it (the same process id and start time): waiting before the bind.
        Assert.Equal(RecoveryStage.Waiting, Assert.IsType<RecoveryMessage>(await ReceiveAsync()).Stage);
        Assert.Equal(RecoveryStage.Replaying, Assert.IsType<RecoveryMessage>(await ReceiveAsync()).Stage);
        Assert.Equal(RecoveryStage.Done, Assert.IsType<RecoveryMessage>(await ReceiveAsync()).Stage);
        Assert.Equal(instance.Pid, (await AttachedReadyAsync()).SwPid);
        Assert.Equal(["setVisible 1 True"], events);
        Assert.Empty(new JournalStore(dataRoot.JournalPath(SlotId.User)).Load()?.EntriesFor(instance.Pid, instance.Started) ?? []);
        await ShutdownAsync();
    }

    [Fact]
    public async Task A_plain_start_waits_for_solidworks_to_answer_and_reports_nothing_meanwhile()
    {
        // SPEC/01 §5.4: a start that is not recovering sends nothing new; the bridge says "SolidWorks
        // is not answering" after 20 s and its 60 s start timeout ends a start that never answers.
        using var release = new ManualResetEventSlim(false);
        _finder.Block = release;
        _finder.Next(FakeFinder.Instance());
        await StartAsync();

        var first = _bridge!.ReceiveAsync(Ct);
        await Task.Delay(300, Ct);
        Assert.False(first.IsCompleted);
        release.Set();
        Assert.Equal(ConnectionState.Attached, Assert.IsType<StateMessage>(await first.WaitAsync(Generous, Ct)).State);
        Assert.Equal(ConnectionState.Attached, Assert.IsType<ReadyMessage>(await ReceiveAsync()).State);
        await ShutdownAsync();
    }

    [Fact]
    public async Task A_worker_started_recovering_reports_waiting_before_it_binds()
    {
        using var release = new ManualResetEventSlim(false);
        _finder.Block = release;
        _finder.Next(FakeFinder.Instance());
        await StartAsync(recovering: true);

        var waiting = Assert.IsType<RecoveryMessage>(await ReceiveAsync());
        Assert.Equal(RecoveryStage.Waiting, waiting.Stage);
        Assert.Null(waiting.Dialog);
        release.Set();
        Assert.Equal(RecoveryStage.Done, Assert.IsType<RecoveryMessage>(await ReceiveAsync()).Stage); // nothing in the journal
        await AttachedReadyAsync();
        await ShutdownAsync();
    }

    [Fact]
    public async Task Entries_of_a_solidworks_attached_after_ready_are_replayed_with_the_hold_and_reported()
    {
        var instance = FakeFinder.Instance();
        var replayer = new FakeReplayer(hasEntries: true, ReplayOutcome.Done);
        var dialogs = new FakeDialogs();
        dialogs.Show("Options");
        await StartAsync(replayer: replayer, dialogs: dialogs);
        Assert.Equal(ConnectionState.NoSolidWorks, Assert.IsType<ReadyMessage>(await ReceiveAsync()).State);

        _finder.Next(instance); // the attach loop finds it
        Assert.Equal(ConnectionState.Attached, (await NextStateAsync()).State);
        var held = await ReceiveRecoveryAsync();
        Assert.Equal((RecoveryStage.Waiting, "Options"), (held.Stage, held.Dialog)); // the same hold as at the start, reported
        await Task.Delay(200, Ct);
        Assert.Equal(0, replayer.Replays);

        dialogs.Show(null);
        Assert.Equal(RecoveryStage.Replaying, (await ReceiveRecoveryAsync()).Stage);
        Assert.Equal(RecoveryStage.Done, (await ReceiveRecoveryAsync()).Stage); // the bridge leaves left_open on this
        Assert.Equal(1, replayer.Replays);
        await ShutdownAsync();
    }

    [Fact]
    public async Task A_shutdown_during_the_starts_hold_ends_the_worker_before_ready()
    {
        _finder.Next(FakeFinder.Instance());
        var dialogs = new FakeDialogs();
        dialogs.Show("Save changes?");
        await StartAsync(replayer: new FakeReplayer(hasEntries: true), dialogs: dialogs, recovering: true);
        Assert.Equal(RecoveryStage.Waiting, Assert.IsType<RecoveryMessage>(await ReceiveAsync()).Stage);
        Assert.Equal("Save changes?", Assert.IsType<RecoveryMessage>(await ReceiveAsync()).Dialog);

        await SendAsync(new ShutdownMessage());

        Assert.Equal(ExitCodes.Ok, await ExitCodeAsync());
        Assert.True(_log.Has("worker.recoveryStopped"));
    }

    [Fact]
    public async Task A_job_gets_its_phases_and_its_result()
    {
        await StartAsync();
        await ReceiveAsync(); // ready

        var run = Tool("echo");
        await SendAsync(run);
        var (phases, result) = await ResultOfAsync(run.JobId);

        Assert.True(result.Ok);
        Assert.Equal("echo", result.Value!.Value.GetProperty("summary").GetString());
        Assert.Equal([JobPhase.Running, JobPhase.Serialising], phases);
        await ShutdownAsync();
    }

    [Fact]
    public async Task The_next_job_sent_on_reading_a_result_is_never_refused_as_busy()
    {
        await StartAsync();
        await ReceiveAsync();

        for (var i = 0; i < 25; i++)
        {
            var run = Tool("echo");
            await SendAsync(run);
            var (_, result) = await ResultOfAsync(run.JobId);
            Assert.True(result.Ok, $"job {i}: {result.Error?.Code} {result.Error?.Message}");
        }
        await ShutdownAsync();
    }

    [Fact]
    public async Task The_query_compiler_is_warm_before_ready_and_a_query_runs_through_the_pipe()
    {
        using var queries = new QueryCache(Query.Queries.Compiler);
        await StartAsync(queries: queries);
        Assert.IsType<ReadyMessage>(await ReceiveAsync());
        Assert.True(_log.Has("query.warm"), string.Join("\n", _log.Lines)); // warmed (the compile server started) before ready
        var waited = System.Diagnostics.Stopwatch.StartNew(); // the script path is warmed after ready, in the background
        while (!_log.Has("script.warm") && waited.Elapsed < Generous)
            await Task.Delay(20, Ct);
        Assert.True(_log.Has("script.warm"), string.Join("\n", _log.Lines));

        var run = new RunMessage(JobId.New(), JobKind.Query, JsonSerializer.SerializeToElement(new { code = "Enumerable.Range(1, 3).Select(i => new { I = i })" }), CallerInfo.Windows, new JobDeadlines(30_000, 600_000));
        await SendAsync(run);
        var (phases, result) = await ResultOfAsync(run.JobId);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("""[{"I":1},{"I":2},{"I":3}]""", result.Value!.Value.GetRawText());
        Assert.Equal([JobPhase.Compiling, JobPhase.Running, JobPhase.Serialising], phases);
        await ShutdownAsync();
    }

    [Fact]
    public async Task Shutdown_does_not_wait_for_a_script_warm_up_behind_a_compilation_that_hangs()
    {
        using var compiler = new QueryCompiler(new QueryLimits
        {
            MaxLambdaNesting = 10,
            MaxBindingCost = QueryLimits.MaxBindingCostCeiling,
            CompileBudget = TimeSpan.FromSeconds(1),
            ServerWallClockLimit = TimeSpan.FromSeconds(15),
        });
        using var queries = new QueryCache(compiler);
        Task<string?>? slow = null;
        var log = new TestLog(name =>
        {
            if (name != "query.warm")
                return;
            // Hold the compile server, as a compilation that hangs would, before the script warm-up asks for it.
            slow = Task.Run(() =>
            {
                using var result = compiler.Compile(Query.CompileServerTests.NestedSums(7), Ct);
                return result.Error?.Message;
            }, Ct);
            var waiting = System.Diagnostics.Stopwatch.StartNew();
            while (!compiler.Server.Busy && waiting.Elapsed < Generous)
                Thread.Sleep(10);
        });
        await StartAsync(queries: queries, configure: services => services with { Log = log });
        Assert.IsType<ReadyMessage>(await ReceiveAsync());

        await ShutdownAsync();

        Assert.False(slow!.IsCompleted, "the worker's exit lasted as long as the compilation holding the server");
        Assert.False(log.Has("script.warm"), string.Join("\n", log.Lines));
        Assert.False(log.Has("script.warmFailed"), string.Join("\n", log.Lines));
        await slow;
    }

    [Fact]
    public async Task A_warm_up_that_fails_is_logged_and_ready_is_still_sent()
    {
        using var compiler = new QueryCompiler(serverExecutable: Path.Combine(_root, "no-such-compile-server.exe"));
        using var queries = new QueryCache(compiler);
        await StartAsync(queries: queries);

        Assert.IsType<ReadyMessage>(await ReceiveAsync());
        Assert.True(_log.Has("query.warmFailed"), string.Join("\n", _log.Lines));
        Assert.False(_log.Has("query.warm"));

        // The worker runs on; a query says why it cannot compile.
        var run = new RunMessage(JobId.New(), JobKind.Query, JsonSerializer.SerializeToElement(new { code = "1" }), CallerInfo.Windows, new JobDeadlines(30_000, 600_000));
        await SendAsync(run);
        var (_, result) = await ResultOfAsync(run.JobId);
        Assert.Equal(ErrorCode.CompileError, result.Error?.Code);
        await ShutdownAsync();
    }

    [Fact]
    public async Task A_warm_up_slower_than_its_wait_does_not_hold_ready_back()
    {
        using var compiler = new QueryCompiler();
        using var queries = new QueryCache(compiler);
        var finishWarm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var log = new TestLog(name =>
        {
            // Keep the warm-up task incomplete even if compilation wins the race with recovery.
            if (name is "query.warm" or "query.warmFailed")
                finishWarm.Task.GetAwaiter().GetResult();
        });
        try
        {
            await StartAsync(queries: queries, warmWait: TimeSpan.Zero, configure: services => services with { Log = log });
            Assert.IsType<ReadyMessage>(await ReceiveAsync());
            Assert.True(log.Has("query.warmSlow"), string.Join("\n", log.Lines));
        }
        finally
        {
            finishWarm.TrySetResult();
        }

        // The compiler still serves the first query.
        var run = new RunMessage(JobId.New(), JobKind.Query, JsonSerializer.SerializeToElement(new { code = "6 * 7" }), CallerInfo.Windows, new JobDeadlines(30_000, 600_000));
        await SendAsync(run);
        var (_, result) = await ResultOfAsync(run.JobId);
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("42", result.Value!.Value.GetRawText());
        await ShutdownAsync();
    }

    [Fact]
    public async Task Without_solidworks_a_read_tool_is_sw_not_running()
    {
        await StartAsync();
        await ReceiveAsync();

        var run = Tool("sw_feature_tree", new { file = @"C:\Work\a.sldprt" });
        await SendAsync(run);
        var (_, result) = await ResultOfAsync(run.JobId);

        Assert.Equal(ErrorCode.SwNotRunning, result.Error?.Code);
        await ShutdownAsync();
    }

    [Fact]
    public async Task Cancel_stops_the_running_job_and_a_second_job_meanwhile_is_refused_as_busy()
    {
        await StartAsync();
        await ReceiveAsync();

        var slow = Tool("wait_for_cancel");
        var second = Tool("echo");
        await SendAsync(slow);
        await SendAsync(second);
        var (_, refused) = await ResultOfAsync(second.JobId);
        Assert.Equal(ErrorCode.SwBusy, refused.Error?.Code);

        await SendAsync(new CancelMessage(slow.JobId));
        var (_, cancelled) = await ResultOfAsync(slow.JobId);
        Assert.Equal(ErrorCode.Cancelled, cancelled.Error?.Code);
        await ShutdownAsync();
    }

    [Fact]
    public async Task Shutdown_cancels_the_job_in_flight_and_exits_cleanly()
    {
        await StartAsync();
        await ReceiveAsync();
        await SendAsync(Tool("wait_for_cancel"));
        await ShutdownAsync();
        Assert.True(_log.Has("job.failed")); // ended as cancelled, not abandoned
    }

    [Fact]
    public async Task The_bridge_closing_the_pipe_ends_the_worker()
    {
        await StartAsync();
        await ReceiveAsync();
        await _bridge!.DisposeAsync();
        await _server.DisposeAsync();
        Assert.Equal(ExitCodes.Ok, await ExitCodeAsync());
    }

    [Fact]
    public async Task A_message_only_the_worker_sends_is_a_protocol_error()
    {
        await StartAsync();
        await ReceiveAsync();
        await SendAsync(new ReadyMessage("0.1.0", ConnectionState.Attached));
        Assert.Equal(ExitCodes.ProtocolError, await ExitCodeAsync());
    }

    [Fact]
    public async Task Heartbeats_come_while_a_job_runs_and_none_after_its_result()
    {
        await StartAsync(configure: s => s with { HeartbeatInterval = TimeSpan.FromMilliseconds(50) });
        Assert.IsType<ReadyMessage>(await ReceiveAsync());
        var run = Tool("sleep_400");
        await SendAsync(run);

        var heartbeats = 0;
        IpcMessage message;
        while ((message = await ReceiveAsync()) is not ResultMessage)
        {
            if (message is HeartbeatMessage heartbeat && heartbeat.JobId == run.JobId)
                heartbeats++;
        }
        Assert.True(heartbeats >= 3, $"{heartbeats} heartbeats before the result");

        // Nothing of the job follows its result (the idle status, with the recycle inputs, may).
        var after = new List<IpcMessage>();
        var quiet = DateTime.UtcNow + TimeSpan.FromMilliseconds(300);
        Task<IpcMessage?>? next = null;
        while (DateTime.UtcNow < quiet)
        {
            next ??= _bridge!.ReceiveAsync(Ct);
            if (await Task.WhenAny(next, Task.Delay(50, Ct)) == next)
            {
                after.Add((await next)!);
                next = null;
            }
        }
        Assert.DoesNotContain(after, m => m is HeartbeatMessage);
        await SendAsync(new ShutdownMessage());
        Assert.Equal(ExitCodes.Ok, await ExitCodeAsync());
        await _client.DisposeAsync();
        if (next is not null)
            await DrainAfterAsync(next);
        else
            await DrainAsync();
    }

    [Fact]
    public async Task While_not_attached_the_idle_status_carries_the_recycle_inputs_and_no_documents()
    {
        await StartAsync();
        Assert.Equal(ConnectionState.NoSolidWorks, Assert.IsType<ReadyMessage>(await ReceiveAsync()).State);

        StatusMessage? status = null;
        while (status is null)
            status = await ReceiveAsync() as StatusMessage;
        Assert.Equal(0, status.OpenDocuments);
        Assert.Null(status.ActiveDocument);
        Assert.True(status.PrivateBytes > 0); // SPEC/02 §8: recycle by memory has its input with no SolidWorks too
        Assert.Equal(0, status.ScriptsLoaded);
        await ShutdownAsync();
    }

    [Fact]
    public async Task A_selection_that_excludes_the_attached_instance_lets_it_go_and_attaches_by_the_new_choice()
    {
        var first = FakeFinder.Instance(4242);
        var second = FakeFinder.Instance(4343);
        _finder.Next(first);
        await StartAsync();
        Assert.Equal(first.Pid, (await AttachedReadyAsync()).SwPid);

        _finder.Next(second);
        await SendAsync(new SelectionMessage([new InstanceRef(first.Pid, first.Started)]));

        Assert.Equal(ConnectionState.NoSolidWorks, (await NextStateAsync()).State);
        var attached = await NextStateAsync();
        Assert.Equal((ConnectionState.Attached, second.Pid), (attached.State, attached.SwPid));
        var (_, result) = await SelectionResultAsync();
        Assert.Equal(new SelectionResultMessage(true, Attached: Ref(second)), result);
        Assert.True(_log.Has("attach.left"));
        Assert.True(_log.Has("selection.changed"));
        await ShutdownAsync();
    }

    [Fact]
    public async Task A_status_read_from_the_instance_before_a_switch_never_follows_the_new_instances_state()
    {
        // B6's acceptance run: after a pin's switch, sw_status showed the pinned SolidWorks with the other one's document.
        // A status read from the instance before was checked, then posted after the new instance's state. Here the read
        // is held on the STA with the switch queued behind it, and the moment after the read (its private bytes) is held
        // until the new instance's state is out: that status must never come after the state.
        var first = FakeFinder.Instance(4242);
        var second = FakeFinder.Instance(4343);
        using var reading = new ManualResetEventSlim(false);
        using var readRelease = new ManualResetEventSlim(false);
        using var pastRead = new ManualResetEventSlim(false);
        using var bytesRelease = new ManualResetEventSlim(false);
        var holdRead = 0;
        var holdBytes = 0;
        _finder.Next(first);
        await StartAsync(configure: s => s with
        {
            ReadStatus = instance =>
            {
                if (ReferenceEquals(instance, first) && Interlocked.Exchange(ref holdRead, 0) == 1)
                {
                    reading.Set();
                    readRelease.Wait(Generous);
                    Volatile.Write(ref holdBytes, 1); // the next private-bytes read is this status's
                }
                return ReferenceEquals(instance, first)
                    ? new StatusMessage(1, DateTimeOffset.UtcNow, new ActiveDocumentInfo(@"C:\Work\first.SLDPRT", DocumentKind.Part, "Default"))
                    : new StatusMessage(0, DateTimeOffset.UtcNow);
            },
            PrivateBytes = () =>
            {
                if (Interlocked.Exchange(ref holdBytes, 0) == 1)
                {
                    pastRead.Set();
                    bytesRelease.Wait(Generous);
                }
                return 1_000_000;
            },
        });
        try
        {
            Assert.Equal(first.Pid, (await AttachedReadyAsync()).SwPid);
            Assert.Equal(1, (await NextStatusAsync()).OpenDocuments); // the first one's document, through the stand-in read

            Volatile.Write(ref holdRead, 1);
            Assert.True(reading.Wait(Generous, Ct), "the held status read");
            _finder.Block = pastRead; // the switch ranks before it lets the first go: only once the read has returned
            _finder.Next(second);
            await SendAsync(new SelectionMessage([], Ref(second)));
            await LoggedAsync("selection.changed");
            readRelease.Set();

            // Read until a status the loop sends after the held one (the loop sends one at a time).
            var seen = new List<IpcMessage>();
            var afterHeld = false;
            while (true)
            {
                var message = await ReceiveAsync();
                seen.Add(message);
                if (message is StatusMessage && afterHeld)
                    break;
                if (message is StateMessage { State: ConnectionState.Attached } attached && attached.SwPid == second.Pid)
                {
                    bytesRelease.Set(); // the held status goes on now: posted, it would follow this state
                    afterHeld = true;
                }
            }
            var switched = seen.FindIndex(m => m is StateMessage { State: ConnectionState.Attached });
            Assert.Equal([ConnectionState.NoSolidWorks, ConnectionState.Attached], seen.OfType<StateMessage>().Select(s => s.State));
            Assert.DoesNotContain(seen.Skip(switched), m => m is StatusMessage { OpenDocuments: > 0 });
            Assert.Equal(0, Assert.IsType<StatusMessage>(seen[^1]).OpenDocuments); // the second one's own status
            Assert.Same(second, _connection.Instance);
            await ShutdownAsync();
        }
        finally
        {
            readRelease.Set();
            pastRead.Set();
            bytesRelease.Set();
        }
    }

    [Fact]
    public async Task A_pin_switches_between_jobs_and_clearing_it_ranks_again()
    {
        var first = FakeFinder.Instance(4242);
        var pinned = FakeFinder.Instance(4343);
        _finder.Next(first);
        await StartAsync();
        Assert.Equal(first.Pid, (await AttachedReadyAsync()).SwPid);

        _finder.Next(pinned);
        await SendAsync(new SelectionMessage([], Ref(pinned)));
        Assert.Equal(ConnectionState.NoSolidWorks, (await NextStateAsync()).State);
        Assert.Equal(pinned.Pid, (await NextStateAsync()).SwPid);
        Assert.Equal(Ref(pinned), (await SelectionResultAsync()).Result.Attached);

        _finder.Next(first); // ranking now picks the other one
        await SendAsync(SelectionMessage.None);
        Assert.Equal(ConnectionState.NoSolidWorks, (await NextStateAsync()).State);
        Assert.Equal(first.Pid, (await NextStateAsync()).SwPid);
        Assert.Equal(new SelectionResultMessage(true, Attached: Ref(first)), (await SelectionResultAsync()).Result);
        Assert.Same(pinned, _finder.Current.Last()); // ranked again with the pinned instance as a candidate
        await ShutdownAsync();
    }

    [Fact]
    public async Task Clearing_the_pin_keeps_the_instance_when_it_ranks_first_anyway()
    {
        var first = FakeFinder.Instance(4242);
        var pinned = FakeFinder.Instance(4343);
        _finder.Next(first);
        await StartAsync();
        Assert.Equal(first.Pid, (await AttachedReadyAsync()).SwPid);
        _finder.Next(pinned);
        await SendAsync(new SelectionMessage([], Ref(pinned)));
        Assert.Equal(Ref(pinned), (await SelectionResultAsync()).Result.Attached);

        _finder.Next(FakeFinder.Instance(4343)); // ranking picks the same process again
        await SendAsync(SelectionMessage.None);

        var (seen, result) = await SelectionResultAsync();
        Assert.Equal(new SelectionResultMessage(true, Attached: Ref(pinned)), result);
        Assert.Empty(seen.OfType<StateMessage>()); // no NoSolidWorks / Attached blip
        Assert.Same(pinned, _connection.Instance);
        Assert.True(_log.Has("attach.kept"));
        await ShutdownAsync();
    }

    [Fact]
    public async Task A_switch_is_refused_while_the_instance_still_has_journal_entries()
    {
        var first = FakeFinder.Instance(4242);
        _finder.Next(first);
        var replayer = new FakeReplayer(true, ReplayOutcome.Incomplete);
        await StartAsync(replayer: replayer, configure: s => s with { RecoveryLimits = new() { ReplayLimit = TimeSpan.FromMilliseconds(200), ReplayRetry = TimeSpan.FromMilliseconds(50) } });
        Assert.Equal(RecoveryStage.LeftOpen, (await ReceiveRecoveryUntilAsync(RecoveryStage.LeftOpen)).Stage);
        var passes = replayer.Replays;

        _finder.Next(FakeFinder.Instance(4343));
        await SendAsync(new SelectionMessage([Ref(first)]));

        // Its entries are tried again first, through recovery: the stages are reported as at an attach.
        Assert.Equal(RecoveryStage.Replaying, (await ReceiveRecoveryAsync()).Stage);
        Assert.Equal(RecoveryStage.LeftOpen, (await ReceiveRecoveryAsync()).Stage);
        var (seen, result) = await SelectionResultAsync();
        Assert.False(result.Applied);
        Assert.Contains("still has journal entries", result.Reason, StringComparison.Ordinal);
        Assert.Equal(Ref(first), result.Attached);
        Assert.Empty(seen.OfType<StateMessage>());
        Assert.True(replayer.Replays > passes);
        Assert.Equal(first.Pid, _connection.Instance?.Pid);
        Assert.Null(_selection.Current.Pinned); // the old pin is kept, as the tray keeps it
        Assert.Equal([Ref(first)], _selection.Current.Excluded); // the exclusion stays: it is another slot's
        await ShutdownAsync();
    }

    [Fact]
    public async Task A_switch_replays_through_recovery_holding_while_a_dialog_is_up_and_switches_once_it_closes()
    {
        var first = FakeFinder.Instance(4242);
        var second = FakeFinder.Instance(4343);
        _finder.Next(first);
        var replayer = new FakeReplayer(hasEntries: false, ReplayOutcome.Done) { EntriesGoWhenDone = true };
        var dialogs = new FakeDialogs();
        await StartAsync(replayer: replayer, dialogs: dialogs);
        Assert.Equal(first.Pid, (await AttachedReadyAsync()).SwPid);

        replayer.Entries = true; // a change a job could not set back
        dialogs.Show("Save changes?");
        _finder.Next(second);
        await SendAsync(new SelectionMessage([Ref(first)]));

        var held = await ReceiveRecoveryAsync();
        Assert.Equal((RecoveryStage.Waiting, "Save changes?"), (held.Stage, held.Dialog));
        await Task.Delay(300, Ct);
        Assert.Equal(0, replayer.Replays); // nothing is closed behind the user's dialog
        Assert.Same(first, _connection.Instance);

        dialogs.Show(null);
        Assert.Equal(RecoveryStage.Replaying, (await ReceiveRecoveryAsync()).Stage);
        Assert.Equal(RecoveryStage.Done, (await ReceiveRecoveryAsync()).Stage);
        var (seen, result) = await SelectionResultAsync();
        Assert.Equal(new SelectionResultMessage(true, Attached: Ref(second)), result);
        Assert.Equal([ConnectionState.NoSolidWorks, ConnectionState.Attached], seen.OfType<StateMessage>().Select(s => s.State));
        Assert.Equal(1, replayer.Replays);
        await ShutdownAsync();
    }

    [Fact]
    public async Task A_dialog_that_outlasts_the_wait_refuses_the_switch()
    {
        var first = FakeFinder.Instance(4242);
        _finder.Next(first);
        var replayer = new FakeReplayer(hasEntries: false, ReplayOutcome.Done) { EntriesGoWhenDone = true };
        var dialogs = new FakeDialogs();
        await StartAsync(replayer: replayer, dialogs: dialogs, configure: s => s with { RecoveryLimits = new() { WaitLimit = TimeSpan.FromMilliseconds(300), DialogPoll = TimeSpan.FromMilliseconds(50) } });
        Assert.Equal(first.Pid, (await AttachedReadyAsync()).SwPid);

        replayer.Entries = true;
        dialogs.Show("Save changes?");
        _finder.Next(FakeFinder.Instance(4343));
        var otherSlots = new InstanceRef(4545, first.Started);
        var pin = new SelectionMessage([otherSlots], Ref(FakeFinder.Instance(4343)));
        await SendAsync(pin);

        Assert.Equal(RecoveryStage.Waiting, (await ReceiveRecoveryAsync()).Stage);
        Assert.Equal(RecoveryStage.LeftOpen, (await ReceiveRecoveryAsync()).Stage);
        var (seen, result) = await SelectionResultAsync();
        Assert.False(result.Applied);
        Assert.Equal(Ref(first), result.Attached);
        Assert.Empty(seen.OfType<StateMessage>());
        Assert.Equal(0, replayer.Replays);
        Assert.Same(first, _connection.Instance);
        Assert.Null(_selection.Current.Pinned); // the pin was not taken
        Assert.Equal([otherSlots], _selection.Current.Excluded); // but the exclusion it brought stays
        await ShutdownAsync();
    }

    [Fact]
    public async Task A_selection_during_a_job_is_applied_after_its_result()
    {
        var first = FakeFinder.Instance(4242);
        var second = FakeFinder.Instance(4343);
        _finder.Next(first);
        await StartAsync();
        Assert.Equal(first.Pid, (await AttachedReadyAsync()).SwPid);

        var run = Tool("hold");
        await SendAsync(run);
        Assert.True(_holding.Wait(Generous, Ct));
        _finder.Next(second);
        await SendAsync(new SelectionMessage([Ref(first)]));
        await Task.Delay(300, Ct);
        Assert.Same(first, _connection.Instance); // not while the job runs
        Assert.False(_log.Has("attach.left"));

        _release.Set();
        var order = new List<IpcMessage>();
        SelectionResultMessage? result = null;
        while (result is null)
        {
            var message = await ReceiveAsync();
            if (message is ResultMessage or StateMessage or SelectionResultMessage)
                order.Add(message);
            result = message as SelectionResultMessage;
        }
        Assert.Equal(run.JobId, Assert.IsType<ResultMessage>(order[0]).JobId); // the result first, then the switch
        Assert.Equal([ConnectionState.NoSolidWorks, ConnectionState.Attached], order.OfType<StateMessage>().Select(s => s.State));
        Assert.Equal(Ref(second), result.Attached);
        await ShutdownAsync();
    }

    [Fact]
    public async Task Each_selection_is_answered_under_its_own_seq_whatever_the_order()
    {
        var first = FakeFinder.Instance(4242);
        var second = FakeFinder.Instance(4343);
        _finder.Next(first);
        await StartAsync();
        Assert.Equal(first.Pid, (await AttachedReadyAsync()).SwPid);

        var run = Tool("hold");
        await SendAsync(run);
        Assert.True(_holding.Wait(Generous, Ct));
        _finder.Next(second);
        await SendAsync(new SelectionMessage([Ref(first)]) { Seq = 7 });
        await SendAsync(new SelectionMessage([Ref(first)]) { Seq = 8 });
        await SendAsync(new SelectionMessage([], AllowedOnly: []) { Seq = 9 }); // refused at once (test features off), before 7 and 8
        var (_, refused) = await SelectionResultAsync();
        Assert.Equal((9L, false), (refused.Seq, refused.Applied));

        _release.Set();
        var (_, replaced) = await SelectionResultAsync();
        Assert.Equal((7L, false), (replaced.Seq, replaced.Applied));
        Assert.Contains("newer selection replaced it", replaced.Reason, StringComparison.Ordinal);
        var (_, applied) = await SelectionResultAsync();
        Assert.Equal(new SelectionResultMessage(true, Attached: Ref(second)) { Seq = 8 }, applied);
        await ShutdownAsync();
    }

    [Fact]
    public async Task A_job_sent_as_a_selection_starts_applying_waits_only_for_its_decision_and_is_refused_when_it_becomes_a_replay()
    {
        var first = FakeFinder.Instance(4242);
        _finder.Next(first);
        var replayer = new FakeReplayer(hasEntries: false, ReplayOutcome.Done) { EntriesGoWhenDone = true };
        var dialogs = new FakeDialogs();
        await StartAsync(replayer: replayer, dialogs: dialogs, configure: s => s with { RecoveryLimits = new() { WaitLimit = TimeSpan.FromSeconds(3), DialogPoll = TimeSpan.FromMilliseconds(50) } });
        Assert.Equal(first.Pid, (await AttachedReadyAsync()).SwPid);

        var a = Tool("hold");
        await SendAsync(a);
        Assert.True(_holding.Wait(Generous, Ct));
        replayer.Entries = true; // a change job A could not set back
        dialogs.Show("Save changes?");
        _finder.Next(FakeFinder.Instance(4343));
        using var deciding = new ManualResetEventSlim(false);
        replayer.OnHasEntries = () => deciding.Wait(Generous); // the decision holds until job B waits for it
        await SendAsync(new SelectionMessage([Ref(first)]));
        _release.Set();
        Assert.Null((await ResultOfAsync(a.JobId)).Result.Error);

        var b = Tool("count") with { ReportExecutionStart = true };
        await SendAsync(b); // as the bridge does on reading A's result: the apply is starting
        await LoggedAsync("job.waitsForSelection");
        deciding.Set();

        // B is refused as soon as the apply turns into a replay, not after the replay's hold.
        var seen = new List<IpcMessage>();
        ResultMessage? refused = null;
        while (refused is null)
        {
            var message = await ReceiveAsync();
            seen.Add(message);
            refused = message is ResultMessage r && r.JobId == b.JobId ? r : null;
        }
        Assert.Equal((ErrorCode.SwBusy, JobRunner.ReplayRunningMessage), (refused.Error?.Code, refused.Error?.Message));
        Assert.True(refused.ExecutionSkipped);
        Assert.DoesNotContain(seen, m => m is RunStartedMessage started && started.JobId == b.JobId);
        Assert.DoesNotContain(seen, m => m is RecoveryMessage { Stage: RecoveryStage.LeftOpen });

        // The replay holds for the dialog, ends left_open, and the switch is refused; B never runs.
        Assert.Equal(RecoveryStage.LeftOpen, (await ReceiveRecoveryUntilAsync(RecoveryStage.LeftOpen)).Stage);
        Assert.False((await SelectionResultAsync()).Result.Applied);
        await Task.Delay(300, Ct);
        Assert.Equal(0, Volatile.Read(ref _counted));
        Assert.Equal(0, replayer.Replays);
        Assert.Same(first, _connection.Instance);
        await ShutdownAsync();
    }

    [Fact]
    public async Task A_replay_started_after_the_pipe_precheck_refuses_the_query_before_execution()
    {
        using var queries = new QueryCache(Query.Queries.Compiler);
        var replayer = new FakeReplayer(hasEntries: true, ReplayOutcome.Done);
        var dialogs = new FakeDialogs();
        dialogs.Show("Save changes?");
        using var attaching = new ManualResetEventSlim(false);
        using var releaseAttach = new ManualResetEventSlim(false);
        replayer.OnHasEntries = () =>
        {
            attaching.Set();
            releaseAttach.Wait(Generous);
        };

        await StartAsync(queries: queries, replayer: replayer, dialogs: dialogs);
        Assert.Equal(ConnectionState.NoSolidWorks, Assert.IsType<ReadyMessage>(await ReceiveAsync()).State);

        var run = new RunMessage(JobId.New(), JobKind.Query, JsonSerializer.SerializeToElement(new { code = "6 * 7" }),
            CallerInfo.Windows, new JobDeadlines(30_000, 600_000)) { ReportExecutionStart = true };
        var seen = new List<IpcMessage>();
        _finder.Next(FakeFinder.Instance());
        try
        {
            // Hold the attach's journal check on the STA while the job passes the worker-side
            // pre-check and compiles. The attach starts its dialog-held replay ahead of the job.
            Assert.True(attaching.Wait(Generous, Ct));
            await SendAsync(run);
            while (true)
            {
                var message = await ReceiveAsync();
                seen.Add(message);
                if (message is PhaseMessage { Phase: JobPhase.Running } phase && phase.JobId == run.JobId)
                    break;
                Assert.False(message is ResultMessage earlyResult && earlyResult.JobId == run.JobId, "The query finished before reaching the STA gate.");
            }
        }
        finally
        {
            releaseAttach.Set();
        }

        while (seen[^1] is not ResultMessage result || result.JobId != run.JobId)
            seen.Add(await ReceiveAsync());
        var refused = Assert.IsType<ResultMessage>(seen[^1]);
        Assert.Equal((ErrorCode.SwBusy, JobRunner.ReplayRunningMessage), (refused.Error?.Code, refused.Error?.Message));
        Assert.True(refused.ExecutionSkipped);
        Assert.Equal(JobTiming.Zero, refused.Timing);
        Assert.DoesNotContain(seen, message => message is RunStartedMessage started && started.JobId == run.JobId);
        Assert.Equal(0, replayer.Replays);
        await ShutdownAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_worker_only_sends_execution_acknowledgments_to_an_opted_in_bridge(bool optIn)
    {
        _finder.Next(FakeFinder.Instance(4242));
        await StartAsync();
        await AttachedReadyAsync();
        var run = Tool("sleep_400") with { ReportExecutionStart = optIn };
        await SendAsync(run);

        var running = false;
        var started = false;
        while (true)
        {
            var message = await ReceiveAsync();
            if (message is PhaseMessage { Phase: JobPhase.Running } phase && phase.JobId == run.JobId)
                running = true;
            if (message is RunStartedMessage acknowledgment && acknowledgment.JobId == run.JobId)
            {
                Assert.True(running);
                Assert.False(started);
                started = true;
            }
            if (message is ResultMessage result && result.JobId == run.JobId)
            {
                Assert.True(result.Ok);
                Assert.False(result.ExecutionSkipped);
                Assert.True(result.Timing.RunMs > 0);
                Assert.Equal(optIn, started);
                break;
            }
        }
        await ShutdownAsync();
    }

    [Fact]
    public async Task A_job_sent_after_a_selections_replay_ends_waits_for_the_switch_and_runs_after_it()
    {
        var first = FakeFinder.Instance(4242);
        var second = FakeFinder.Instance(4343);
        _finder.Next(first);
        var replayer = new FakeReplayer(hasEntries: false, ReplayOutcome.Done) { EntriesGoWhenDone = true };
        await StartAsync(replayer: replayer);
        Assert.Equal(first.Pid, (await AttachedReadyAsync()).SwPid);

        var a = Tool("hold");
        await SendAsync(a);
        Assert.True(_holding.Wait(Generous, Ct));
        replayer.Entries = true; // a change job A could not set back: the switch replays first
        _finder.Next(second);
        using var switching = new ManualResetEventSlim(false);
        var checks = 0;
        replayer.OnHasEntries = () =>
        {
            if (Interlocked.Increment(ref checks) == 2)
                switching.Wait(Generous); // the switch after the replay (its entries check) is slow
        };
        await SendAsync(new SelectionMessage([Ref(first)]));
        _release.Set();
        Assert.Null((await ResultOfAsync(a.JobId)).Result.Error);
        Assert.Equal(RecoveryStage.Done, (await ReceiveRecoveryUntilAsync(RecoveryStage.Done)).Stage);
        await Until(() => Volatile.Read(ref checks) == 2, "the switch's entries check");

        // B comes after the replay ended, while the switch is still being made (as the bridge sends it on reading done).
        var b = Tool("count");
        await SendAsync(b);
        await LoggedAsync("job.waitsForSelection");
        await Task.Delay(200, Ct);
        Assert.Equal(0, Volatile.Read(ref _counted)); // held back: it must not run beside the switch
        switching.Set();

        var seen = new List<IpcMessage>();
        ResultMessage? done = null;
        while (done is null)
        {
            var message = await ReceiveAsync();
            seen.Add(message);
            done = message is ResultMessage r && r.JobId == b.JobId ? r : null;
        }
        Assert.Null(done.Error);
        var answered = seen.FindIndex(m => m is SelectionResultMessage);
        Assert.True(answered >= 0, "the switch was answered before B's result");
        Assert.Equal(new SelectionResultMessage(true, Attached: Ref(second)), seen[answered]);
        Assert.Equal(1, Volatile.Read(ref _counted));
        Assert.Same(second, _connection.Instance);
        await ShutdownAsync();
    }

    [Fact]
    public async Task A_job_waiting_for_a_selections_decision_can_be_cancelled_and_never_runs()
    {
        var first = FakeFinder.Instance(4242);
        var second = FakeFinder.Instance(4343);
        _finder.Next(first);
        var replayer = new FakeReplayer(hasEntries: false);
        await StartAsync(replayer: replayer);
        Assert.Equal(first.Pid, (await AttachedReadyAsync()).SwPid);

        var a = Tool("hold");
        await SendAsync(a);
        Assert.True(_holding.Wait(Generous, Ct));
        _finder.Next(second);
        using var deciding = new ManualResetEventSlim(false);
        replayer.OnHasEntries = () => deciding.Wait(Generous); // the decision is slow (a SolidWorks busy answering)
        await SendAsync(new SelectionMessage([Ref(first)]));
        _release.Set();
        Assert.Null((await ResultOfAsync(a.JobId)).Result.Error);

        var b = Tool("count");
        await SendAsync(b);
        await LoggedAsync("job.waitsForSelection");
        await SendAsync(new CancelMessage(b.JobId)); // the bridge's deadline, or the tray
        var (_, cancelled) = await ResultOfAsync(b.JobId);
        Assert.Equal(ErrorCode.Cancelled, cancelled.Error?.Code);

        deciding.Set();
        var (_, result) = await SelectionResultAsync();
        Assert.Equal(new SelectionResultMessage(true, Attached: Ref(second)), result);
        Assert.Equal(0, Volatile.Read(ref _counted));
        await ShutdownAsync();
    }

    [Fact]
    public async Task A_selection_that_came_before_ready_is_applied_once_ready()
    {
        var first = FakeFinder.Instance(4242);
        var second = FakeFinder.Instance(4343);
        _finder.Next(first);
        var dialogs = new FakeDialogs();
        dialogs.Show("Save changes?");
        await StartAsync(replayer: new FakeReplayer(hasEntries: true, ReplayOutcome.Done) { EntriesGoWhenDone = true }, dialogs: dialogs, recovering: true);
        Assert.Equal(RecoveryStage.Waiting, (await ReceiveRecoveryAsync()).Stage);
        Assert.Equal("Save changes?", (await ReceiveRecoveryAsync()).Dialog); // attached to the first, its replay held

        _finder.Next(second);
        await SendAsync(new SelectionMessage([Ref(first)]));
        await Task.Delay(200, Ct);
        dialogs.Show(null);

        Assert.Equal(RecoveryStage.Done, (await ReceiveRecoveryUntilAsync(RecoveryStage.Done)).Stage);
        await AttachedReadyAsync();
        var (seen, result) = await SelectionResultAsync();
        Assert.Equal(new SelectionResultMessage(true, Attached: Ref(second)), result);
        Assert.Equal(second.Pid, seen.OfType<StateMessage>().Last().SwPid);
        await ShutdownAsync();
    }

    [Fact]
    public async Task An_allow_list_is_refused_unless_test_features_are_on()
    {
        await StartAsync();
        Assert.IsType<ReadyMessage>(await ReceiveAsync());
        await SendAsync(new SelectionMessage([], AllowedOnly: []));
        var (_, result) = await SelectionResultAsync();
        Assert.False(result.Applied);
        Assert.Contains("Debug builds only", result.Reason, StringComparison.Ordinal);
        Assert.True(_log.Has("selection.refused"));
        await ShutdownAsync();
    }

    [Fact]
    public async Task Test_jobs_are_refused_unless_test_features_are_on()
    {
        await StartAsync();
        Assert.IsType<ReadyMessage>(await ReceiveAsync());
        var run = new RunMessage(JobId.New(), JobKind.Test, JsonSerializer.SerializeToElement(new { what = "setCommandInProgress", args = new { holdMs = 0 } }), CallerInfo.Windows, new JobDeadlines(30_000, 600_000));
        await SendAsync(run);
        var (_, result) = await ResultOfAsync(run.JobId);
        Assert.Equal(ErrorCode.InvalidArgument, result.Error?.Code);
        await ShutdownAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _release.Set(); // a held job ends, so the worker can
        if (_bridge is not null)
            await _bridge.DisposeAsync();
        await _server.DisposeAsync();
        await _client.DisposeAsync();
        if (_worker is not null)
            await _worker.WaitAsync(Generous, CancellationToken.None).ContinueWith(_ => { }, TaskScheduler.Default);
        _connection.Dispose();
        _sta.Dispose();
        _holding.Dispose();
        _release.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private async Task StartAsync(InstanceStateProvider? states = null, QueryCache? queries = null, TimeSpan? warmWait = null, IJournalReplayer? replayer = null, FakeDialogs? dialogs = null, bool recovering = false, Func<WorkerServices, WorkerServices>? configure = null)
    {
        await Task.WhenAll(_server.WaitForConnectionAsync(Ct), _client.ConnectAsync(Ct));
        var dataRoot = new DataRoot(_root);
        var tools = new IToolHandler[]
        {
            new FakeTool("echo", false, _ => new JsonObject { ["summary"] = "echo" }),
            new FakeTool("wait_for_cancel", false, c =>
            {
                c.Cancel.WaitHandle.WaitOne(Generous);
                c.Cancel.ThrowIfCancellationRequested();
                return new JsonObject { ["summary"] = "not cancelled" };
            }),
            new FeatureTreeTool(),
            new FakeTool("sleep_400", false, _ =>
            {
                Thread.Sleep(400);
                return new JsonObject { ["summary"] = "slept" };
            }),
            new FakeTool("count", false, _ =>
            {
                Interlocked.Increment(ref _counted);
                return new JsonObject { ["summary"] = "counted" };
            }),
            new FakeTool("hold", false, _ =>
            {
                _holding.Set();
                _release.Wait(Generous);
                return new JsonObject { ["summary"] = "held" };
            }),
        }.ToDictionary(t => t.Name);
        var services = new WorkerServices(_sta, _connection, states ?? new InstanceStateProvider(dataRoot, _log, TimeProvider.System), tools, _log, TimeProvider.System, dataRoot, "0.1.0")
        {
            PollInterval = TimeSpan.FromMilliseconds(50),
            StatusInterval = TimeSpan.FromMilliseconds(100),
            Queries = queries,
            WarmWait = warmWait ?? Generous,
            Recovering = recovering,
            Replayer = replayer,
            Dialogs = dialogs ?? new FakeDialogs(),
            SolidWorksPids = () => [FakeFinder.Instance().Pid], // never the real Running Object Table
            StartTimeOf = pid => pid == FakeFinder.Instance().Pid ? FakeFinder.Instance().Started : null,
            IsRunning = (_, _) => true,
            Selection = _selection,
        };
        _worker = new WorkerHost(configure is null ? services : configure(services)).RunAsync(_client, Ct);
        _bridge = new FramedChannel(_server, leaveOpen: true);
    }

    private async Task ShutdownAsync()
    {
        await SendAsync(new ShutdownMessage());
        var drained = DrainAsync();
        Assert.Equal(ExitCodes.Ok, await ExitCodeAsync());
        await _client.DisposeAsync(); // the worker's process would end here, and its end of the pipe with it
        await drained.WaitAsync(Generous, Ct);
    }

    // Reads what the worker still sends until it closes the pipe, as the bridge does.
    private async Task DrainAsync()
    {
        try
        {
            while (await _bridge!.ReceiveAsync(Ct) is not null)
            {
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or IpcProtocolException)
        {
            // the worker's end closed
        }
    }

    private async Task<int> ExitCodeAsync()
    {
        try
        {
            return await _worker!.WaitAsync(Generous, Ct);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException("The worker did not exit. Its log:\n" + string.Join("\n", _log.Lines), ex);
        }
    }

    private Task SendAsync(IpcMessage message) => _bridge!.SendAsync(message, Ct);

    private static async Task Until(Func<bool> condition, string what)
    {
        var until = DateTime.UtcNow + Generous;
        while (!condition())
        {
            if (DateTime.UtcNow > until)
                throw new TimeoutException("Timed out waiting for: " + what);
            await Task.Delay(10, Ct);
        }
    }

    // Waits until the worker has logged the event.
    private async Task LoggedAsync(string name)
    {
        var until = DateTime.UtcNow + Generous;
        while (!_log.Has(name))
        {
            if (DateTime.UtcNow > until)
                throw new TimeoutException($"'{name}' was never logged. The log:\n" + string.Join("\n", _log.Lines));
            await Task.Delay(20, Ct);
        }
    }

    // The start's state and ready when it attached: the state that names the instance comes first (SPEC/02 §4.1 as built).
    private async Task<StateMessage> AttachedReadyAsync()
    {
        var state = Assert.IsType<StateMessage>(await ReceiveAsync());
        Assert.Equal(ConnectionState.Attached, state.State);
        Assert.Equal(ConnectionState.Attached, Assert.IsType<ReadyMessage>(await ReceiveAsync()).State);
        return state;
    }

    // The next status message; other messages meanwhile are passed over.
    private async Task<StatusMessage> NextStatusAsync()
    {
        while (true)
        {
            if (await ReceiveAsync() is StatusMessage status)
                return status;
        }
    }

    // The next state message; status, heartbeat and other messages meanwhile are passed over.
    private async Task<StateMessage> NextStateAsync()
    {
        while (true)
        {
            if (await ReceiveAsync() is StateMessage state)
                return state;
        }
    }

    // Reads up to the next selectionResult; returns it and what came before it.
    private async Task<(List<IpcMessage> Seen, SelectionResultMessage Result)> SelectionResultAsync()
    {
        var seen = new List<IpcMessage>();
        while (true)
        {
            var message = await ReceiveAsync();
            if (message is SelectionResultMessage result)
                return (seen, result);
            seen.Add(message);
        }
    }

    private static InstanceRef Ref(AttachedInstance instance) => new(instance.Pid, instance.Started);

    private async Task<RecoveryMessage> ReceiveRecoveryUntilAsync(RecoveryStage stage)
    {
        while (true)
        {
            if (await ReceiveAsync() is RecoveryMessage recovery && recovery.Stage == stage)
                return recovery;
        }
    }

    // Finishes a read already started, then drains what is left, as the bridge does.
    private async Task DrainAfterAsync(Task<IpcMessage?> pending)
    {
        try
        {
            if (await pending.WaitAsync(Generous, Ct) is null)
                return;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or IpcProtocolException)
        {
            return;
        }
        await DrainAsync();
    }

    // The next recovery message; status and state messages the loops send meanwhile are passed over.
    private async Task<RecoveryMessage> ReceiveRecoveryAsync()
    {
        while (true)
        {
            if (await ReceiveAsync() is RecoveryMessage recovery)
                return recovery;
        }
    }

    private async Task<IpcMessage> ReceiveAsync() =>
        await _bridge!.ReceiveAsync(Ct).WaitAsync(Generous, Ct) ?? throw new InvalidOperationException("The worker closed the pipe.");

    private async Task<(List<JobPhase> Phases, ResultMessage Result)> ResultOfAsync(JobId job)
    {
        var phases = new List<JobPhase>();
        while (true)
        {
            switch (await ReceiveAsync())
            {
                case PhaseMessage phase when phase.JobId == job:
                    phases.Add(phase.Phase);
                    break;
                case ResultMessage result when result.JobId == job:
                    return (phases, result);
            }
        }
    }

    private static RunMessage Tool(string name, object? payload = null) =>
        new(JobId.New(), JobKind.Tool, JsonSerializer.SerializeToElement(payload ?? new { }), CallerInfo.Windows, new JobDeadlines(30_000, 600_000), name);

    private sealed class FakeTool(string name, bool needsSolidWorks, Func<ToolContext, JsonObject> run) : IToolHandler
    {
        public string Name => name;

        public bool NeedsSolidWorks => needsSolidWorks;

        public JsonObject Run(JsonElement payload, ToolContext context) => run(context);
    }
}
