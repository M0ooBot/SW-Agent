using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class StudyCaptureInspectionTests
{
    [Fact]
    public void The_digest_binds_original_identity_and_live_state_to_one_destination()
    {
        var observed = Plan();
        var decoded = StudyCaptureInspection.Parse(observed.ToPayload());

        Assert.Equal(observed.Inputs, decoded.Inputs);
        Assert.Equal(observed.ComputeHash(), decoded.ComputeHash());
        Assert.NotEqual(observed.ComputeHash(), (observed with { RunFolder = @"C:\study\second" }).ComputeHash());
        Assert.NotEqual(observed.ComputeHash(), (observed with
        {
            Instance = observed.Instance with { Start = observed.Instance.Start.AddTicks(1) },
        }).ComputeHash());
        Assert.NotEqual(observed.ComputeHash(), (observed with
        {
            Inputs = [observed.Inputs[0], observed.Inputs[1] with { UpdateStamp = 2 }, observed.Inputs[2]],
        }).ComputeHash());
    }

    [Fact]
    public void The_plan_refuses_missing_or_aliased_inputs_and_unqualified_scopes()
    {
        var observed = Plan();
        var (parent, child, sibling) = (observed.Inputs[0], observed.Inputs[1], observed.Inputs[2]);
        Reject(observed with { Inputs = [parent, child] });
        Reject(observed with { Inputs = [parent, child, sibling with { Saved = child.Saved }] });
        Reject(observed with { Inputs = [parent, child, sibling with { Path = child.Path.ToLowerInvariant() }] });
        Reject(observed with { Inputs = [parent, child with { Dirty = false }, sibling] });
        Reject(observed with { Inputs = [parent, child, sibling with { Path = @"C:\source\nested.sldasm" }] });
        Reject(observed with { RunFolder = @"\\remote\studies\run" });
        Reject(observed with { RunFolder = @"C:\study\..\run" });
        Reject(observed with { RunFolder = @"C:\study\CON" });
        Reject(observed with { RunFolder = @"C:\study\LPT1" });

        static void Reject(StudyCaptureInspection plan) => Assert.Throws<ArgumentException>(() => plan.ToPayload());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("agent-session")]
    public void Capture_approval_and_recovery_bind_attribution_and_original_inspection(string? initiatingSession)
    {
        var job = JobId.New();
        var approval = new StudyCaptureActRequest("c_" + job.Value[2..], "service:" + job.Value, Guid.NewGuid().ToString("N"),
            "", Plan(), job, "Sim", "study", initiatingSession);
        approval = approval with { PlanHash = approval.ComputePlanHash() };

        Assert.Equal(approval.PlanHash.ToLowerInvariant(), approval.PlanHash);
        var previousFormat = approval with { PlanHash = approval.PlanHash.ToUpperInvariant() };
        Assert.Equal(previousFormat.PlanHash, StudyCaptureActRequest.Parse(previousFormat.ToPayload()).PlanHash);
        Assert.Throws<ArgumentException>(() => StudyCaptureActRequest.Parse((approval with { AuthorizeVariants = true }).ToPayload()));
        var authorized = approval with { AuthorizeVariants = true };
        authorized = authorized with { PlanHash = authorized.ComputePlanHash() };
        Assert.True(StudyCaptureActRequest.Parse(authorized.ToPayload()).AuthorizeVariants);

        var roundTrip = StudyCaptureRecoveryRequest.Parse(new StudyCaptureRecoveryRequest(approval).ToPayload());
        Assert.Equal(approval.PlanHash, roundTrip.Approval.PlanHash);
        Assert.Equal(initiatingSession, roundTrip.Approval.InitiatingSessionId);
        Assert.Equal(approval.Plan.ComputeHash(), roundTrip.Approval.Plan.ComputeHash());
        Assert.Throws<ArgumentException>(() => StudyCaptureActRequest.Parse((approval with { ClientId = "another-client" }).ToPayload()));
        Assert.Throws<ArgumentException>(() => StudyCaptureActRequest.Parse((approval with { StudyId = "another-study" }).ToPayload()));
        Assert.Throws<ArgumentException>(() => StudyCaptureActRequest.Parse((approval with { Nonce = Guid.NewGuid().ToString("N") }).ToPayload()));
    }

    private static StudyCaptureInspection Plan()
    {
        var hash = new string('a', 64);
        return new(new InstanceRef(42, DateTimeOffset.UnixEpoch), @"C:\study\run", new(1, 70, 0),
            [
                new(@"C:\source\airframe.sldasm", new(new(1, 71, 0), 100, hash), true, 1, hash),
                new(@"C:\source\child.sldprt", new(new(1, 72, 0), 100, hash), true, 1, hash),
                new(@"C:\source\sibling.sldprt", new(new(1, 73, 0), 100, hash), false, 1, hash),
            ], hash);
    }
}
