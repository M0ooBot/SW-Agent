using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Extensions;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Host.Documents;
using SwAgent.Host.Query;
using SwAgent.Core.Timing;

namespace SwAgent.Host.Jobs;

internal sealed partial class JobRunner
{
    private async Task<ResultMessage> RunAgentWriteAsync(RunMessage run, Stopwatch total, List<JobFinding> findings,
        CancellationToken cancel)
    {
        AgentWriteRequest request;
        AgentWriteActRequest? act;
        try
        {
            act = run.Tool == AgentWriteActRequest.Tool ? AgentWriteActRequest.Parse(run.Payload) : null;
            request = act?.Plan.Request ?? AgentWriteRequest.Parse(run.Payload);
            using var parameters = JsonDocument.Parse(request.Params.ToJsonString());
            _ = SnippetRequest.ParseParameters(parameters.RootElement);
        }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            return Failed(run, JobError.From(ErrorCode.InvalidArgument, error), JobTiming.Zero);
        }
        if (services.AgentWriteGeneration is not { } generation || generation != request.WorkerGeneration ||
            services.Queries is not { } queries || services.AcknowledgeWriteBoundary is null)
            return Failed(run, new JobError(ErrorCode.PreflightFailed,
                "The negotiated write or its bound worker generation is unavailable. Discover the attached write capabilities again."), JobTiming.Zero);

