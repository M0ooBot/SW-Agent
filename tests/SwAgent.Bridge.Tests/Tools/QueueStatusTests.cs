using System.Text.Json;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Bridge.Tests.Tools;

/// <summary><c>sw_status.queue</c> (issue #2).</summary>
public sealed class QueueStatusTests
{
    private static readonly DateTimeOffset When = new(2026, 11, 27, 9, 0, 0, TimeSpan.Zero);
    private static readonly JsonElement NoArguments = JsonDocument.Parse("{}").RootElement.Clone();

    private static Job NewJob(string session, string tool, DateTimeOffset created, DurableJobAttribution? durable = null) =>
        new(JobId.New(), new JobRequest(session, tool, JobKind.Tool, NoArguments, CallerInfo.Windows, new JobDeadlines(30_000, 600_000), JobResultReader.Client,
            Durable: durable, Origin: new("Codex", CallerPlatform.Windows)), created);

    [Fact]
    public void A_slot_lists_its_holder_and_the_queued_jobs_with_their_waiting_time()
    {
        var running = NewJob("s1", AgentWriteRequest.Tool, When, new("c_01CHANGE", "sw_run_snippet"));
        running.MarkDispatched(When.AddSeconds(1));
        var waiting = NewJob("s2", "sw_feature_tree", When.AddSeconds(2));

        var slot = QueueStatus.Slot("user", new QueueView(running, [waiting], 12), When.AddSeconds(5));

        Assert.Equal("user", slot["slot"]!.GetValue<string>());
        Assert.Equal("solidworks", slot["resource"]!.GetValue<string>());
        var holder = slot["running"]!;
        Assert.Equal(running.Id.Value, holder["jobId"]!.GetValue<string>());
        Assert.Equal("c_01CHANGE", holder["changeId"]!.GetValue<string>());
        Assert.Equal("sw_run_snippet", holder["tool"]!.GetValue<string>());
        Assert.Equal(AgentWriteRequest.Tool, holder["workerTool"]!.GetValue<string>());
        Assert.Equal("running", holder["stage"]!.GetValue<string>());
        Assert.Equal(4000, holder["elapsedMs"]!.GetValue<long>());
        Assert.Null(holder["kind"]);
        var queued = Assert.Single(slot["waiting"]!.AsArray())!;
        Assert.Equal(waiting.Id.Value, queued["jobId"]!.GetValue<string>());
        Assert.Equal("queued", queued["stage"]!.GetValue<string>());
        Assert.Equal(When.AddSeconds(2), queued["since"]!.GetValue<DateTimeOffset>());
        Assert.Equal(3000, queued["elapsedMs"]!.GetValue<long>());
        Assert.Equal((AgentSession.SessionRef("s2"), "Codex", "windows"),
            (queued["session"]!.GetValue<string>(), queued["agent"]!.GetValue<string>(), queued["caller"]!.GetValue<string>()));
        Assert.Null(queued["sessionId"]);
        Assert.Equal(12, slot["waitingCount"]!.GetValue<int>());
    }

    [Fact]
    public void An_idle_slot_has_no_holder_and_an_empty_queue()
    {
        var slot = QueueStatus.Slot("user", new QueueView(null, [], 0), When);

        Assert.Null(slot["running"]);
        Assert.Empty(slot["waiting"]!.AsArray());
        Assert.Equal(0, slot["waitingCount"]!.GetValue<int>());
    }
}
