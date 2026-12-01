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
        Assert.False(request.ToPayload().TryGetProperty("expectedState", out _));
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

    [Fact]
    public void Creation_preference_is_scoped_to_the_exact_approved_request()
    {
        var request = new AgentWriteRequest(new InstanceRef(123, DateTimeOffset.UnixEpoch),
            "ctx.SetResult(1);", "edits-open-document", [], null,
            new JsonObject { ["preferences"] = new JsonArray(AgentWriteRequest.InputDimensionPreference) },
            "part", null, "agent-managed", "Create a study", "test-worker");
        var parsed = AgentWriteRequest.Parse(request.ToPayload());
        Assert.True(parsed.UsesCreatedPartPreferences);

        var plan = new AgentWritePlan(parsed, AgentWritePlan.CreatePart, "34.0.0", false, "retain-artifacts",
            null, null, null, new JsonObject());
        var approved = new AgentWriteActRequest("c_00000000000000000000000001", "session", Guid.NewGuid().ToString("N"),
            plan.ComputeHash(), plan);
        Assert.True(AgentWriteActRequest.Parse(approved.ToPayload()).Plan.Request.UsesCreatedPartPreferences);
        var withoutPreference = plan with { Request = parsed with { Params = new JsonObject() } };
        Assert.Throws<ArgumentException>(() =>
            AgentWriteActRequest.Parse((approved with { Plan = withoutPreference }).ToPayload()));
        Assert.Throws<ArgumentException>(() => AgentWriteRequest.Parse((request with { NewDocument = null }).ToPayload()));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"swInputDimValOnCreate\"")]
    [InlineData("[10]")]
    [InlineData("[null]")]
    [InlineData("[\"swStepAP\"]")]
    [InlineData("[\"swinputdimvaloncreate\"]")]
    [InlineData("[\"swInputDimValOnCreate\",\"swInputDimValOnCreate\"]")]
    public void Creation_refuses_unapproved_or_malformed_preference_declarations(string declared)
    {
        var parameters = new JsonObject { ["preferences"] = JsonNode.Parse(declared) };
        Assert.Throws<ArgumentException>(() =>
            AgentWriteRequest.ValidatePreferences(parameters, "part", "edits-open-document"));
    }

    [Fact]
    public void Expected_state_round_trips_and_is_covered_by_approval_hash()
    {
        var request = new AgentWriteRequest(new InstanceRef(123, DateTimeOffset.UnixEpoch),
            "ctx.SetResult(1);", "edits-open-document", ["doc:Part1"],
            null, new JsonObject(), null, "Default", "agent-managed", "Update a measured part", "test-worker",
            ExpectedState: "state:issued");
        var parsed = AgentWriteRequest.Parse(request.ToPayload());
        Assert.Equal(request.ExpectedState, parsed.ExpectedState);
        var plan = new AgentWritePlan(parsed, AgentWritePlan.LiveEdit, "34.0.0", false, "manual-checked-copy",
            "", null, new JsonObject(), new JsonObject());
        var approved = new AgentWriteActRequest("c_00000000000000000000000001", "session", Guid.NewGuid().ToString("N"),
            plan.ComputeHash(), plan);
        Assert.Equal(approved.PlanHash, AgentWriteActRequest.Parse(approved.ToPayload()).Plan.ComputeHash());
        Assert.Throws<ArgumentException>(() => AgentWriteActRequest.Parse(
            (approved with { Plan = plan with { Request = parsed with { ExpectedState = "state:different" } } }).ToPayload()));
        Assert.Throws<ArgumentException>(() =>
            AgentWriteRequest.Parse((request with { ExpectedState = " " }).ToPayload()));
    }
}
