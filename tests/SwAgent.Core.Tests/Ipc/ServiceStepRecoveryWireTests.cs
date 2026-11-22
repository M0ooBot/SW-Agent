using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class ServiceStepRecoveryWireTests
{
    private static readonly InstanceRef Instance = new(42, DateTimeOffset.UnixEpoch);
    private static readonly JobId Job = JobId.Parse("j_00000000000000000000000001");
    private static readonly string PriorChange = "c_" + Job.Value[2..];
    private static readonly WriteFileIdentity Folder = new(1, 1, 0);
    private static readonly ServiceOpenStepProvenance Provenance = new(Job, "34.1.1");

    [Fact]
    public void Recovery_preserves_legacy_payloads_and_binds_a_typed_receipt_to_the_original_change()
    {
        var request = new WriteRecoveryRequest(PriorChange, Instance, Path.GetFullPath("output"), Folder, "part.step");
        Assert.False(request.ToPayload().TryGetProperty("serviceOpenStep", out _));
        Assert.Null(WriteRecoveryRequest.Parse(request.ToPayload()).ServiceOpenStep);
        var linked = request with { ServiceOpenStep = Provenance };
        Assert.Equal(Provenance, WriteRecoveryRequest.Parse(linked.ToPayload()).ServiceOpenStep);
        Assert.Throws<ArgumentException>(() => WriteRecoveryRequest.Parse((linked with
        {
            ChangeId = "c_00000000000000000000000002",
        }).ToPayload()));
        Assert.Throws<ArgumentException>(() => WriteRecoveryRequest.Parse((linked with
        {
            NativePart = true, FileName = "part.sldprt",
        }).ToPayload()));
    }

    [Fact]
    public void Interrupted_restore_retains_distinct_current_and_original_change_ids()
    {
        var restoreId = "c_00000000000000000000000002";
        var request = new WriteRecoveryRequest(restoreId, Instance, Path.GetFullPath("output"), Folder, "part.step",
            ServiceOpenStep: Provenance, ServiceRestorePriorChangeId: PriorChange);
        var decoded = WriteRecoveryRequest.Parse(request.ToPayload());
        Assert.Equal(restoreId, decoded.ChangeId);
        Assert.Equal(PriorChange, decoded.ServiceRestorePriorChangeId);
        Assert.Equal(Provenance, decoded.ServiceOpenStep);
        Assert.Throws<ArgumentException>(() => WriteRecoveryRequest.Parse((request with { ServiceOpenStep = null }).ToPayload()));
        Assert.Throws<ArgumentException>(() => WriteRecoveryRequest.Parse((request with { ServiceRestorePriorChangeId = restoreId }).ToPayload()));
    }

    [Fact]
    public void Approved_restore_hash_includes_the_exact_original_service_receipt()
    {
        var legacy = new StepRestorePlan(Instance, PriorChange, Path.GetFullPath("output"), Folder, "part.step",
            Archived: new(new(1, 7, 0), 100, new string('a', 64)), OutputTree: []);
        var linked = legacy with { ServiceOpenStep = Provenance };
        Assert.NotEqual(legacy.ComputeHash(), linked.ComputeHash());
        var approval = new WriteRestoreRequest("c_00000000000000000000000002", "mcp-session",
            Guid.NewGuid().ToString("N"), linked.ComputeHash(), linked);
        Assert.Equal(Provenance, WriteRestoreRequest.Parse(approval.ToPayload()).Plan.ServiceOpenStep);
        Assert.Throws<ArgumentException>(() => WriteRestoreRequest.Parse((approval with { Plan = legacy }).ToPayload()));

        var differentPrior = linked with { PriorChangeId = "c_00000000000000000000000003" };
        Assert.Throws<ArgumentException>(() => WriteRestoreRequest.Parse((approval with
        {
            Plan = differentPrior,
            PlanHash = differentPrior.ComputeHash(),
        }).ToPayload()));
    }
}
