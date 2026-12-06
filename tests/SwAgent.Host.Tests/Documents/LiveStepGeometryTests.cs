using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Documents;

/// <summary>
/// The same-coordinate material proof. SolidWorks is replaced by a stand-in modeler whose solids are sets of
/// unit cells and whose regularized Booleans are set operations, so each case is decided on real region
/// semantics; what the native modeler returns for those operations is measured live by the coordinator.
/// The stand-in's coincidence answer is set by each case, as SolidWorks would report it.
/// </summary>
public sealed class LiveStepGeometryTests
{
    private static readonly double[] Identity = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0];

    // What SolidWorks 2024 reported for two exact copies of a 25-tooth spur gear: 86.4 degrees about z.
    private static readonly double[] GearSelfSymmetry =
        [0.06279052641466185, 0.9980267279950822, 0, -0.9980267279950822, 0.06279052641466185, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0];

    // Two-fold symmetric (180 degrees about z) and not four-fold: a stand-in for a gear's rotational symmetry.
    private static readonly Cell[] Gear =
    [
        new(-2, 0, 0), new(-1, 0, 0), new(0, 0, 0), new(1, 0, 0), new(2, 0, 0), new(1, 1, 0), new(-1, -1, 0),
    ];

    // No rotational symmetry.
    private static readonly Cell[] LShape = [new(0, 0, 0), new(1, 0, 0), new(2, 0, 0), new(0, 1, 0), new(0, 2, 0)];

    [Fact]
    public void Geometry_capture_refuses_two_visible_solids_and_reports_the_body_counts()
    {
        var modeler = new StandInModeler();
        var first = modeler.Live(Gear);
        var second = modeler.Live(LShape);
        var part = StandIn.Create<PartDoc>(
            (nameof(PartDoc.GetBodies2), args => (int)args[0]! == (int)swBodyType_e.swSolidBody
                ? new object[] { first.Solid.Body, second.Solid.Body }
                : Array.Empty<object>()));

        var error = Assert.Throws<IOException>(() => LiveStepGeometry.Capture(part));

        Assert.Equal("The native geometry proof requires one solid body, which must be visible, and no sheet bodies " +
            "(found 2 solid, 2 visible, 0 sheet).", error.Message);
    }

    [Fact]
    public void An_unchanged_symmetric_solid_matches_although_coincidence_reports_a_nonidentity_rotation()
    {
        var modeler = new StandInModeler { Transform = GearSelfSymmetry };
        var live = modeler.Live(Gear);
        using var stored = LiveStepGeometry.Capture(live.Part);

        Assert.True(stored.Matches(live.Part, allowBooleanProof: true));
        Assert.Equal(["SWBODYCUT", "SWBODYCUT", "SWBODYINTERSECT"], modeler.Operations);
    }

    [Fact]
    public void A_checkpoint_geometry_refusal_uses_the_failed_comparison_without_a_second_probe()
    {
        double[] translated = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0.001, 0, 0, 1, 0, 0, 0];
        var modeler = new StandInModeler { Transform = translated };
        var live = modeler.Live(LShape);
        var copy = modeler.Live(LShape.Select(cell => cell with { X = cell.X + 1 }));
        using var stored = LiveStepGeometry.Capture(live.Part);
        var expected = new AgentDocumentState("owned", "", "Private.SLDPRT", null, true, 1, (int)swDocumentTypes_e.swDocPART,
            true);

        var comparison = AgentDocuments.CompareCheckpointCopy((ModelDoc2)live.Part, (ModelDoc2)copy.Part, expected, 1,
            stored, "", ownedArtifact: true, CancellationToken.None);
        var message = AgentDocuments.CopyMismatchMessage(comparison.Mismatches);

        Assert.Contains("native geometry mismatch: the solids did not match in place", message, StringComparison.Ordinal);
        Assert.DoesNotContain("translation", message, StringComparison.Ordinal);
        Assert.DoesNotContain(expected.Title, message, StringComparison.Ordinal);
        Assert.Equal(1, modeler.CoincidenceChecks);
        Assert.Equal(["SWBODYCUT"], modeler.Operations);
    }

    [Fact]
    public void Owned_cleanup_can_prove_an_unchanged_solid_when_native_coincidence_returns_false()
    {
        // SolidWorks 2026 returned false with no transform for even a self-comparison of the 40-tooth gear.
        var modeler = new StandInModeler { Coincident = false, Transform = null };
        var live = modeler.Live(Gear);
        using var stored = LiveStepGeometry.Capture(live.Part);

        Assert.False(stored.Matches(live.Part));
        Assert.Empty(modeler.Operations);
        var timing = new StageTiming();
        Assert.True(stored.Matches(live.Part, allowBooleanProof: true, timing));
        Assert.Equal(["SWBODYCUT", "SWBODYCUT", "SWBODYINTERSECT", "SWBODYINTERSECT"], modeler.Operations);
        Assert.Equal(
            ["matchGeometry", "captureCurrentGeometry", "coincidence", "storedMinusCurrent", "currentMinusStored",
                "storedIntersectCurrentWithTopology", "currentIntersectStoredWithTopology"],
            timing.Snapshot().Select(entry => entry.CallSite));
    }

    [Fact]
    public void Owned_cleanup_refuses_changed_material_even_when_native_coincidence_returns_false()
    {
        var modeler = new StandInModeler { Coincident = false, Transform = null };
        var live = modeler.Live(Gear);
        using var stored = LiveStepGeometry.Capture(live.Part);
        live.Cells = [.. Gear, new Cell(2, 1, 0)];

        Assert.False(stored.Matches(live.Part, allowBooleanProof: true));
        Assert.Equal(["SWBODYCUT", "SWBODYCUT"], modeler.Operations);
    }

    [Theory]
    [InlineData("split")]
    [InlineData("wrong topology")]
    [InlineData("reverse intersection empty")]
    [InlineData("unavailable")]
    [InlineData("malformed cut result")]
    public void False_coincidence_requires_a_matching_single_solid_from_both_intersections(string fault)
    {
        const int Intersect = (int)swBodyOperationType_e.SWBODYINTERSECT;
        var modeler = new StandInModeler { Coincident = false, Transform = null };
        var live = modeler.Live(Gear);
        using var stored = LiveStepGeometry.Capture(live.Part);
        var wrongTopology = modeler.Live(Gear);
        wrongTopology.Faces = 7;

        var intersections = 0;
        modeler.Override = (operation, _) => operation == Intersect ? (++intersections, fault) switch
        {
            (_, "split") => new(0, [modeler.Temporary(Gear), modeler.Temporary(Gear)]),
            (_, "wrong topology") => new(0, [wrongTopology.Solid.Body]),
            (2, "reverse intersection empty") => new(0, null),
            (_, "unavailable") => new((int)swBodyOperationError_e.swBodyOperationBooleanFail, null),
            _ => null,
        } : fault == "malformed cut result" ? new(0, new object[0, 0]) : null;

        Assert.Throws<IOException>(() => stored.Matches(live.Part, allowBooleanProof: true));
    }

    [Fact]
    public void A_reopened_cleanup_checkpoint_can_prove_its_geometry_when_native_coincidence_returns_false()
    {
        var modeler = new StandInModeler { Coincident = false, Transform = null };
        var live = modeler.Live(Gear);
        var copy = modeler.Live(Gear);
        using var stored = LiveStepGeometry.Capture(live.Part);
        var expected = new AgentDocumentState("owned", "", "Private.SLDPRT", null, true, 1,
            (int)swDocumentTypes_e.swDocPART, true);

        var publicCheckpoint = AgentDocuments.CompareCheckpointCopy((ModelDoc2)live.Part, (ModelDoc2)copy.Part,
            expected, 1, stored, "", ownedArtifact: false, CancellationToken.None);
        Assert.Contains("native geometry mismatch: the solids did not match in place", publicCheckpoint.Mismatches);
        Assert.Empty(modeler.Operations);

        var ownedCheckpoint = AgentDocuments.CompareCheckpointCopy((ModelDoc2)live.Part, (ModelDoc2)copy.Part,
            expected, 1, stored, "", ownedArtifact: true, CancellationToken.None);
        Assert.Equal(["content was not compared because the copy reported no active configuration"], ownedCheckpoint.Mismatches);
        Assert.Equal(["SWBODYCUT", "SWBODYCUT", "SWBODYINTERSECT", "SWBODYINTERSECT"], modeler.Operations);
    }

    [Theory]
    [InlineData("storedMinusCurrent", 0)]
    [InlineData("currentMinusStored", 1)]
    [InlineData("storedIntersectCurrentWithTopology", 2)]
    [InlineData("currentIntersectStoredWithTopology", 3)]
    public void A_checkpoint_budget_stop_prevents_the_exact_Boolean_and_escapes_copy_comparison(string stage, int completed)
    {
        var modeler = new StandInModeler { Coincident = false, Transform = null };
        var live = modeler.Live(Gear);
        var copy = modeler.Live(Gear);
        using var stored = LiveStepGeometry.Capture(live.Part);
        var expected = new AgentDocumentState("owned", "", "Private.SLDPRT", null, true, 1,
            (int)swDocumentTypes_e.swDocPART, true);
        var artifact = new AgentDocumentArtifact("artifact:fixture", "change", expected);
        var refusal = new CleanupBudgetStop(artifact, stage, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1));

        Assert.Same(refusal, Assert.Throws<CleanupBudgetStop>(() =>
            AgentDocuments.CompareCheckpointCopy((ModelDoc2)live.Part, (ModelDoc2)copy.Part,
                expected, 1, stored, "", ownedArtifact: true, CancellationToken.None, requireBudget: (name, operation) =>
                {
                    if (operation == CleanupNativeOperation.Boolean && name == stage)
                        throw refusal;
                })));
        Assert.Equal(completed, modeler.Operations.Count);
    }

    [Fact]
    public void Unavailable_native_coincidence_never_tries_a_Boolean()
    {
        var failure = Assert.IsType<COMException>(Marshal.GetExceptionForHR(unchecked((int)0x80004005)));
        var modeler = new StandInModeler { CoincidenceFailure = failure };
        var live = modeler.Live(Gear);
        using var stored = LiveStepGeometry.Capture(live.Part);

        Assert.Same(failure, Assert.Throws<COMException>(
            () => stored.Matches(live.Part, allowBooleanProof: true)));
        Assert.Empty(modeler.Operations);
    }

    public static TheoryData<string> NonIdentityCoincidence => ["unchanged symmetric", "moved by its symmetry", "rotated off it"];

    [Theory]
    [MemberData(nameof(NonIdentityCoincidence))]
    public void A_route_without_the_fallback_refuses_every_nonidentity_coincidence_without_a_Boolean(string state)
    {
        // Every route other than owned artifact cleanup keeps the identity contract: no Boolean, no wider acceptance.
        var modeler = new StandInModeler
        {
            Transform = GearSelfSymmetry,
            Override = (_, _) => throw new InvalidOperationException("A route without the fallback ran a Boolean."),
        };
        var live = modeler.Live(Gear);
        using var stored = LiveStepGeometry.Capture(live.Part);
        live.Cells = state switch
        {
            "moved by its symmetry" => Rotate180(Gear),
            "rotated off it" => Rotate90(Gear),
            _ => Gear,
        };

        Assert.False(stored.Matches(live.Part));
        Assert.False(stored.Matches(live.Part, allowBooleanProof: false));
        Assert.Empty(modeler.Operations);
    }

    [Fact]
    public void An_unchanged_solid_matches_with_the_identity_transform()
    {
        var modeler = new StandInModeler();
        var live = modeler.Live(LShape);
        using var stored = LiveStepGeometry.Capture(live.Part);

        // The identity answer is the proof on every route, so the fallback adds no Boolean and no new failure.
        Assert.True(stored.Matches(live.Part));
        Assert.True(stored.Matches(live.Part, allowBooleanProof: true));
        Assert.Empty(modeler.Operations);
    }

    // The proof logic accepts this when the modeler reports both differences empty. SolidWorks 2024 instead returned
    // sliver solids from the cut for a 25-tooth gear turned by its 86.4 degree symmetry, so natively it is refused.
    [Fact]
    public void A_solid_moved_onto_itself_by_a_valid_nonidentity_symmetry_matches()
    {
        var modeler = new StandInModeler();
        var live = modeler.Live(Gear);
        using var stored = LiveStepGeometry.Capture(live.Part);
        live.Cells = Rotate180(Gear);
        modeler.Transform = [-1, 0, 0, 0, -1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0];

        Assert.True(stored.Matches(live.Part, allowBooleanProof: true));
    }

    [Fact]
    public void A_congruent_symmetric_solid_rotated_off_its_symmetry_differs()
    {
        var modeler = new StandInModeler();
        var live = modeler.Live(Gear);
        using var stored = LiveStepGeometry.Capture(live.Part);
        live.Cells = Rotate90(Gear);
        modeler.Transform = [0, 1, 0, -1, 0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0];

        Assert.False(stored.Matches(live.Part, allowBooleanProof: true));
    }

    [Fact]
    public void Owned_cleanup_refuses_a_malformed_reserved_transform_slot_before_any_Boolean()
    {
        double[] malformedIdentity = [.. Identity];
        malformedIdentity[15] = double.NaN;
        var modeler = new StandInModeler { Transform = malformedIdentity };
        var live = modeler.Live(LShape);
        using var stored = LiveStepGeometry.Capture(live.Part);

        // Ordinary callers retain the existing check of just the rotation, translation and scale.
        Assert.True(stored.Matches(live.Part));
        Assert.False(stored.Matches(live.Part, allowBooleanProof: true));
        Assert.Empty(modeler.Operations);
    }

    public static TheoryData<string> AsymmetricMoves => ["translated", "rotated90", "rotated180"];

    [Theory]
    [MemberData(nameof(AsymmetricMoves))]
    public void A_moved_asymmetric_solid_differs_although_it_is_congruent(string move)
    {
        var modeler = new StandInModeler();
        var live = modeler.Live(LShape);
        using var stored = LiveStepGeometry.Capture(live.Part);
        live.Cells = move switch
        {
            "translated" => [.. LShape.Select(cell => cell with { X = cell.X + 1 })],
            "rotated90" => Rotate90(LShape),
            _ => Rotate180(LShape),
        };
        modeler.Transform = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0.001, 0, 0, 1, 0, 0, 0];

        Assert.False(stored.Matches(live.Part, allowBooleanProof: true));
        Assert.Equal("SWBODYCUT", modeler.Operations[0]);
    }

    [Fact]
    public void A_changed_solid_with_unchanged_topology_counts_differs()
    {
        var modeler = new StandInModeler { Transform = GearSelfSymmetry };
        var live = modeler.Live(Gear);
        using var stored = LiveStepGeometry.Capture(live.Part);
        live.Cells = [.. Gear.Where(cell => cell != new Cell(1, 1, 0)), new Cell(2, 1, 0)];

        Assert.False(stored.Matches(live.Part, allowBooleanProof: true));
    }

    [Fact]
    public void A_grown_solid_is_caught_by_the_reverse_difference()
    {
        var modeler = new StandInModeler { Transform = GearSelfSymmetry };
        var live = modeler.Live(LShape);
        using var stored = LiveStepGeometry.Capture(live.Part);
        live.Cells = [.. LShape, new Cell(1, 1, 0)];

        Assert.False(stored.Matches(live.Part, allowBooleanProof: true));
        Assert.Equal(["SWBODYCUT", "SWBODYCUT"], modeler.Operations);
    }

    [Fact]
    public void Changed_topology_counts_differ_before_any_Boolean()
    {
        var modeler = new StandInModeler();
        var live = modeler.Live(Gear);
        using var stored = LiveStepGeometry.Capture(live.Part);
        live.Faces = 7;

        Assert.False(stored.Matches(live.Part, allowBooleanProof: true));
        Assert.Empty(modeler.Operations);
    }

    public static TheoryData<bool, double[]?> NotCongruent => new()
    {
        { false, Identity },
        { true, null },
        { true, [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1] },
        { true, [1, 0, 0, 0, 1, 0, 0, 0, 1, double.NaN, 0, 0, 1, 0, 0, 0] },
        { true, [0.06279052641466185, 0.9980267279950822, 0, -0.9980267279950822, 0.06279052641466185, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, double.NaN] },
    };

    [Theory]
    [MemberData(nameof(NotCongruent))]
    public void Missing_or_malformed_congruence_differs_before_any_Boolean(bool coincident, double[]? transform)
    {
        var modeler = new StandInModeler { Coincident = coincident, Transform = transform };
        var live = modeler.Live(LShape);
        using var stored = LiveStepGeometry.Capture(live.Part);

        Assert.False(stored.Matches(live.Part, allowBooleanProof: true));
        Assert.Empty(modeler.Operations);
    }

    [Fact]
    public void A_renamed_solid_differs_when_the_name_is_compared()
    {
        var modeler = new StandInModeler();
        var live = modeler.Live(LShape);
        using var stored = LiveStepGeometry.Capture(live.Part, compareName: true);
        live.Name = "Renamed";

        Assert.False(stored.Matches(live.Part, allowBooleanProof: true));
        Assert.Empty(modeler.Operations);
    }

    [Fact]
    public void An_empty_result_reported_as_EmptyBody_is_accepted()
    {
        var modeler = new StandInModeler
        {
            Transform = GearSelfSymmetry, EmptyCode = (int)swBodyOperationError_e.swBodyOperationEmptyBody,
        };
        var live = modeler.Live(Gear);
        using var stored = LiveStepGeometry.Capture(live.Part);

        Assert.True(stored.Matches(live.Part, allowBooleanProof: true));
    }

    [Fact]
    public void A_disjoint_cut_means_the_solids_differ()
    {
        var modeler = new StandInModeler
        {
            Transform = GearSelfSymmetry,
            Override = (operation, _) => operation == (int)swBodyOperationType_e.SWBODYCUT
                ? new((int)swBodyOperationError_e.swBodyOperationDisjointBodies, null)
                : null,
        };
        var live = modeler.Live(LShape);
        using var stored = LiveStepGeometry.Capture(live.Part);

        Assert.False(stored.Matches(live.Part, allowBooleanProof: true));
    }

    public static TheoryData<string> Unavailable =>
        ["cut failed", "cut unknown code", "empty code with bodies", "non-solid result", "null result element", "contradiction",
            "intersection failed", "copy failed"];

    [Theory]
    [MemberData(nameof(Unavailable))]
    public void An_unrecognised_or_contradictory_native_outcome_fails_closed(string fault)
    {
        var modeler = new StandInModeler { Transform = GearSelfSymmetry };
        var live = modeler.Live(Gear);
        using var stored = LiveStepGeometry.Capture(live.Part);
        const int Cut = (int)swBodyOperationType_e.SWBODYCUT;
        const int Intersect = (int)swBodyOperationType_e.SWBODYINTERSECT;
        modeler.Override = (operation, _) => (fault, operation) switch
        {
            ("cut failed", Cut) => new((int)swBodyOperationError_e.swBodyOperationBooleanFail, null),
            ("cut unknown code", Cut) => new(123456, null),
            ("empty code with bodies", Cut) => new((int)swBodyOperationError_e.swBodyOperationEmptyBody, [modeler.Temporary([new(9, 9, 9)])]),
            ("non-solid result", Cut) => new(0, [modeler.Temporary([new(9, 9, 9)], swBodyType_e.swSheetBody)]),
            ("null result element", Cut) => new(0, [null]),
            ("contradiction", Intersect) => new(0, null),
            ("intersection failed", Intersect) => new((int)swBodyOperationError_e.swBodyOperationPartialCoincidence, null),
            _ => null,
        };
        modeler.FailCopyAfter = fault == "copy failed" ? 1 : null;

        var timing = new StageTiming();
        Assert.Throws<IOException>(() => stored.Matches(live.Part, allowBooleanProof: true, timing));
        var expectedLastStage = fault is "intersection failed" or "contradiction" ? "storedIntersectCurrent" : "storedMinusCurrent";
        Assert.Equal(expectedLastStage, timing.Snapshot()[^1].CallSite);
    }

    [Fact]
    public void The_comparison_touches_only_fresh_copies_and_reads_only_the_body_inventory()
    {
        // The part stand-in answers only GetBodies2 and the modeler refuses any Boolean whose operand is the live
        // body, the held body or a copy already used, so passing proves the document and both solids are untouched.
        var modeler = new StandInModeler { Transform = GearSelfSymmetry };
        var live = modeler.Live(Gear);
        using var stored = LiveStepGeometry.Capture(live.Part);

        Assert.True(stored.Matches(live.Part, allowBooleanProof: true));
        Assert.True(stored.Matches(live.Part, allowBooleanProof: true));
        Assert.Equal(6, modeler.Operations.Count);
        Assert.All(modeler.Solids.Where(solid => solid.Depth < 2), solid => Assert.False(solid.Used));
    }

    private static Cell[] Rotate90(IEnumerable<Cell> cells) => [.. cells.Select(cell => new Cell(-cell.Y, cell.X, cell.Z))];

    private static Cell[] Rotate180(IEnumerable<Cell> cells) => [.. cells.Select(cell => new Cell(-cell.X, -cell.Y, cell.Z))];

    private readonly record struct Cell(int X, int Y, int Z);

    private sealed record Answer(int Code, object? Results)
    {
        internal Answer(int code, object?[]? results) : this(code, (object?)results) { }
    }

    private sealed class Solid
    {
        public required Body2 Body { get; init; }
        public required HashSet<Cell> Cells { get; set; }
        public required Solid? Source { get; init; }
        public required Func<string> Name { get; init; }
        public int Faces { get; set; } = 6;
        public bool Used { get; set; }

        /// <summary>0 for the live document's body, 1 for a held capture, 2 for a copy of a capture.</summary>
        public int Depth => Source is null ? 0 : Source.Depth + 1;
    }

    /// <summary>The live part: a document whose only solid can be changed between captures.</summary>
    private sealed class LivePart
    {
        public required PartDoc Part { get; init; }
        public required Solid Solid { get; init; }

        public IEnumerable<Cell> Cells { set => Solid.Cells = [.. value]; }
        public int Faces { set => Solid.Faces = value; }
        public string Name { get; set; } = "Gear";
    }

    public interface IPartModel : PartDoc, ModelDoc2;

    private sealed class StandInModeler
    {
        private int _copies;

        public List<Solid> Solids { get; } = [];
        public List<string> Operations { get; } = [];
        public bool Coincident { get; set; } = true;
        public int CoincidenceChecks { get; private set; }
        public COMException? CoincidenceFailure { get; init; }
        public double[]? Transform { get; set; } = Identity;
        public int EmptyCode { get; set; } = (int)swBodyOperationError_e.swBodyOperationNoError;
        public Func<int, Solid, Answer?>? Override { get; set; }
        public int? FailCopyAfter { get; set; }

        public LivePart Live(IEnumerable<Cell> cells)
        {
            LivePart? live = null;
            var solid = Make([.. cells], source: null, () => live!.Name, swBodyType_e.swSolidBody);
            var part = StandIn.Create<IPartModel>(
                ("get_ConfigurationManager", _ => null),
                (nameof(PartDoc.GetBodies2), args =>
                    (int)args[0]! is (int)swBodyType_e.swSolidBody or (int)swBodyType_e.swAllBodies
                        ? new object[] { solid.Body } : Array.Empty<object>()));
            live = new() { Part = part, Solid = solid };
            return live;
        }

        public Body2 Temporary(IEnumerable<Cell> cells, swBodyType_e type = swBodyType_e.swSolidBody) =>
            Make([.. cells], source: null, () => "Result", type).Body;

        private Solid Make(HashSet<Cell> cells, Solid? source, Func<string> name, swBodyType_e type)
        {
            Solid? solid = null;
            var body = StandIn.Create<Body2>(
                (nameof(Body2.Copy), _ => Copy(solid!)),
                ("get_Name", _ => solid!.Name()),
                ("GetType", _ => (int)type),
                (nameof(Body2.GetFaceCount), _ => solid!.Faces),
                (nameof(Body2.GetEdgeCount), _ => 12),
                (nameof(Body2.GetVertexCount), _ => 8),
                (nameof(Body2.GetCoincidenceTransform2), args =>
                {
                    CoincidenceChecks++;
                    if (CoincidenceFailure is { } exception)
                        throw exception;
                    args[1] = Transform is null ? null : StandIn.Create<MathTransform>(("get_ArrayData", _ => Transform));
                    return Coincident;
                }),
                (nameof(Body2.Operations2), args =>
                {
                    var answer = Operate(solid!, (int)args[0]!, Find((Body2)args[1]!));
                    args[2] = answer.Code;
                    return answer.Results;
                }));
            solid = new() { Body = body, Cells = cells, Source = source, Name = name, Faces = source?.Faces ?? 6 };
            Solids.Add(solid);
            return solid;
        }

        private Body2? Copy(Solid source)
        {
            if (FailCopyAfter is { } limit && _copies++ >= limit)
                return null;
            return Make([.. source.Cells], source, source.Name, swBodyType_e.swSolidBody).Body;
        }

        private Solid Find(Body2 body) => Solids.Single(solid => ReferenceEquals(solid.Body, body));

        private Answer Operate(Solid target, int operation, Solid tool)
        {
            foreach (var operand in new[] { target, tool })
            {
                // Only a fresh copy of a capture may be an operand: never the live body, a held capture or a reused copy.
                Assert.True(operand.Depth == 2 && !operand.Used, "A Boolean operand was not a fresh temporary copy.");
                operand.Used = true;
            }
            Operations.Add(((swBodyOperationType_e)operation).ToString());
            if (Override?.Invoke(operation, target) is { } answer)
                return answer;
            var cells = operation switch
            {
                (int)swBodyOperationType_e.SWBODYCUT => target.Cells.Except(tool.Cells).ToHashSet(),
                (int)swBodyOperationType_e.SWBODYINTERSECT => target.Cells.Intersect(tool.Cells).ToHashSet(),
                _ => throw new InvalidOperationException("Unexpected Boolean."),
            };
            return cells.Count == 0 ? new(EmptyCode, null) : new(0, [Temporary(cells)]);
        }
    }
}
