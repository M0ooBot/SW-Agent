using SwAgent.Core.Errors;
using SwAgent.Host.Verification;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// A verified read where no application sink may be advised (SolidWorks 2024, spike 14): the session is sampled before and
/// after the script and at each comparison, and what a sample finds is said as a notice would have said it.
/// </summary>
public sealed partial class CheckedActRecheckTests
{
    private static VerifiedReadOutcome Read(ActHarness act, Action during) =>
        new VerifiedReadExecutor(act.App, CallerContext.Windows, TestContext.Current.CancellationToken)
            .Execute([act.Part.Path], _ =>
            {
                during();
                return null;
            });

    [Theory]
    [InlineData("32.5.0")]
    [InlineData("34.0.0")]
    public Task A_read_of_an_undisturbed_session_passes(string revision) => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", bystanders: 2, events: true, revision: revision);

        Assert.Empty(Read(act, () => { }).Findings);
    });

    [Theory]
    [InlineData("32.5.0")]
    [InlineData("34.0.0")]
    public Task A_switch_that_stays_is_reported_on_both(string revision) => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", bystanders: 2, events: true, revision: revision);

        var outcome = Read(act, () => act.App.ActivateDoc3(act.Bystanders[0].Title, false, 0, 0));

        Assert.Contains(outcome.Findings, finding => finding.Kind == "activationUnattributed");
    });

    [Fact]
    public Task A_document_opened_during_the_script_is_said_as_an_open_notice_says_it() => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", events: true, revision: "32.5.0");

        var outcome = Read(act, () => act.Open.Add(new Part { Title = "Later", Path = Path.Combine(Path.GetTempPath(), "later.sldprt") }));

        Assert.Equal(ErrorCode.VerifyFailed, outcome.Error);
        Assert.Contains(outcome.Findings, finding => finding is { Kind: "inventoryChanged", Evidence: "SolidWorks reported a document open or close." });
    });

    // The accepted limit (SPEC/11): a document opened and closed again between two samples is not seen.
    [Fact]
    public Task A_document_opened_and_closed_between_two_samples_goes_unnoticed() => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", events: true, revision: "32.5.0");

        var outcome = Read(act, () =>
        {
            var later = new Part { Title = "Later" };
            act.Open.Add(later);
            act.Open.Remove(later);
        });

        Assert.Empty(outcome.Findings);
    });

    [Theory]
    [InlineData("32.5.0")]
    [InlineData("34.0.0")]
    public Task A_save_during_the_script_is_reported_on_both(string revision) => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", events: true, revision: revision);

        var outcome = Read(act, () => act.Part.Raise("FileSavePostNotify", 1, act.Part.Path));

        Assert.Contains(outcome.Findings, finding => finding.Kind == "solidWorksSave");
    });

    // The pass that saw the old window is not the last one: the look at its end moves the count and the pass is made again.
    [Fact]
    public Task A_switch_during_the_comparison_that_stays_is_reported() => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", bystanders: 1, events: true, revision: "32.5.0");
        var after = false;
        var switched = false;
        act.Part.Reading = _ =>
        {
            if (!after || switched)
                return;
            switched = true;
            act.App.ActivateDoc3(act.Bystanders[0].Title, false, 0, 0);
        };

        var outcome = Read(act, () => after = true);

        Assert.True(switched);
        Assert.Contains(outcome.Findings, finding => finding.Kind == "activationUnattributed");
    });

    [Fact]
    public Task A_switch_while_the_baseline_is_read_refuses_the_read_in_the_words_of_the_baseline() => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", bystanders: 1, events: true, revision: "32.5.0");
        var switched = false;
        act.Part.Reading = _ =>
        {
            if (switched)
                return;
            switched = true;
            act.App.ActivateDoc3(act.Bystanders[0].Title, false, 0, 0);
        };

        var outcome = Read(act, () => { });

        Assert.Equal(ErrorCode.PreflightFailed, outcome.Error);
    });

    [Fact]
    public Task A_document_opened_while_the_baseline_is_read_refuses_the_read() => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", events: true, revision: "32.5.0");
        var opened = false;
        act.Part.Reading = _ =>
        {
            if (opened)
                return;
            opened = true;
            act.Open.Add(new Part { Title = "Later", Path = Path.Combine(Path.GetTempPath(), "later.sldprt") });
        };
        var ran = false;

        var outcome = Read(act, () => ran = true);

        Assert.False(ran);
        Assert.Equal(ErrorCode.PreflightFailed, outcome.Error);
    });
}
