using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Jobs;

internal sealed partial class JobRunner
{
    private Outcome ExecuteAgentDocumentTool(RunMessage run, Stopwatch total, List<JobFinding> findings, CancellationToken cancel)
    {
        var instance = services.Connection.Instance;
        using var journal = run.Tool is AgentDocumentTools.CleanupPreflight or AgentDocumentTools.CleanupAct
            ? new CleanupTimingJournal(services.DataRoot.ResultsDir, run.JobId, run.Deadlines.ComputeMs, staged: run.OwnedStagePlan is not null,
                maxGuardStages: run.OwnedStagePlan?.StageStarts)
            : null;
        Action<int, string>? recordStart = journal is null ? null : journal.RecordStart;
        Action<StageTiming.Entry>? recordEnd = journal is null ? null :
            entry => journal.Record(entry.CallSite, entry.Milliseconds, entry.Sequence);
#if DEBUG
        if (journal is not null && instance is not null && run.Tool == AgentDocumentTools.CleanupAct &&
            run.Payload.TryGetProperty("changeId", out var changeField) &&
            changeField.ValueKind == JsonValueKind.String && changeField.GetString() is { } changeId)
        {
            var observedSequence = 0;
            recordStart = (sequence, stage) =>
            {
                journal.RecordStart(sequence, stage);
                if (OwnedStopAcceptance.Reach(services.DataRoot, new(instance.Pid, instance.Started), changeId, stage, cancel))
                    observedSequence = sequence;
            };
            recordEnd = entry =>
            {
                if (observedSequence == entry.Sequence)
                    File.WriteAllText(Path.Combine(services.DataRoot.Root, "owned-stop-acceptance", changeId + ".finished"), "");
                journal.Record(entry.CallSite, entry.Milliseconds, entry.Sequence);
            };
        }
#endif
        using var stages = CreateOwnedStages(run, journal, cancel);
        var timing = journal is null ? null : new StageTiming(recordEnd, recordStart);
        using var elapsed = timing?.Measure("worker");
        var budget = services.BridgeClock is { } clock
            ? new CleanupStageBudget(clock, cancel, services.ReleaseInput)
            {
#if DEBUG && HOLD_OFF_PROBE
                FixtureMode = services.DataRoot.Instance is not null,
#endif
            }
            : null;
        try
        {
            StartOwnedSetup(run, stages, total);
            if (instance?.App is not ISldWorks app)
                return Outcome.Failed(new JobError(ErrorCode.SwNotRunning, NoSolidWorks), total.ElapsedMilliseconds);
            var attached = new InstanceRef(instance.Pid, instance.Started);
            if (run.Tool == AgentDocumentTools.CleanupAct)
            {
                var request = AgentCleanupActRequest.Parse(run.Payload);
#if DEBUG
                if (stages is not null)
                    stages.AfterStart = (stage, member, sequence, allowance) => OwnedStopAcceptance.ReachStage(
                        services.DataRoot, attached, request.ChangeId, run.JobId, stage, member, sequence, allowance, cancel);
#endif
                var identity = new WriteBoundaryIdentity(run.JobId, request.ChangeId, request.OwnerSessionId,
                    request.Plan.Instance, Guid.ParseExact(request.Nonce, "N"), request.PlanHash);
                return ExecuteControlledWrite(run, identity, (process, boundary) =>
                {
                    services.Send(new PhaseMessage(run.JobId, JobPhase.BackingUp));
                    var cleanupEntered = false;
                    try
                    {
                        return LiveStepInputHold.Run((ISldWorks)process.App, process.Pid, request.Plan.Artifact.Document.Title, run,
                            OwnedHoldDuration(run, total), services.Send, findings.Add,
                            hold =>
                            {
                                cleanupEntered = true;
                                stages?.BindHold(hold);
                                using var command = CommandScope(run, process);
                                command.HoldReads();
                                return request.Plan.AssemblyEditEvidence is not null
                                    ? AgentAssemblyEditCleanup.Cleanup((ISldWorks)process.App, services.DataRoot, request,
                                        Path.Combine(services.DataRoot.BackupsDir, request.ChangeId), CreateAgentCheckpointReader(process),
                                        () => hold.IsHolding, boundary, findings.Add,
                                        point => services.Log.Event("assemblyCleanup.checkpoint", $"{request.ChangeId}: {point}"),
                                        services.AgentWriteGeneration, cancel)
                                    : AgentDocuments.Cleanup((ISldWorks)process.App, request,
                                        services.DataRoot, () => hold.IsHolding && !services.ReleaseInput.IsCancellationRequested, boundary,
                                        CreateAgentCheckpointReader(process, findings.Add), cancel,
                                        finding => RecordCleanupFinding(findings, finding, journal), timing, budget, journal,
                                        () => services.ReleaseInput.IsCancellationRequested || hold.WasReleasedByUser, stages,
                                        () => InteractivePrecheck.FindBusy((ISldWorks)process.App, process.Pid));
                            }, services.ReleaseInput, cancel, services.BridgeClock);
                    }
                    catch (OperationCanceledException) when (!cleanupEntered && cancel.IsCancellationRequested &&
                        request.Plan.AssemblyEditEvidence is null)
                    {
                        var interruption = new CleanupInterruptionEvidence(request.Plan.OrderedArtifacts());
                        interruption.RecordCheckedStage("inputHold");
                        foreach (var finding in interruption.Findings("inputHold", "cooperative-stop", stillHolding: false))
                            RecordCleanupFinding(findings, finding, journal);
                        throw;
                    }
                }, findings, cancel, reportBackupDirectory: request.Plan.AssemblyEditEvidence is not null);
            }

            cancel.ThrowIfCancellationRequested();
            if (InteractivePrecheck.FindBusy(app, instance.Pid) is { } busy)
                throw new WritePreflight.BusyException($"SolidWorks cannot be inspected right now: {busy}");
            services.Send(new PhaseMessage(run.JobId, JobPhase.Preflighting));
            if (run.Tool == AgentDocumentTools.CleanupPreflight)
            {
                var request = AgentCleanupRequest.Parse(run.Payload);
                if (request.Instance != attached)
                    return Outcome.Failed(new JobError(ErrorCode.SwLost, "The requested SolidWorks generation is stale. The artifact was retained."),
                        total.ElapsedMilliseconds);
                using var command = CommandScope(run, instance);
                command.HoldReads();
                var cleanup = AgentAssemblyEditCleanup.HasReceipt(services.DataRoot, request)
                    ? timing.Time("inspectLiveAssemblyEditCleanup", () =>
                        AgentAssemblyEditCleanup.Inspect(app, services.DataRoot, request, services.AgentWriteGeneration, cancel))
                    : AgentDocuments.InspectCleanup(app, request, timing, budget, cancel, stages);
                return new Outcome(JsonSerializer.SerializeToNode(cleanup, JsonSerializerOptions.Web),
                    null, total.ElapsedMilliseconds, 0, null);
            }

            var describe = run.Tool == AgentDocumentTools.Describe;
            var args = new Payload(run.Payload, describe ? AgentDocumentTools.Describe : AgentDocumentTools.Checkpoint);
            var target = args.RequiredString(describe ? "target" : "documentRef");
            args.RejectUnknown();
            if (!describe && !target.StartsWith(AgentDocuments.ReferencePrefix, StringComparison.Ordinal))
                throw new ArgumentException("Checkpoint requires a document reference returned by sw_describe_document.");
            using var document = AgentDocuments.Resolve(app, target);
            if (describe)
                return new Outcome(JsonSerializer.SerializeToNode(document.State, JsonSerializerOptions.Web), null, total.ElapsedMilliseconds, 0, null);
            services.Send(new PhaseMessage(run.JobId, JobPhase.BackingUp));
            var checkpoint = LiveStepInputHold.Run(app, instance.Pid, document.State.Title, run,
                TimeSpan.FromMilliseconds(run.Deadlines.ComputeMs) - total.Elapsed, services.Send, findings.Add,
                hold =>
                {
                    using var command = CommandScope(run, instance);
                    command.HoldReads();
                    return AgentDocuments.CaptureCheckpoint(app, document.State, Path.Combine(services.DataRoot.BackupsDir, "checkpoints"),
                        CreateAgentCheckpointReader(instance), _ => CleanupStageBudget.RequireAvailable(null,
                            () => hold.IsHolding, () => services.ReleaseInput.IsCancellationRequested || hold.WasReleasedByUser, cancel),
                        null, cancel);
                }, services.ReleaseInput, cancel);
            return new Outcome(JsonSerializer.SerializeToNode(checkpoint, JsonSerializerOptions.Web), null, total.ElapsedMilliseconds, 0, null);
        }
        catch (Exception error)
        {
            var lost = Lost(instance, error);
            if (error is CleanupBudgetStop stop && !lost && !cancel.IsCancellationRequested)
            {
                findings.Add(stop.Finding());
                return Outcome.Failed(JobError.From(ErrorCode.PreflightFailed, stop), total.ElapsedMilliseconds);
            }
            if (error is CleanupStageInterrupted interrupted && !lost)
            {
                if (run.Tool == AgentDocumentTools.CleanupPreflight && interrupted.InputWasReleased)
                    findings.Add(new JobFinding("ownedInputReleased", "", interrupted.Message));
                return Outcome.Failed(interrupted.Error, total.ElapsedMilliseconds);
            }
            var failure = JobErrors.ClassifyKnown(error, cancel.IsCancellationRequested, lost) ??
                JobError.From(error is ArgumentException or JsonException ? ErrorCode.InvalidArgument : ErrorCode.PreflightFailed, error);
            return Outcome.Failed(failure, total.ElapsedMilliseconds, lost ? instance : null);
        }
    }

