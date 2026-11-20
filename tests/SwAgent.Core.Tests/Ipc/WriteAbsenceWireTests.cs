using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class WriteAbsenceWireTests
{
    private const string Change = "c_00000000000000000000000001";
    private const string PriorChange = "c_00000000000000000000000002";
    private const string Leaf = "created.step";
    private static readonly InstanceRef Instance = new(123, DateTimeOffset.UnixEpoch);
    private static readonly WriteFileIdentity Output = new(1, 1, 0);
    private static readonly WriteFileState FileState = new(new(1, 2, 0), 42, new string('A', 64));

    [Fact]
    public void Create_round_trips_worker_scope_and_the_bound_approval_with_no_existing_output()
    {
        var preflight = new ClosedStepInputs(Path.GetFullPath("nested/source/part.sldprt"), FileState,
            Path.GetFullPath("nested/output"), Output, Leaf);
        var inputs = ClosedStepInputs.Read(preflight.ToJson());
        Assert.Equal(preflight, inputs);
        var plan = new ClosedStepPlan(Instance, ClosedStepPlan.SupportedCode, inputs!.Source, inputs.SourceState,
            inputs.OutputFolder, inputs.OutputIdentity, inputs.FileName, inputs.ExistingOutput, "Default");
        var approved = new WriteActRequest(Change, "owner", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        Assert.Equal(approved, WriteActRequest.Parse(approved.ToPayload()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Restore_round_trips_both_absent_original_and_absent_current(bool restoreAbsence)
    {
        var plan = new StepRestorePlan(Instance, PriorChange, Path.GetFullPath("nested/output"), Output, Leaf,
            Current: restoreAbsence ? FileState : null, Archived: restoreAbsence ? null : FileState);
        var preview = new StepRestoreInputs(plan, restoreAbsence ? null : Path.GetFullPath("backup/original.step"), false);
        Assert.Equal(preview, StepRestoreInputs.Read(preview.ToJson()));
        var approved = new WriteRestoreRequest(Change, "owner", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        Assert.Equal(approved, WriteRestoreRequest.Parse(approved.ToPayload()));
    }
}
