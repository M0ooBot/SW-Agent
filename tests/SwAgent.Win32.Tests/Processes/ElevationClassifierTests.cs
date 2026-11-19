using SwAgent.Win32.Processes;
using Xunit;

namespace SwAgent.Win32.Tests.Processes;

/// <summary>The elevation classifier of SPEC/02 §9.3 on recorded process facts (an elevated SolidWorks needs a person's UAC answer).</summary>
public sealed class ElevationClassifierTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 19, 10, 0, 0, TimeSpan.Zero);

    private static ProcessFacts Facts(TokenElevation elevation, TimeSpan? age = null) =>
        new(4242, age is { } a ? Now - a : null, @"C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS\SLDWORKS.exe", "34.1.0.53", elevation);

    [Fact]
    public void A_process_in_the_running_object_table_is_reachable()
    {
        Assert.Null(ElevationClassifier.Classify(Facts(TokenElevation.Elevated, TimeSpan.FromHours(1)), inRot: true, selfElevated: false, Now));
    }

    [Fact]
    public void A_process_without_a_moniker_is_not_judged_within_its_first_30_seconds()
    {
        Assert.Null(ElevationClassifier.Classify(Facts(TokenElevation.Elevated, TimeSpan.FromSeconds(29)), inRot: false, selfElevated: false, Now));
        Assert.NotNull(ElevationClassifier.Classify(Facts(TokenElevation.Elevated, TimeSpan.FromSeconds(30)), inRot: false, selfElevated: false, Now));
    }

    [Theory]
    [InlineData(TokenElevation.Elevated, false)]
    [InlineData(TokenElevation.NotElevated, true)]
    public void A_different_elevation_either_way_round_is_a_certain_mismatch(TokenElevation theirs, bool selfElevated)
    {
        Assert.Equal(new Unreachable(ElevationClassifier.ElevationMismatch, true),
            ElevationClassifier.Classify(Facts(theirs, TimeSpan.FromMinutes(5)), inRot: false, selfElevated, Now));
    }

    [Theory]
    [InlineData(TokenElevation.Elevated, true)]
    [InlineData(TokenElevation.NotElevated, false)]
    public void The_same_elevation_is_not_registered(TokenElevation theirs, bool selfElevated)
    {
        Assert.Equal(new Unreachable(ElevationClassifier.NotRegistered, true),
            ElevationClassifier.Classify(Facts(theirs, TimeSpan.FromMinutes(5)), inRot: false, selfElevated, Now));
    }

    [Fact]
    public void A_refused_token_while_not_elevated_is_an_uncertain_mismatch()
    {
        Assert.Equal(new Unreachable(ElevationClassifier.ElevationMismatch, false),
            ElevationClassifier.Classify(Facts(TokenElevation.AccessDenied, TimeSpan.FromMinutes(5)), inRot: false, selfElevated: false, Now));
    }

    [Fact]
    public void A_refused_token_while_elevated_or_an_unreadable_one_is_an_uncertain_not_registered()
    {
        Assert.Equal(new Unreachable(ElevationClassifier.NotRegistered, false),
            ElevationClassifier.Classify(Facts(TokenElevation.AccessDenied, TimeSpan.FromMinutes(5)), inRot: false, selfElevated: true, Now));
        Assert.Equal(new Unreachable(ElevationClassifier.NotRegistered, false),
            ElevationClassifier.Classify(Facts(TokenElevation.Unknown, TimeSpan.FromMinutes(5)), inRot: false, selfElevated: false, Now));
    }

    [Fact]
    public void An_unknown_start_time_is_judged_as_past_the_grace()
    {
        Assert.Equal(ElevationClassifier.ElevationMismatch,
            ElevationClassifier.Classify(Facts(TokenElevation.Elevated), inRot: false, selfElevated: false, Now)?.Reason);
    }
}
