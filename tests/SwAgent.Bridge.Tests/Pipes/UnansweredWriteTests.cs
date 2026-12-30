using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Timing;
using SwAgent.Bridge.Tools;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Bridge.Tests.Pipes;

public sealed class UnansweredWriteTests
{
    private static Job Write(string tool, bool dispatched = true)
    {
        var request = new JobRequest("s1", tool, JobKind.Tool, JsonDocument.Parse("{}").RootElement.Clone(), CallerInfo.Windows,
            new JobDeadlines(1, 1), JobResultReader.Bridge, Durable: new("change-1", "sw_run_snippet"));
        var job = new Job(JobId.New(), request, DateTimeOffset.UtcNow);
        if (dispatched)
            job.MarkDispatched(DateTimeOffset.UtcNow);
        job.Complete(ToolResult.Failure(ErrorCode.SwLost, "The worker ended."), null, DateTimeOffset.UtcNow);
        return job;
    }

    [Theory]
    [InlineData(UnrestrictedSnippetActRequest.Tool, "unrestricted")]
    [InlineData(UnrestrictedSnippetRequest.Tool, "unrestricted/preflight")]
    [InlineData(AgentWriteRequest.Tool, "agent-v1/preflight")]
    [InlineData(AgentWriteActRequest.Tool, "agent-v1")] // a payload that does not parse names no plan route
    [InlineData(AgentDocumentTools.CleanupAct, "cleanup")]
    public void A_write_the_worker_never_answered_is_logged_once_with_its_route(string tool, string route)
    {
        using var folder = new TempFolder();
        var data = new DataRoot(folder.Path);
        var observations = new BridgeObservations(TimeProvider.System, new TimingLog(data, new MemoryLog()));
        var job = Write(tool);

        observations.RecordWorkerCompletion("user", job, _ => throw new InvalidOperationException("No monitor call."));
        observations.RecordWorkerCompletion("user", job, _ => throw new InvalidOperationException("No monitor call."));

        var line = JsonNode.Parse(Assert.Single(File.ReadAllLines(data.TimingLogPath(DateOnly.FromDateTime(DateTime.Now)))))!;
        Assert.Equal(route, line["route"]!.GetValue<string>());
        Assert.Null(line["phases"]);
    }

    [Fact]
    public void A_job_that_never_reached_the_worker_is_not_a_write_to_count()
    {
        Assert.Null(UnansweredWrite.Route(Write(UnrestrictedSnippetActRequest.Tool, dispatched: false)));
    }
}
