using System.IO;
using System.Text.Json;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Timing;

internal sealed class BridgeObservations(TimeProvider time, TimingLog log)
{
    internal const int Backlog = 64;
    private static readonly TimeSpan TurnGap = TimeSpan.FromMinutes(2);
    private static readonly byte[] Newline = [(byte)'\n'];
    private readonly Lock _gate = new();
    private readonly Lock _completionGate = new();
    private readonly Lock _unattributedCompletion = new();
    private readonly string _id = Guid.NewGuid().ToString("N");
    private readonly MonitorEnvelope?[] _events = new MonitorEnvelope[Backlog];
    private readonly Queue<MonitorCall> _calls = new();
    private readonly Queue<MonitorFlag> _flags = new();
    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);
    private TaskCompletionSource _changed = NewSignal();
    private DateOnly _safetyDay = Day(time.GetUtcNow());
    private SafetyTally _safety = new();
    private MonitorState _state = new([], [], [], 0, null, Safety: MonitorSafety.Empty(Day(time.GetUtcNow())));
    private long _sequence;
    private long _nextTurnKey;
    private long? _lastTurnPrune;

    public event Action? Changed;

    public MonitorState State
    {
        get { lock (_gate) return _state; }
    }

    public void UpdateState(IReadOnlyList<MonitorSession> sessions, IReadOnlyList<MonitorSlot> slots,
        IReadOnlyList<ExtensionRouteStatus>? extensionCalls = null)
    {
        lock (_gate)
        {
            if (_state.Sessions.SequenceEqual(sessions) && _state.Slots.SequenceEqual(slots) &&
                (_state.ExtensionCalls ?? []).SequenceEqual(extensionCalls ?? []))
                return;
            var confirmations = slots.Select(slot => slot.CurrentWrite)
                .OfType<MonitorWrite>().Where(write => write.Stage == "confirming").ToArray();
            _state = _state with { Sessions = sessions, Slots = slots, PendingConfirmations = confirmations,
                ExtensionCalls = extensionCalls is { Count: > 0 } ? extensionCalls : null };
            PublishLocked(NewEnvelope("state") with { State = _state });
        }
        Changed?.Invoke();
    }

    public void RetireSession(string session)
    {
        lock (_gate)
        {
            var stamp = time.GetTimestamp();
            if (_turns.TryGetValue(session, out var turn))
                turn.RetiredAt = stamp;
            PruneRetiredTurns(stamp);
        }
    }

    public CallStart BeginCall(string? session)
    {
        CallStart start;
        lock (_gate)
        {
            var now = time.GetUtcNow();
            var stamp = time.GetTimestamp();
            PruneRetiredTurns(stamp);
            Turn? turn = null;
            if (session is not null)
            {
                if (!_turns.TryGetValue(session, out turn) ||
                    turn.Active == 0 && time.GetElapsedTime(turn.LastEnd, stamp) > TurnGap)
                    _turns[session] = turn = new Turn((turn?.Number ?? 0) + 1, stamp, ++_nextTurnKey);
                else if (turn.Active == 0)
                    turn.IdleMs += (long)time.GetElapsedTime(turn.LastEnd, stamp).TotalMilliseconds;
                turn.RetiredAt = null;
                turn.Active++;
            }
            start = new CallStart(Guid.NewGuid().ToString("N"), now, stamp, turn);
            _state = _state with { LastCallAt = now };
            PublishLocked(NewEnvelope("state") with { State = _state });
        }
        Changed?.Invoke();
        return start;
    }

    public IReadOnlyList<string> FinishCall(CallStart start, MonitorCall call, string? effect = null,
        int? originalCharacters = null, Func<CallObservation, ObservedCallFlags>? observe = null,
        Func<IReadOnlyList<string>, int>? deliver = null)
    {
        ObservedCallFlags? detected;
        // Keep one session's results in completion order. A spill to that session's result file
        // must not hold the shared state lock or prevent another session from completing.
        lock (start.Turn?.CompletionGate ?? _unattributedCompletion)
        {
            lock (_completionGate)
            {
                lock (_gate)
                {
                    if (start.Turn is { } turn)
                    {
                        var stamp = EndTurnCallLocked(start);
                        call = call with
                        {
                            Turn = turn.Number,
                            TurnElapsedMs = (long)time.GetElapsedTime(turn.Started, stamp).TotalMilliseconds,
                            EstimatedIdleMs = turn.IdleMs,
                        };
                    }
                    call = call with { CallId = start.Id, OriginalResultCharacters = originalCharacters };
                }
                detected = observe?.Invoke(new CallObservation(call, effect, originalCharacters ?? call.ResultCharacters, start.Turn?.Key));
            }
            if (deliver is not null)
            {
                var characters = deliver(detected?.Hints ?? []);
                call = call with { ResultCharacters = characters, EstimatedTokens = (characters + 3) / 4 };
            }
            lock (_gate)
            {
                if (detected is { Flags.Count: > 0 })
                {
                    call = call with { Flags = detected.Flags.Select(flag => flag.Code).ToArray() };
                    foreach (var flag in detected.Flags)
                        RecordFlagLocked(flag with
                        {
                            SessionId = call.Session, Tool = call.Tool, JobId = call.JobId, Slot = call.Slot, CallId = call.CallId, Turn = call.Turn,
                        });
                }
                Retain(_calls, call);
                PublishLocked(NewEnvelope("call") with { Call = call });
            }
        }
        log.Write(call);
        if (detected is { Flags.Count: > 0 })
            Changed?.Invoke();
        return detected?.Hints ?? [];
    }

    public void AbandonCall(CallStart start)
    {
        lock (_gate)
            EndTurnCallLocked(start);
    }

    private long EndTurnCallLocked(CallStart start)
    {
        var stamp = time.GetTimestamp();
        if (start.Turn is { } turn && !start.TurnEnded)
        {
            start.TurnEnded = true;
            turn.Active--;
            turn.LastEnd = stamp;
        }
        return stamp;
    }

    public void RecordFlag(MonitorFlag flag)
    {
        lock (_gate)
            RecordFlagLocked(flag);
        log.WriteFlag(flag);
        Changed?.Invoke();
    }

    private void RecordFlagLocked(MonitorFlag flag)
    {
        Retain(_flags, flag);
        _state = _state with { FlagCount = _state.FlagCount + 1 };
        // A direct-COM advisory also counts toward the day's SPEC/11 measures: the flag carries the state, with both counts.
        if (flag.Code == SafetyTally.DirectComFlag && CountsToday(flag.Time) && _safety.AddDirectCom(flag.SourceId))
            _state = _state with { Safety = _safety.Snapshot(_safetyDay) };
        PublishLocked(NewEnvelope("flag") with { Flag = flag, State = flag.Code == SafetyTally.DirectComFlag ? _state : null });
    }

    /// <summary>
    /// Counts the day's SPEC/11 measures (§9 item 4) the timing log already holds, once when the bridge starts, so a restart keeps
    /// the day's direct-COM, waived-change and observed-read counts.
    /// </summary>
    public void SeedSafety()
    {
        var day = Day(time.GetUtcNow());
        // Only the measure lines are kept: a busy day's log holds thousands of call lines.
        var lines = log.ReadDay(day, line => line.Contains(SafetyTally.Kind, StringComparison.Ordinal) ||
            line.Contains(SafetyTally.DirectComFlag, StringComparison.Ordinal));
        lock (_gate)
        {
            CountsToday(time.GetUtcNow());
            foreach (var line in lines)
                _safety.TryAddLine(line);
            _state = _state with { Safety = _safety.Snapshot(_safetyDay) };
            PublishLocked(NewEnvelope("state") with { State = _state });
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// Counts a finished change whose act ran with at least one waived rule (SPEC/11 §9 item 4), by rule id. A change that never
    /// dispatched its act (refused, declined, expired) or stopped before its first write (<c>not_confirmed</c>) relaxed nothing.
    /// </summary>
    /// <param name="change">The finished record.</param>
    public void RecordFinishedChange(ChangeRecord change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (change.Policy is not { Waivers.Length: > 0 } policy || change.Outcome is "not_confirmed" or "cancelled" ||
            !change.Stages.Any(step => step.Stage == ChangeStage.Acting))
            return;
        Measure(() => RecordSafety(SafetyTally.WaivedChange, change.Stages[^1].At, change.Id,
            [.. policy.Waivers.Select(waiver => waiver.RuleId).Distinct(StringComparer.Ordinal)], change.Owner.SessionId, change.Outcome));
    }

    /// <summary>Counts an observed read that ran (SPEC/11 §9 item 4), by the rules it relaxed.</summary>
    /// <param name="read">The read's record.</param>
    public void RecordObservedRead(ObservedReadRecord read)
    {
        ArgumentNullException.ThrowIfNull(read);
        Measure(() => RecordSafety(SafetyTally.ObservedRead, read.Finished, read.Id, read.RuleIds ?? [], read.SessionId, read.Outcome));
    }

    // A measure runs on the thread that finished the change or read: it must never fail that work.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification =
        "A monitor measure is best effort; an exception would surface from the change history's Finish after the record is written.")]
    private void Measure(Action record)
    {
        try { record(); }
        catch (Exception error)
        {
            log.Failed(error.Message);
        }
    }

    private void RecordSafety(string kind, DateTimeOffset at, string id, IReadOnlyList<string> ruleIds, string? session, string? outcome)
    {
        bool counted, earlierDay;
        lock (_gate)
        {
            var today = CountsToday(at);
            earlierDay = !today;
            counted = today && (kind == SafetyTally.WaivedChange ? _safety.AddWaivedChange(id, ruleIds) : _safety.AddObservedRead(id, ruleIds));
            if (counted)
            {
                _state = _state with { Safety = _safety.Snapshot(_safetyDay) };
                PublishLocked(NewEnvelope("state") with { State = _state });
            }
        }
        // The log keeps every measure, so --timing-report has it: one from an earlier day (a change finished just before midnight,
        // recorded after another event started the new day) goes to that day's file, though the monitor counts only today's.
        // Only a repeat of one already counted today is dropped.
        if (counted || earlierDay)
            log.WriteSafety(at, kind, id, ruleIds, session, outcome);
        if (counted)
            Changed?.Invoke();
    }

    // The counts cover one local day, the day of the timing log they are written to: a later day starts them again, and an event
    // from an earlier day (an advisory written while no bridge ran) is in its own day's log only.
    private bool CountsToday(DateTimeOffset at)
    {
        var day = Day(at);
        if (day > _safetyDay)
        {
            _safetyDay = day;
            _safety = new SafetyTally();
            _state = _state with { Safety = MonitorSafety.Empty(day) };
        }
        return day == _safetyDay;
    }

    private static DateOnly Day(DateTimeOffset at) => DateOnly.FromDateTime(at.LocalDateTime);

    public void RecordWorkerCompletion(string slot, Jobs.Job job, Func<CallObservation, ObservedCallFlags> observe)
    {
        if (job.Result is not { } result || job.FinishedAt is not { } end)
            return;
        if (job.TakeObservationTiming() is not { } timing)
        {
            LogUnanswered(slot, job, result, end);
            return;
        }

        var start = job.DispatchedAt ?? job.CreatedAt;
        var request = job.Request;
        var service = request.Service is { } attribution
            ? new MonitorService(attribution.ClientName, attribution.StudyId, attribution.MonitorInitiator, attribution.BridgeJobId ?? job.Id.Value, attribution.Extension)
            : null;
        var origin = request.Service is { } submitted ? submitted.InitiatingSessionId : request.SessionId;
        var label = State.Sessions.FirstOrDefault(session => session.SessionId == origin)?.Label;
        var call = new MonitorCall(start, end, origin, label, request.Durable?.PublicTool ?? request.Tool,
            result.Error?.ToWire() ?? "ok", (long)(end - start).TotalMilliseconds, 0,
            JobId: service?.JobId ?? request.Durable?.ChangeId ?? job.Id.Value, Slot: slot, QueueWaitMs: (long)job.QueueWait.TotalMilliseconds,
            CompileMs: timing.CompileMs, SolidWorksMs: timing.RunMs, SerialiseMs: timing.SerialiseMs, WorkerMs: timing.TotalMs,
            Service: service, SlowMember: timing.SlowMember, SlowMemberMs: timing.SlowMemberMs, JobSessionId: origin,
            WorkerJobId: job.Id.Value, WorkerTool: request.Tool, IsWorkerObservation: true, ChangeId: request.Durable?.ChangeId,
            Route: timing.Route, Phases: timing.Phases, Calls: timing.Calls,
            OpenDocuments: timing.OpenDocuments);
        FinishCall(new CallStart(Guid.NewGuid().ToString("N"), start, 0, null), call, observe: observe);
    }

    // A write the worker never answered still gets its line in the timing log, without phases. Only the log: the monitor's
    // calls and flags are as before.
    private void LogUnanswered(string slot, Jobs.Job job, ToolResult result, DateTimeOffset end)
    {
        if (UnansweredWrite.Route(job) is not { } route || !job.TakeUnanswered())
            return;
        var start = job.DispatchedAt ?? job.CreatedAt;
        var request = job.Request;
        log.Write(new MonitorCall(start, end, request.SessionId, null, request.Durable?.PublicTool ?? request.Tool,
            result.Error?.ToWire() ?? "ok", (long)(end - start).TotalMilliseconds, 0,
            JobId: request.Durable?.ChangeId ?? job.Id.Value, Slot: slot, QueueWaitMs: (long)job.QueueWait.TotalMilliseconds,
            JobSessionId: request.SessionId, WorkerJobId: job.Id.Value, WorkerTool: request.Tool, IsWorkerObservation: true,
            ChangeId: request.Durable?.ChangeId, Route: route));
    }

    public async Task ServeAsync(Stream pipe, CancellationToken cancellationToken)
    {
        using var end = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var watch = WatchPeerAsync(pipe, end);
        try
        {
            var message = Snapshot("subscription");
            while (!end.IsCancellationRequested)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(message, MonitorJsonContext.Default.MonitorEnvelope);
                await pipe.WriteAsync(bytes, end.Token).ConfigureAwait(false);
                await pipe.WriteAsync(Newline, end.Token).ConfigureAwait(false);
                message = await NextAsync(message.Sequence, end.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // This connection owns no jobs or approvals.
        }
        finally
        {
            await end.CancelAsync().ConfigureAwait(false);
            await watch.ConfigureAwait(false);
        }
    }

    internal MonitorEnvelope Snapshot(string reason)
    {
        lock (_gate)
            return SnapshotLocked(reason);
    }

    internal async Task<MonitorEnvelope> NextAsync(long sequence, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                if (_sequence - sequence > Backlog)
                    return SnapshotLocked("overflow");
                if (sequence < _sequence)
                    return _events[(sequence + 1) % Backlog]!;
                changed = _changed.Task;
            }
            await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private MonitorEnvelope SnapshotLocked(string reason) => new(1, _id, _sequence, "snapshot", reason,
        _state, Calls: _calls.ToArray(), Flags: _flags.ToArray());

    private MonitorEnvelope NewEnvelope(string kind) => new(1, _id, ++_sequence, kind);

    // A shim can reconnect after the registry grace but before the two-minute turn gap.
    private void PruneRetiredTurns(long stamp)
    {
        if (_lastTurnPrune is { } last && time.GetElapsedTime(last, stamp) < TurnGap)
            return;
        _lastTurnPrune = stamp;
        foreach (var entry in _turns)
        {
            var turn = entry.Value;
            if (turn is { Active: 0, RetiredAt: { } retired } &&
                time.GetElapsedTime(Math.Max(retired, turn.LastEnd), stamp) > TurnGap)
                _turns.Remove(entry.Key);
        }
    }

    private void PublishLocked(MonitorEnvelope message)
    {
        _events[message.Sequence % Backlog] = message;
        var signal = _changed;
        _changed = NewSignal();
        signal.SetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void Retain<T>(Queue<T> history, T entry)
    {
        if (history.Count == Backlog)
            history.Dequeue();
        history.Enqueue(entry);
    }

    private static async Task WatchPeerAsync(Stream pipe, CancellationTokenSource end)
    {
        try
        {
            // The monitor role has no input after the hello. Both EOF and input end the subscription.
            _ = await pipe.ReadAsync(new byte[1], end.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
        await end.CancelAsync().ConfigureAwait(false);
    }

    internal sealed record CallStart(string Id, DateTimeOffset StartedAt, long Stamp, Turn? Turn)
    {
        public bool TurnEnded { get; set; }
    }

    internal sealed class Turn(long number, long started, long key)
    {
        public Lock CompletionGate { get; } = new();
        public long Number { get; } = number;
        public long Started { get; } = started;
        public long Key { get; } = key;
        public int Active { get; set; }
        public long IdleMs { get; set; }
        public long LastEnd { get; set; }
        public long? RetiredAt { get; set; }
    }
}
