using System.Collections.Concurrent;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Host.Sta;
using Xunit;

namespace SwAgent.Host.Tests.Sta;

/// <summary>
/// The heartbeat of SPEC/02 §4.2 (spike 1's mechanism): one posted message outstanding at most, taken
/// by the STA thread's message-only window while idle or by <c>MessagePending</c> while a call waits;
/// <c>inComCallSince</c> only while the last sign of a waiting call is under 2 s old; the heartbeat
/// thread beating while a job runs and never after its result.
/// </summary>
public sealed class HeartbeatTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 19, 10, 0, 0, TimeSpan.Zero);
    private readonly ManualClock _clock = new(T0);
    private readonly HeartbeatSignal _signal;
    private readonly ComMessageFilter _filter;
    private readonly StaRunner _sta;

    public HeartbeatTests()
    {
        _signal = new HeartbeatSignal(_clock);
        _filter = new ComMessageFilter(heartbeat: _signal);
        _sta = new StaRunner("heartbeat test STA", _filter);
    }

    [Fact]
    public void The_sta_thread_owns_a_message_only_window_whose_procedure_takes_the_message_while_idle()
    {
        Assert.NotEqual(0, _signal.Window);
        Assert.True(_signal.TryPost());
        Assert.True(SpinWait.SpinUntil(() => !_signal.Outstanding, TimeSpan.FromSeconds(10)), "the idle pump did not hand the message to the window");
        Assert.Equal(0, _signal.TakenInCall);
        Assert.True(_signal.TryPost()); // and the next one can go
    }

    [Fact]
    public async Task One_message_is_outstanding_at_most_and_message_pending_takes_it_out_of_the_queue()
    {
        var taken = await _sta.RunAsync(() =>
        {
            // The STA is busy (as in a long call or computation): the post stays in its queue.
            var first = _signal.TryPost();
            var second = _signal.TryPost();
            // What COM does while an outgoing call waits and a message arrives.
            _filter.MessagePending(0, 1500, 1);
            return (first, second, outstanding: _signal.Outstanding, posted: _signal.TryPost());
        });

        Assert.True(taken.first);
        Assert.False(taken.second);
        Assert.False(taken.outstanding);
        Assert.True(taken.posted);
        Assert.Equal(1, _signal.TakenInCall);
        Assert.Equal(T0.AddMilliseconds(-1500), _signal.InComCallSince());
    }

    [Fact]
    public void In_com_call_since_holds_only_while_the_last_sign_is_under_two_seconds_old()
    {
        Assert.Null(_signal.InComCallSince());
        _signal.OnMessagePending(3000);
        Assert.Equal(T0.AddSeconds(-3), _signal.InComCallSince());

        _clock.Now = T0.AddSeconds(1.9);
        Assert.Equal(T0.AddSeconds(-3), _signal.InComCallSince());
        _clock.Now = T0.AddSeconds(2);
        Assert.Null(_signal.InComCallSince()); // the call returned

        _signal.OnRetryRejected(500); // a rejected call counts too
        Assert.Equal(T0.AddSeconds(1.5), _signal.InComCallSince());
    }

    [Fact]
    public void The_heartbeat_thread_beats_while_a_job_runs_and_never_after_stop()
    {
        var sent = new ConcurrentQueue<IpcMessage>();
        using var heartbeat = new JobHeartbeat(_signal, sent.Enqueue, _clock, TimeSpan.FromMilliseconds(50));
        var job = JobId.New();
        Thread.Sleep(150);
        Assert.Empty(sent); // no job, no heartbeat

        heartbeat.Start(job);
        Assert.True(SpinWait.SpinUntil(() => sent.Count >= 3, TimeSpan.FromSeconds(10)));
        heartbeat.Stop(job);
        var count = sent.Count;
        Thread.Sleep(200);

        Assert.Equal(count, sent.Count);
        Assert.All(sent, m => Assert.Equal(job, Assert.IsType<HeartbeatMessage>(m).JobId));
        Assert.All(sent, m => Assert.Null(((HeartbeatMessage)m).InComCallSince)); // no call waited
    }

    [Fact]
    public void A_long_document_open_gets_a_progress_note_after_5_s_and_every_15_s()
    {
        var sent = new ConcurrentQueue<IpcMessage>();
        using var heartbeat = new JobHeartbeat(_signal, sent.Enqueue, _clock, TimeSpan.FromMilliseconds(20));
        var job = JobId.New();
        heartbeat.Start(job);
        heartbeat.OnPhase(new PhaseMessage(job, JobPhase.OpeningDocument));
        Thread.Sleep(100);
        Assert.DoesNotContain(sent, m => m is ProgressMessage);

        _clock.Now = T0.AddSeconds(6);
        Assert.True(SpinWait.SpinUntil(() => sent.Any(m => m is ProgressMessage), TimeSpan.FromSeconds(10)));
        Thread.Sleep(100);
        var note = Assert.Single(sent.OfType<ProgressMessage>());
        Assert.Equal("still opening the document (6 s so far)", note.Line);

        _clock.Now = T0.AddSeconds(21);
        Assert.True(SpinWait.SpinUntil(() => sent.OfType<ProgressMessage>().Count() == 2, TimeSpan.FromSeconds(10)));

        heartbeat.OnPhase(new PhaseMessage(job, JobPhase.Running)); // the open ended: no more notes
        _clock.Now = T0.AddSeconds(60);
        Thread.Sleep(100);
        Assert.Equal(2, sent.OfType<ProgressMessage>().Count());
        heartbeat.Stop(job);
    }

    public void Dispose() => _sta.Dispose();

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private long _ticks = now.UtcTicks;

        public DateTimeOffset Now
        {
            get => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
            set => Interlocked.Exchange(ref _ticks, value.UtcTicks);
        }

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
