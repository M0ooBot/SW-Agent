using System.Text.Json.Nodes;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Jobs;

/// <summary>
/// What a refused call waited behind (issue #2): the worker job holding the SolidWorks slot, the change holding the
/// write slot, or a worker state such as a restart. Captured when the refusal is decided, so a persisted receipt keeps
/// the holder and the elapsed time it had then.
/// </summary>
/// <param name="Kind"><c>job</c>, <c>change</c> or <c>worker</c>.</param>
/// <param name="Since">When the holder began holding: a job's dispatch (or arrival while queued), a change's start, a worker state's start.</param>
/// <param name="ElapsedMs">Milliseconds from <paramref name="Since"/> to the refusal.</param>
/// <param name="JobId">The holding worker job, when known.</param>
/// <param name="ChangeId">The durable change that owns the holder, when there is one.</param>
/// <param name="Tool">The public tool the holder was called through.</param>
/// <param name="WorkerTool">The internal worker tool, when it differs from <paramref name="Tool"/>.</param>
/// <param name="Stage">The holder's job or change stage.</param>
/// <param name="SessionId">The MCP session that owns the holder.</param>
/// <param name="Agent">The owning session's display client, when the bridge knows it.</param>
/// <param name="Caller">Where the owning session runs: <c>wsl</c> or <c>windows</c>.</param>
/// <param name="Service">The registered service that initiated the holder.</param>
/// <param name="What">The worker state, for <c>worker</c>.</param>
internal sealed record QueueHolder(string Kind, DateTimeOffset Since, long ElapsedMs, string? JobId = null, string? ChangeId = null,
    string? Tool = null, string? WorkerTool = null, string? Stage = null, string? SessionId = null, string? Agent = null,
    string? Caller = null, ServiceJobAttribution? Service = null, string? What = null)
{
    internal const string Field = "blockedBy";

    /// <summary>A worker job, running or queued ahead.</summary>
    public static QueueHolder ForJob(Job job, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(job);
        var request = job.Request;
        var tool = request.Durable?.PublicTool ?? request.Tool;
        var since = job.DispatchedAt ?? job.CreatedAt;
        return new("job", since, QueueJobReceipt.Elapsed(since, now), job.Id.Value, request.Durable?.ChangeId, tool,
            tool == request.Tool ? null : request.Tool, job.Stage.ToWire(), request.Service is null ? request.SessionId : null,
            request.Agent, request.Caller.Kind == CallerPlatform.Wsl ? "wsl" : "windows", request.Service);
    }

    /// <summary>The change holding the write slot, with its worker job when one is running.</summary>
    public static QueueHolder ForChange(HeldWrite held, string? jobId, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(held);
        return new("change", held.Since, QueueJobReceipt.Elapsed(held.Since, now), jobId, held.ChangeId, held.Tool,
            Stage: held.Stage, SessionId: held.Service is null ? held.Session : null, Agent: held.Agent, Service: held.Service);
    }

    /// <summary>A worker state that keeps calls from the slot.</summary>
    public static QueueHolder ForWorker(string what, DateTimeOffset since, DateTimeOffset now) =>
        new("worker", since, QueueJobReceipt.Elapsed(since, now), What: what);

    public JsonObject ToJson()
    {
        var result = new JsonObject { ["kind"] = Kind };
        Add(result, "jobId", JobId);
        Add(result, "changeId", ChangeId);
        Add(result, "tool", Tool);
        Add(result, "workerTool", WorkerTool);
        Add(result, "stage", Stage);
        Add(result, "what", What);
        Add(result, "sessionId", SessionId);
        Add(result, "agent", Agent);
        Add(result, "caller", Caller);
        if (Service is not null)
            result["service"] = Service.ToJson();
        result["since"] = Since;
        result["elapsedMs"] = ElapsedMs;
        return result;
    }

    private static void Add(JsonObject result, string name, string? value)
    {
        if (value is not null)
            result[name] = value;
    }
}
