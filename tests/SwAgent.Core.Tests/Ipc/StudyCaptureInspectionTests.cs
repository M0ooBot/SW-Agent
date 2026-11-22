using SwAgent.Core.Ipc;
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
