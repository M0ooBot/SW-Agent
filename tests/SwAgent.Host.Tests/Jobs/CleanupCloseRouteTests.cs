using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// #66: closing a document makes SolidWorks activate another window, and activating a part with a pending rebuild rebuilds it. A
/// cleanup close is steered onto a window with nothing to rebuild, or refused before anything closes.
/// </summary>
public sealed class CleanupCloseRouteTests
{
    private static CloseWindow Window(string name, bool pending = false, bool visible = true, string path = "") =>
        new("document:" + name, name, path, visible, pending);

    [Fact]
    public void With_nothing_waiting_for_a_rebuild_the_close_is_direct()
    {
        CloseWindow[] windows = [Window("Part1"), Window("Part2"), Window("Part3"), Window("Hidden", pending: true, visible: false)];

        Assert.IsType<CloseRoute.Direct>(AgentDocuments.PlanClose(windows, "document:Part3", "document:Part2", []));
    }

    [Fact]
    public void A_close_returns_to_the_active_window_when_another_part_waits_for_a_rebuild()
    {
        CloseWindow[] windows = [Window("Part1"), Window("Part2", pending: true), Window("Part3"), Window("Part4")];

        var route = Assert.IsType<CloseRoute.Steered>(AgentDocuments.PlanClose(windows, "document:Part4", "document:Part3", []));

        Assert.Equal("document:Part4", route.Landing.DocumentRef);
    }

    [Fact]
    public void A_pending_or_closing_active_window_hands_the_focus_to_a_kept_window_before_a_later_artifact()
    {
        CloseWindow[] windows = [Window("Kept"), Window("Later"), Window("Pending", pending: true), Window("Closing")];

        var fromPending = Assert.IsType<CloseRoute.Steered>(AgentDocuments.PlanClose(windows, "document:Pending", "document:Closing",
            ["document:Later"]));
        var fromClosing = Assert.IsType<CloseRoute.Steered>(AgentDocuments.PlanClose(windows, "document:Closing", "document:Closing",
            ["document:Later"]));

        Assert.Equal("document:Kept", fromPending.Landing.DocumentRef);
        Assert.Equal("document:Kept", fromClosing.Landing.DocumentRef);
        var onlyLater = Assert.IsType<CloseRoute.Steered>(AgentDocuments.PlanClose([.. windows.Where(window => window.Title != "Kept")],
            "document:Closing", "document:Closing", ["document:Later"]));
        Assert.Equal("document:Later", onlyLater.Landing.DocumentRef);
    }

    [Fact]
    public void A_landing_needs_a_title_nothing_else_open_shares()
    {
        CloseWindow[] windows = [Window("Part1"), Window("Part1.SLDPRT", path: @"C:\work\Part1.SLDPRT"), Window("Pending", pending: true),
            Window("Closing")];

        var refused = Assert.IsType<CloseRoute.Refused>(AgentDocuments.PlanClose(windows, "document:Closing", "document:Closing", []));

        Assert.Contains("'Pending'", refused.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_close_that_could_only_rebuild_another_part_is_refused(bool artifactPending)
    {
        CloseWindow[] windows = artifactPending
            ? [Window("Pending", pending: true), Window("Kept"), Window("Closing", pending: true)]
            : [Window("Pending", pending: true), Window("Closing")];

        var refused = Assert.IsType<CloseRoute.Refused>(AgentDocuments.PlanClose(windows, "document:Closing", "document:Closing", []));

        Assert.Contains("'Pending'", refused.Reason, StringComparison.Ordinal);
        Assert.Contains("not rebuilt", refused.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_batch_is_refused_before_its_first_close_when_a_later_close_could_only_rebuild_another_part()
    {
        CloseWindow[] windows = [Window("Pending", pending: true), Window("First"), Window("Second")];

        // The first close can land on the second artifact; the second then has only the pending part left to activate.
        var error = Assert.Throws<IOException>(() => AgentDocuments.RequireClosableWithoutRebuild(windows, "document:Second",
            ["document:First", "document:Second"]));
        Assert.Contains("Nothing was closed", error.Message, StringComparison.Ordinal);
        Assert.Contains("'Second'", error.Message, StringComparison.Ordinal);

        AgentDocuments.RequireClosableWithoutRebuild([.. windows, Window("Kept")], "document:Second", ["document:First", "document:Second"]);
        AgentDocuments.RequireClosableWithoutRebuild([Window("First"), Window("Second")], "document:Second", ["document:First", "document:Second"]);
        // Closing the only other window leaves SolidWorks nothing but the pending part to activate.
        Assert.Throws<IOException>(() => AgentDocuments.RequireClosableWithoutRebuild([Window("Pending", pending: true), Window("Only")],
            "document:Only", ["document:Only"]));
    }
}
