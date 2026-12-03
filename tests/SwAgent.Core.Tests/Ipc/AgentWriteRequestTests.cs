using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core.Extensions;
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
            null, new JsonObject { ["preferences"] = new JsonArray(AgentWriteRequest.InputDimensionToggle) },
            "part", null, "agent-managed", "Create a study part", "test-worker");
        var parsed = AgentWriteRequest.Parse(request.ToPayload());
        Assert.True(AgentWriteRequest.DeclaresInputDimensionToggle(parsed.Params));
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
        Assert.Throws<ArgumentException>(() => AgentWriteActRequest.Parse(
            (approved with { Plan = plan with { Request = parsed with { Params = new JsonObject() } } }).ToPayload()));
    }

    [Fact]
    public void Extension_plan_hash_binds_the_job_version_and_digest_and_refuses_a_changed_descriptor()
    {
        using var json = JsonDocument.Parse("""{"data": "Größe", "number":5}""");
        var job = json.RootElement;
        var invocation = new ExtensionInvocation("echo", "Echo", "1.0.0", null, "unknown", "coords", "Echo.Coordinates",
            Path.GetFullPath("worker"), "Echo.dll", new() { ["Echo.dll"] = new string('a', 64) },
            job, ExtensionInvocation.HashJob(job), [], true, []);
        var request = new AgentWriteRequest(new InstanceRef(123, DateTimeOffset.UnixEpoch), ExtensionInvocation.SourceStub,
            "edits-open-document", [], null, new JsonObject(), "part", null, "agent-managed",
            "Create", "generation", Extension: invocation);
        var parsed = AgentWriteRequest.Parse(request.ToPayload());
        Assert.Equal(invocation.ApprovalBinding(), parsed.Extension!.ApprovalBinding());
        var plan = new AgentWritePlan(parsed.ForPlan(), AgentWritePlan.CreatePart, "34.1.1", false,
            "retain-artifacts", null, null, null, new JsonObject());
        Assert.Null(plan.Request.Extension);
        var act = new AgentWriteActRequest("c_00000000000000000000000001", "session", Guid.NewGuid().ToString("N"),
            plan.ComputeHash(), plan, invocation);
        Assert.Equal(act.PlanHash, AgentWriteActRequest.Parse(act.ToPayload()).Plan.ComputeHash());
        var otherJob = JsonSerializer.SerializeToElement(new { data = 42 });
        foreach (var changed in new[]
        {
            invocation with { Job = otherJob, JobHash = ExtensionInvocation.HashJob(otherJob) },
            invocation with { Version = "2.0.0" },
            invocation with { Digest = new string('b', 64), Development = false },
        })
        {
            Assert.Throws<ArgumentException>(() => AgentWriteActRequest.Parse((act with { Extension = changed }).ToPayload()));
            var changedPlan = plan with { Request = (request with { Extension = changed }).ForPlan() };
            Assert.NotEqual(plan.ComputeHash(), changedPlan.ComputeHash());
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("\"swInputDimValOnCreate\"")]
    [InlineData("[null]")]
    [InlineData("[1]")]
    [InlineData("[\"swinputdimvaloncreate\"]")]
    [InlineData("[\"swStepAP\"]")]
    [InlineData("[\"swInputDimValOnCreate\",\"swInputDimValOnCreate\"]")]
    public void Creation_rejects_malformed_or_unlisted_preference_declarations(string declaration)
    {
        var request = new AgentWriteRequest(new InstanceRef(123, DateTimeOffset.UnixEpoch),
            "ctx.SetResult(1);", "edits-open-document", [],
            null, new JsonObject { ["preferences"] = JsonNode.Parse(declaration) },
            "part", null, "agent-managed", "Create a study part", "test-worker");
        var error = Assert.Throws<ArgumentException>(() => AgentWriteRequest.Parse(request.ToPayload()));
        Assert.Contains("params.preferences", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Absent_or_empty_declarations_grant_no_toggle()
    {
        Assert.False(AgentWriteRequest.DeclaresInputDimensionToggle(new JsonObject()));
        Assert.False(AgentWriteRequest.DeclaresInputDimensionToggle(new JsonObject { ["preferences"] = new JsonArray() }));
    }

    [Fact]
    public void Creation_preference_is_scoped_to_the_exact_approved_request()
    {
        var request = new AgentWriteRequest(new InstanceRef(123, DateTimeOffset.UnixEpoch),
            "ctx.SetResult(1);", "edits-open-document", [], null,
            new JsonObject { ["preferences"] = new JsonArray(AgentWriteRequest.InputDimensionToggle) },
            "part", null, "agent-managed", "Create a study", "test-worker");
        var parsed = AgentWriteRequest.Parse(request.ToPayload());
        Assert.True(parsed.RequiresInMemoryPreferences);

        var plan = new AgentWritePlan(parsed, AgentWritePlan.CreatePart, "34.0.0", false, "retain-artifacts",
            null, null, null, new JsonObject());
        var approved = new AgentWriteActRequest("c_00000000000000000000000001", "session", Guid.NewGuid().ToString("N"),
            plan.ComputeHash(), plan);
        Assert.True(AgentWriteActRequest.Parse(approved.ToPayload()).Plan.Request.RequiresInMemoryPreferences);
        var withoutPreference = plan with { Request = parsed with { Params = new JsonObject() } };
        Assert.Throws<ArgumentException>(() =>
            AgentWriteActRequest.Parse((approved with { Plan = withoutPreference }).ToPayload()));
        var live = request with { NewDocument = null, Targets = ["doc:Model"] };
        Assert.True(AgentWriteRequest.Parse(live.ToPayload()).RequiresInMemoryPreferences);
        Assert.Throws<ArgumentException>(() =>
            AgentWriteRequest.Parse((live with { Effect = "modifies-models" }).ToPayload()));
    }

    [Fact]
    public void Batch_intent_round_trips_and_is_bound_to_its_approved_plan()
    {
        var request = new AgentWriteRequest(new InstanceRef(123, DateTimeOffset.UnixEpoch),
            "using (Kit.Batch(ctx.Document!)) { }", "edits-open-document", ["doc:Fixture"], null, new JsonObject(),
            null, null, "agent-managed", "Edit a study assembly", "test-worker", Batch: true);
        var parsed = AgentWriteRequest.Parse(request.ToPayload());
        Assert.True(parsed.Batch == true);
        var plan = new AgentWritePlan(parsed, AgentWritePlan.LiveAssemblyEdit, "32.5.0", false,
            "manual-assembly-copy", null, null, null, new JsonObject());
        var act = new AgentWriteActRequest("c_00000000000000000000000001", "session", Guid.NewGuid().ToString("N"),
            plan.ComputeHash(), plan);
        Assert.True(AgentWriteActRequest.Parse(act.ToPayload()).Plan.Request.Batch == true);
        var undeclared = plan with { Request = parsed with { Batch = null } };
        Assert.Throws<ArgumentException>(() => AgentWriteActRequest.Parse((act with { Plan = undeclared }).ToPayload()));
        var wrongRoute = plan with { Route = AgentWritePlan.LiveSave };
        Assert.Throws<ArgumentException>(() => AgentWriteActRequest.Parse(
            (act with { Plan = wrongRoute, PlanHash = wrongRoute.ComputeHash() }).ToPayload()));
        Assert.Throws<ArgumentException>(() => AgentWriteRequest.Parse((parsed with { Effect = "modifies-models" }).ToPayload()));
        Assert.Throws<ArgumentException>(() => AgentWriteRequest.Parse((parsed with { NewDocument = "drawing" }).ToPayload()));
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
