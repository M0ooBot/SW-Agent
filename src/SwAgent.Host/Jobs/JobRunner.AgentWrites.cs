using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Host.Query;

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
            return Failed(run, new JobError(ErrorCode.InvalidArgument, error.Message), JobTiming.Zero);
        }
        if (services.AgentWriteGeneration is not { } generation || generation != request.WorkerGeneration ||
            services.Queries is not { } queries || services.AcknowledgeWriteBoundary is null)
            return Failed(run, new JobError(ErrorCode.PreflightFailed,
                "The negotiated write or its bound worker generation is unavailable. Discover the attached write capabilities again."), JobTiming.Zero);

        services.Send(new PhaseMessage(run.JobId, JobPhase.Compiling));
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
                ? InspectAgentWrite(run, request, findings, cancel)
                : ExecuteAgentWrite(run, act, compiled.Query, total, findings, cancel), compileMs).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return Failed(run, new JobError(ErrorCode.Cancelled, "The negotiated write was cancelled."),
                new JobTiming(compileClock.ElapsedMilliseconds, 0, 0, total.ElapsedMilliseconds));
        }
    }

    private Outcome InspectAgentWrite(RunMessage run, AgentWriteRequest request, List<JobFinding> findings, CancellationToken cancel)
    {
        var clock = Stopwatch.StartNew();
        var instance = services.Connection.Instance;
        if (instance is null)
            return Outcome.Failed(new JobError(ErrorCode.SwLost, NoSolidWorks), clock.ElapsedMilliseconds);
        try
        {
            services.Send(new PhaseMessage(run.JobId, JobPhase.Preflighting));
            var plan = AgentWritePreflight.Inspect(request, instance, services.DataRoot, cancel);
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
            var problem = lost || cancel.IsCancellationRequested ? JobErrors.Classify(error, cancel.IsCancellationRequested, lost) :
                new JobError(error is WritePreflight.BusyException ? ErrorCode.UserBusy : ErrorCode.PreflightFailed, error.Message);
            return Outcome.Failed(problem, clock.ElapsedMilliseconds, lost ? instance : null);
        }
    }

    private Outcome ExecuteAgentWrite(RunMessage run, AgentWriteActRequest request, CompiledQuery script, Stopwatch total,
        List<JobFinding> findings, CancellationToken cancel)
    {
        var identity = new WriteBoundaryIdentity(run.JobId, request.ChangeId, request.OwnerSessionId,
            request.Plan.Request.Instance, Guid.ParseExact(request.Nonce, "N"), request.PlanHash);
        return ExecuteControlledWrite(run, identity, (instance, boundary) =>
        {
            var app = (ISldWorks)instance.App;
            var state = services.StateFor(instance);
            var host = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started);
            var hidden = new HiddenDoc<ModelDoc2>(host, state.Journal, state.Leftovers, state.Unrestored,
                services.Log, services.Time, new HiddenDocOptions(OnFinding: findings.Add));
            var caller = CallerContext.FromCallerInfo(run.Caller);
            var remaining = TimeSpan.FromMilliseconds(run.Deadlines.ComputeMs) - total.Elapsed;
            return LiveStepInputHold.Run(app, instance.Pid, request.Plan.Source ?? request.Plan.Route, run, remaining,
                services.Send, findings.Add, hold =>
                    new AgentWriteAct(request, instance, services.DataRoot, caller, hidden, state.Journal,
                        hold, boundary, Execute, findings.Add, cancel).Run(),
                services.ReleaseInput, cancel);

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
                        !string.Equals(finding.Identity, request.Plan.Destination, StringComparison.OrdinalIgnoreCase))
                        failure ??= $"The claimed file '{finding.Identity}' is outside the approved destination.";
                }, _ => { }, distinguishFileClaims: true);
                var context = new ScriptContext(app, parameters, dryRun: false, model, reporter,
                    value => QueryResultWalker.CaptureScriptResult(value, caller, cancel), cancel);
                script.ExecuteScript(runtime, context);
                if (failure is not null)
                    throw new IOException($"The snippet reported a failure: {failure}");
                return context.TryGetResult(out var result) ? result : null;
            }
        }, findings, cancel);
    }
}
