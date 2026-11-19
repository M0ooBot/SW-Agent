using System.Globalization;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;

namespace SwAgent.Host.Sta;

/// <summary>
/// The heartbeat thread (SPEC/02 §4.2, DESIGN.md §4.1): a dedicated background thread, neither the STA
/// nor the thread pool, that runs while a job runs. Every second it posts the heartbeat message to the
/// STA thread's window (<see cref="HeartbeatSignal.TryPost"/>, never two outstanding) and sends
/// <c>heartbeat {jobId, inComCallSince}</c>. It also sends the worker's own stage note for a document
/// open that takes long (<c>progress</c>, SPEC/02 §4.1): after 5 s in <c>opening-document</c>, then
/// every 15 s. Messages for a job are sent under the lock <see cref="Stop"/> takes, so none follows
/// the job's result.
/// </summary>
internal sealed class JobHeartbeat : IDisposable
{
    /// <summary>How often a heartbeat is sent while a job runs.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(1);

    /// <summary>How long a document open runs before the first note.</summary>
    public static readonly TimeSpan LongOpen = TimeSpan.FromSeconds(5);

    /// <summary>How often the note is repeated while the open goes on.</summary>
    public static readonly TimeSpan LongOpenRepeat = TimeSpan.FromSeconds(15);

    private readonly HeartbeatSignal _signal;
    private readonly Action<IpcMessage> _send;
    private readonly TimeProvider _time;
    private readonly TimeSpan _interval;
    private readonly Thread _thread;
    private readonly object _gate = new(); // Monitor.Wait and PulseAll: an object, not a Lock
    private JobId? _job;
    private JobPhase? _phase;
    private DateTimeOffset _phaseSince;
    private DateTimeOffset? _noted;
    private bool _disposed;

    /// <summary>Starts the thread; it sends nothing until <see cref="Start"/>.</summary>
    /// <param name="signal">The STA thread's heartbeat signal.</param>
    /// <param name="send">Posts a message to the bridge (never blocks).</param>
    /// <param name="time">The clock, for the open note.</param>
    /// <param name="interval">How often to beat; <see cref="DefaultInterval"/> when null.</param>
    public JobHeartbeat(HeartbeatSignal signal, Action<IpcMessage> send, TimeProvider time, TimeSpan? interval = null)
    {
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(send);
        ArgumentNullException.ThrowIfNull(time);
        _signal = signal;
        _send = send;
        _time = time;
        _interval = interval ?? DefaultInterval;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_interval, TimeSpan.Zero, nameof(interval));
        _thread = new Thread(Loop) { IsBackground = true, Name = "SwAgent heartbeat" };
        _thread.Start();
    }

    /// <summary>A job started: beat for it.</summary>
    /// <param name="job">The job.</param>
    public void Start(JobId job)
    {
        lock (_gate)
        {
            _job = job;
            _phase = null;
            _noted = null;
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>A job ended: once this returns, nothing more is sent for it.</summary>
    /// <param name="job">The job.</param>
    public void Stop(JobId job)
    {
        lock (_gate)
        {
            if (_job == job)
            {
                _job = null;
                Monitor.PulseAll(_gate);
            }
        }
    }

    /// <summary>The running job entered a phase (the worker's own <c>phase</c> message).</summary>
    /// <param name="phase">The message.</param>
    public void OnPhase(PhaseMessage phase)
    {
        ArgumentNullException.ThrowIfNull(phase);
        lock (_gate)
        {
            if (_job != phase.JobId || _phase == phase.Phase)
                return;
            _phase = phase.Phase;
            _phaseSince = _time.GetUtcNow();
            _noted = null;
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Monitor.PulseAll(_gate);
        }
        _thread.Join(TimeSpan.FromSeconds(5));
    }

    private void Loop()
    {
        lock (_gate)
        {
            while (true)
            {
                while (!_disposed && _job is null)
                    Monitor.Wait(_gate);
                if (_disposed)
                    return;
                var job = _job!.Value;
                var due = Environment.TickCount64 + (long)_interval.TotalMilliseconds;
                for (var left = due - Environment.TickCount64; !_disposed && _job == job && left > 0; left = due - Environment.TickCount64)
                    Monitor.Wait(_gate, TimeSpan.FromMilliseconds(left));
                if (_disposed)
                    return;
                if (_job != job)
                    continue;

                // Under the lock: Stop waits for this, so nothing is sent after the job's result. Both
                // calls only post (a window message, the outbox) and never block.
                _signal.TryPost();
                _send(new HeartbeatMessage(job, _signal.InComCallSince()));
                if (OpenNote() is { } note)
                    _send(new ProgressMessage(job, note));
            }
        }
    }

    private string? OpenNote()
    {
        if (_phase != JobPhase.OpeningDocument)
            return null;
        var now = _time.GetUtcNow();
        var open = now - _phaseSince;
        if (open < LongOpen || (_noted is { } noted && now - noted < LongOpenRepeat))
            return null;
        _noted = now;
        return string.Create(CultureInfo.InvariantCulture, $"still opening the document ({open.TotalSeconds:0} s so far)");
    }
}
