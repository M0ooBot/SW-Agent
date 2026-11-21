using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class LivePartWriteActTests
{
    [Fact]
    public void Compensation_refuses_a_same_path_and_title_replacement()
    {
        var reopened = new UiDocument(@"C:\models\part.SLDPRT", "part", Guid.NewGuid());
        var replacement = reopened with { Identity = Guid.NewGuid() };
        LivePartWriteAct.RequireRestoredIdentity(reopened, reopened);
        Assert.Throws<IOException>(() => LivePartWriteAct.RequireRestoredIdentity(reopened, replacement));
        Assert.Throws<IOException>(() => LivePartWriteAct.RequireRestoredIdentity(reopened, null));
        Assert.Throws<IOException>(() => LivePartWriteAct.RequireRestoredIdentity(null, replacement));
    }

    [Fact]
    public void A_free_construction_segment_changes_the_replay_comparison()
    {
        var rebuilt = new LivePartStructure(["0|Sketch1|ProfileFeature"], ["sketch|Sketch1", "line|False|0|0|0|1|0|0"]);
        var live = rebuilt with { Sketches = [.. rebuilt.Sketches, "line|True|0|0|0|0|1|0"] };
        Assert.False(rebuilt.SameAs(live));
    }
}
