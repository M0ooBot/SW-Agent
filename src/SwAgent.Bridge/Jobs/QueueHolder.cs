using System.Text.Json.Nodes;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Tools;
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
/// <param name="Session">The owning MCP session's label (<see cref="AgentSession.SessionRef"/>), never its id.</param>
/// <param name="Agent">The owning session's display client, when the bridge knows it.</param>
/// <param name="Caller">Where the owning session runs, <c>wsl</c> or <c>windows</c>, when the bridge knows it.</param>
/// <param name="Service">The registered service that initiated the holder.</param>
/// <param name="What">The worker state, for <c>worker</c>.</param>
internal sealed record QueueHolder(string Kind, DateTimeOffset Since, long ElapsedMs, string? JobId = null, string? ChangeId = null,
    string? Tool = null, string? WorkerTool = null, string? Stage = null, string? Session = null, string? Agent = null,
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
            tool == request.Tool ? null : request.Tool, job.Stage.ToWire(),
            request.Service is null ? AgentSession.SessionRef(request.SessionId) : null, request.Origin?.Agent,
            request.Origin?.Caller is { } caller ? caller == CallerPlatform.Wsl ? "wsl" : "windows" : null, request.Service);
    }

    /// <summary>The change holding the write slot, with its worker job when one is running.</summary>
    public static QueueHolder ForChange(HeldWrite held, string? jobId, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(held);
        return new("change", held.Since, QueueJobReceipt.Elapsed(held.Since, now), jobId, held.ChangeId, held.Tool,
            Stage: held.Stage, Session: held.Service is null ? AgentSession.SessionRef(held.Session) : null, Agent: held.Agent,
            Service: held.Service);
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
        Add(result, "session", Session);
        Add(result, "agent", Agent);
        Add(result, "caller", Caller);
        if (Service is not null)
            result["service"] = Service.ToJson();
        result["since"] = Since;
        result["elapsedMs"] = ElapsedMs;
        return result;
    }

    /// <summary>
    /// Marks each holder or queue entry in a result with <c>yours</c>: whether the calling session owns it. Labels are
    /// compared, so the caller learns nothing about other sessions' ids.
    /// </summary>
    /// <param name="result">The result about to be sent.</param>
    /// <param name="viewerSessionId">The calling session.</param>
    /// <returns>The result, marked where it names a session.</returns>
    internal static ToolResult ForViewer(ToolResult result, string viewerSessionId)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!result.Has(QueueJobReceipt.Field) && !result.Has("queue") && !result.Has("busy") && !result.Has("writeChange"))
            return result;
        var viewer = AgentSession.SessionRef(viewerSessionId);
        return result.Edit(body =>
        {
            Mark(body[QueueJobReceipt.Field]?[Field]);
            if (body[QueueJobReceipt.Field]?["jobs"] is JsonArray jobs)
                foreach (var job in jobs)
                    Mark(job?[Field]);
            if (body["queue"] is JsonArray slots)
            {
                foreach (var slot in slots)
                {
                    Mark(slot?["running"]);
                    if (slot?["waiting"] is JsonArray waiting)
                        foreach (var entry in waiting)
                            Mark(entry);
                }
            }
            Mark(body["busy"]);
            Mark(body["writeChange"]);
            Mark(body["studyWriteChange"]);
        });

        void Mark(JsonNode? node)
        {
            if (node is not JsonObject entry)
                return;
            // Service work is the calling session's when that session initiated it through the service.
            var owner = entry["service"] is JsonObject service ? service["initiatingSession"] : entry["session"];
            if (owner is JsonValue value && value.TryGetValue<string>(out var label))
                entry["yours"] = label == viewer;
            else if (entry["kind"]?.GetValue<string>() is not "worker")
                entry["yours"] = false;
        }
    }

    private static void Add(JsonObject result, string name, string? value)
    {
        if (value is not null)
            result[name] = value;
    }
}
