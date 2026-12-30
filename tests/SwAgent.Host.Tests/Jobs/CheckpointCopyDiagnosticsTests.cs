using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Support;
using SwAgent.Host.Verification;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>The reopened native checkpoint comparison names the first differing position, kind and field.</summary>
public sealed class CheckpointCopyDiagnosticsTests
{
    private const string Sketch = "Tooth Space Sketch";
    private static readonly bool[] Unsuppressed = [false];

    private static readonly LivePartStructure.BSplineShape Cubic = new(Identity: 3005, Start: 0, End: 1, Closed: false,
        Periodic: false, Dimension: 3, Order: 4, PeriodicData: 0, ControlPoints: 4, Knots: 8);
    private static readonly double[] Controls = [0.01, 0, 0, 0.011, 0.001, 0, 0.012, 0.0025, 0, 0.0125, 0.004, 0];
    private static readonly double[] Knots = [0, 0, 0, 0, 1, 1, 1, 1];
    private static readonly LivePartStructure.EquationDefinition Involute = new(
        "\"Base Radius\" * ( cos ( t ) + t * sin ( t ) )", "\"Base Radius\" * ( sin ( t ) - t * cos ( t ) )",
        "", 0, 0.62, false, 0, 0, 0, false, false);

    private sealed record Part(
        string[]? Features = null,
        ReadModelContent.ReadProperty[]? Properties = null,
        ReadModelContent.ReadDimension[]? Dimensions = null,
        string[]? Tree = null,
        string[]? Sketches = null)
    {
        /// <summary>The same shape <see cref="AgentDocuments.ReadCheckpointContent(SolidWorks.Interop.sldworks.ModelDoc2, string, CancellationToken, bool)"/>
        /// serializes.</summary>
        public string Content() => JsonSerializer.Serialize(new
        {
            Features = Features ?? ["Origin", "Front Plane", "Sketch1", "Boss-Extrude1", Sketch],
            Properties = Properties ?? [new ReadModelContent.ReadProperty("", "Description", "Spur gear, involute flank", 30, false)],
            Dimensions = (Dimensions ?? [new ReadModelContent.ReadDimension("D1@Sketch1", 0.02)]).AsEnumerable(),
            Structure = new LivePartStructure(Tree ?? ["0|Sketch1|ProfileFeature", "0|Boss-Extrude1|Extrusion"],
                Sketches ?? SketchRows()),
        });
    }

    private static string[] SketchRows(string? spline = null, string point = "0.01|0|0", string? relation = null) =>
        ["sketch|" + Sketch, "plane|1|0|0|0|1|0|0|0|1|0|0|0|1|0|0|0", point, "line|True|0|0|0|0.02|0|0",
            spline ?? Spline(Involute, Cubic, Knots),
            relation ?? $"relation|4|False|segment|1|2|{spline ?? Spline(Involute, Cubic, Knots)}"];

    private static string Spline(LivePartStructure.EquationDefinition equation, LivePartStructure.BSplineShape shape,
        double[] knots, double[]? controls = null) =>
        LivePartStructure.EquationSpline(false, equation, ["0.01|0|0", "0.0125|0.004|0"], 0,
            LivePartStructure.BSpline(shape, controls ?? Controls, knots, Sketch), Sketch);