    private OwnedStageGuard? CreateOwnedStages(RunMessage run, CleanupTimingJournal? journal, CancellationToken cancel)
    {
        if (run.OwnedStagePlan is null)
            return null;
        if (services.BridgeClock is not { } clock || journal is null)
            throw new InvalidOperationException("A staged owned-document job requires a bridge clock and timing journal.");
        var stages = new OwnedStageGuard(run.JobId, clock, journal, services.Send, cancel, services.ReleaseInput);
#if DEBUG
        if (run.Tool is AgentDocumentTools.CleanupPreflight or AgentWriteRequest.Tool &&
            services.Connection.Instance is { } instance)
        {
            var attached = new InstanceRef(instance.Pid, instance.Started);
            stages.AfterStart = (stage, member, sequence, allowance) => OwnedStopAcceptance.ReachPreflightStage(
                services.DataRoot, attached, run.Tool == AgentDocumentTools.CleanupPreflight,
                run.JobId, stage, member, sequence, allowance, cancel);
        }
#endif
        return stages;
    }

    private void StartOwnedSetup(RunMessage run, OwnedStageGuard? stages, Stopwatch total)
    {
        if (stages is null)
            return;
        // The bridge starts setup on dispatch. Keep the worker's compile and STA queue time
        // in the wall measurement, and record setup before the first ownership inventory read.
        stages.Start("setup", setupLead: total.Elapsed);
        CaptureOwnershipInventory(run);
    }

