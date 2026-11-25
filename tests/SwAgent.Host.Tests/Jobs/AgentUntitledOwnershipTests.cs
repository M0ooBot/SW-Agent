using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class AgentUntitledOwnershipTests
{
    [Fact]
    public void The_observed_visible_untitled_part_can_be_an_independent_bystander()
    {
        var untitled = new OpenDocument("", "ImportedReference", true);
        var saved = new OpenDocument(@"C:\work\Study.sldprt", "Study", true);
        Assert.True(WriteOwnership.IsUnambiguousUntitledPart(untitled, [untitled, saved], []));
    }

    [Fact]
    public void Ambiguous_titles_and_known_reference_ownership_disqualify_a_bystander()
    {
        var untitled = new OpenDocument("", "ImportedReference", true);
        var alias = new OpenDocument(@"C:\work\ImportedReference.sldprt", "Different title", true);
        Assert.False(WriteOwnership.IsUnambiguousUntitledPart(untitled, [untitled, alias], []));
        Assert.False(WriteOwnership.IsUnambiguousUntitledPart(untitled, [untitled],
            [("ImportedReference", "Owner")]));
        Assert.False(WriteOwnership.IsUnambiguousUntitledPart(untitled with { Visible = false }, [untitled], []));
    }
}
