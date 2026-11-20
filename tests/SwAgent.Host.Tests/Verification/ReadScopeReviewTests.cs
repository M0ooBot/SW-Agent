using SwAgent.Host.Verification;
using Xunit;

namespace SwAgent.Host.Tests.Verification;

public sealed class ReadScopeReviewTests
{
    [Fact]
    public void An_already_overflowed_notice_baseline_refuses_dispatch_even_if_the_epoch_matches()
    {
        var checkpoint = new ReadSessionNotices.Checkpoint(Epoch: 512, Overflowed: true);
        var error = Assert.Throws<InvalidOperationException>(() =>
            checkpoint.RequirePreflightCoverage(checkpoint.Epoch, "The epoch changed."));
        Assert.Contains("retention limit", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Notice_overflow_after_dispatch_is_a_hard_verification_finding()
    {
        var baseline = new ReadSessionNotices.Checkpoint(Epoch: 512, Overflowed: false);
        baseline.RequirePreflightCoverage(baseline.Epoch, "The epoch changed.");

        var reports = new VerifiedReadFindings(path => path, null);
        var final = baseline with { Epoch = 513, Overflowed = true };
        final.ReportCoverageLoss(reports.Add);
        Assert.True(reports.Failed);
        Assert.Equal("noticeCoverageLost", Assert.Single(reports.Items).Kind);
    }

    [Fact]
    public void Remapped_alias_invalidates_the_plan_even_when_the_same_files_remain_in_scope()
    {
        var baseline = new ReadScope([new("part", "part", null), new("assembly", "assembly", null)],
            ["part", "assembly"], [], [])
        {
            TargetAliases = new Dictionary<string, string> { ["source"] = "part" },
        };
        var remapped = baseline with
        {
            TargetAliases = new Dictionary<string, string> { ["source"] = "assembly" },
        };

        Assert.True(baseline.SameTopology(baseline));
        Assert.False(baseline.SameTopology(remapped));
    }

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

    [Theory]
    [InlineData("drawing")]
    [InlineData("doc:Drawing1")]
    public void A_drawing_input_is_refused_for_missing_measured_view_configurations(string source)
    {
        var error = Assert.Throws<InvalidOperationException>(() => ReadScope.RequireLoadedSource(DocType.Drawing, source));

        Assert.Contains(source, error.Message, StringComparison.Ordinal);
        Assert.Contains("view configurations", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_loaded_path_only_input_edge_requires_direct_occurrence_evidence()
    {
        var parent = Guid.NewGuid();
        var child = Guid.NewGuid();
        IReadOnlyDictionary<string, Guid[]> loaded = new Dictionary<string, Guid[]>
        {
            ["assembly"] = [parent],
            ["part"] = [child],
            ["drawing not in scope"] = [Guid.NewGuid()],
        };
        var edge = new ReadReference("assembly", "part", "part", "part");
        var nestedOccurrence = new LiveOccurrence("assembly", "sub/part", "part", "Default", 2, child, "Default");

        Assert.Throws<InvalidOperationException>(() => ReadScope.RequireLoadedEdges([edge], [], loaded));
        Assert.Throws<InvalidOperationException>(() => ReadScope.RequireLoadedEdges([edge], [nestedOccurrence], loaded));
        Assert.Throws<InvalidOperationException>(() => ReadScope.RequireLoadedEdges(
            [edge], [nestedOccurrence with { Direct = true, Model = Guid.NewGuid() }], loaded));

        ReadScope.RequireLoadedSource(DocType.Assembly, "assembly");
        ReadScope.RequireLoadedEdges([edge], [nestedOccurrence with { Direct = true }], loaded);
    }

    [Fact]
    public void A_derived_parts_loaded_reference_with_no_configuration_proof_is_refused()
    {
        IReadOnlyDictionary<string, Guid[]> loaded = new Dictionary<string, Guid[]>
        {
            ["derived part"] = [Guid.NewGuid()],
            ["source part"] = [Guid.NewGuid()],
        };
        var edge = new ReadReference("derived part", "source", "source part", "source part");

        Assert.Throws<InvalidOperationException>(() => ReadScope.RequireLoadedEdges([edge], [], loaded));
        ReadScope.RequireLoadedEdges([edge with { Resolved = "unloaded source" }], [], loaded);
        var alternate = edge with { Recorded = "source alias", RecordedFile = "source part", Resolved = "unloaded source" };
        Assert.Throws<InvalidOperationException>(() => ReadScope.RequireLoadedEdges([alternate], [], loaded));
    }

    [Theory]
    [InlineData(true, "inputChanged")]
    [InlineData(false, "changedDuringJob")]
    public void First_dirty_notice_is_reported_after_the_model_returns_to_its_clean_baseline(bool input, string expected)
    {
        var initial = new ReadModelState(138, false, "Default", new([], [], []));
        var restored = new ReadModelState(138, false, "Default", new([], [], []));
        Assert.True(initial.SameAs(restored));

        var model = Guid.NewGuid();
        var notice = new ReadNotice(model, "part", ReadNoticeKind.Modified);
        var findings = new List<VerifiedReadFinding>();
        VerifiedReadExecutor.DispatchNotices([notice], path => path,
            id => id == model ? (input, initial.Dirty) : null, findings.Add);

        var finding = Assert.Single(findings);
        Assert.Equal(expected, finding.Kind);
        Assert.Equal("part", finding.Identity);
        findings.Clear();
        VerifiedReadExecutor.DispatchNotices([notice], path => path,
            id => id == model ? (input, true) : null, findings.Add);
        Assert.Empty(findings);
    }

    private sealed record Node(LiveOccurrence Occurrence, Node[] Children);
}
