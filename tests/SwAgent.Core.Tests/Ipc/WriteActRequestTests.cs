using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class WriteActRequestTests
{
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
