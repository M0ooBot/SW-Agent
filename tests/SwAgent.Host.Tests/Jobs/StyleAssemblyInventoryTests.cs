#if DEBUG
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class StyleAssemblyInventoryTests
{
    private static readonly UiDocument Assembly = new(@"C:\Private\Style.sldasm", "Style", Guid.NewGuid());
    private static readonly UiDocument Part = new(@"C:\Private\Support.sldprt", "Support", Guid.NewGuid());

    [Fact]
    public void SameSlotsMatchRegardlessOfEnumerationOrder()
    {
        Assert.True(AgentAcceptanceFixture.StyleInventoryMatches(Assembly, [Assembly, Part], Assembly, [Part, Assembly]));
    }

    [Fact]
    public void SameComIdentityDoesNotPermitASiblingToChangePath()
    {
        var changed = Part with { Path = @"C:\Other\Support.sldprt" };
        Assert.False(AgentAcceptanceFixture.StyleInventoryMatches(Assembly, [Assembly, Part], Assembly, [Assembly, changed]));
    }

    [Fact]
    public void SameComIdentityAndPathDoNotPermitASiblingToChangeTitle()
    {
        var changed = Part with { Title = "Different Support" };
        Assert.False(AgentAcceptanceFixture.StyleInventoryMatches(Assembly, [Assembly, Part], Assembly, [Assembly, changed]));
    }

    [Fact]
    public void ReopeningTheSameSiblingPathDoesNotPreserveTheSlot()
    {
        var changed = Part with { Identity = Guid.NewGuid() };
        Assert.False(AgentAcceptanceFixture.StyleInventoryMatches(Assembly, [Assembly, Part], Assembly, [Assembly, changed]));
    }

    [Fact]
    public void AnAdditionalSlotPreventsExactOwnership()
    {
        var changed = Part with { Path = @"C:\Other\Support.sldprt", Identity = Guid.NewGuid() };
        Assert.False(AgentAcceptanceFixture.StyleInventoryMatches(Assembly, [Assembly, Part], Assembly, [Assembly, Part, changed]));
    }
}
#endif
