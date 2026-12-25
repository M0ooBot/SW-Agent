using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// SPEC/12: reads that told a write nothing are gone. Each saving is counted, and a change made by someone else at the moments the
/// removed read covered is still refused before the write reports success.
/// </summary>
public sealed partial class CheckedActRecheckTests
{
    private const string Changed = "A pre-existing SolidWorks document changed during the negotiated write.";

    [Fact]
    public Task An_unchanged_selection_is_compared_without_listing_the_documents_again() => OnSta(() =>
    {
        // Every bystander used to take the slow comparison, which lists all open documents once for each of them.
        int ListingsAfterTheSnippet(int bystanders, bool selected)
        {
            using var act = new ActHarness("live-edit", bystanders);
            if (selected)
                foreach (var part in act.Bystanders)
                    part.Picks.Add([7]);
            var verifying = 0;
            act.Boundary = boundary =>
            {
                if (boundary == ChangeBoundary.Verifying)
                    verifying = act.Listings;
            };

            Assert.Null(act.RunThrough());
            return act.Listings - verifying;
        }

        Assert.Equal(ListingsAfterTheSnippet(1, selected: false), ListingsAfterTheSnippet(3, selected: false));
        Assert.Equal(ListingsAfterTheSnippet(1, selected: true), ListingsAfterTheSnippet(3, selected: true));
    });

    [Theory]
    [InlineData("added")]
    [InlineData("removed")]
    [InlineData("replaced")]
    public Task A_bystanders_changed_selection_is_still_refused(string change) => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", bystanders: 2);
        var bystander = act.Bystanders[1];
        bystander.Picks.Add([7]);
        act.Snippet = () =>
        {
            if (change == "added")
                bystander.Picks.Add([8]);
            else if (change == "removed")
                bystander.Picks.Clear();
            else
                bystander.Picks[0] = [9];
        };

        var error = Assert.IsType<IOException>(act.RunThrough());

        Assert.Equal(Changed, error.Message);
    });

    [Fact]
    public Task A_selection_SolidWorks_calls_the_same_entity_passes_though_its_reference_bytes_differ() => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", bystanders: 1);
        var bystander = act.Bystanders[0];
        bystander.Picks.Add([7]);
        bystander.SameEntities.Add((7, 9));
        act.Snippet = () => bystander.Picks[0] = [9];

        Assert.Null(act.RunThrough());
    });

    [Fact]
    public Task The_targets_content_is_not_read_by_the_check_that_ignores_it() => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", bystanders: 1);
        var (target, bystander) = (0, 0);
        act.Boundary = boundary =>
        {
            if (boundary == ChangeBoundary.Verifying)
                (target, bystander) = (act.Part.ContentReads, act.Bystanders[0].ContentReads);
        };

        Assert.Null(act.RunThrough());

        Assert.Equal(target, act.Part.ContentReads);
        Assert.Equal(bystander + 1, act.Bystanders[0].ContentReads);
    });

    [Theory]
    [InlineData("property")]
    [InlineData("stamp")]
    [InlineData("title")]
    public Task A_bystander_the_snippet_changed_is_still_refused(string change) => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", bystanders: 1);
        act.Snippet = () => Tamper(act.Bystanders[0], change);

        var error = Assert.IsType<IOException>(act.RunThrough());

        Assert.Equal(Changed, error.Message);
    });

    [Theory]
    [InlineData("closed")]
    [InlineData("path")]
    public Task A_target_that_left_or_moved_is_still_refused(string change) => OnSta(() =>
    {
        using var act = new ActHarness("live-edit", bystanders: 1);
        act.Snippet = () =>
        {
            if (change == "closed")
                act.Open.Remove(act.Part);
            else
                act.Part.Drift("path");
        };

        Assert.NotNull(act.RunThrough());
        Assert.Null(act.Result);
    });

    private static void Tamper(Part part, string change)
    {
        if (change == "property")
            part.Properties = ["Tampered"];
        else
            part.Drift(change);
    }
}
