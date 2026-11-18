using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Host.Logging;
using SwAgent.Host.Sta;

namespace SwAgent.Host.Jobs;

/// <summary>What a <see cref="JobRunner"/> needs.</summary>
/// <param name="Sta">The STA thread jobs run on.</param>
/// <param name="Connection">The SolidWorks connection.</param>
/// <param name="StateFor">The journal and leftovers of an attached instance (called on the STA thread).</param>
/// <param name="Tools">The tools by name.</param>
/// <param name="Log">The worker log.</param>
/// <param name="Time">The clock.</param>
/// <param name="DataRoot">Where truncated results are written.</param>
/// <param name="Send">Posts a message to the bridge (never blocks).</param>
/// <param name="TestDelayOpen">Debug builds, <c>--test-delay-open</c>: how long each hidden open is held.</param>
internal sealed record JobRunnerServices(
    StaRunner Sta,
    SolidWorksConnection Connection,
    Func<AttachedInstance, InstanceState> StateFor,
    IReadOnlyDictionary<string, IToolHandler> Tools,
    IWorkerLog Log,
    TimeProvider Time,
    DataRoot DataRoot,
    Action<IpcMessage> Send,
    TimeSpan TestDelayOpen = default);

/// <summary>
/// Runs one job (SPEC/01 §5.1, §5.3): on the STA thread with the job's <see cref="IKitRuntime"/>
/// installed, reporting its phases; classifies a failure; caps the value and writes the full one
/// to <c>results\&lt;jobId&gt;.json</c> when cut. The bridge enforces the deadlines; the worker only
/// honours cancellation.
/// </summary>
internal sealed class JobRunner(JobRunnerServices services)
{
    /// <summary>Runs <paramref name="run"/> and returns its result message (phases are sent on the way).</summary>
    /// <param name="run">The job.</param>
    /// <param name="cancel">The job's cancellation (<c>cancel</c> from the bridge, or shutdown).</param>
    /// <returns>The result to send.</returns>
    public async Task<ResultMessage> RunAsync(RunMessage run, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(run);
        var total = Stopwatch.StartNew();
        services.Send(new PhaseMessage(run.JobId, JobPhase.Running));

        Outcome outcome;
        try
        {
            outcome = await services.Sta.RunAsync(() => Execute(run, cancel)).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            outcome = Outcome.Failed(new JobError(ErrorCode.SwNotRunning, "The worker is shutting down."), 0);
        }
        if (outcome.LostInstance is { } lost)
            services.Connection.ReportLost(lost, "a call failed with a disconnect error");

        if (outcome.Error is { } error)
        {
            services.Log.Event("job.failed", $"{run.JobId} {run.Tool ?? run.Kind.ToString()}: {error.Code.ToWire()}: {error.Message}");
            return ResultMessage.Failure(run.JobId, error, new JobTiming(0, outcome.RunMs, 0, total.ElapsedMilliseconds));
        }

        services.Send(new PhaseMessage(run.JobId, JobPhase.Serialising));
        var serialise = Stopwatch.StartNew();
        var shaped = ResultShaper.Shape(outcome.Value!);
        string? fullPath = null;
        if (shaped.Truncated)
        {
            fullPath = services.DataRoot.ResultPath(run.JobId);
            Directory.CreateDirectory(services.DataRoot.ResultsDir);
            await File.WriteAllTextAsync(fullPath, outcome.Value!.ToJsonString(), CancellationToken.None).ConfigureAwait(false);
        }
        var value = ToElement(shaped.Value);
        var timing = new JobTiming(0, outcome.RunMs, serialise.ElapsedMilliseconds, total.ElapsedMilliseconds);
        services.Log.Event("job.done", $"{run.JobId} {run.Tool} run={outcome.RunMs}ms total={timing.TotalMs}ms truncated={shaped.Truncated}");
        return ResultMessage.Success(run.JobId, value, timing, fullPath);
    }

    // On the STA thread. Never throws: every failure becomes the job's error.
    private Outcome Execute(RunMessage run, CancellationToken cancel)
    {
        var clock = Stopwatch.StartNew();
        if (run.Kind == JobKind.Query)
            return Outcome.Failed(new JobError(ErrorCode.InvalidArgument, "sw_query is not available in this worker yet (Phase A build step 4 adds the query compiler)."), 0);
        if (run.Tool is null || !services.Tools.TryGetValue(run.Tool, out var tool))
            return Outcome.Failed(new JobError(ErrorCode.InvalidArgument, $"The worker has no tool '{run.Tool}'."), 0);

        var instance = services.Connection.Instance;
        if (tool.NeedsSolidWorks && instance is null)
            return Outcome.Failed(new JobError(ErrorCode.SwNotRunning, "No usable SolidWorks (2024 or newer) is running. Ask the user to start it."), 0);

        CallerContext caller;
        try
        {
            caller = CallerContext.FromCallerInfo(run.Caller);
        }
        catch (ArgumentException ex)
        {
            return Outcome.Failed(new JobError(ErrorCode.InvalidArgument, ex.Message), 0);
        }

        var runtime = new JobKitRuntime(
            () => instance?.App as ISldWorks ?? throw new SolidWorksNotAttachedException("No usable SolidWorks (2024 or newer) is running. Ask the user to start it."),
            caller,
            app =>
            {
                var state = services.StateFor(instance!);
                return new HiddenDoc<ModelDoc2>(
                    new SldWorksHiddenDocHost(app),
                    state.Journal,
                    state.Leftovers,
                    state.Unrestored,
                    services.Log,
                    services.Time,
                    new HiddenDocOptions(opening => services.Send(new PhaseMessage(run.JobId, opening ? JobPhase.OpeningDocument : JobPhase.Running)), services.TestDelayOpen));
            },
            cancel);
        try
        {
            using (KitRuntime.Install(runtime))
            {
                var value = tool.Run(run.Payload, new ToolContext(caller, cancel));
                return new Outcome(value, null, clock.ElapsedMilliseconds, null);
            }
        }
#pragma warning disable CA1031 // Every failure of the job's code is the job's result, classified for the agent.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var lost = instance is not null && (ComErrors.IsDisconnect(ex) || !ReferenceEquals(services.Connection.Instance, instance));
            services.Log.Event("job.exception", $"{run.JobId} {ex.GetType().FullName} {ComErrors.Hex(ex.HResult)}: {ex.Message}");
            return Outcome.Failed(JobErrors.Classify(ex, cancel.IsCancellationRequested, lost), clock.ElapsedMilliseconds, lost ? instance : null);
        }
    }

    private static JsonElement ToElement(JsonNode node)
    {
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }

    private sealed record Outcome(JsonObject? Value, JobError? Error, long RunMs, AttachedInstance? LostInstance)
    {
        public static Outcome Failed(JobError error, long runMs, AttachedInstance? lost = null) => new(null, error, runMs, lost);
    }
}
