namespace SwAgent.Bridge.Tests.Support;

/// <summary>
/// A clock that moves only when the test says so (<see cref="Advance"/>), with timers, so
/// <c>Task.Delay(…, clock)</c> and the like fire exactly when the test advances past them: a test of
/// what a timer does can then never race the machine's speed. Thread-safe; callbacks run on the
/// thread that advances (or on the thread pool for a timer due at once).
/// </summary>
internal sealed class ManualClock : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
    private long _timestamp;

    /// <inheritdoc/>
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <inheritdoc/>
    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
            return _now;
    }

    /// <inheritdoc/>
    public override long GetTimestamp()
    {
        lock (_gate)
            return _timestamp;
    }

    /// <inheritdoc/>
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Moves the clock on and fires every timer that falls due on the way (a periodic one once).</summary>
    /// <param name="by">How far.</param>
    public void Advance(TimeSpan by)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(by, TimeSpan.Zero);
        List<ManualTimer> due;
        lock (_gate)
        {
            _now += by;
            _timestamp += by.Ticks;
            due = [.. _timers.Where(t => t.DueAt <= _now)];
            foreach (var timer in due)
                timer.Rearm(_now);
        }
        foreach (var timer in due)
            timer.Fire();
    }

    private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
    {
        private TimeSpan _period = Timeout.InfiniteTimeSpan;

        public DateTimeOffset? DueAt { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            var now = false;
            lock (clock._gate)
            {
                _period = period;
                clock._timers.Remove(this);
                DueAt = null;
                if (dueTime == Timeout.InfiniteTimeSpan)
                    return true;
                if (dueTime <= TimeSpan.Zero)
                {
                    now = true;
                    Rearm(clock._now);
                }
                else
                {
                    DueAt = clock._now + dueTime;
                    clock._timers.Add(this);
                }
            }
            if (now)
                ThreadPool.QueueUserWorkItem(_ => Fire());
            return true;
        }

        // Under the clock's lock: the next due time after firing, or none.
        public void Rearm(DateTimeOffset now)
        {
            clock._timers.Remove(this);
            DueAt = null;
            if (_period != Timeout.InfiniteTimeSpan && _period > TimeSpan.Zero)
            {
                DueAt = now + _period;
                clock._timers.Add(this);
            }
        }

        public void Fire() => callback(state);

        public void Dispose()
        {
            lock (clock._gate)
            {
                clock._timers.Remove(this);
                DueAt = null;
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
