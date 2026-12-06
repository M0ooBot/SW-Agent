using SwAgent.Core.Safety;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// SPEC/11 §6.5: a disk backup is restored only while the part is closed in every SolidWorks session, so the restored file is what
/// opens next and no live state is discarded. Anything else refuses with a scope rule and a next step, never as an ask.
/// </summary>
public sealed class AgentDiskRestoreTests
{
    [Fact]
    public void A_part_closed_everywhere_is_restored() =>
        AgentDiskRestore.RequireClosedScope(DocumentWritePreflight.State.Closed, "closed", []);

    [Theory]
    [InlineData("Visible")]
    [InlineData("Loaded")]
    [InlineData("Hidden")]
    [InlineData("Foreign")]
    [InlineData("ForeignUnloaded")]
    [InlineData("Unknown")]
    public void A_part_open_or_loaded_in_any_session_refuses_with_the_next_step(string observed)
    {
        var state = Enum.Parse<DocumentWritePreflight.State>(observed);
        var refusal = Assert.Throws<IOException>(() => AgentDiskRestore.RequireClosedScope(state, $"{state} in a SolidWorks session", []));
        Assert.Equal(SafetyRules.ScopeRestoreTargetOpen, SafetyRules.RuleOf(refusal));
        Assert.True(SafetyRules.HasNoRelaxedPath(refusal));
        Assert.Contains("Next step: save or close the part", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_session_that_could_not_be_inspected_refuses()
    {
        var refusal = Assert.Throws<IOException>(() => AgentDiskRestore.RequireClosedScope(DocumentWritePreflight.State.Closed, "closed",
            ["SolidWorks 4242 did not answer."]));
        Assert.Contains("not every session could be inspected", refusal.Message, StringComparison.Ordinal);
    }
}
