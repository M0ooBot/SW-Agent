using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Jobs;

/// <summary>Owns the user slot while a write request is admitted and its read-only preflight runs.</summary>
internal sealed class WriteAdmission(ChangeHistory changes, InstanceSlot slot, IBridgeLog log, TimeProvider time)
{
    private readonly Lock _gate = new();
    private RunningPreflight? _running;
    private int _pinChanges;

    public async Task<ToolResult> RunAsync(AgentSession session, WritePreflightRequest request, JsonElement original,
        TimeSpan inlineWindow, CancellationToken clientCancel)
    {
        if (changes.SlotStatus is { } held)
            return Busy(held);
        var started = await Task.Run(() => Start(session, request, original), clientCancel).ConfigureAwait(false);
        if (started.Refusal is { } refusal)
            return refusal;
        var active = started.Active!;
        try { return await active.Completion.WaitAsync(inlineWindow, time, clientCancel).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            try { return (changes.Find(active.Id) ?? throw new IOException("The admitted change record disappeared.")).ToResult(); }
            catch (Exception error) when (IsLedgerFailure(error)) { return PersistenceFailure(error, active.Id); }
        }
    }

    public ToolResult Cancel(string id, string sessionId)
    {
        lock (_gate)
        {
            try
            {
                if (changes.Find(id) is not { } record)
                    return ToolResult.Failure(ErrorCode.NotFound, $"No durable change has the id {id}.");
                if (record.Owner.SessionId != sessionId)
                    return ToolResult.Failure(ErrorCode.NotOwner, $"Only the owning session can cancel change {id}.");
                if (record.Stage == ChangeStage.Done)
                    return ToolResult.Failure(ErrorCode.InvalidArgument, $"Change {id} has already completed.");
                if (_running is not { } running || running.Id != id)
                    return ToolResult.Failure(ErrorCode.SwBusy, $"Change {id} has no running preflight to cancel. Poll sw_change for its state.");
                if (running.Job.IsDone)
                    return ToolResult.Failure(ErrorCode.SwBusy, $"Change {id} is publishing its final report.");
                var cancelled = slot.Scheduler.Cancel(running.Job.Id, sessionId);
                return cancelled.Ok ? ToolResult.Success($"Cancellation requested for change {id}.", ("id", id)) :
                    cancelled.WithField("changeId", JsonValue.Create(id)!);
            }
            catch (Exception error) when (IsLedgerFailure(error)) { return PersistenceFailure(error, id); }
        }
    }

    public void SessionExpired(string sessionId)
    {
        lock (_gate)
        {
            if (_running is { Job.IsDone: false } running && running.Job.Request.SessionId == sessionId)
                _ = slot.Scheduler.Cancel(running.Job.Id, sessionId);
        }
    }

    public Task DrainAsync()
    {
        lock (_gate)
            return _running?.Completion ?? Task.CompletedTask;
    }

    public async Task<string?> PinAsync(InstanceRef? pin)
    {
        lock (_gate)
        {
            try
            {
                if (changes.Active() is { } change)
                    return $"Change {change.Id} holds the write slot at {ChangeHistory.StageName(change.Stage)}.";
            }
            catch (Exception error) when (IsLedgerFailure(error))
            {
                _ = PersistenceFailure(error);
                return "The durable write slot could not be checked.";
            }
            _pinChanges++;
        }
        try { return await slot.PinAsync(pin).ConfigureAwait(false); }
        finally { lock (_gate) _pinChanges--; }
    }

    /// <summary>Only pre-act changes can be finalized here. Interrupted writes need a recovery executor.</summary>
    public void SettleInterruptedPreflight()
    {
        lock (_gate)
        {
            try
            {
                if (changes.Active() is { Stage: ChangeStage.Queued or ChangeStage.Preflight } change)
                    changes.Finish(change.Id, change.Stage, "cancelled", undoAvailable: false,
                        ToolResult.Failure(ErrorCode.Cancelled, "The bridge restarted before any write was dispatched."));
            }
            catch (Exception error) when (IsLedgerFailure(error)) { _ = PersistenceFailure(error); }
        }
    }

