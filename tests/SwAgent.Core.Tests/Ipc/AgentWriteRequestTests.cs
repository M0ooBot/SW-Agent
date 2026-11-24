using System.Text.Json.Nodes;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class AgentWriteRequestTests
{
    [Fact]
    public void Creation_round_trips_absent_scope_and_binds_approval()
    {
        var request = new AgentWriteRequest(new InstanceRef(123, DateTimeOffset.UnixEpoch),
            "ctx.SetResult(Kit.Read.OpenDocuments());", "edits-open-document", [],
            null, new JsonObject(), "part", null, "agent-managed", "Create a study part", "test-worker");
        var parsed = AgentWriteRequest.Parse(request.ToPayload());
        Assert.Null(parsed.OutputFolder);
        Assert.Null(parsed.ActiveConfiguration);
        Assert.Equal(request.Purpose, parsed.Purpose);
        Assert.Equal(request.WorkerGeneration, parsed.WorkerGeneration);

        var plan = new AgentWritePlan(parsed, AgentWritePlan.CreatePart, "34.0.0", false, "retain-artifacts",
            null, null, null, new JsonObject { ["template"] = "test.prtdot" });
        var approved = new AgentWriteActRequest("c_00000000000000000000000001", "session", Guid.NewGuid().ToString("N"),
            plan.ComputeHash(), plan);
        Assert.Equal(approved.PlanHash, AgentWriteActRequest.Parse(approved.ToPayload()).Plan.ComputeHash());
        Assert.Throws<ArgumentException>(() => AgentWriteActRequest.Parse(
            (approved with { Plan = plan with { Request = parsed with { WorkerGeneration = "other-worker" } } }).ToPayload()));
        Assert.Throws<ArgumentException>(() => AgentWriteActRequest.Parse(
            (approved with { Plan = plan with { Request = parsed with { RecoveryPolicy = "verified-only" } } }).ToPayload()));
    }
}