    private static string First(Part live, Part copy) => AgentDocuments.FirstContentDifference(live.Content(), copy.Content());

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Checkpoint_keeps_independent_inventory_and_structure_reads(bool transientInInventory)
    {
        // Of the two walks, which the one walk falls back to on a refusal.
        using var two = CheaperReads.Use(CheaperRead.None);
        var observations = new List<string>();
        var baselineTop = Feature("Original");
        var transientTop = Feature("Transient", Feature("Transient child", subfeature: true));
        var baseline = AgentDocuments.ReadCheckpointContent(Model(baselineTop, baselineTop), "Default", CancellationToken.None);
        observations.Clear();
        var observed = AgentDocuments.ReadCheckpointContent(
            transientInInventory ? Model(transientTop, baselineTop) : Model(baselineTop, transientTop),
            "Default", CancellationToken.None);

        var detail = AgentDocuments.FirstContentDifference(baseline, observed);
        Assert.StartsWith(transientInInventory ? "feature inventory:" : "feature tree:", detail, StringComparison.Ordinal);
        Assert.Equal(2, observations.Count(row => row == "begin feature read"));
        Assert.Equal(2, observations.Count(row => row == "properties"));
        Assert.Equal(transientInInventory ? 2 : 1, observations.Count(row => row == "dimensions"));
        Assert.Equal(transientInInventory ? 1 : 2, observations.Count(row => row == "structure"));
        Assert.True(observations.IndexOf("dimensions") < observations.IndexOf("properties"));
        Assert.True(observations.LastIndexOf("properties") < observations.LastIndexOf("begin feature read"));
        Assert.True(observations.LastIndexOf("begin feature read") < observations.IndexOf("structure"));

        ModelDoc2 Model(Feature inventory, Feature structure)
        {
            var phase = 0;
            var properties = StandIn.Create<CustomPropertyManager>(("GetNames", _ => null), ("get_Count", _ => 0));
            var extension = StandIn.Create<ModelDocExtension>(("get_CustomPropertyManager", _ =>
            {
                observations.Add("properties");
                return properties;
            }));
            return StandIn.Create<ModelDoc2>(("FirstFeature", _ =>
            {
                observations.Add("begin feature read");
                return ++phase == 1 ? inventory : structure;
            }), ("get_Extension", _ => extension));
        }

        Feature Feature(string name, Feature? child = null, bool subfeature = false) =>
            StandIn.Create<Feature>(
                ("get_Name", _ => name), ("GetFirstSubFeature", _ => child),
                (subfeature ? "GetNextSubFeature" : "GetNextFeature", _ => null),
                ("GetFirstDisplayDimension", _ =>
                {
                    observations.Add("dimensions");
                    return null;
                }),
                ("GetTypeName2", _ =>
                {
                    observations.Add("structure");
                    return "Extrusion";
                }),
                ("IsSuppressed2", _ => Unsuppressed));
    }