    private (RunningPreflight? Active, ToolResult? Refusal) Start(AgentSession session,
        WritePreflightRequest request, JsonElement original)
    {
        lock (_gate)
        {
            string? admittedId = null;
            try
            {
                if (changes.SlotStatus is { } held)
                    return (null, Busy(held));
                var supervisor = slot.Supervisor.Snapshot();
                if (_pinChanges != 0 || supervisor.SelectionPending || supervisor.State != BridgeState.Ready)
                    return (null, ToolResult.Failure(ErrorCode.SwBusy, "Wait for the current SolidWorks attachment to settle."));
                if (supervisor.Attached is not { } instance)
                    return (null, ToolResult.Failure(ErrorCode.SwNotRunning, "No SolidWorks process is attached for write preflight."));

                var scope = request with { Instance = instance };
                var owner = new ChangeOwner(session.SessionId, session.Client);
                var frozen = JsonSerializer.SerializeToElement(new { original, scope = scope.ToPayload() });
                if (!changes.TryAdmit(owner, new ChangeInstance(instance.Pid, instance.Start), SnippetRequest.Tool,
                        "Inspect file export scope", frozen, out var admitted))
                    return (null, Busy(HeldWrite.From(admitted)));
                admittedId = admitted.Id;
                changes.Advance(admitted.Id, ChangeStage.Queued, ChangeStage.Preflight);
                var job = slot.Scheduler.Submit(new JobRequest(session.SessionId, WritePreflightRequest.Tool, JobKind.Tool,
                    scope.ToPayload(), session.Caller, ToolDispatcher.ReadToolDeadlines));
                var running = new RunningPreflight(admitted.Id, job);
                _running = running;
                running.Completion = CompleteAsync(running);
                return (running, null);
            }
            catch (Exception error) when (IsLedgerFailure(error)) { return (null, PersistenceFailure(error, admittedId)); }
            catch (ObjectDisposedException)
            {
                var shuttingDown = ToolResult.Failure(ErrorCode.Cancelled, "SW-Agent shut down before an export could be dispatched.");
                if (admittedId is null)
                    return (null, shuttingDown);
                try { return (null, changes.Finish(admittedId, ChangeStage.Preflight, "cancelled", undoAvailable: false, shuttingDown).ToResult()); }
                catch (Exception error) when (IsLedgerFailure(error)) { return (null, PersistenceFailure(error, admittedId)); }
            }
        }
    }

    private async Task<ToolResult> CompleteAsync(RunningPreflight running)
    {
        var job = running.Job;
        while (!job.IsDone)
        {
            var changed = job.ChangedAsync();
            if (!job.IsDone)
                await changed.ConfigureAwait(false);
        }

        var check = job.Result!;
        var report = check.Ok ? ToolResult.Failure(ErrorCode.BridgeUnavailable,
            "The closed export checks completed. A confirmed write executor is unavailable; no snippet was executed.")
            .WithField("preflight", check.ToJson()) : check;
        try
        {
            return changes.Finish(running.Id, ChangeStage.Preflight, report.Error!.Value.ToWire(), undoAvailable: false, report).ToResult();
        }
        catch (Exception error) when (IsLedgerFailure(error)) { return PersistenceFailure(error, running.Id); }
        finally
        {
            lock (_gate)
                if (ReferenceEquals(_running, running))
                    _running = null;
        }
    }

    private static ToolResult Busy(HeldWrite change) => ToolResult.Failure(ErrorCode.WriteBusy, "Another change holds the write slot.")
        .WithField("busy", change.ToJson());

    private static bool IsLedgerFailure(Exception error) => error is IOException or UnauthorizedAccessException or JsonException;

    private ToolResult PersistenceFailure(Exception error, string? id = null)
    {
        log.Event("changes.write_failed", $"{id}: {error.Message}");
        var result = ToolResult.Failure(ErrorCode.BridgeUnavailable, "The durable write state could not be accessed.");
        return id is null ? result : result.WithField("changeId", JsonValue.Create(id)!);
    }

    private sealed class RunningPreflight(string id, Job job)
    {
        public string Id { get; } = id;
        public Job Job { get; } = job;
        public Task<ToolResult> Completion { get; set; } = null!;
    }
}
