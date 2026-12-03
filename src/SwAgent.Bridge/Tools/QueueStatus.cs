using System.Text.Json.Nodes;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Slots;

namespace SwAgent.Bridge.Tools;

/// <summary>
/// <c>sw_status.queue</c> (issue #2): for each instance slot an agent can reach, the job holding SolidWorks and the
/// jobs queued behind it in dispatch order, at most <see cref="MaxWaiting"/> of them, with the queue's length. Read from
/// the schedulers only; never queued.
/// </summary>
internal static class QueueStatus
{
    /// <summary>The most queued jobs listed per slot.</summary>
    public const int MaxWaiting = 10;

    /// <summary>The queue of each slot, <c>user</c> first.</summary>
    /// <param name="slots">The slots.</param>
    /// <param name="now">The time the elapsed times are measured to.</param>
    /// <returns>One entry per slot.</returns>
    public static JsonArray Answer(IEnumerable<InstanceSlot> slots, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(slots);
        return new([.. slots.Select(slot => (JsonNode?)Slot(slot.Id.Value, slot.Scheduler.Queue(MaxWaiting), now))]);
    }

    internal static JsonObject Slot(string slot, QueueView queue, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(queue);
        return new()
        {
            ["slot"] = slot,
            ["resource"] = "solidworks",
            ["running"] = queue.Running is { } running ? Entry(running, now) : null,
            ["waiting"] = new JsonArray([.. queue.Waiting.Select(job => (JsonNode?)Entry(job, now))]),
            ["waitingCount"] = queue.WaitingCount,
        };
    }

    // The same identity fields a refusal's blockedBy gives, without its kind.
    private static JsonObject Entry(Job job, DateTimeOffset now)
    {
        var entry = QueueHolder.ForJob(job, now).ToJson();
        entry.Remove("kind");
        if (JobResults.Extension(job) is { } extension)
            entry["extension"] = JobResults.DescribeExtension(extension);
        return entry;
    }
}
