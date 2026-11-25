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
    public void ADocumentReferenceCannotAuthorizeArtifactCleanup()
    {
        var scope = new AgentCleanupRequest(new InstanceRef(1234, DateTimeOffset.UnixEpoch), PriorChangeId, [DocumentRef]);
        Assert.Throws<ArgumentException>(() => AgentCleanupRequest.Parse(scope.ToPayload()));
    }
}
