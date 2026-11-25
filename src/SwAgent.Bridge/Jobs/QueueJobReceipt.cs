using System.Text.Json.Nodes;

namespace SwAgent.Bridge.Jobs;

/// <summary>Worker queue evidence. Guarded changes persist the evidence for each worker job.</summary>
internal sealed record QueueJobReceipt(string JobId, string Slot, string? ChangeStage, long QueueWaitMs,
    long? ExecutionMs, long? WorkerRunMs, bool? WorkerDispatched, string Outcome)
{
    internal const string Field = "queueReceipt";
    private const string Resource = "solidworks";

    internal static long Elapsed(DateTimeOffset start, DateTimeOffset end) =>
        Math.Max(0, (long)(end - start).TotalMilliseconds);

    public JsonObject ToJson()
    {
        var result = Metrics(Slot, QueueWaitMs, ExecutionMs, WorkerDispatched, Outcome);
        result["jobId"] = JobId;
        result["workerRunMs"] = WorkerRunMs;
        if (ChangeStage is not null)
            result["changeStage"] = ChangeStage;
        return result;
    }

    public static JsonObject ForChange(string id, string slot, IReadOnlyList<QueueJobReceipt> jobs, string outcome)
    {
        var dispatched = jobs.Any(job => job.WorkerDispatched == true);
        var result = Metrics(slot, jobs.Sum(job => job.QueueWaitMs),
            dispatched ? jobs.Sum(job => job.ExecutionMs.GetValueOrDefault()) : null,
            dispatched ? true : jobs.Any(job => job.WorkerDispatched is null) ? null : false, outcome);
        result["changeId"] = id;
        result["jobs"] = new JsonArray(jobs.Select(job => (JsonNode?)job.ToJson()).ToArray());
        return result;
    }

    public static JsonObject ForRefusal(string slot, string outcome)
    {
        var result = Metrics(slot, 0, null, false, outcome);
        if (outcome == "write_busy")
            result["resource"] = "write-slot";
        return result;
    }

    private static JsonObject Metrics(string slot, long queueWaitMs, long? executionMs, bool? dispatched, string outcome) =>
        new()
        {
            ["slot"] = slot,
            ["resource"] = Resource,
            ["queueWaitMs"] = queueWaitMs,
            ["executionMs"] = executionMs,
            ["workerDispatched"] = dispatched,
            ["outcome"] = outcome,
        };
}
