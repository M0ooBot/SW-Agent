using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Host.Verification;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class AgentDocumentTests
{
    private const string DocumentRef = "document:0123456789abcdef0123456789abcdef";
    private const string ArtifactRef = "artifact:0123456789abcdef0123456789abcdef";

    [Fact]
    public void Missing_origin_measurements_are_distinct_from_a_measured_zero()
    {
        Assert.Null(AgentDocuments.MeasuredCaptureMilliseconds([]));
        Assert.Null(AgentDocuments.MeasuredCaptureMilliseconds([new("track", 12), new("bodyCount", 5)]));
        Assert.Equal(0, AgentDocuments.MeasuredCaptureMilliseconds([new("readContent", 0)]));
        Assert.Equal(15, AgentDocuments.MeasuredCaptureMilliseconds(
            [new("track", 30), new("readContent", 12), new("captureGeometry", 3)]));
    }

    [Fact]
    public void CleanupRechecksTheFinalGateAfterPublishingTheCloseStage()
    {
        var holding = true;
        var closed = false;
        var timing = new StageTiming(started: (_, _) => holding = false);

        var error = Assert.Throws<IOException>(() => AgentDocuments.CloseUnchangedArtifact(
            inspectReferences: () => { },
            requireUnchanged: () => Assert.True(holding),
            requireNoMutationNotices: () =>
            {
                if (!holding)
                    throw new IOException("Input released.");
            },
            close: () => closed = true,
            timing: timing));

        Assert.Equal("Input released.", error.Message);
        Assert.False(closed);
        Assert.Equal("closeAfterFinalChecks", Assert.Single(timing.Snapshot()).CallSite);
    }

    [Theory]
    [InlineData("stamp")]
    [InlineData("identity")]
    [InlineData("configuration")]
    [InlineData("notice")]
    [InlineData("unchanged")]
    public void CleanupReusesOnlyTheCurrentComparisonWithoutMutation(string change)
    {
        var compared = new AgentDocumentState(DocumentRef, "", "Part1", "Default", true, 61, 1, true);
        var observed = compared;
        var mutation = false;
        var closed = false;

        void AttemptClose() => AgentDocuments.CloseUnchangedArtifact(
            inspectReferences: () =>
            {
                observed = change switch
                {
                    "stamp" => compared with { Stamp = 62 },
                    "identity" => compared with { DocumentRef = "document:replacement" },
                    "configuration" => compared with { Configuration = "Other" },
                    _ => compared,
                };
                mutation = change == "notice";
            },
            requireUnchanged: () => AgentDocuments.RequireUnchangedSinceComparison(compared, observed, RequireNoMutation),
            requireNoMutationNotices: RequireNoMutation,
            close: () => closed = true);

        void RequireNoMutation()
        {
            if (mutation)
                throw new IOException("A mutation notice was reported.");
        }

        if (change == "unchanged")
            AttemptClose();
        else
            Assert.Throws<IOException>(AttemptClose);

        Assert.Equal(change == "unchanged", closed);
    }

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
    public void ARefusedOriginatingProofNamesTheStateThatMoved()
    {
        var recorded = new AgentDocumentState(DocumentRef, "", "Gear1", "Default", true, 61, 1, true);

        var drift = AgentDocuments.StateDrift(recorded, recorded with { Stamp = 63, Dirty = false });
        Assert.Contains("update stamp 61 to 63", drift, StringComparison.Ordinal);
        Assert.Contains("dirty True to False", drift, StringComparison.Ordinal);
        Assert.DoesNotContain("configuration", drift, StringComparison.Ordinal);

        // Names of configurations, titles and paths are user data: only the kind of state that moved is named.
        var renamed = AgentDocuments.StateDrift(recorded,
            recorded with { Configuration = "Customer Long", Title = "Secret", Path = @"C:\Users\Someone\Secret.sldprt" });
        Assert.Contains("active configuration, title, path", renamed, StringComparison.Ordinal);
        Assert.DoesNotContain("Customer", renamed, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret", renamed, StringComparison.Ordinal);
        Assert.DoesNotContain("Default", renamed, StringComparison.Ordinal);
    }

    [Fact]
    public void ANoticeIsNamedByKindWithoutItsIdentityOrOrigin()
    {
        var save = new ReadNotice(Guid.NewGuid(), @"C:\Users\Someone\Secret.sldprt", ReadNoticeKind.Save, SaveKind: 2,
            Origin: "ChangeCustomPropertyNotify (Customer, configuration Secret)");
        Assert.Equal("a save (SolidWorks save type 2)", AgentDocuments.NoticeName(save));
        Assert.Equal("a feature, dimension, property, undo or redo change",
            AgentDocuments.NoticeName(save with { Kind = ReadNoticeKind.Content, SaveKind = null }));
        Assert.All(Enum.GetValues<ReadNoticeKind>(), kind =>
        {
            var name = AgentDocuments.NoticeName(save with { Kind = kind });
            Assert.DoesNotContain("Secret", name, StringComparison.Ordinal);
            Assert.DoesNotContain("Customer", name, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void AContentMismatchNamesTheDifferingSectionsButNoValues()
    {
        static string Content(string feature = "Boss-Extrude1", double length = 0.01, string sketch = "line|False|0|0|0")
        {
            string[] properties = ["Material=Customer Alloy"], tree = ["0|Sketch1|ProfileFeature"];
            return System.Text.Json.JsonSerializer.Serialize(new
            {
                Features = new[] { feature },
                Properties = properties,
                Dimensions = new[] { new { Name = "D1@Sketch1", Value = length } },
                Structure = new { Features = tree, Sketches = new[] { sketch } },
            });
        }

        var recorded = Content();
        Assert.Empty(AgentDocuments.ContentDifferences(recorded, Content()));
        Assert.Equal(["dimensions"], AgentDocuments.ContentDifferences(recorded, Content(length: 0.02)));
        Assert.Equal(["sketch geometry and relations"],
            AgentDocuments.ContentDifferences(recorded, Content(sketch: "line|False|0|0|1e-06")));
        var both = AgentDocuments.ContentDifferences(recorded, Content(feature: "Cut-Extrude1", length: 0.02));
        Assert.Equal(["feature inventory", "dimensions"], both);
        Assert.Equal(["unreadable content"], AgentDocuments.ContentDifferences(recorded, "not json"));
        Assert.DoesNotContain(both, name => name.Contains("Customer", StringComparison.Ordinal) ||
            name.Contains("0.02", StringComparison.Ordinal) || name.Contains("Cut-Extrude1", StringComparison.Ordinal));
    }

    [Fact]
    public void EveryOwnershipRecordStatesItsOwnCleanupProof()
    {
        var unproven = AgentDocuments.CleanupProofFinding(ArtifactRef, "SolidWorks reported a change to the document.", 61);
        Assert.Equal(new JobFinding("artifactCleanupUnproven", ArtifactRef, "SolidWorks reported a change to the document."), unproven);

        // A later record of the same artifact supersedes the earlier refusal instead of leaving it standing.
        var recorded = AgentDocuments.CleanupProofFinding(ArtifactRef, null, 63);
        Assert.Equal("artifactCleanupProofRecorded", recorded.Kind);
        Assert.Equal(ArtifactRef, recorded.Path);
        Assert.Contains("stamp 63", recorded.Detail, StringComparison.Ordinal);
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