    [Fact]
    public void Cleanup_retains_the_exact_changed_gear_with_the_sketch_and_field()
    {
        const string change = "c_00000000000000000000000001";
        var original = new AgentDocumentState("document:gear", "", "Bevel", "Default", true, 20, 1, true);
        var artifact = new AgentDocumentArtifact("artifact:gear", change, original);
        var sibling = original with { DocumentRef = "document:sibling", Title = "Spur" };
        var siblingArtifact = new AgentDocumentArtifact("artifact:sibling", change, sibling);
        var request = new AgentCleanupRequest(new InstanceRef(123, DateTimeOffset.UnixEpoch), change,
            [artifact.ArtifactRef, siblingArtifact.ArtifactRef]);
        var edited = original with { Stamp = 21 };
        AgentDocumentState[] inventory = [edited, sibling];
        var content = new Part().Content();
        var modified = new Part(Sketches: SketchRows(Spline(Involute with { X = "2 * t" }, Cubic, Knots))).Content();

        var retained = Assert.Throws<IOException>(() => AgentDocuments.RequireOwnedArtifact(request, artifact, inventory,
            artifact.ArtifactRef, observed =>
            {
                Assert.Equal(edited, observed);
                return AgentDocuments.FirstContentDifference(content, modified, includeSketchName: true);
            }));

        Assert.StartsWith("'Bevel' (artifact:gear) was left open for you to save or close.", retained.Message, StringComparison.Ordinal);
        Assert.Contains(Sketch, retained.Message, StringComparison.Ordinal);
        Assert.Contains("equation text differs", retained.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("2 * t", retained.Message, StringComparison.Ordinal);
        Assert.Equal(siblingArtifact, AgentDocuments.RequireOwnedArtifact(request, siblingArtifact, inventory, siblingArtifact.ArtifactRef));
    }

    [Fact]
    public void Save_set_approved_content_refusal_names_the_live_document()
    {
        var live = new AgentDocumentState("document:gear", "", "Bevel", "Default", true, 20, 1, true);
        var sample = new Part().Content();
        var target = new AgentFirstSaveSetTarget("doc:Bevel", @"C:\Bevel.sldprt", live,
            "artifact:gear", "c_00000000000000000000000001", new AgentFirstSaveSetPartEvidence(AgentDocuments.ContentHash(sample), 0));
        using var proof = new FirstSavePartProof(target, sample);

        var changed = sample.Replace("Extrusion", "Cut", StringComparison.Ordinal);
        var refusal = Assert.Throws<IOException>(() => proof.RequireApproved(live, 0, changed, AgentDocuments.ContentHash(changed)));

        Assert.StartsWith("The live document 'Bevel'", refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("reopened", refusal.Message, StringComparison.Ordinal);
        var publicMessage = AgentWriteAct.SaveSetMemberFailureMessage(target, refusal.Message);
        Assert.StartsWith("Save-set member document:gear ('Bevel'): The live document 'Bevel'", publicMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void A_native_parameter_change_is_named_by_sketch_row_kind_and_field_with_only_its_size()
    {
        var reparameterized = new Part(Sketches: SketchRows(Spline(Involute, Cubic with { End = 1.0313 },
            [0, 0, 0, 0, 1.0313, 1.0313, 1.0313, 1.0313])));

        var detail = First(new Part(), reparameterized);
        Assert.Equal("sketch geometry and relations: sketch row 4 (position 4) (spline): native end parameter " +
            "differs by 0.0313", detail);
        Assert.DoesNotContain("Base Radius", detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Each_spline_field_is_named_and_the_equation_text_never_appears()
    {
        var moved = Controls.ToArray();
        moved[4] += 1e-9;
        Assert.EndsWith("(spline): native control points differs",
            First(new Part(), new Part(Sketches: SketchRows(Spline(Involute, Cubic, Knots, moved)))), StringComparison.Ordinal);
        Assert.EndsWith("(spline): native knots differs",
            First(new Part(), new Part(Sketches: SketchRows(Spline(Involute, Cubic, [0, 0, 0, 0, 1, 1, 1, 1.5])))),
            StringComparison.Ordinal);
        Assert.EndsWith("(spline): equation range end differs by 0.01",
            First(new Part(), new Part(Sketches: SketchRows(Spline(Involute with { RangeEnd = 0.63 }, Cubic, Knots)))),
            StringComparison.Ordinal);

        var equation = First(new Part(), new Part(Sketches: SketchRows(Spline(Involute with { X = "\"Base Radius\" * t" },
            Cubic, Knots))));
        Assert.EndsWith("(spline): equation text differs", equation, StringComparison.Ordinal);
        Assert.DoesNotContain("Base Radius", equation, StringComparison.Ordinal);
    }

    [Fact]
    public void Save_set_can_name_the_sketch_and_field_even_if_other_content_also_changed()
    {
        var live = new Part();
        var changed = new Part(Dimensions: [new ReadModelContent.ReadDimension("D1@Sketch1", 0.025)],
            Sketches: SketchRows(Spline(Involute with { X = "t * 0" }, Cubic, Knots)));

        var difference = AgentDocuments.FirstContentDifference(live.Content(), changed.Content(), includeSketchName: true);

        Assert.Contains("dimensions:", difference, StringComparison.Ordinal);
        Assert.Contains($"Sketch '{Sketch}'", difference, StringComparison.Ordinal);
        Assert.Contains("equation text differs", difference, StringComparison.Ordinal);
        Assert.DoesNotContain("t * 0", difference, StringComparison.Ordinal);
    }

    [Fact]
    public void Save_set_prepass_names_state_and_content_differences_together()
    {
        var baseline = new Part().Content();
        var changed = new Part(Sketches: SketchRows(Spline(Involute with { X = "t * 0" }, Cubic, Knots))).Content();
        var state = new AgentDocumentState("document:part", "", "Part1", "Default", false, 1, 1, true);
        var target = new AgentFirstSaveSetTarget(state.DocumentRef, "part.sldprt", state, "artifact:part",
            "c_00000000000000000000000001", new(AgentDocuments.ContentHash(baseline), 1));
        using var proof = new FirstSavePartProof(target, baseline);
        proof.RequireApproved(state, 1, baseline, AgentDocuments.ContentHash(baseline));

        var refusal = Assert.Throws<IOException>(() => proof.RequireApproved(state with { Stamp = 2, Dirty = true, Title = "Displaced Part1" },
            1, changed, AgentDocuments.ContentHash(changed)));

        Assert.Contains("stamp 1 to 2", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("title changed from 'Part1' to 'Displaced Part1'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains($"Sketch '{Sketch}'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("equation text differs", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_relation_difference_names_the_relation_type_and_the_entity()
    {
        var live = new Part(Sketches: SketchRows(relation: "relation|4|False|segment|1|2|line|True|0|0|0|0.02|0|0;point|3|4|0|0|0"));
        var copy = new Part(Sketches: SketchRows(relation: "relation|4|False|segment|1|2|line|True|0|0|0|0.02|0|0;point|3|4|0|0|0.5"));

        Assert.Equal("sketch geometry and relations: sketch row 5 (position 5) (relation (horizontal)): entity 2 " +
            "point coordinate differs by 0.5", First(live, copy));
    }

    [Fact]
    public void Sketch_rows_that_exist_on_one_side_or_change_kind_are_named()
    {
        var live = new Part();
        Assert.Equal("sketch geometry and relations: sketch row 6 (position 6): relation (tangent) row only " +
            "in the copy", First(live, new Part(Sketches: [.. SketchRows(), "relation|6|False|point|1|2|0|0|0"])));
        Assert.Equal("sketch geometry and relations: sketch row 2 (position 2) (point): point coordinate differs " +
            "by 1E-13", First(live, new Part(Sketches: SketchRows(point: "0.0100000000001|0|0"))));
        Assert.Equal("sketch geometry and relations: row 0 (sketch): sketch name differs",
            First(live, new Part(Sketches: ["sketch|Sketch1", "plane|1"])));
    }

    [Fact]
    public void Feature_property_and_dimension_differences_name_positions_without_captured_names()
    {
        var live = new Part(Properties: [new("Default", "Material", "Customer Alloy 7", 30, false)]);

        Assert.Equal("feature inventory: position 5 only in the copy; also differs: feature tree",
            First(new Part(), new Part(Features: ["Origin", "Front Plane", "Sketch1", "Boss-Extrude1", Sketch, "History"],
                Tree: ["0|Sketch1|ProfileFeature", "0|Boss-Extrude1|Extrusion", "0|History|HistoryFolder"])));
        var property = First(live, new Part(Properties: [new("Default", "Material", "Customer Alloy 8x", 30, true)]));
        Assert.Equal("custom properties: position 0: value, linked differs", property);
        Assert.DoesNotContain("Customer", property, StringComparison.Ordinal);
        Assert.DoesNotContain("Default", property, StringComparison.Ordinal);
        Assert.Equal("custom properties: position 1 only in the copy",
            First(new Part(), new Part(Properties: [new("", "Description", "Spur gear, involute flank", 30, false),
                new("", "SW_UnitsLinear", "0", 3, false)])));
        Assert.Equal("dimensions: position 0 value differs by 1E-13",
            First(new Part(), new Part(Dimensions: [new("D1@Sketch1", 0.02 + 1e-13)])));
        Assert.Equal("feature tree: position 0 differs", First(new Part(), new Part(Tree: ["0|Boss-Extrude1|Extrusion", "0|Sketch1|ProfileFeature"])));
    }

    [Fact]
    public void Unreadable_or_identical_content_and_long_messages_are_bounded()
    {
        var content = new Part().Content();
        Assert.Equal("unreadable content", AgentDocuments.FirstContentDifference(content, "not json"));
        Assert.Equal("none", AgentDocuments.FirstContentDifference(content, content));

        var message = AgentDocuments.CopyMismatchMessage([new string('x', 5000)]);
        Assert.StartsWith(AgentDocuments.CopyMismatchPrefix + ": ", message, StringComparison.Ordinal);
        Assert.True(message.Length < 2200);
    }

    [Fact]
    public void Field_names_follow_the_nearest_row_keyword()
    {
        string[] arc = "arc|False|0|0|0|0.01|1|0.01|0|0|0|0.01|0".Split('|');
        Assert.Equal("radius", AgentDocuments.FieldName(arc, 5));
        Assert.Equal("direction", AgentDocuments.FieldName(arc, 6));
        Assert.Equal("end point", AgentDocuments.FieldName(arc, 12));
        string[] plane = "plane|1|0|0".Split('|');
        Assert.Equal("sketch plane transform", AgentDocuments.FieldName(plane, 3));
        string[] relation = "relation|2|False|segment|5|6|line|False|0|0|0|1|0|0".Split('|', ';');
        Assert.Equal("relation suppression", AgentDocuments.FieldName(relation, 2));
        Assert.Equal("entity 1 entity identifier", AgentDocuments.FieldName(relation, 5));
        Assert.Equal("entity 1 end point", AgentDocuments.FieldName(relation, 11));
    }

    [Fact]
    public void A_checkpoint_refusal_does_not_echo_captured_names_or_paths()
    {
        const string name = @"C:\private\ConfidentialGear.sldprt";
        var refusal = AgentDocuments.CopyMismatchMessage(
        [
            First(new Part(Features: [name]), new Part(Features: [])),
            First(new Part(Tree: [$"0|{name}|Extrusion"]), new Part(Tree: [])),
            First(new Part(Sketches: [$"sketch|{name}", "plane|1"]), new Part(Sketches: ["sketch|Copy", "plane|1"])),
            First(new Part(Properties: [new(name, name, name, 30, false)]), new Part(Properties: [])),
            First(new Part(Dimensions: [new($"D1@Sketch@{name}", 0.02)]), new Part(Dimensions: [])),
        ]);

        Assert.DoesNotContain("ConfidentialGear", refusal, StringComparison.Ordinal);
        Assert.DoesNotContain("private", refusal, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Cleanup_checks_the_witness_after_incoming_references_and_before_close(bool changeDuringInspection,
        bool changeDuringFinalObservation)
    {
        var changed = false;
        var calls = new List<string>();
        void Close() => AgentDocuments.CloseUnchangedArtifact(
            inspectReferences: () =>
            {
                calls.Add("references");
                changed = changeDuringInspection;
            },
            requireUnchanged: () =>
            {
                calls.Add("witness");
                if (changed)
                    throw new IOException("The originating witness recorded a mutation.");
                calls.Add("final observation");
                changed = changeDuringFinalObservation;
            },
            requireNoMutationNotices: () =>
            {
                calls.Add("final notices");
                if (changed)
                    throw new IOException("The last observation raised a mutation notice.");
            },
            close: () => calls.Add("close"));

        if (changeDuringInspection)
        {
            Assert.Throws<IOException>(Close);
            Assert.Equal(["references", "witness"], calls);
        }
        else if (changeDuringFinalObservation)
        {
            Assert.Throws<IOException>(Close);
            Assert.Equal(["references", "witness", "final observation", "final notices"], calls);
        }
        else
        {
            Close();
            Assert.Equal(["references", "witness", "final observation", "final notices", "close"], calls);
        }
    }
}
