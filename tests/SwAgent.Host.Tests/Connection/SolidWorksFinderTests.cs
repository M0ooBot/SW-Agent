using SolidWorks.Interop.sldworks;
using SwAgent.Host.Connection;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Connection;

/// <summary>
/// What the finder asks a bound SolidWorks, over stand-ins that answer only what a test allows
/// (anything else throws): an instance still starting is asked nothing after
/// <c>StartupProcessCompleted</c> and is not handed back; one older than 2024 is not asked it.
/// </summary>
public sealed class SolidWorksFinderTests
{
    private static readonly DateTimeOffset Started = new(2026, 11, 18, 7, 0, 0, TimeSpan.Zero);

    [Fact]
    public void An_instance_still_starting_is_asked_nothing_more_and_not_handed_back()
    {
        var app = StandIn.Create<ISldWorks>(
            ("GetProcessID", _ => 7),
            ("RevisionNumber", _ => "34.0.0"),
            ("get_StartupProcessCompleted", _ => false));

        var (candidate, handed) = SolidWorksFinder.ProbeApp(7, app, _ => throw new InvalidOperationException("The start time is not read for an instance still starting."));

        Assert.Null(handed);
        Assert.Equal(new InstanceCandidate(7, "34.0.0", false, null, StillStarting: true), candidate);
        Assert.Contains("is still starting", InstanceRanking.Unusable(candidate), StringComparison.Ordinal);
    }

    [Fact]
    public void An_instance_done_starting_is_probed_and_handed_back()
    {
        var app = StandIn.Create<ISldWorks>(
            ("GetProcessID", _ => 7),
            ("RevisionNumber", _ => "34.0.0"),
            ("get_StartupProcessCompleted", _ => true),
            ("get_ActiveDoc", _ => null));

        var (candidate, handed) = SolidWorksFinder.ProbeApp(7, app, _ => Started);

        Assert.Same(app, handed);
        Assert.Equal(new InstanceCandidate(7, "34.0.0", false, Started), candidate);
        Assert.Null(InstanceRanking.Unusable(candidate));
    }

    [Theory]
    [InlineData("31.5.0")]
    [InlineData("beta")]
    public void An_instance_older_than_2024_or_unreadable_is_not_asked_whether_it_started(string revision)
    {
        var app = StandIn.Create<ISldWorks>(
            ("GetProcessID", _ => 7),
            ("RevisionNumber", _ => revision));

        var (candidate, handed) = SolidWorksFinder.ProbeApp(7, app, _ => Started);

        Assert.Null(handed);
        Assert.NotNull(InstanceRanking.Unusable(candidate));
    }

    [Fact]
    public void An_instance_answering_as_another_process_is_asked_nothing_more()
    {
        var app = StandIn.Create<ISldWorks>(("GetProcessID", _ => 8));

        var (candidate, handed) = SolidWorksFinder.ProbeApp(7, app, _ => Started);

        Assert.Null(handed);
        Assert.Contains("answers as PID 8", candidate.Problem, StringComparison.Ordinal);
    }
}
