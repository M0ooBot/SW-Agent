using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Sta;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Connection;

/// <summary>The connection's state machine (DESIGN.md §7.1): NoSolidWorks, Attached, Lost, and back.</summary>
public sealed partial class SolidWorksConnectionTests : IDisposable
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);
    private readonly StaRunner _sta = new("test STA", new ComMessageFilter());
    private readonly FakeFinder _finder = new();
    private readonly TestLog _log = new();
    private readonly List<StateMessage> _states = [];
    private readonly List<(AttachedInstance Instance, Action OnExit)> _watches = [];
    private readonly SolidWorksConnection _connection;

    public SolidWorksConnectionTests()
    {
        _connection = new SolidWorksConnection(_sta, _finder, pinnedPid: null, _log, (instance, onExit) =>
        {
            lock (_watches)
                _watches.Add((instance, onExit));
            return null;
        });
        _connection.StateChanged += m =>
        {
            lock (_states)
                _states.Add(m);
        };
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Starts_with_no_solidworks_and_stays_so_while_none_is_found()
    {
        Assert.Equal(ConnectionState.NoSolidWorks, _connection.State);
        Assert.False(await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct));
        Assert.Null(_connection.Instance);
        Assert.Empty(_states);
        Assert.True(_log.Has("attach.none"));
    }

    [Fact]
    public async Task Attaching_reports_the_process_its_start_time_and_revision()
    {
        var instance = FakeFinder.Instance();
        _finder.Next(instance);

        Assert.True(await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct));

        Assert.Same(instance, _connection.Instance);
        var state = Assert.Single(_states);
        Assert.Equal(new StateMessage(ConnectionState.Attached, instance.Pid, instance.Started, "34.0.0"), state);
        Assert.Equal(state, _connection.Describe());
        Assert.Same(instance, Assert.Single(_watches).Instance);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Exact_adoption_never_announces_an_instance_that_becomes_excluded_or_exits_during_the_exit_watch(bool exclude)
    {
        var found = FakeFinder.Instance();
        var reference = new InstanceRef(found.Pid, found.Started);
        var selection = new SelectionState(new InstanceSelection(new SelectionMessage([], AllowedOnly: [reference])));
        var instance = found with { Selection = selection };
        _finder.Next(instance);
        using var connection = new SolidWorksConnection(_sta, _finder, pinnedPid: found.Pid, _log, (_, onExit) =>
        {
            if (exclude)
                selection.Set(new InstanceSelection(new SelectionMessage([reference], AllowedOnly: [reference])));
            else
                onExit();
            return null;
        });
        connection.StateChanged += _states.Add;

        Assert.False(await _sta.RunAsync(connection.TryAttach).WaitAsync(Generous, Ct));
        Assert.Equal(ConnectionState.NoSolidWorks, connection.State);
        Assert.Null(connection.Instance);
        Assert.Empty(_states);
    }

    [Fact]
    public async Task A_lost_instance_goes_lost_then_back_to_no_solidworks_after_its_release_on_the_sta()
    {
        var instance = FakeFinder.Instance();
        _finder.Next(instance);
        await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct);

        _watches.Single().OnExit(); // the process exited
        await _sta.RunAsync(() => { }).WaitAsync(Generous, Ct); // the release was queued behind any work in flight

        Assert.Equal(
            [ConnectionState.Attached, ConnectionState.Lost, ConnectionState.NoSolidWorks],
            _states.Select(s => s.State));
        Assert.Equal(instance.Pid, _states[1].SwPid);
        Assert.Equal(ConnectionState.NoSolidWorks, _connection.State);
        Assert.Null(_connection.Instance);

        _connection.ReportLost(instance, "a late report");
        Assert.Equal(3, _states.Count); // a report about an instance already gone is ignored
    }

    [Fact]
    public async Task After_a_loss_the_next_look_attaches_again()
    {
        var first = FakeFinder.Instance(1);
        var second = FakeFinder.Instance(2);
        _finder.Next(first);
        await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct);
        _connection.ReportLost(first, "test");
        await _sta.RunAsync(() => { }).WaitAsync(Generous, Ct);

        _finder.Next(second);
        Assert.True(await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct));
        Assert.Same(second, _connection.Instance);
    }

    [Fact]
    public async Task The_attach_loop_keeps_looking_while_there_is_none()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var loop = _connection.RunAttachLoopAsync(TimeSpan.FromMilliseconds(10), stop.Token);
        while (_finder.Calls < 3)
            await Task.Delay(10, Ct);
        _finder.Next(FakeFinder.Instance());
        while (_connection.State != ConnectionState.Attached)
            await Task.Delay(10, Ct);

        var calls = _finder.Calls;
        await Task.Delay(100, Ct);
        Assert.Equal(calls, _finder.Calls); // attached: no more looking
        await stop.CancelAsync();
        await loop.WaitAsync(Generous, Ct);
    }

    [Fact]
    public async Task A_pinned_pid_is_passed_to_the_finder()
    {
        using var pinned = new SolidWorksConnection(_sta, _finder, pinnedPid: 777, _log, (_, _) => null);
        await _sta.RunAsync(pinned.TryAttach).WaitAsync(Generous, Ct);
        Assert.Equal(777, Assert.Single(_finder.Asked));
    }

    [Fact]
    public async Task An_exit_seen_while_attaching_is_reported_after_attached()
    {
        // The watch starts before Attached is announced and sees the process already gone.
        var states = new List<ConnectionState>();
        using var connection = new SolidWorksConnection(_sta, _finder, null, _log, (_, onExit) =>
        {
            onExit();
            return null;
        });
        connection.StateChanged += m => states.Add(m.State);
        _finder.Next(FakeFinder.Instance());

        await _sta.RunAsync(connection.TryAttach).WaitAsync(Generous, Ct);
        await _sta.RunAsync(() => { }).WaitAsync(Generous, Ct);

        Assert.Equal([ConnectionState.Attached, ConnectionState.Lost, ConnectionState.NoSolidWorks], states);
        Assert.Equal(ConnectionState.NoSolidWorks, connection.State);
    }

    [Fact]
    public async Task A_failing_listener_does_not_stop_the_attach_or_its_watch()
    {
        _connection.StateChanged += _ => throw new InvalidOperationException("listener bug");
        _finder.Next(FakeFinder.Instance());

        Assert.True(await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct));

        Assert.Equal(ConnectionState.Attached, _connection.State);
        Assert.Single(_watches); // the watch started before any listener ran
        Assert.True(_log.Has("state.listenerFailed"));
    }

    private static AttachedInstance Answering(Func<object?> pid) =>
        FakeFinder.Instance() with { App = StandIn.Create<ISldWorks>(("GetProcessID", _ => pid())) };

    private static Exception Failure(int hr) => Marshal.GetExceptionForHR(hr)!;

    private const int ObjectDisconnected = unchecked((int)0x80010108);

    private async Task<(bool Survived, bool Marked)> AskAsync(AttachedInstance instance, Exception error)
    {
        _finder.Next(instance);
        await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct);
        var survived = await _sta.RunAsync(() => _connection.SurvivedDisconnect(instance, error)).WaitAsync(Generous, Ct);
        return (survived, ComErrors.IsDocumentClosed(error));
    }

    // A closed document disconnects its own objects with the code a lost SolidWorks also gives: the application is asked.
    [Fact]
    public async Task A_disconnected_object_is_survived_when_the_application_answers()
    {
        var instance = Answering(() => 4242);

        Assert.Equal((true, true), await AskAsync(instance, Failure(ObjectDisconnected)));
        Assert.Same(instance, _connection.Instance);
    }

    [Theory]
    [InlineData(unchecked((int)0x800706BA))] // killed: RPC_S_SERVER_UNAVAILABLE
    [InlineData(unchecked((int)0x80010001))] // hung: the call is refused until the message filter gives up
    [InlineData(unchecked((int)0x80010108))] // the application object itself is gone
    public async Task A_failing_application_call_leaves_it_lost(int answer) =>
        Assert.Equal((false, false), await AskAsync(Answering(() => throw Failure(answer)), Failure(ObjectDisconnected)));

    [Fact]
    public async Task Another_process_answering_leaves_it_lost() =>
        Assert.Equal((false, false), await AskAsync(Answering(() => 7), Failure(ObjectDisconnected)));

    [Fact]
    public async Task Another_disconnect_is_not_asked_about() =>
        Assert.Equal((false, false), await AskAsync(Answering(() => throw new InvalidOperationException("asked")),
            Failure(unchecked((int)0x800706BA))));

    // Exiting while it answers: the exit is seen before the answer is believed.
    [Fact]
    public async Task An_exit_seen_during_the_call_leaves_it_lost()
    {
        var instance = Answering(() =>
        {
            _watches[^1].OnExit();
            return 4242;
        });

        Assert.Equal((false, false), await AskAsync(instance, Failure(ObjectDisconnected)));
    }

    // A hung SolidWorks would block the call for as long as it hangs, so its window is looked at first.
    [Fact]
    public async Task A_hung_solidworks_is_not_asked()
    {
        var asked = 0;
        var instance = Answering(() => ++asked == 0 ? 0 : 4242);
        using var connection = new SolidWorksConnection(_sta, _finder, null, _log, (_, _) => null, hung: _ => true);
        _finder.Next(instance);
        await _sta.RunAsync(connection.TryAttach).WaitAsync(Generous, Ct);

        Assert.False(await _sta.RunAsync(() => connection.SurvivedDisconnect(instance, Failure(ObjectDisconnected))).WaitAsync(Generous, Ct));
        Assert.Equal(0, asked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_exit_is_waited_for_a_little(bool exits)
    {
        var instance = FakeFinder.Instance();
        _finder.Next(instance);
        await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct);
        if (exits)
            _ = Task.Delay(TimeSpan.FromMilliseconds(200), Ct).ContinueWith(_ => _watches[^1].OnExit(), Ct);

        Assert.Equal(exits, await _connection.LostWithinAsync(instance, TimeSpan.FromSeconds(exits ? 20 : 0.3)).WaitAsync(Generous, Ct));
    }

    [Fact]
    public async Task Off_the_sta_thread_nothing_is_asked()
    {
        var instance = Answering(() => 4242);
        _finder.Next(instance);
        await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct);

        Assert.False(_connection.SurvivedDisconnect(instance, Failure(ObjectDisconnected)));
    }

    [Fact]
    public void Attaching_off_the_sta_thread_is_refused() =>
        Assert.Throws<InvalidOperationException>(() => _connection.TryAttach());

    public void Dispose()
    {
        _connection.Dispose();
        _sta.Dispose();
    }
}
