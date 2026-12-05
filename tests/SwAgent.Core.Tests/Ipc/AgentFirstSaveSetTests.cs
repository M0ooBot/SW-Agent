using System.Text.Json.Nodes;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class AgentFirstSaveSetTests
{
    private const string Origin = "c_00000000000000000000000001";
    private static readonly string Folder = Path.GetFullPath("native-first-save-set");

    [Fact]
    public void Declaration_keeps_target_mapping_and_saves_the_assembly_last()
    {
        var plan = Plan(Request(new JsonArray("Assembly.sldasm", "Part.sldprt")));
        var scope = AgentFirstSaveSetScope.Read(AgentWritePlan.Parse(plan.ToJson()));
        Assert.Equal("document:00000000000000000000000000000001", scope.Targets[0].Document.DocumentRef);
        Assert.Equal(Path.Combine(Folder, "Assembly.sldasm"), scope.Targets[0].Destination);
        Assert.Equal(["Part.sldprt", "Assembly.sldasm"], scope.SaveOrder().Select(item => Path.GetFileName(item.Destination)));
        Assert.Equal(plan.ComputeHash(), AgentWritePlan.Parse(plan.ToJson()).ComputeHash());
    }

    [Fact]
    public void New_approvals_bind_each_part_hash_and_body_count_but_old_receipts_remain_readable()
    {
        var plan = Plan(Request(new JsonArray("Assembly.sldasm", "Part.sldprt")));
        var originalHash = plan.ComputeHash();
        var oldScope = AgentFirstSaveSetScope.Read(plan);
        Assert.Throws<ArgumentException>(() => AgentFirstSaveSetScope.Read(plan, requirePartEvidence: true));

        var proof = new AgentFirstSaveSetPartEvidence(new string('a', 64), 0);
        var newPart = oldScope.Targets[1] with { PartEvidence = proof };
        var scope = oldScope with { Targets = [oldScope.Targets[0], newPart] };
        plan.Evidence["saveSet"] = scope.ToJson();
        Assert.NotEqual(originalHash, plan.ComputeHash());
        var approvedHash = plan.ComputeHash();
        Assert.Equal(proof, AgentFirstSaveSetScope.Read(AgentWritePlan.Parse(plan.ToJson()), requirePartEvidence: true)
            .Targets[1].PartEvidence);

        var differentBody = newPart with { PartEvidence = proof with { BodyCount = 1 } };
        plan.Evidence["saveSet"] = (scope with { Targets = [scope.Targets[0], differentBody] }).ToJson();
        Assert.NotEqual(approvedHash, plan.ComputeHash());

        var invalidPart = newPart with { PartEvidence = proof with { BodyCount = 2 } };
        plan.Evidence["saveSet"] = (scope with { Targets = [scope.Targets[0], invalidPart] }).ToJson();
        Assert.Throws<ArgumentException>(() => AgentFirstSaveSetScope.Read(plan, requirePartEvidence: true));
    }

    [Fact]
    public void Private_content_is_keyed_by_a_valid_change_identifier()
    {
        var expected = Path.Combine(Folder, "save-set-preflight", Origin);
        Assert.Equal(expected, AgentFirstSaveSetScope.PreflightDirectory(Folder, Origin));
        Assert.Throws<ArgumentException>(() => AgentFirstSaveSetScope.PreflightDirectory(Folder, "../other"));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""["part.sldprt"]""")]
    [InlineData("""["part.sldprt","PART.SLDPRT"]""")]
    [InlineData("""["assembly.sldasm","another.sldasm"]""")]
    [InlineData("""["native.sldasm","native.sldprt"]""")]
    [InlineData("""["NUL.sldasm","part.sldprt"]""")]
    [InlineData("""["..\\escape.sldasm","part.sldprt"]""")]
    [InlineData("""["assembly.sldasm","~$part.sldprt"]""")]
    [InlineData("""["assembly.sldasm",null]""")]
    public void Declaration_refuses_invalid_or_colliding_native_destinations(string json) =>
        Assert.Throws<ArgumentException>(() => AgentFirstSaveSetScope.FileNames(Request(JsonNode.Parse(json))));

    [Fact]
    public void Native_leaves_leave_room_for_the_generated_lock_entry()
    {
        var prefix = new string('x', 246);
        Assert.Equal(253, AgentFirstSaveSetScope.FileNames(Request(new JsonArray("Assembly.sldasm", prefix + ".sldprt")))[1].Length);
        Assert.Throws<ArgumentException>(() => AgentFirstSaveSetScope.FileNames(
            Request(new JsonArray("Assembly.sldasm", prefix + "x.sldprt"))));
    }

    [Fact]
    public void Exact_owner_is_bound_at_dispatch_and_cannot_be_substituted()
    {
        var plan = Plan(Request(new JsonArray("Assembly.sldasm", "Part.sldprt")));
        var act = new AgentWriteActRequest(Origin, "exact-owner", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        Assert.Equal("exact-owner", AgentWriteActRequest.Parse(act.ToPayload()).Plan.Request.OwnerSessionId);
        Assert.Throws<ArgumentException>(() => AgentWriteActRequest.Parse((act with { OwnerSessionId = "another-owner" }).ToPayload()));
    }

    [Fact]
    public void Evidence_cannot_remap_a_destination_or_supply_an_unapproved_overwrite()
    {
        var plan = Plan(Request(new JsonArray("Assembly.sldasm", "Part.sldprt")));
        var scope = AgentFirstSaveSetScope.Read(plan);
        var second = scope.Targets[1];
        var altered = scope with { Targets = [scope.Targets[0], second with { Destination = Path.Combine(Folder, "different.sldprt") }] };
        plan.Evidence["saveSet"] = altered.ToJson();
        Assert.Throws<ArgumentException>(() => AgentFirstSaveSetScope.Read(plan));

        var occupied = scope with { OutputTree = [new("Part.sldprt", new(1, 2, 3), false, 10, DateTime.UnixEpoch, new string('a', 64))] };
        plan.Evidence["saveSet"] = occupied.ToJson();
        Assert.Throws<ArgumentException>(() => AgentFirstSaveSetScope.Read(plan));
        plan.Request.Params["overwrite"] = true;
        Assert.NotNull(AgentFirstSaveSetScope.Read(plan).Existing(second));

        plan.Evidence["saveSet"] = (scope with
        {
            OutputTree = [new("~$Part.sldprt", new(1, 4, 5), false, 10, DateTime.UnixEpoch, new string('b', 64))],
        }).ToJson();
        Assert.Throws<ArgumentException>(() => AgentFirstSaveSetScope.Read(plan));
    }

    private static AgentWritePlan Plan(AgentWriteRequest request)
    {
        var names = AgentFirstSaveSetScope.FileNames(request);
        var targets = request.Targets.Select((reference, index) => new AgentFirstSaveSetTarget(reference,
            Path.Combine(Folder, names[index]), new AgentDocumentState(reference, "", "Target" + index,
                "Default", true, 1, index == 0 ? 2 : 1, true), "artifact:" + (index + 1), Origin)).ToArray();
        var scope = new AgentFirstSaveSetScope(Folder, new(1, 2, 2), [], targets);
        return new(request, AgentWritePlan.FirstSaveSet, "32.5.0", true,
            "manual-checked-copy", null, null, null, new JsonObject { ["saveSet"] = scope.ToJson() });
    }

    private static AgentWriteRequest Request(JsonNode? names) =>
        new(new InstanceRef(123, DateTimeOffset.UnixEpoch), "ctx.SetResult(true);", "writes-new-files",
            ["document:00000000000000000000000000000001", "document:00000000000000000000000000000002"],
            Folder, new JsonObject { ["fileNames"] = names }, null, null, "agent-managed",
            "Save the fixture", "worker-generation", OwnerSessionId: "exact-owner");
}