    private TimeSpan OwnedHoldDuration(RunMessage run, Stopwatch total) =>
        run.OwnedStagePlan is null
            ? TimeSpan.FromMilliseconds(run.Deadlines.ComputeMs) - total.Elapsed
            : services.BridgeClock!.Remaining;

    private static void RecordCleanupFinding(List<JobFinding> findings, JobFinding finding, CleanupTimingJournal? journal)
    {
        if (finding.Kind == "artifactClosed")
            journal?.RecordVerifiedClose(finding.Path);
        if (finding.Kind == "cleanupInterrupted" && journal is not null && JsonNode.Parse(finding.Detail) is JsonObject evidence)
            journal.RecordCleanupInterruption(evidence);
        findings.Add(finding);
    }

    private JobCommandScope CommandScope(RunMessage run, AttachedInstance instance)
    {
        var mode = CommandInProgressSetting.Read(services.DataRoot.Root, services.Log.Event);
        services.Log.Event("job.commandInProgress", $"{run.JobId} {run.Tool} {mode}");
        return new(new SldWorksSettings((ISldWorks)instance.App), services.StateFor(instance).Journal, mode);
    }

    private HiddenDoc<ModelDoc2> CreateAgentCheckpointReader(AttachedInstance attached, Action<JobFinding>? report = null)
    {
        var state = services.StateFor(attached);
        return new HiddenDoc<ModelDoc2>(new SldWorksHiddenDocHost((ISldWorks)attached.App, attached.Pid, attached.Started),
            state.Journal, state.Leftovers, state.Unrestored, services.Log, services.Time,
            report is null ? null : new HiddenDocOptions(OnFinding: report));
    }
}
