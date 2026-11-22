using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class StudyVariantInputTests
{
    [Fact]
    public void Approval_and_recovery_bind_artifacts_attribution_datum_and_regions()
    {
        var request = new StudyVariantRequest(new InstanceRef(42, DateTimeOffset.UnixEpoch),
            Input(), @"C:\study\run\capture.json", new(1, 70, 0), new(1, 71, 0),
            JobId.New(), "sim", "study", "agent-session");

        var recovered = StudyVariantRecoveryRequest.Parse(new StudyVariantRecoveryRequest(request).ToPayload()).Approval;
        Assert.Equal(request.ComputeHash(), recovered.ComputeHash());
        Assert.NotEqual(request.ComputeHash(), (request with { CaptureManifestIdentity = new(1, 90, 0) }).ComputeHash());
        Assert.NotEqual(request.ComputeHash(), (request with { RunFolderIdentity = new(1, 90, 0) }).ComputeHash());
        Assert.NotEqual(request.ComputeHash(), (request with { StudyId = "other" }).ComputeHash());
        Assert.NotEqual(request.ComputeHash(), (request with
        {
            Input = request.Input with { Datum = request.Input.Datum with { OriginMm = [21, 10, 0] } },
        }).ComputeHash());
        Assert.NotEqual(request.ComputeHash(), (request with
        {
            Input = request.Input with { RequiredRegions = ["base-side-right"] },
        }).ComputeHash());
    }

    [Fact]
    public void Missing_or_ambiguous_regions_and_unregistered_scope_are_refused()
    {
        var input = Input();
        Reject(input with { RequiredRegions = [] });
        Reject(input with { RequiredRegions = ["base-cap-near", "base-cap-near"] });
        Reject(input with { RequiredRegions = ["unknown"] });
        Reject(input with { CaptureSha256 = "stale" });
        Reject(input with { PartLeaf = @"C:\source\child.sldprt" });
        Reject(input with { DimensionMetres = 0.061 });
        Reject(input with { Datum = input.Datum with { Profile = "undeclared" } });
        Reject(input with { Datum = input.Datum with { OriginMm = [0, 0] } });

        static void Reject(StudyVariantInput rejected) =>
            Assert.Throws<ArgumentException>(() => StudyVariantInput.Parse(rejected.ToPayload()));
    }

    private static StudyVariantInput Input() => new(JobId.New(), new string('a', 64), "child.sldprt", .034,
        new StudyAircraftDatum("airframe", "firewall", StudyAircraftDatum.FirewallBox, [20, 10, 0]),
        ["base-cap-near", "base-cap-far"]);
}
