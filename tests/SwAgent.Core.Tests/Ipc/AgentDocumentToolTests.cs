using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class AgentDocumentToolTests
{
    private const string DocumentRef = "document:0123456789abcdef0123456789abcdef";
    private const string ArtifactRef = "artifact:0123456789abcdef0123456789abcdef";
    private const string PriorChangeId = "c_00000000000000000000000001";
    private const string CleanupChangeId = "c_00000000000000000000000002";

    [Fact]
    public void CleanupApprovalIsBoundToThePriorChangeArtifactAndObservation()
    {
        var artifact = new AgentDocumentArtifact(ArtifactRef, PriorChangeId,
            new AgentDocumentState(DocumentRef, "", "Study1", "Default", true, 72, 1, true));
        var scope = new AgentCleanupRequest(new InstanceRef(1234, DateTimeOffset.UnixEpoch), PriorChangeId, [ArtifactRef]);
        var draft = new AgentCleanupActRequest(CleanupChangeId, "session", Guid.NewGuid().ToString("N"), "",
            new AgentCleanupPlan(scope, artifact));
        var approved = draft with { PlanHash = draft.ComputePlanHash() };

        Assert.Equal(approved.PlanHash, AgentCleanupActRequest.Parse(approved.ToPayload()).PlanHash);

        var payload = JsonNode.Parse(approved.ToPayload().GetRawText())!;
        payload["plan"]!["artifact"]!["document"]!["stamp"] = 73;
        using var altered = JsonDocument.Parse(payload.ToJsonString());
        Assert.Throws<ArgumentException>(() => AgentCleanupActRequest.Parse(altered.RootElement));
    }

    [Fact]
    public void CleanupSetBindsAssemblyFirstAndNamesAReferencedPartKeptOpen()
    {
        const string partRef = "artifact:1123456789abcdef0123456789abcdef";
        const string keptRef = "artifact:2123456789abcdef0123456789abcdef";
        var assembly = new AgentDocumentArtifact(ArtifactRef, PriorChangeId,
            new AgentDocumentState(DocumentRef, "", "Assembly1", "Default", true, 72, 2, true));
        var part = new AgentDocumentArtifact(partRef, PriorChangeId,
            new AgentDocumentState("document:1123456789abcdef0123456789abcdef", "", "Part1", "Default", true, 73, 1, true));
        var scope = new AgentCleanupRequest(new InstanceRef(1234, DateTimeOffset.UnixEpoch), PriorChangeId,
            [partRef, keptRef, ArtifactRef]);
        var retention = new AgentCleanupRetention(keptRef, "Part2", "User assembly references the part.");
        var plan = new AgentCleanupPlan(scope, assembly, [part], [retention]);
        var draft = new AgentCleanupActRequest(CleanupChangeId, "session", Guid.NewGuid().ToString("N"), "", plan);
        var approved = draft with { PlanHash = draft.ComputePlanHash() };

        var parsed = AgentCleanupActRequest.Parse(approved.ToPayload());
        Assert.Equal([assembly, part], parsed.Plan.OrderedArtifacts());
        Assert.Equal(retention, Assert.Single(parsed.Plan.RetainedArtifacts!));
        Assert.False((plan with { Artifact = part, AdditionalArtifacts = [assembly] }).CoversRequest());
        Assert.False((plan with { RetainedArtifacts = null }).CoversRequest());
        Assert.False(AgentCleanupRequest.ValidArtifactRefs([ArtifactRef, ArtifactRef]));
    }

    [Fact]
    public void ADocumentReferenceCannotAuthorizeArtifactCleanup()
    {
        var scope = new AgentCleanupRequest(new InstanceRef(1234, DateTimeOffset.UnixEpoch), PriorChangeId, [DocumentRef]);
        Assert.Throws<ArgumentException>(() => AgentCleanupRequest.Parse(scope.ToPayload()));
    }
}
