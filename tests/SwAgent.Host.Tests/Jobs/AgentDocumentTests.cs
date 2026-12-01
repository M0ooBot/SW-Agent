using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class AgentDocumentTests
{
    private const string DocumentRef = "document:0123456789abcdef0123456789abcdef";
    private const string ArtifactRef = "artifact:0123456789abcdef0123456789abcdef";

    [Fact]
    public void RenameAndFirstSaveKeepTheReferenceButTitleReuseDoesNot()
    {
        var original = new AgentDocumentState(DocumentRef, "", "Part1", "Default", true, 61, 1, true);
        var saved = original with { Path = @"C:\Study\Wing.sldprt", Title = "Wing", Dirty = false };
        var unrelated = original with { DocumentRef = "document:fedcba9876543210fedcba9876543210" };

        Assert.True(AgentDocuments.Matches(original, "doc:Part1"));
        Assert.True(AgentDocuments.Matches(saved, DocumentRef));
        Assert.True(AgentDocuments.Matches(saved, @"C:\Study\Wing.sldprt"));
        Assert.False(AgentDocuments.Matches(saved, "doc:Part1"));
        Assert.False(AgentDocuments.Matches(unrelated, DocumentRef));
    }

    [Fact]
    public void CleanupRefusesWorkerRestartTitleReuseAndLaterEdits()
    {
        const string origin = "c_00000000000000000000000001";
        var request = new AgentCleanupRequest(new InstanceRef(1000, DateTimeOffset.UnixEpoch), origin, [ArtifactRef]);
        var original = new AgentDocumentState(DocumentRef, "", "Study1", "Default", true, 61, 1, true);
        var ownership = new AgentDocumentArtifact(ArtifactRef, origin, original);
        var replacement = original with { DocumentRef = "document:fedcba9876543210fedcba9876543210" };
        var laterEdit = original with { Stamp = 62 };

        Assert.Equal(ownership, AgentDocuments.RequireOwnedArtifact(request, ownership, [original]));
        Assert.Throws<IOException>(() => AgentDocuments.RequireOwnedArtifact(request, null, [original]));
        Assert.Throws<IOException>(() => AgentDocuments.RequireOwnedArtifact(request, ownership, [replacement]));
        Assert.Throws<IOException>(() => AgentDocuments.RequireOwnedArtifact(request, ownership, [laterEdit]));
    }

    [Fact]
    public void UntitledAssemblyAndPartAreEligibleBesideAnUnrelatedAssembly()
    {
        const string origin = "c_00000000000000000000000001";
        var request = new AgentCleanupRequest(new InstanceRef(1000, DateTimeOffset.UnixEpoch), origin, [ArtifactRef]);
        var owned = new AgentDocumentState(DocumentRef, "", "Study1", "Default", true, 61, 2, true);
        var bystander = new AgentDocumentState("document:user", @"C:\User\Other.SLDASM", "Other", "Default", true, 42, 2, true);
        var artifact = new AgentDocumentArtifact(ArtifactRef, origin, owned);

        Assert.Equal(artifact, AgentDocuments.RequireOwnedArtifact(request, artifact, [owned, bystander]));
        var part = owned with { Type = 1 };
        Assert.Equal(part, AgentDocuments.RequireOwnedArtifact(request, artifact with { Document = part }, [part, bystander]).Document);
        var saved = owned with { Path = @"C:\User\Study1.SLDASM" };
        Assert.Throws<IOException>(() => AgentDocuments.RequireOwnedArtifact(request, artifact with { Document = saved }, [saved, bystander]));
    }

    [Fact]
    public void ATitleReferenceCanIdentifyAnUntitledArtifactWithoutEquatingASavedFile()
    {
        var target = new UiDocument("", "Part1", Guid.NewGuid());
        Assert.True(AgentAssemblyReferences.MatchesReference("Part1.SLDPRT", target));
        Assert.False(AgentAssemblyReferences.MatchesReference("Part2.SLDPRT", target));
        Assert.False(AgentAssemblyReferences.MatchesReference(@"C:\User\Part1.SLDPRT", target));
        var saved = target with { Path = @"C:\User\Part1.SLDPRT" };
        Assert.True(AgentAssemblyReferences.MatchesReference(@"c:\user\part1.sldprt", saved));
    }

    [Fact]
    public void InterruptedCreationRefreshesTheOriginalArtifactWithoutTransferringOwnership()
    {
        const string origin = "c_00000000000000000000000001";
        var initial = new AgentDocumentState(DocumentRef, "", "Study1", "Default", false, 61, 1, true);
        var artifact = AgentDocuments.NewOrRefreshedArtifact(null, origin, initial);
        var surviving = initial with { Stamp = 62, Dirty = true };
        var refreshed = AgentDocuments.NewOrRefreshedArtifact(artifact, origin, surviving);
        var request = new AgentCleanupRequest(new InstanceRef(1000, DateTimeOffset.UnixEpoch), origin, [artifact.ArtifactRef]);

        Assert.Equal(artifact.ArtifactRef, refreshed.ArtifactRef);
        Assert.Equal(initial, artifact.Document);
        Assert.Equal(refreshed, AgentDocuments.RequireOwnedArtifact(request, refreshed, [surviving]));
        Assert.Throws<IOException>(() => AgentDocuments.RequireOwnedArtifact(request, artifact, [surviving]));
        Assert.Throws<IOException>(() => AgentDocuments.NewOrRefreshedArtifact(artifact, "different-change", surviving));
        Assert.Throws<IOException>(() => AgentDocuments.NewOrRefreshedArtifact(artifact, origin,
            surviving with { DocumentRef = "document:different" }));
    }

    [Fact]
    public void RegistryPinsLiveIdentityAndDoesNotReissueClosedReferences()
    {
        var acquired = new List<nint>();
        var released = new List<nint>();
        using var registry = new AgentDocumentReferences(acquired.Add, released.Add);
        var first = registry.For(13);
        Assert.Equal(first, registry.For(13));
        Assert.Empty(registry.RetireMissing(new HashSet<nint> { 13 }));
        Assert.Equal(new nint[] { 13 }, acquired);
        Assert.Empty(released);

        Assert.Equal(new[] { first }, registry.RetireMissing(new HashSet<nint>()));
        Assert.Equal(new nint[] { 13 }, released);
        Assert.NotEqual(first, registry.For(13));

        using var restarted = new AgentDocumentReferences(_ => { }, _ => { });
        Assert.NotEqual(registry.For(13), restarted.For(13));
    }

    [Fact]
    public void CleanupRefusesAliasFromAnotherSavedDocumentsPath()
    {
        var first = new AgentDocumentState(DocumentRef, "", "Study1", "Default", true, 61, 1, true);
        var collision = first with
        {
            DocumentRef = "document:fedcba9876543210fedcba9876543210",
            Path = @"C:\Study\Study1.sldprt",
            Title = "Fixture2",
        };
        Assert.Throws<IOException>(() => AgentDocuments.RequireUniqueCloseAlias([first, collision], first));
    }
}
