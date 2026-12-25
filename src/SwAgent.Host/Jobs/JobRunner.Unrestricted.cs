using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Host.Query;

namespace SwAgent.Host.Jobs;

internal sealed partial class JobRunner
{
    // SPEC/11 §7: the unrestricted snippet's preflight (scope and floor at admission) and act (copies, snippet, observation).
    private async Task<ResultMessage> RunUnrestrictedAsync(RunMessage run, Stopwatch total, List<JobFinding> findings, CancellationToken cancel)
    {
        UnrestrictedSnippetRequest request;
        UnrestrictedSnippetActRequest? act;
        try
        {
            act = run.Tool == UnrestrictedSnippetActRequest.Tool ? UnrestrictedSnippetActRequest.Parse(run.Payload) : null;
            request = act?.Plan.Request ?? UnrestrictedSnippetRequest.Parse(run.Payload);
            using var parameters = JsonDocument.Parse(request.Params.ToJsonString());
            _ = SnippetRequest.ParseParameters(parameters.RootElement);
        }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            return Failed(run, JobError.From(ErrorCode.InvalidArgument, error), JobTiming.Zero);
        }
        if (services.Slot != SlotId.User || services.AgentWriteGeneration is not { } generation || generation != request.WorkerGeneration ||
            services.Queries is not { } queries || services.AcknowledgeWriteBoundary is null)
            return Failed(run, new JobError(ErrorCode.PreflightFailed,
                "The unrestricted snippet executor or its bound worker generation is unavailable. Check sw_status.writeCapabilities."), JobTiming.Zero);

        services.Send(new PhaseMessage(run.JobId, JobPhase.Compiling));
        var compileClock = Stopwatch.StartNew();
        try
        {
            using var compiled = await Task.Run(() => queries.GetOrCompileScript(request.Code, cancel), CancellationToken.None).ConfigureAwait(false);
            compileClock.Stop();
            var compileMs = compileClock.ElapsedMilliseconds;
            if (!compiled.Succeeded)
                return Failed(run, new JobError(compiled.Error.Code, compiled.Error.Message), new JobTiming(compileMs, 0, 0, total.ElapsedMilliseconds));
            services.Log.Event("snippet.compiled", $"{run.JobId} {run.Tool} {(compiled.FromCache ? "cached" : "compiled")} in {compileMs} ms");
            return await RunOnStaAsync(run, total, () => act is null
                ? InspectUnrestricted(run, request, findings, cancel)
                : ExecuteUnrestricted(run, act, compiled.Query, total, findings, cancel), compileMs).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return Failed(run, new JobError(ErrorCode.Cancelled, "The unrestricted snippet was cancelled before it ran."),
                new JobTiming(compileClock.ElapsedMilliseconds, 0, 0, total.ElapsedMilliseconds));
        }
    }

    private Outcome InspectUnrestricted(RunMessage run, UnrestrictedSnippetRequest request, List<JobFinding> findings, CancellationToken cancel)
    {
        var clock = Stopwatch.StartNew();
        var instance = services.Connection.Instance;
        if (instance is null)
            return Outcome.Failed(new JobError(ErrorCode.SwLost, NoSolidWorks), clock.ElapsedMilliseconds);
        try
        {
            services.Send(new PhaseMessage(run.JobId, JobPhase.Preflighting));
            using var command = CommandScope(run, instance);
            var plan = UnrestrictedSnippetPreflight.Inspect(request, instance, services.DataRoot, cancel, command.HoldReads);
            return new Outcome(new JsonObject { [UnrestrictedSnippetPlan.Field] = plan.ToJson() }, null, clock.ElapsedMilliseconds, 0, null);
        }
#pragma warning disable CA1031 // The worker reports cancellation, COM disconnect and scope checks in the normal envelope.
        catch (Exception error)
#pragma warning restore CA1031
        {
            var lost = Lost(instance, error);
            if (!lost && !cancel.IsCancellationRequested)
                findings.Add(new JobFinding("unrestrictedPreflight", string.Join(", ", request.Targets), error.Message));
            var problem = lost || cancel.IsCancellationRequested ? JobErrors.Classify(error, cancel.IsCancellationRequested, lost) :
                JobError.From(error is WritePreflight.BusyException ? ErrorCode.UserBusy : ErrorCode.PreflightFailed, error);
            return Outcome.Failed(problem, clock.ElapsedMilliseconds, lost ? instance : null);
        }
    }

    private Outcome ExecuteUnrestricted(RunMessage run, UnrestrictedSnippetActRequest request, CompiledQuery script, Stopwatch total,
        List<JobFinding> findings, CancellationToken cancel)
    {
        var identity = new WriteBoundaryIdentity(run.JobId, request.ChangeId, request.OwnerSessionId,
            request.Plan.Request.Instance, Guid.ParseExact(request.Nonce, "N"), request.PlanHash);
        return ExecuteControlledWrite(run, identity, (instance, boundary) =>
        {
            var app = (ISldWorks)instance.App;
            var caller = CallerContext.FromCallerInfo(run.Caller);
            // Kit.Read keeps its journaled hidden opens; the session is expected to change, so no read stamp applies.
            var runtime = new JobKitRuntime(() => app, caller, attached =>
            {
                var state = services.StateFor(instance);
                return new HiddenDoc<ModelDoc2>(new SldWorksHiddenDocHost(attached, instance.Pid, instance.Started), state.Journal,
                    state.Leftovers, state.Unrestored, services.Log, services.Time, new HiddenDocOptions(OnFinding: finding =>
                    {
                        if (!findings.Contains(finding))
                            findings.Add(finding);
                    }));
            }, cancel);
            var remaining = TimeSpan.FromMilliseconds(run.Deadlines.ComputeMs) - total.Elapsed;
            services.Log.Event("script.purpose", $"{run.JobId} {request.Plan.Request.Purpose}");
            JobCommandScope? command = null;
            return LiveStepInputHold.Run(app, instance.Pid, UnrestrictedSnippetRequest.Route, run, remaining, services.Send, findings.Add,
                hold =>
                {
                    // Kit.Read as in other snippets, plus Kit write grants scoped to the declared targets and output folder (§7.2 item 3).
                    var kit = new UnrestrictedKitRuntime(runtime, app, request.Plan, services.StateFor(instance).Journal, () => hold.IsHolding,
                        findings.Add, cancel);
                    using var held = command = CommandScope(run, instance);
                    held.HoldReads();
                    return new UnrestrictedSnippetAct(request, instance, services.DataRoot, hold, boundary, (model, parameters) => Execute(kit, model, parameters),
                        error => Lost(instance, error), findings.Add, cancel).Run();
                },
                services.ReleaseInput, cancel, services.BridgeClock);

            JsonNode? Execute(IKitRuntime kit, ModelDoc2? model, ScriptParams parameters)
            {
                WaitForTestDelay(cancel);
                var reporter = new ScriptJobReporter(run.JobId, services.Log, services.Send, finding =>
                {
                    if (findings.Count < SnippetWireLimits.MaxFindings)
                        findings.Add(new JobFinding(finding.Kind, finding.Identity, finding.Evidence));
                }, _ => { }, distinguishFileClaims: true);
                var context = new ScriptContext(app, parameters, dryRun: false, model, reporter,
                    value => QueryResultWalker.CaptureScriptResult(value, caller, cancel), cancel);
                command!.RunSnippet(() => script.ExecuteScript(kit, context));
                return context.TryGetResult(out var result) ? result : null;
            }
        }, findings, cancel);
    }
}
