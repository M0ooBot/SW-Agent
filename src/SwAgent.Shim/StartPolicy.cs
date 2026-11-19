using SwAgent.Core;

namespace SwAgent.Shim;

/// <summary>The shim's waits and intervals (SPEC/02 §10.3, §11.2); <see cref="Default"/> holds the spec's values, tests shorten them.</summary>
internal sealed record ShimTimings
{
    /// <summary>The spec's values.</summary>
    public static ShimTimings Default { get; } = new();

    /// <summary>How long a tool call waits for the connection while a start is under way.</summary>
    public TimeSpan CallWait { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>The first wait between looks at an absent pipe while a start is under way; it doubles…</summary>
    public TimeSpan ProbeFirst { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>…up to this.</summary>
    public TimeSpan ProbeMax { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The wait between looks when no start is under way (and before the client's <c>initialize</c>, with the pipe there).</summary>
    public TimeSpan ProbeIdle { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The first interval between triggers; it doubles each time a trigger brought no pipe…</summary>
    public TimeSpan TriggerInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>…up to this.</summary>
    public TimeSpan TriggerIntervalMax { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long after a trigger or a drop a start counts as under way.</summary>
    public TimeSpan StartWindow { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How often a disabled task is tried again (an update is under way).</summary>
    public TimeSpan DisabledRetry { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How soon a task found running (with no pipe) is looked at again.</summary>
    public TimeSpan RunningRetry { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>How often a pipe owned by another user or elevation is tried again.</summary>
    public TimeSpan NotOwnedRetry { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long the bridge has to answer the replayed <c>initialize</c>.</summary>
    public TimeSpan ReplayTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>What keeps the shim from starting the bridge at all.</summary>
/// <param name="Answer">What a tool call gets meanwhile.</param>
/// <param name="What">For the log.</param>
internal sealed record StartHold(BridgeUnavailable Answer, string What);

/// <summary>
/// When the shim triggers the bridge's scheduled task, and what a tool call gets while there is no bridge
/// (SPEC/02 §10.3, §11.2, §11.3, §11.6). Pure logic over the times it is given; thread-safe (the pipe watcher
/// triggers, the client's calls ask what to answer).
/// <list type="bullet">
/// <item><c>quit-by-user.json</c> present: never (the user quit from the tray);</item>
/// <item><c>start-failed.json</c> under 10 minutes old: never; its reason is the answer;</item>
/// <item>the task disabled (an update is swapping files): no fallback, tried again every 2 s, "being updated";</item>
/// <item>the task running already with no pipe (a bridge coming up, or a killed one Task Scheduler has not seen end):
/// nothing is run (<c>IgnoreNew</c> would ignore it), and it is looked at again in 500 ms without touching the
/// interval, for at most <see cref="ShimTimings.StartWindow"/> of continuous <c>Running</c>; after that (a bridge
/// hung while starting) it is looked at once per interval and no longer counts as a start under way;</item>
/// <item>otherwise at most once per interval, the interval starting at 30 s and doubling up to 10 minutes each
/// time a trigger brought no pipe (reset when a bridge is reached).</item>
/// </list>
/// Whether a start is under way (what decides that a tool call waits) is kept here as one "under way until" time,
/// moved on by a started trigger, a task found running, a drop and a pipe seen with a connect due; plus a trigger
/// in progress, the session's first look not yet done, and an update.
/// </summary>
/// <param name="timings">The intervals.</param>
/// <param name="quitByUser">Whether <c>quit-by-user.json</c> is there now.</param>
/// <param name="startFailed">What <c>start-failed.json</c> says now, or null.</param>
internal sealed class StartPolicy(ShimTimings timings, Func<bool> quitByUser, Func<StartFailure?> startFailed)
{
    private readonly Lock _gate = new();
    private DateTimeOffset? _lastTrigger;
    private TriggerOutcome? _lastOutcome;
    private TimeSpan _interval = timings.TriggerInterval;
    private bool _triggeredSinceReached;
    private bool _triggering;
    private bool _firstLookPending = true;
    private DateTimeOffset? _runningSince;
    private DateTimeOffset _underWayUntil = DateTimeOffset.MinValue;

    /// <summary>The interval before the next trigger after a started one.</summary>
    public TimeSpan Interval
    {
        get
        {
            lock (_gate)
                return _interval;
        }
    }

    /// <summary>Whether <c>quit-by-user.json</c> is there now.</summary>
    public bool QuitByUser => quitByUser();

    /// <summary>Whether the last trigger found the task disabled.</summary>
    public bool Updating
    {
        get
        {
            lock (_gate)
                return _lastOutcome == TriggerOutcome.Disabled;
        }
    }

    /// <summary>Whether the last trigger found no task.</summary>
    public bool TaskMissing
    {
        get
        {
            lock (_gate)
                return _lastOutcome == TriggerOutcome.Missing;
        }
    }

    /// <summary>What keeps the shim from starting the bridge now, or null.</summary>
    /// <param name="now">The time now.</param>
    /// <returns>The hold.</returns>
    public StartHold? Hold(DateTimeOffset now)
    {
        if (quitByUser())
            return new StartHold(BridgeUnavailable.QuitFromTray(), BridgeStartMarkers.QuitByUserFileName);
        if (startFailed() is { } failure && failure.HoldsAt(now))
            return new StartHold(BridgeUnavailable.StartFailed(failure.Reason), BridgeStartMarkers.StartFailedFileName + ": " + failure.Reason);
        return null;
    }

    /// <summary>Whether to trigger the task now (the pipe being absent).</summary>
    /// <param name="now">The time now.</param>
    /// <returns>True to trigger.</returns>
    public bool ShouldTrigger(DateTimeOffset now)
    {
        if (Hold(now) is not null)
            return false;
        lock (_gate)
        {
            if (_lastTrigger is not { } last)
                return true;
            var wait = _lastOutcome switch
            {
                TriggerOutcome.Disabled => timings.DisabledRetry,
                TriggerOutcome.Running when RunningIsYoung(now) => timings.RunningRetry,
                _ => _interval,
            };
            return now - last >= wait;
        }
    }

    /// <summary>The session's first look at the pipe (and its trigger, if one was due) is done: until then a start counts as under way.</summary>
    public void Looked()
    {
        lock (_gate)
            _firstLookPending = false;
    }

    /// <summary>A trigger is about to run: a start counts as under way until <see cref="Triggered"/> says how it went.</summary>
    public void BeginTrigger()
    {
        lock (_gate)
            _triggering = true;
    }

    /// <summary>Records a trigger.</summary>
    /// <param name="outcome">What it did.</param>
    /// <param name="now">When.</param>
    public void Triggered(TriggerOutcome outcome, DateTimeOffset now)
    {
        lock (_gate)
            Record(outcome, now);
    }

    private void Record(TriggerOutcome outcome, DateTimeOffset now)
    {
        _triggering = false;
        _lastTrigger = now;
        _lastOutcome = outcome;
        if (outcome == TriggerOutcome.Running)
        {
            // Nothing was run: the interval stays as it is, and the next look comes soon while the run is young.
            _runningSince ??= now;
            UnderWayUntil(_runningSince.Value + timings.StartWindow);
            return;
        }
        _runningSince = null;
        if (outcome == TriggerOutcome.Disabled)
            return; // nothing was run either; an update is under way while the task stays disabled
        if (_triggeredSinceReached)
        {
            // The previous trigger brought no pipe (else the bridge would have been reached and this reset).
            _interval = _interval * 2 > timings.TriggerIntervalMax ? timings.TriggerIntervalMax : _interval * 2;
        }
        _triggeredSinceReached = true;
        if (outcome == TriggerOutcome.Started)
            UnderWayUntil(now + timings.StartWindow);
    }

    private bool RunningIsYoung(DateTimeOffset now) => _runningSince is { } since && now - since < timings.StartWindow;

    private void UnderWayUntil(DateTimeOffset until)
    {
        if (until > _underWayUntil)
            _underWayUntil = until;
    }

    /// <summary>A bridge was reached: the interval starts again from its first value, and no start is under way.</summary>
    public void Reached()
    {
        lock (_gate)
        {
            _interval = timings.TriggerInterval;
            _triggeredSinceReached = false;
            _lastTrigger = null;
            _lastOutcome = null;
            _runningSince = null;
            _underWayUntil = DateTimeOffset.MinValue;
        }
    }

    /// <summary>The connection dropped: a reconnect is under way.</summary>
    /// <param name="now">When.</param>
    public void Dropped(DateTimeOffset now)
    {
        lock (_gate)
            UnderWayUntil(now + timings.StartWindow);
    }

    /// <summary>The pipe is there and a connect is due (one about to begin, or one that failed for a moment): a start is under way.</summary>
    /// <param name="now">When the pipe was seen.</param>
    public void PipeSeen(DateTimeOffset now)
    {
        lock (_gate)
            UnderWayUntil(now + timings.StartWindow);
    }

    /// <summary>
    /// Whether a start is under way: the session's first look not yet done, a trigger in progress, a started trigger in the
    /// last 30 s, the task found running for less than 30 s, a reconnect after a drop, the pipe seen with a connect due, or
    /// an update. Never while a hold says no start will come.
    /// </summary>
    /// <param name="now">The time now.</param>
    /// <returns>True while one is.</returns>
    public bool StartUnderWay(DateTimeOffset now)
    {
        if (Hold(now) is not null)
            return false;
        lock (_gate)
            return _firstLookPending || _triggering || _lastOutcome == TriggerOutcome.Disabled || now < _underWayUntil;
    }

    /// <summary>What a tool call gets now when it cannot be relayed.</summary>
    /// <param name="now">The time now.</param>
    /// <returns>The answer.</returns>
    public BridgeUnavailable Answer(DateTimeOffset now)
    {
        if (Hold(now) is { } hold)
            return hold.Answer;
        if (Updating)
            return BridgeUnavailable.BeingUpdated();
        if (TaskMissing)
            return BridgeUnavailable.NoStartPossible();
        return BridgeUnavailable.StartingTimedOut();
    }
}
