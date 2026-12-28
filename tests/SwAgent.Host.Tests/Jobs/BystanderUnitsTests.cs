using SolidWorks.Interop.sldworks;
using SwAgent.Host.Jobs;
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
    public void A_referencing_assemblys_changed_unit_settings_are_a_difference()
    {
        var part = new Part();
        var before = LoadedPartEdit.CaptureParent((ModelDoc2)part.Model, CancellationToken.None);
        part.Units = 3;

        var differences = before.Differences(LoadedPartEdit.CaptureParent((ModelDoc2)part.Model, CancellationToken.None));

        Assert.Equal(["its unit settings"], differences);
    }
}
