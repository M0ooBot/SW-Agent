using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class WriteActRequestTests
{
    [Fact]
    public void Output_tree_requires_parent_order_and_the_selected_physical_state()
    {
        var root = new WriteFileIdentity(1, 1, 0);
        var folder = new WriteOutputEntry("folder", new(1, 2, 0), true, null, DateTime.UnixEpoch, null);
        var nested = new WriteOutputEntry("folder\\note.txt", new(1, 3, 0), false, 1, DateTime.UnixEpoch, new string('A', 64));
        var selected = new WriteOutputEntry("part.step", new(1, 4, 0), false, 2, DateTime.UnixEpoch, new string('B', 64));
        var expected = new WriteFileState(selected.Identity, 2, selected.Sha256!);
        var plan = new ClosedStepPlan(new(123, DateTimeOffset.UnixEpoch), ClosedStepPlan.SupportedCode,
            Path.GetFullPath("sample.sldprt"), expected, Path.GetFullPath("output"), root, selected.RelativePath, expected,
            "Default", [folder, nested, selected]);
        Assert.Equal(plan.OutputTree, RoundTrip(plan).Plan.OutputTree);
        Assert.Throws<ArgumentException>(() => WriteOutputTree.Validate([nested, folder, selected], root));
        Assert.Throws<ArgumentException>(() => WriteOutputTree.Validate([folder, nested with { Identity = selected.Identity }, selected], root));
        Assert.Throws<ArgumentException>(() => RoundTrip(plan with { ExistingOutput = null }));
        Assert.Throws<ArgumentException>(() => WriteOutputTree.Validate([selected with { RelativePath = "..\\part.step" }], root));

        static WriteActRequest RoundTrip(ClosedStepPlan plan)
        {
            var request = new WriteActRequest("c_00000000000000000000000001", "session", Guid.NewGuid().ToString("N"),
                plan.ComputeHash(), plan);
            return WriteActRequest.Parse(request.ToPayload());
        }
    }

    [Theory]
    [InlineData("part.step", true)]
    [InlineData("part.rev2.STP", true)]
    [InlineData(".step", false)]
    [InlineData("CON.step", false)]
    [InlineData("PRN.more.step", false)]
    [InlineData("COM1 .step", false)]
    [InlineData("LPT².step", false)]
    [InlineData("../part.step", false)]
    [InlineData("part:extra.step", false)]
    [InlineData("part.step ", false)]
    [InlineData(null, false)]
    public void Output_leaf_must_be_an_ordinary_step_file_name(string? leaf, bool expected) =>
        Assert.Equal(expected, ClosedStepPlan.IsStepLeaf(leaf));
}
