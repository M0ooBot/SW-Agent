using SolidWorks.Interop.sldworks;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Support;
using SwAgent.Host.Verification;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>A change of another open document's unit settings moves neither its stamp nor its save flag.</summary>
public sealed partial class CheckedActRecheckTests
{
    [Theory]
    [InlineData("live-edit")]
    [InlineData("empty-assembly")]
    [InlineData("first-save-run")]
    [InlineData("export-run")]
    [InlineData("export-batch-run")]
    [InlineData("create-part")]
    public Task A_bystanders_changed_unit_settings_are_refused_and_named(string route) => OnSta(() =>
    {
        using var act = new ActHarness(route, bystanders: 1);
        var bystander = act.Bystanders[0];
        WhenTheWriteRuns(act, route, () => bystander.Units = 3);

        var error = Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.Contains(bystander.Title, error.Message, StringComparison.Ordinal);
    });

    [Theory]
    [InlineData("live-edit")]
    [InlineData("first-save-run")]
    public Task A_bystander_with_its_own_units_that_stay_passes(string route) => OnSta(() =>
    {
        using var act = new ActHarness(route, bystanders: 1);
        act.Bystanders[0].Units = 3;
        WhenTheWriteRuns(act, route, () => { });

        Assert.Null(act.RunThrough());
    });

    // The snippet does what its route needs to get to its end, then the test's own change.
    private static void WhenTheWriteRuns(ActHarness act, string route, Action change)
    {
        if (route == "create-part")
            act.Creating = () =>
            {
                var created = new Part { Title = "Part1" };
                act.Target = created.Model;
                return created.Model;
            };
        act.Snippet = () =>
        {
            if (route == "first-save-run")
                act.Runtime!.FirstSaveOpenPart(act.Part.Title, SwPath.From(act.NativeDestination!, CallerContext.Windows));
            change();
        };
    }

    // SPEC/12 "clean documents": a document left unread has its unit settings read all the same, notice or none.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_bystander_the_clean_documents_rule_leaves_unread_still_has_its_units_compared(bool notice) => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", bystanders: 1, events: true) { CleanDocuments = "on" };
        var bystander = act.Bystanders[0];
        act.Snippet = () =>
        {
            bystander.Units = 3;
            if (notice)
                bystander.Raise("UnitsChangeNotify");
        };

        var error = Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.Contains(bystander.Title, error.Message, StringComparison.Ordinal);
    });

    [Fact]
    public Task A_unit_setting_that_cannot_be_read_fails_the_write() => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", bystanders: 1);
        act.Snippet = () => act.Bystanders[0].Reading = step =>
        {
            if (step == "settings")
                throw new InvalidOperationException("No unit setting.");
        };

        Assert.NotNull(act.RunThrough());
    });

    [Fact]
    public Task A_verified_read_reads_the_unit_settings_of_its_inputs_only() => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", bystanders: 2, events: true);
        var reads = new int[3];
        Part[] parts = [act.Part, .. act.Bystanders];
        for (var index = 0; index < parts.Length; index++)
        {
            var at = index;
            parts[at].Reading = step => reads[at] += step == "settings" ? 1 : 0;
        }

        var outcome = new VerifiedReadExecutor(act.App, CallerContext.Windows, TestContext.Current.CancellationToken)
            .Execute([act.Part.Path], _ => null);

        Assert.Empty(outcome.Findings);
        Assert.True(reads[0] > 0, "The input's unit settings were not read.");
        Assert.Equal((0, 0), (reads[1], reads[2]));
    });

    [Fact]
    public Task A_verified_read_that_changes_an_inputs_unit_settings_says_so() => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", events: true);

        var outcome = new VerifiedReadExecutor(act.App, CallerContext.Windows, TestContext.Current.CancellationToken)
            .Execute([act.Part.Path], _ =>
            {
                act.Part.Units = 3;
                return null;
            });

        Assert.Contains(outcome.Findings, finding => finding.Kind == "inputChanged");
    });

    [Fact]
    public void A_first_save_sets_bystander_with_changed_unit_settings_is_refused_and_named()
    {
        static ClosedStepAct.SessionModel With(string units) =>
            new(null!, true, new ReadModelState(1, false, "Default", null, units));

        AgentWriteAct.RequireSaveSetBystander("p1.SLDPRT", With("length unit=0"), With("length unit=0"), () => true);
        var error = Assert.Throws<IOException>(() => AgentWriteAct.RequireSaveSetBystander("p1.SLDPRT", With("length unit=0"),
            With("length unit=3"), () => true));

        Assert.Contains("p1.SLDPRT", error.Message, StringComparison.Ordinal);
    }

    // The stand-in answers these and no other preference, so a setting read that is not listed there fails every comparison.
    [Fact]
    public void Every_unit_setting_is_read_and_no_other_preference()
    {
        var asked = new List<int>();
        var extension = StandIn.Create<ModelDocExtension>(("GetUserPreferenceInteger", args =>
        {
            asked.Add((int)args[0]!);
            return 0;
        }));

        _ = DocumentUnits.Read(StandIn.Create<ModelDoc2>(("get_Extension", _ => extension)));

        Assert.Equal(StandIn.UnitSettingIds.Order(), asked.Order());
    }

    [Fact]
    public void A_referencing_assemblys_changed_unit_settings_are_a_difference()
    {
        var part = new Part();
        var before = LoadedPartEdit.CaptureParent((ModelDoc2)part.Model, CancellationToken.None);
        part.Units = 3;

        var differences = before.Differences(LoadedPartEdit.CaptureParent((ModelDoc2)part.Model, CancellationToken.None));

        Assert.Equal(["its unit settings"], differences);
    }
}
