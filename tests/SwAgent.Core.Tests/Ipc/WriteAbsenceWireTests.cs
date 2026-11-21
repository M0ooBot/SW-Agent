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

    [Fact]
    public void Interrupted_loaded_retry_binds_the_retained_parent_to_the_new_approval()
    {
        var folder = Path.GetFullPath("assembly");
        var first = new WriteNativeRestoreFile(new(folder, Output, "first.SLDPRT"), FileState,
            FileState with { Identity = new(1, 3, 0) });
        var second = new WriteNativeRestoreFile(new(folder, Output, "second.SLDPRT"),
            FileState with { Identity = new(1, 4, 0) }, FileState with { Identity = new(1, 5, 0) });
        var parent = Path.Combine(folder, "parent.SLDASM");
        var parentDisk = FileState with { Identity = new(1, 6, 0) };
        var hash = new string('b', 64);
        var prior = new WriteLoadedBatchPrior(parent, first, second, Interrupted: true, parentDisk, hash);
        var member = new WriteLoadedAssemblyMember(.030, hash, 100, .020, hash);
        var assembly = new WriteLoadedAssembly(parent, parentDisk, hash, 101, true, hash, member, member, Guid.NewGuid());
        var plan = new StepRestorePlan(Instance, PriorChange, folder, Output, first.Scope.FileName, first.Current, first.Archived,
            NativePart: true, NativeBatch: new(hash, [first, second]), LoadedAssembly: assembly, LoadedPrior: prior);
        var approval = new WriteRestoreRequest(Change, "owner", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);

        Assert.Equal(prior, WriteRestoreRequest.Parse(approval.ToPayload()).Plan.LoadedPrior);
        var tampered = approval with { Plan = plan with { LoadedPrior = prior with { ParentContentSha256 = new string('c', 64) } } };
        Assert.Throws<ArgumentException>(() => WriteRestoreRequest.Parse(tampered.ToPayload()));
        var incomplete = plan with { LoadedPrior = prior with { ParentDisk = null } };
        Assert.Throws<ArgumentException>(() =>
            WriteRestoreRequest.Parse((approval with { Plan = incomplete, PlanHash = incomplete.ComputeHash() }).ToPayload()));
    }
}
