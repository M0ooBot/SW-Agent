using SwAgent.Host.Verification;
using Xunit;

namespace SwAgent.Host.Tests.Verification;

public sealed class ReadScopeReviewTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Loaded_discovered_children_are_walked_in_occurrence_context(bool sameConfiguration)
    {
        var nested = new LiveOccurrence("assembly", "sub/unsaved-part", "fresh-part", "A", 2, Guid.NewGuid(), "A");
        var sub = new LiveOccurrence("assembly", "sub", "subassembly", "A", 2, Guid.NewGuid(), sameConfiguration ? "A" : "B");
        var other = sub with { Name = "sub-copy", Configuration = "B" };
        var tree = new Node(sub, [new Node(nested, [])]);
        var roots = sameConfiguration ? new[] { tree } : [tree, new Node(other, [])];

        var visited = LiveReferenceInventory.Walk(roots, node => node.Occurrence, node => node.Children,
            _ => {}, TestContext.Current.CancellationToken);

        Assert.Contains(nested, visited);
        var inventory = new HashSet<Guid> { nested.Model!.Value, sub.Model!.Value };
        if (sameConfiguration)
            LiveReferenceInventory.RequireComparable(visited, inventory);
        else
            Assert.Throws<InvalidOperationException>(() => LiveReferenceInventory.RequireComparable(visited, inventory));
    }

    [Fact]
    public void An_occurrence_without_a_matching_loaded_model_baseline_is_refused()
    {
        var child = new LiveOccurrence("assembly", "part", "part-path", "Default", 2, Guid.NewGuid(), "Default");
        Assert.Throws<InvalidOperationException>(() => LiveReferenceInventory.RequireComparable([child], new HashSet<Guid>()));
    }

    [Fact]
    public void Non_string_and_odd_solidworks_arrays_are_refused()
    {
        int[] malformed = [1, 2];
        string[] odd = ["part"];
        Assert.Throws<InvalidOperationException>(() => ReadScope.ReadPairs(malformed, "assembly"));
        Assert.Throws<InvalidOperationException>(() => ReadScope.ReadPairs(new object[] { "part", 42 }, "assembly"));
        Assert.Throws<InvalidOperationException>(() => ReadScope.ReadPairs(odd, "assembly"));
        Assert.Equal(("part", "local-model"), Assert.Single(ReadScope.ReadPairs(new object[] { "part", "local-model" }, "assembly")));
    }

    [Fact]
    public void A_restore_during_cutoff_does_not_discard_an_observed_input_edit_or_uncertain_coverage()
    {
        var inputEdit = new VerifiedReadFinding("inputChanged", "shaft", "Changed dimension");
        var diskLoss = new VerifiedReadFinding("CoverageLost", "shaft", "Observation ended");
        var inventoryChange = new VerifiedReadFinding("inventoryChanged", "(session)", "Document disappeared");
        var pass = new ReadVerificationPass();
        long epoch = 0;
        var attempts = 0;

        var coherent = pass.Run(() => epoch, report =>
        {
            attempts++;
            if (attempts != 1)
                return; // The input and inventory now match the baseline.
            report(inputEdit);
            report(diskLoss);
            report(inventoryChange);
            epoch++;
        }, TestContext.Current.CancellationToken);

        Assert.True(coherent);
        Assert.Equal(2, attempts);
        Assert.Contains(inputEdit, pass.Observed);
        Assert.Contains(diskLoss, pass.Observed);
        Assert.Contains(inventoryChange, pass.Observed);
    }

    private sealed record Node(LiveOccurrence Occurrence, Node[] Children);
}
