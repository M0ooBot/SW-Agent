using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class AgentUntitledOwnershipTests
{
    [Theory]
    [InlineData(null, "another-session", true)]
    [InlineData("owner", "owner", true)]
    [InlineData("owner", "another-session", false)]
    [InlineData("owner", null, false)]
    public void Single_part_first_save_preserves_untracked_user_parts_and_active_owner_boundaries(
        string? existingOwner, string? requester, bool accepted) =>
        Assert.Equal(accepted, AgentDocuments.CanFirstSaveSingle(existingOwner, requester));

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
