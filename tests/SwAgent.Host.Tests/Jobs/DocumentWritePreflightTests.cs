using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class DocumentWritePreflightTests
{
    [Fact]
    public void Inventory_distinguishes_live_document_ownership_and_unloaded_components()
    {
        const string visible = @"C:\models\visible.sldprt";
        const string loaded = @"C:\models\loaded.sldprt";
        const string hidden = @"C:\models\hidden.sldprt";
        const string lightweight = @"C:\models\lightweight.sldprt";
        const string parent = @"C:\models\parent.sldasm";
        var inventory = new WriteOwnership.Inventory(10, DateTimeOffset.UnixEpoch,
            [new(visible, "visible", true), new(loaded, "loaded", false), new(hidden, "hidden", false),
                new("", "Part1", true), new("", "Part2", true), new("", "PART2", false)],
            [], [(loaded, parent)], [new(lightweight, parent, "lightweight")]);

        var targets = DocumentWritePreflight.Classify([visible, loaded, hidden, lightweight, "doc:part1", "doc:part2",
            "doc:closed"], inventory.Pid, [inventory], []);

        Assert.Equal([DocumentWritePreflight.State.Visible, DocumentWritePreflight.State.Loaded,
            DocumentWritePreflight.State.Hidden, DocumentWritePreflight.State.Unloaded,
            DocumentWritePreflight.State.Untitled, DocumentWritePreflight.State.AmbiguousUntitled,
            DocumentWritePreflight.State.Missing], targets.Select(target => target.State));
        Assert.Contains(parent, targets[1].Display);
        Assert.Contains(parent, targets[3].Display);
    }

    [Fact]
    public void Peer_ownership_and_incomplete_inspection_do_not_report_a_closed_target()
    {
        const string held = @"C:\models\held.sldprt";
        const string unknown = @"C:\models\unknown.sldprt";
        var attached = new WriteOwnership.Inventory(10, DateTimeOffset.UnixEpoch, [], [], [], []);
        var peer = new WriteOwnership.Inventory(11, DateTimeOffset.UnixEpoch, [new(held, "Held", true)], [], [], []);

        var targets = DocumentWritePreflight.Classify([held, unknown], attached.Pid, [attached, peer], ["PID 12 could not be inspected."]);

        Assert.Equal(DocumentWritePreflight.State.Foreign, targets[0].State);
        Assert.Contains("SolidWorks PID 11", targets[0].Display);
        Assert.Equal(DocumentWritePreflight.State.Unknown, targets[1].State);
        Assert.Contains("PID 12", targets[1].Display);
    }

    [Fact]
    public void A_peers_as_saved_component_reference_is_reported_as_unloaded()
    {
        const string part = @"C:\models\component.sldprt";
        const string assembly = @"C:\models\parent.sldasm";
        var attached = new WriteOwnership.Inventory(10, DateTimeOffset.UnixEpoch, [], [], [], []);
        var peer = new WriteOwnership.Inventory(11, DateTimeOffset.UnixEpoch, [], [], [], [new(part, assembly, "suppressed")]);

        var target = Assert.Single(DocumentWritePreflight.Classify([part], attached.Pid, [attached, peer], []));
        var refusal = DocumentWritePreflight.Refusal("modifies-models", [target]);

        Assert.Equal(DocumentWritePreflight.State.ForeignUnloaded, target.State);
        Assert.Contains($"as-saved reference to a suppressed component of '{assembly}' in SolidWorks PID 11", refusal);
        Assert.DoesNotContain("held", refusal);
    }

    [Fact]
    public void A_closed_only_package_identifies_the_target_and_gives_close_first_guidance()
    {
        var target = new DocumentWritePreflight.Target("component", DocumentWritePreflight.State.Loaded, "'parent'");

        var refusal = DocumentWritePreflight.Refusal("modifies-models", [target], closedTargetsOnly: true);

        Assert.Contains("This package requires closed file targets", refusal);
        Assert.Contains("Close each target or its owning document first", refusal);
        Assert.Contains("'component' (loaded by 'parent')", refusal);
    }

    [Fact]
    public void Mixed_targets_are_reported_together_and_closed_targets_keep_the_file_route()
    {
        var open = new DocumentWritePreflight.Target("open", DocumentWritePreflight.State.Visible);
        var closed = new DocumentWritePreflight.Target("closed", DocumentWritePreflight.State.Closed);

        var refusal = DocumentWritePreflight.Refusal("modifies-models", [open, closed]);

        Assert.Contains("'open' (visible open document)", refusal);
        Assert.Contains("'closed' (closed file)", refusal);
        Assert.Null(DocumentWritePreflight.Refusal("modifies-models", [closed]));
        Assert.Contains("requires an unambiguous live target", DocumentWritePreflight.Refusal("edits-open-document", [closed]));
    }

    [Theory]
    [InlineData("edits-open-document", "Visible", "backup route")]
    [InlineData("modifies-models", "Loaded", "distinct live and disk states")]
    [InlineData("writes-new-files", "Visible", "preserving the source path")]
    [InlineData("writes-new-files", "Untitled", "identity remap")]
    public void Refusal_names_the_missing_evidence(string effect, string state, string expected) =>
        Assert.Contains(expected, DocumentWritePreflight.Refusal(effect,
            [new("source", Enum.Parse<DocumentWritePreflight.State>(state))]));
}
