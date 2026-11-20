using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Jobs;

/// <summary>Owns the user slot from admission through approval, the reserved worker item and durable reporting.</summary>
internal sealed class WriteAdmission(ChangeHistory changes, InstanceSlot slot, IBridgeLog log, TimeProvider time,
    string backupsDirectory, IWriteApprovalPresenter? presenter, TimeSpan? approvalTimeout = null)
{
    private readonly Lock _gate = new();
    private RunningWrite? _running;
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
                if (record.Stage == ChangeStage.Verifying)
                    return ToolResult.Success($"Verification of change {id} will finish before it reports.", ("id", id));
                RequestCancellation(running);
                return ToolResult.Success($"Cancellation requested for change {id}.", ("id", id));
            }
            catch (Exception error) when (IsLedgerFailure(error)) { return PersistenceFailure(error, id); }
        }
    }

    public void SessionExpired(string sessionId)
    {
        lock (_gate)
        {
            if (_running is { } running && running.Session.SessionId == sessionId &&
                changes.SlotStatus is { Stage: "preflight" or "confirming" })
                RequestCancellation(running);
        }
    }

    public bool StopConfirmation()
    {
        lock (_gate)
        {
            if (_running is not { } running || changes.SlotStatus is not { Stage: "confirming" })
                return false;
            RequestCancellation(running);
            return true;
        }
    }

    private void RequestCancellation(RunningWrite running)
    {
        running.Cancellation.Cancel();
        if (!running.Job.IsDone)
            _ = slot.Scheduler.Cancel(running.Job.Id, running.Session.SessionId);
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
                var active = changes.Active();
                if (active is { Stage: ChangeStage.Queued or ChangeStage.Preflight or ChangeStage.Confirming or ChangeStage.Backup } change)
                    changes.Finish(change.Id, change.Stage, "cancelled", undoAvailable: false,
                        ToolResult.Failure(ErrorCode.Cancelled, "The bridge restarted before any write was dispatched."));
                else if (active is { Stage: ChangeStage.Acting } acting)
                    changes.Advance(acting.Id, ChangeStage.Acting, ChangeStage.NeedsRecovery);
                else if (active is { Stage: ChangeStage.Verifying } verifying)
                    changes.Finish(verifying.Id, ChangeStage.Verifying, "verify_incomplete", undoAvailable: false,
                        WithBackupDirectory(ToolResult.Failure(ErrorCode.VerifyIncomplete,
                            "The bridge restarted after the act ended and before verification finished."), verifying.Id));
            }
            catch (Exception error) when (IsLedgerFailure(error)) { _ = PersistenceFailure(error); }
        }
    }

    private (RunningWrite? Active, ToolResult? Refusal) Start(AgentSession session,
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
                var running = new RunningWrite(admitted.Id, job, session, scope, original, supervisor.WorkerGeneration);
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

    private async Task<ToolResult> CompleteAsync(RunningWrite running)
    {
        try
        {
            var check = await JobResultAsync(running.Job).ConfigureAwait(false);
            if (running.Cancellation.IsCancellationRequested)
                return Finish(running, ChangeStage.Preflight, Cancelled());
            if (!check.Ok)
                return Finish(running, ChangeStage.Preflight, check);
            var instance = running.Scope.Instance!;
            if (presenter is null || !CanAct(slot.Supervisor.Snapshot(), instance, running.WorkerGeneration))
                return Finish(running, ChangeStage.Preflight, ToolResult.Failure(ErrorCode.BridgeUnavailable,
                    "The closed export checks completed. A confirmed write executor is unavailable; no snippet was executed.")
                    .WithField("preflight", check.ToJson()));
            if (running.Scope.StepFileName is not { } leaf || check.ToJson()["closedStepInputs"] is not { } inputsNode ||
                ClosedStepInputs.Read(inputsNode) is not { } inputs || !string.Equals(inputs.FileName, leaf, StringComparison.Ordinal))
                return Finish(running, ChangeStage.Preflight, ToolResult.Failure(ErrorCode.PreflightFailed,
                    "This executor supports only the guarded compiled single-part STEP route with complete file evidence."));

            var code = running.Original.GetProperty("code").GetString()!;
            var plan = new ClosedStepPlan(instance, code, inputs.Source, inputs.SourceState, inputs.OutputFolder,
                inputs.OutputIdentity, leaf, inputs.ExistingOutput, "Default");
            var intent = new WriteActRequest(running.Id, running.Session.SessionId, Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
            var payload = intent.ToPayload();
            try { _ = WriteActRequest.Parse(payload); }
            catch (ArgumentException error)
            {
                return Finish(running, ChangeStage.Preflight, ToolResult.Failure(ErrorCode.PreflightFailed, error.Message));
            }
            lock (_gate)
            {
                if (running.Cancellation.IsCancellationRequested)
                    return Finish(running, ChangeStage.Preflight, Cancelled());
                changes.Advance(running.Id, ChangeStage.Preflight, ChangeStage.Confirming, payload);
            }
            if (await RequestApprovalAsync(running, intent).ConfigureAwait(false) is { } dismissed)
                return Finish(running, ChangeStage.Confirming, dismissed);

            Job actJob;
            lock (_gate)
            {
                if (running.Cancellation.IsCancellationRequested)
                    return Finish(running, ChangeStage.Confirming, Cancelled());
                if (!CanAct(slot.Supervisor.Snapshot(), instance, running.WorkerGeneration))
                    return Finish(running, ChangeStage.Confirming,
                        ToolResult.Failure(ErrorCode.SwLost, "The bound SolidWorks generation or executable capability changed after approval."));
                changes.Advance(running.Id, ChangeStage.Confirming, ChangeStage.Backup);
                try
                {
                    actJob = slot.Scheduler.Submit(new JobRequest(running.Session.SessionId, WriteActRequest.Tool, JobKind.Tool,
                        payload, running.Session.Caller, ToolDispatcher.ReadToolDeadlines));
                }
                catch (ObjectDisposedException)
                {
                    return Finish(running, ChangeStage.Backup, ToolResult.Failure(ErrorCode.Cancelled,
                        "SW-Agent shut down before the export was dispatched."));
                }
                running.Boundary = new WriteBoundaryIdentity(actJob.Id, running.Id, running.Session.SessionId, instance,
                    Guid.ParseExact(intent.Nonce, "N"), intent.PlanHash);
                running.Job = actJob;
            }
            return FinishAct(running, await JobResultAsync(actJob).ConfigureAwait(false));
        }
        catch (Exception error) when (IsLedgerFailure(error)) { return PersistenceFailure(error, running.Id); }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_running, running))
                    _running = null;
                running.Cancellation.Dispose();
            }
        }
    }

    public string? CommitBoundary(WriteBoundaryRequest transition)
    {
        lock (_gate)
        {
            if (_running is not { Boundary: { } bound } running || running.Job.IsDone ||
                running.WorkerGeneration != transition.WorkerGeneration || bound != transition.Identity)
                return "The worker request does not match the reserved approved change.";
            if (transition.Next == WriteBoundaryStage.Acting && running.Cancellation.IsCancellationRequested)
                return "The owner cancelled before the act began.";
            var from = transition.Expected == WriteBoundaryStage.Backup ? ChangeStage.Backup : ChangeStage.Acting;
            var to = transition.Next == WriteBoundaryStage.Acting ? ChangeStage.Acting : ChangeStage.Verifying;
            if (changes.Find(bound.ChangeId)?.Stage != from)
                return "The durable change stage has already advanced or no longer matches.";
            changes.Advance(bound.ChangeId, from, to);
            return null;
        }
    }

    private async Task<ToolResult?> RequestApprovalAsync(RunningWrite running, WriteActRequest intent)
    {
        var plan = intent.Plan;
        var destination = Path.Combine(plan.OutputFolder, plan.FileName);
        var paths = new WriteApprovalPath[]
        {
            new("Closed source", plan.Source, plan.SourceState.Sha256),
            new(plan.ExistingOutput is null ? "Create STEP" : "Replace STEP", destination, plan.ExistingOutput?.Sha256),
        };
        var caller = running.Session.Caller.Kind == CallerPlatform.Wsl ? $"WSL · {running.Session.Caller.Distro}" : "Windows";
        var review = new WriteApproval(running.Id, running.Session.Client, caller, "writes-new-files",
            running.Original.GetProperty("purpose").GetString()!, plan.ExistingOutput is null ? "Create" : "Replace", destination,
            plan.Code, [.. paths], plan.OutputFolder,
            Path.Combine(backupsDirectory, running.Id), intent.PlanHash);
        using var expires = new CancellationTokenSource(approvalTimeout ?? TimeSpan.FromMinutes(10), time);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(expires.Token, running.Cancellation.Token);
        try
        {
            var accepted = await presenter!.PresentAsync(review, cancellation.Token).ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            return accepted ? null : ToolResult.Failure(ErrorCode.NotConfirmed, "The STEP export was declined.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return running.Cancellation.IsCancellationRequested ? Cancelled() :
                ToolResult.Failure(ErrorCode.NotConfirmed, "The STEP export confirmation expired.");
        }
        catch (InvalidOperationException error)
        {
            log.Event("write.confirmationFailed", $"{running.Id}: {error.Message}");
            return ToolResult.Failure(ErrorCode.BridgeUnavailable, "The STEP export confirmation could not be displayed.");
        }
    }

    private ToolResult FinishAct(RunningWrite running, ToolResult result)
    {
        var stage = changes.Find(running.Id)?.Stage ?? throw new IOException("The approved change record disappeared.");
        if (stage == ChangeStage.Acting)
        {
            return changes.Advance(running.Id, stage, ChangeStage.NeedsRecovery, interruption: result).ToResult();
        }
        if (stage == ChangeStage.Backup && result.Ok)
            result = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker did not acknowledge the required act and verification boundaries.");
        if (stage == ChangeStage.Verifying && !result.Ok)
        {
            if (result.Error != ErrorCode.VerifyFailed)
                result = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The act ended, but verification was interrupted. Outputs and backups were retained.")
                    .WithField("interruption", result.ToJson());
            result = WithBackupDirectory(result, running.Id);
        }
        return Finish(running, stage, result);
    }

    private ToolResult Finish(RunningWrite running, ChangeStage stage, ToolResult report) =>
        changes.Finish(running.Id, stage, report.Error?.ToWire() ?? "ok", undoAvailable: false, report).ToResult();

    private ToolResult WithBackupDirectory(ToolResult report, string changeId) => report.ToJson()["backupDir"] is null
        ? report.WithField("backupDir", JsonValue.Create(Path.Combine(backupsDirectory, changeId))!) : report;

    private static bool CanAct(SupervisorSnapshot supervisor, InstanceRef instance, string? generation) => supervisor.Attached == instance &&
        generation is not null && supervisor.WorkerGeneration == generation &&
        supervisor.Connection?.Revision == "34.0.0" &&
        supervisor.State == BridgeState.Ready && !supervisor.SelectionPending &&
        supervisor.WriteCapabilities?.Contains(WriteCapabilities.ClosedStep, StringComparer.Ordinal) == true;

    private static ToolResult Cancelled() => ToolResult.Failure(ErrorCode.Cancelled, "The owner cancelled before the export ran.");

    private static async Task<ToolResult> JobResultAsync(Job job)
    {
        while (!job.IsDone)
        {
            var changed = job.ChangedAsync();
            if (!job.IsDone)
                await changed.ConfigureAwait(false);
        }
        return job.Result!;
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

    private sealed class RunningWrite(string id, Job job, AgentSession session, WritePreflightRequest scope, JsonElement original,
        string? workerGeneration)
    {
        public string Id { get; } = id;
        public Job Job { get; set; } = job;
        public AgentSession Session { get; } = session;
        public WritePreflightRequest Scope { get; } = scope;
        public JsonElement Original { get; } = original;
        public string? WorkerGeneration { get; } = workerGeneration;
        public CancellationTokenSource Cancellation { get; } = new();
        public WriteBoundaryIdentity? Boundary { get; set; }
        public Task<ToolResult> Completion { get; set; } = null!;
    }
}