        services.Send(new PhaseMessage(run.JobId, JobPhase.Compiling));
        var extension = act?.Extension ?? request.Extension;
        if (extension is not null)
        {
            if (services.Slot != SlotId.User)
                return Failed(run, new JobError(ErrorCode.InvalidArgument, "Extension jobs run only on the user slot."), JobTiming.Zero);
            var resolved = Stopwatch.StartNew();
            Dictionary<string, string> files;
            try
            {
                files = await Task.Run(() => WorkerLibraryFiles.Resolve(extension), cancel).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or OperationCanceledException)
            {
                return Failed(run, new JobError(cancel.IsCancellationRequested ? ErrorCode.Cancelled :
                    act is null ? ErrorCode.PreflightFailed : ErrorCode.ExtensionFailed,
                    $"Extension '{extension.Id}', entry '{extension.Entry}': {error.Message}"), JobTiming.Zero);
            }
            services.Log.Event("extension.resolved", $"{run.JobId} {extension.Id}:{extension.Entry} {resolved.ElapsedMilliseconds} ms");
            return await RunOnStaAsync(run, total, () => act is null
                ? InspectAgentWrite(run, request.ForPlan(), total, findings, cancel)
                : ExecuteAgentWrite(run, act,
                    (runtime, context) => ExtensionJobRunner.Execute(extension, files, runtime, context,
                        milliseconds => services.Log.Event("extension.entryReady", $"{run.JobId} {extension.Id}:{extension.Entry} {milliseconds} ms"),
                        services.ExtensionJobStarted),
                    total, findings, cancel)).ConfigureAwait(false);
        }
        var compileClock = Stopwatch.StartNew();
        try
        {
            using var compiled = await Task.Run(() => queries.GetOrCompileScript(request.Code, cancel),
                CancellationToken.None).ConfigureAwait(false);
            compileClock.Stop();
            var compileMs = compileClock.ElapsedMilliseconds;
            if (!compiled.Succeeded)
                return Failed(run, new JobError(compiled.Error.Code, compiled.Error.Message),
                    new JobTiming(compileMs, 0, 0, total.ElapsedMilliseconds));
            services.Log.Event("snippet.compiled",
                $"{run.JobId} {run.Tool} {(compiled.FromCache ? "cached" : "compiled")} in {compileMs} ms");
            return await RunOnStaAsync(run, total, () => act is null
                ? InspectAgentWrite(run, request, total, findings, cancel)
                : ExecuteAgentWrite(run, act, compiled.Query.ExecuteScript, total, findings, cancel), compileMs).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return Failed(run, new JobError(ErrorCode.Cancelled, "The negotiated write was cancelled."),
                new JobTiming(compileClock.ElapsedMilliseconds, 0, 0, total.ElapsedMilliseconds));
        }
    }

    private Outcome InspectAgentWrite(RunMessage run, AgentWriteRequest request, Stopwatch total, List<JobFinding> findings,
        CancellationToken cancel)
    {
        var clock = Stopwatch.StartNew();
        JobMeasurements.SetRoute("agent-v1/preflight");
        using var phase = JobMeasurements.Phase("preflight");
        using var timingJournal = AgentFirstSaveSetScope.IsRequested(request.Effect, request.Params)
            ? new CleanupTimingJournal(services.DataRoot.ResultsDir, run.JobId, run.Deadlines.ComputeMs, staged: run.OwnedStagePlan is not null,
                maxGuardStages: run.OwnedStagePlan?.StageStarts)
            : null;
        var timing = timingJournal is null ? null : new StageTiming(
            entry => timingJournal.Record(entry.CallSite, entry.Milliseconds, entry.Sequence), timingJournal.RecordStart);
        using var elapsed = timing?.Measure("workerPreflight");
        using var stages = CreateOwnedStages(run, timingJournal, cancel);
        var instance = services.Connection.Instance;
        if (instance is null)
            return Outcome.Failed(new JobError(ErrorCode.SwLost, NoSolidWorks), clock.ElapsedMilliseconds);
        try
        {
            StartOwnedSetup(run, stages, total);
            services.Send(new PhaseMessage(run.JobId, JobPhase.Preflighting));
            var saveSetChangeId = run.Payload.TryGetProperty(AgentFirstSaveSetScope.PreflightChangeField, out var change)
                ? change.GetString() : null;
            // SPEC/11 §6.3 item 1: the closed-part STEP scope is read in preflight through a journaled hidden read-only open.
            var hiddenState = services.StateFor(instance);
            var stepScope = new HiddenStepScopeProbe(new HiddenDoc<ModelDoc2>(
                new SldWorksHiddenDocHost((ISldWorks)instance.App, instance.Pid, instance.Started), hiddenState.Journal, hiddenState.Leftovers,
                hiddenState.Unrestored, services.Log, services.Time, new HiddenDocOptions(OnFinding: findings.Add)));
            var plan = AgentWritePreflight.Inspect(request, instance, services.DataRoot, cancel, saveSetChangeId, saveSetTiming: timing,
                saveSetStages: stages, stepScope: stepScope);
            var result = new JsonObject { [AgentWriteActRequest.ApprovalField] = plan.ToJson() };
            var qualification = StepRevisionQualification.Describe(plan.Revision, plan.Route);
            if (qualification.State == "unverified-revision")
                result["qualification"] = JsonSerializer.SerializeToNode(qualification, AgentWritePreflight.Wire);
            return new Outcome(result, null, clock.ElapsedMilliseconds, 0, null);
        }
#pragma warning disable CA1031 // The worker reports cancellation, COM disconnect and scope checks in the normal envelope.
        catch (Exception error)
#pragma warning restore CA1031
        {
            var lost = Lost(instance, error);
            if (error is StaleMeasurementException stale)
                findings.Add(stale.Finding(string.Join(", ", request.Targets)));
            if (!lost && !cancel.IsCancellationRequested)
                findings.Add(new JobFinding("agentWritePreflight", string.Join(", ", request.Targets),
                    $"SolidWorks {instance.Revision}, {request.Effect}: {error.Message} Approval cannot proceed."));
            if (error is CleanupStageInterrupted interrupted && !lost)
            {
                if (run.OwnedStagePlan is not null && interrupted.InputWasReleased)
                    findings.Add(new JobFinding("ownedInputReleased", "", interrupted.Message));
                return Outcome.Failed(interrupted.Error, clock.ElapsedMilliseconds);
            }
            var problem = lost || cancel.IsCancellationRequested ? JobErrors.Classify(error, cancel.IsCancellationRequested, lost) :
                JobError.From(error is WritePreflight.BusyException ? ErrorCode.UserBusy : ErrorCode.PreflightFailed, error);
            return Outcome.Failed(problem, clock.ElapsedMilliseconds, lost ? instance : null);
        }
    }

    private Outcome ExecuteAgentWrite(RunMessage run, AgentWriteActRequest request,
        Action<IKitRuntime, ScriptContext> execute, Stopwatch total, List<JobFinding> findings, CancellationToken cancel)
    {
        using var captureJournal = request.Plan.Route is AgentWritePlan.CreatePart or AgentWritePlan.CreateAssembly or AgentWritePlan.FirstSaveSet
            ? new CleanupTimingJournal(services.DataRoot.ResultsDir, run.JobId, run.Deadlines.ComputeMs, staged: run.OwnedStagePlan is not null,
                maxGuardStages: run.OwnedStagePlan?.StageStarts)
            : null;
        using var stages = CreateOwnedStages(run, captureJournal, cancel);
        var identity = new WriteBoundaryIdentity(run.JobId, request.ChangeId, request.OwnerSessionId,
            request.Plan.Request.Instance, Guid.ParseExact(request.Nonce, "N"), request.PlanHash);
        JobMeasurements.SetRoute("agent-v1/" + request.Plan.Route);
        AgentWriteAct? act = null;
        var outcome = ExecuteControlledWrite(run, identity, (instance, boundary) =>
        {
            StartOwnedSetup(run, stages, total);
            var app = (ISldWorks)instance.App;
            var state = services.StateFor(instance);
            var host = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started);
            var hidden = new HiddenDoc<ModelDoc2>(host, state.Journal, state.Leftovers, state.Unrestored,
                services.Log, services.Time, new HiddenDocOptions(OnFinding: findings.Add));
            var caller = CallerContext.FromCallerInfo(run.Caller);
            var remaining = OwnedHoldDuration(run, total);
            return LiveStepInputHold.Run(app, instance.Pid, request.Plan.Source ?? request.Plan.Route, run, remaining,
                services.Send, findings.Add, hold =>
                {
                    stages?.BindHold(hold);
                    act = new AgentWriteAct(request, instance, services.DataRoot, caller, hidden, state.Journal,
                        hold, boundary, Execute, findings.Add, cancel,
                        phase => services.Log.Event("assembly.checkpoint", $"{request.ChangeId}: {phase}"),
                        captureJournal, stages)
                    {
                        ComputeLeft = () => TimeSpan.FromMilliseconds(run.Deadlines.ComputeMs) - total.Elapsed,
                        TimeCheckLog = line => services.Log.Event("assembly.timeCheck", line),
                        Lost = error => Lost(instance, error),
                        ShadowLog = line => services.Log.Event(
                            line.Contains("DISAGREEMENT", StringComparison.Ordinal) ? "job.cleanShadow.DISAGREEMENT" : "job.cleanShadow", line),
                    };
                    return act.Run();
                },
                services.ReleaseInput, cancel, services.BridgeClock);

            JsonNode? Execute(IKitRuntime runtime, ModelDoc2? model, ScriptParams parameters)
            {
                WaitForTestDelay(cancel);
                string? failure = null;
                var reporter = new ScriptJobReporter(run.JobId, services.Log, services.Send, finding =>
                {
                    if (findings.Count < SnippetWireLimits.MaxFindings)
                        findings.Add(new JobFinding(finding.Kind, finding.Identity, finding.Evidence));
                    if (finding.Kind == "scriptFailed")
                        failure ??= finding.Evidence;
                    if (finding.Kind is "reportedWrite" or "reportedModification" &&
                        !string.Equals(finding.Identity, request.Plan.Destination, StringComparison.OrdinalIgnoreCase) &&
                        (request.Plan.Route != AgentWritePlan.FirstSaveSet || !AgentFirstSaveSetScope.Read(request.Plan).Targets.Any(
                            target => string.Equals(finding.Identity, target.Destination, StringComparison.OrdinalIgnoreCase))))
                        failure ??= $"The claimed file '{finding.Identity}' is outside the approved destination.";
                }, _ => { }, distinguishFileClaims: true);
                var context = new ScriptContext(app, parameters, dryRun: false, model, reporter,
                    value => QueryResultWalker.CaptureScriptResult(value, caller, cancel), cancel);
                execute(runtime, context);
                if (failure is not null)
                    throw new IOException($"The snippet reported a failure: {failure}");
                return context.TryGetResult(out var result) ? result : null;
            }
        }, findings, cancel, classifySaveSetFailure: request.Plan.Route == AgentWritePlan.FirstSaveSet,
            targets: (request.Plan.Document?["path"]?.GetValue<string>() ?? request.Plan.Source) is { Length: > 0 } written ? [written] : []);
        // Only now that the act has wholly succeeded are the component copies it did not need deleted.
        if (outcome.Error is null)
            act?.RemoveUnneededCopies();
        return outcome;
    }
}
