using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class LivePartStructureTests
{
    private const string Sketch = "Tooth Space Sketch";

    // A clamped cubic with four control points: 4 + 4 knots.
    private static readonly LivePartStructure.BSplineShape Cubic = new(Identity: 3005, Start: 0, End: 1, Closed: false,
        Periodic: false, Dimension: 3, Order: 4, PeriodicData: 0, ControlPoints: 4, Knots: 8);
    private static readonly double[] Controls = [0.01, 0, 0, 0.011, 0.001, 0, 0.012, 0.0025, 0, 0.0125, 0.004, 0];
    private static readonly double[] Knots = [0, 0, 0, 0, 1, 1, 1, 1];

    private static readonly LivePartStructure.EquationDefinition Involute = new(
        "\"Base Radius\" * ( cos ( t + \"Flank Offset\" ) + t * sin ( t + \"Flank Offset\" ) )",
        "\"Base Radius\" * ( sin ( t + \"Flank Offset\" ) - t * cos ( t + \"Flank Offset\" ) )",
        "", 0, 0.62, false, 0, 0, 0, false, false);

    [Fact]
    public void The_same_native_b_spline_reads_identically_and_any_control_point_or_knot_change_is_visible()
    {
        var native = LivePartStructure.BSpline(Cubic, Controls, Knots, Sketch);
        Assert.Equal(native, LivePartStructure.BSpline(Cubic, Controls.ToArray(), Knots.ToArray(), Sketch));

        var moved = Controls.ToArray();
        moved[4] += 1e-9;
        Assert.NotEqual(native, LivePartStructure.BSpline(Cubic, moved, Knots, Sketch));
        Assert.NotEqual(native, LivePartStructure.BSpline(Cubic, Controls, (double[])[0, 0, 0, 0, 2, 2, 2, 2], Sketch));
        Assert.NotEqual(native, LivePartStructure.BSpline(Cubic with { End = 0.5 }, Controls, Knots, Sketch));
    }

    [Fact]
    public void Knots_that_cannot_define_a_parameter_domain_are_refused()
    {
        Assert.Throws<IOException>(() => LivePartStructure.BSpline(Cubic, Controls, (double[])[0, 0, 0, 0, 0, 0, 0, 0], Sketch));
        Assert.Throws<IOException>(() => LivePartStructure.BSpline(Cubic, Controls, (double[])[1, 1, 1, 1, 0, 0, 0, 0], Sketch));
        Assert.Throws<IOException>(() => LivePartStructure.BSpline(Cubic, Controls,
            (double[])[0, 0, 0, 0, 1, 1, 1, double.PositiveInfinity], Sketch));
    }

    [Fact]
    public void A_spline_row_splits_into_fields_without_the_equation_text_leaking_a_separator()
    {
        var native = LivePartStructure.BSpline(Cubic, Controls, Knots, Sketch);
        var row = LivePartStructure.EquationSpline(false, Involute with { X = "a|b;c", Y = "d" }, ["0.01|0|0", "0.0125|0.004|0"],
            0, native, Sketch);
        var fields = row.Split('|', ';');
        Assert.Equal(["spline", "False", "equation"], fields[..3]);
        Assert.StartsWith("[", fields[3], StringComparison.Ordinal);
        Assert.Equal("points", fields[12]);
        Assert.Equal(["handles", "0", "bspline", "3005", "0", "1"], fields[19..25]);
        Assert.Equal("controls", fields[^4]);
        Assert.Equal("knots", fields[^2]);
    }

    [Fact]
    public void An_incomplete_or_unsupported_native_b_spline_is_refused()
    {
        Assert.Throws<IOException>(() => LivePartStructure.BSpline(Cubic, Controls[..^3], Knots, Sketch));
        Assert.Throws<IOException>(() => LivePartStructure.BSpline(Cubic, Controls, Knots[..^1], Sketch));
        Assert.Throws<IOException>(() => LivePartStructure.BSpline(Cubic with { Knots = 7 }, Controls, Knots[..^1], Sketch));
        Assert.Throws<IOException>(() => LivePartStructure.BSpline(Cubic with { Periodic = true }, Controls, Knots, Sketch));
        Assert.Throws<IOException>(() => LivePartStructure.BSpline(Cubic with { PeriodicData = 1 }, Controls, Knots, Sketch));
        Assert.Throws<IOException>(() => LivePartStructure.BSpline(Cubic with { Dimension = 2, Knots = 8 },
            Controls[..8], Knots, Sketch));
        Assert.Throws<IOException>(() => LivePartStructure.BSpline(Cubic with { End = 0 }, Controls, Knots, Sketch));
        Assert.Throws<IOException>(() => LivePartStructure.BSpline(Cubic, Controls.Select(value => (object)value).ToArray(),
            Knots, Sketch));
        Assert.Throws<IOException>(() => LivePartStructure.BSpline(Cubic, null, Knots, Sketch));

        var invalid = Controls.ToArray();
        invalid[0] = double.NaN;
        Assert.Throws<IOException>(() => LivePartStructure.BSpline(Cubic, invalid, Knots, Sketch));
    }

    [Fact]
    public void An_equation_driven_spline_compares_its_full_definition_with_its_native_curve()
    {
        var native = LivePartStructure.BSpline(Cubic, Controls, Knots, Sketch);
        string[] ends = ["0.01|0|0", "0.0125|0.004|0"];
        var recorded = LivePartStructure.EquationSpline(false, Involute, ends, 0, native, Sketch);

        Assert.Equal(recorded, LivePartStructure.EquationSpline(false, Involute, ends, 0, native, Sketch));
        Assert.NotEqual(recorded, LivePartStructure.EquationSpline(true, Involute, ends, 0, native, Sketch));
        Assert.NotEqual(recorded, LivePartStructure.EquationSpline(false, Involute with { RangeEnd = 0.63 }, ends, 0, native, Sketch));
        Assert.NotEqual(recorded, LivePartStructure.EquationSpline(false, Involute with { LockEnd = true }, ends, 0, native, Sketch));
        Assert.NotEqual(recorded, LivePartStructure.EquationSpline(false, Involute with { XOffset = 1e-6 }, ends, 0, native, Sketch));
        Assert.NotEqual(recorded, LivePartStructure.EquationSpline(false, Involute, ends, 1, native, Sketch));
        Assert.NotEqual(recorded, LivePartStructure.EquationSpline(false, Involute, [ends[1], ends[0]], 0, native, Sketch));

        // Unchanged equation text still differs when the solved native curve does, as after a global variable edit.
        var moved = Controls.ToArray();
        moved[^2] += 1e-6;
        Assert.NotEqual(recorded, LivePartStructure.EquationSpline(false, Involute, ends, 0,
            LivePartStructure.BSpline(Cubic, moved, Knots, Sketch), Sketch));
    }

    [Fact]
    public void Equation_text_cannot_imitate_a_field_boundary()
    {
        var native = LivePartStructure.BSpline(Cubic, Controls, Knots, Sketch);
        var first = Involute with { X = "a|b", Y = "c" };
        var second = Involute with { X = "a", Y = "b|c" };
        Assert.NotEqual(LivePartStructure.EquationSpline(false, first, [], 0, native, Sketch),
            LivePartStructure.EquationSpline(false, second, [], 0, native, Sketch));
    }

    [Fact]
    public void A_spline_without_an_equation_is_refused_with_its_sketch_named()
    {
        var native = LivePartStructure.BSpline(Cubic, Controls, Knots, Sketch);
        var error = Assert.Throws<IOException>(() => LivePartStructure.EquationSpline(false,
            Involute with { X = " ", Y = null }, [], 0, native, Sketch));
        Assert.Contains(Sketch, error.Message, StringComparison.Ordinal);
        Assert.Throws<IOException>(() => LivePartStructure.EquationSpline(false, Involute, [], -1, native, Sketch));
    }

    // A failed SolidWorks call, as the runtime raises it from an HRESULT.
    private sealed class ComFailure(int hresult) : COMException("A stand-in COM failure.", hresult);

    // A SolidWorks sketch segment that is also a spline, as the interop hands one back.
    public interface ISplineSegment : SketchSegment, SketchSpline;

    private const string EquationText = "\"Base Radius\" * cos ( t )";

    private static ISplineSegment EquationCurve(Func<object?[], object?>? parameters = null, Func<object?[], object?>? curve = null,
        bool style = false, object? controls = null, string equationX = EquationText) => StandIn.Create<ISplineSegment>(
        ("get_ConstructionGeometry", _ => false),
        ("GetType", _ => (int)swSketchSegments_e.swSketchSPLINE),
        ("get_IsStyleSpline", _ => style),
        ("GetEquationParameters2", parameters ?? (args =>
        {
            (args[0], args[1], args[2]) = (equationX, Involute.Y, Involute.Z);
            (args[3], args[4], args[5], args[6]) = (Involute.RangeStart, Involute.RangeEnd, Involute.AngleRange, Involute.Rotation);
            (args[7], args[8], args[9], args[10]) = (Involute.XOffset, Involute.YOffset, Involute.LockStart, Involute.LockEnd);
            return true;
        })),
        ("GetPoints2", _ => new object[] { SketchPoint(0.01, 0, 0), SketchPoint(0.0125, 0.004, 0) }),
        ("GetSplineHandleCount", _ => 0),
        ("GetCurve", curve ?? (_ => NativeCurve(controls ?? Controls.ToArray()))));

    private static SketchPoint SketchPoint(double x, double y, double z) =>
        StandIn.Create<SketchPoint>(("get_X", _ => x), ("get_Y", _ => y), ("get_Z", _ => z));

    private static Curve NativeCurve(object controls) => NativeCurve(controls, Cubic, Knots);

    private static Curve NativeCurve(object controls, LivePartStructure.BSplineShape shape, double[] knots) => StandIn.Create<Curve>(
        ("Identity", _ => shape.Identity),
        ("GetEndParams", args =>
        {
            (args[0], args[1], args[2], args[3]) = (shape.Start, shape.End, shape.Closed, shape.Periodic);
            return true;
        }),
        ("Evaluate2", args => (double)args[0]! == shape.Start ? Controls[..3] : Controls[^3..]),
        ("GetBCurveParams5", _ => StandIn.Create<SplineParamData>(
            ("get_Dimension", _ => shape.Dimension), ("get_Order", _ => shape.Order), ("get_Periodic", _ => shape.PeriodicData),
            ("get_ControlPointsCount", _ => shape.ControlPoints), ("get_KnotPointsCount", _ => shape.Knots),
            ("GetControlPoints", args =>
            {
                args[0] = controls;
                return true;
            }),
            ("GetKnotPoints", args =>
            {
                args[0] = knots.ToArray();
                return true;
            }))));

    [Fact]
    public void Only_an_opted_in_2D_sketch_reads_an_equation_driven_spline()
    {
        var expected = LivePartStructure.EquationSpline(false, Involute with { X = EquationText },
            ["0.01|0|0", "0.0125|0.004|0"], 0, LivePartStructure.BSpline(Cubic, Controls, Knots, Sketch), Sketch);
        Assert.Equal(expected, LivePartStructure.Segment(EquationCurve(), is3D: false, Sketch, SplineRecord.Exact));

        // Without the opt-in no spline API is called (the stand-in would throw NotSupportedException): every spline is refused.
        var unscoped = StandIn.Create<ISplineSegment>(("get_ConstructionGeometry", _ => false),
            ("GetType", _ => (int)swSketchSegments_e.swSketchSPLINE));
        var refused = Assert.Throws<IOException>(() => LivePartStructure.Segment(unscoped, is3D: false, Sketch, SplineRecord.Refused));
        Assert.Equal($"Sketch '{Sketch}' includes a spline segment whose live geometry cannot be verified.", refused.Message);
        var in3D = Assert.Throws<IOException>(() => LivePartStructure.Segment(unscoped, is3D: true, Sketch, SplineRecord.Exact));
        Assert.Contains("a 3D spline segment", in3D.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_whole_part_refuses_its_equation_curve_unless_the_capture_opts_in()
    {
        var model = PartWithSketch(EquationCurve());
        var refused = Assert.Throws<IOException>(() => LivePartStructure.Capture(model, CancellationToken.None));
        Assert.Contains("spline segment", refused.Message, StringComparison.Ordinal);

        var structure = LivePartStructure.Capture(PartWithSketch(EquationCurve()), CancellationToken.None, splines: SplineRecord.Exact);
        Assert.Equal(["0|Tooth Space Sketch|ProfileFeature"], structure.Features);
        Assert.Contains(structure.Sketches, line => line.StartsWith("spline|False|equation|", StringComparison.Ordinal));
    }

    [Fact]
    public void Protected_assembly_part_content_keeps_zero_knot_support_and_refuses_a_moved_trim()
    {
        var stable = EquationCurve();
        var shifted = EquationCurve(curve: _ => NativeCurve(Controls, Cubic with { Start = 0.125 }, Knots));

        var baseline = ReadProtectedPart(stable);
        Assert.Equal(baseline, ReadProtectedPart(stable));
        var observed = ReadProtectedPart(shifted);
        Assert.NotEqual(baseline, observed);
        var difference = AgentDocuments.FirstContentDifference(baseline, observed, includeSketchName: true);
        Assert.Contains(Sketch, difference, StringComparison.Ordinal);
        Assert.Contains("native start", difference, StringComparison.Ordinal);
    }

    [Fact]
    public void Protected_assembly_part_content_canonicalizes_full_support_and_keeps_knots_and_equations_exact()
    {
        // The wheel's reported native parameter bits in all four archived rebuild runs.
        var first = BitConverter.Int64BitsToDouble(0x3FAD274E07856C96);
        var last = BitConverter.Int64BitsToDouble(0x3FED41AD8A1990EC);
        var span = BitConverter.Int64BitsToDouble(0x3FEB6F38A9A13A23);
        var knots = new[] { first, first, first, first, last, last, last, last };
        var zeroOrigin = Cubic with { End = span };
        var absolute = Cubic with { Start = first, End = last };
        var baseline = ReadProtectedPart(EquationCurve(curve: _ => NativeCurve(Controls, zeroOrigin, knots)));

        string Observe(double[] vector, string equation = EquationText) =>
            ReadProtectedPart(EquationCurve(curve: _ => NativeCurve(Controls, absolute, vector), equationX: equation));

        Assert.Equal(baseline, Observe(knots));
        var movedKnots = knots.Select(knot => knot == last ? Math.BitIncrement(knot) : knot).ToArray();
        Assert.Contains("native knots differs",
            AgentDocuments.FirstContentDifference(baseline, Observe(movedKnots), includeSketchName: true), StringComparison.Ordinal);
        Assert.Contains("equation text differs",
            AgentDocuments.FirstContentDifference(baseline, Observe(knots, EquationText + " + 1"), includeSketchName: true),
            StringComparison.Ordinal);
    }

    [Fact]
    public void Protected_assembly_part_content_uses_knot_bits_across_a_row_rounding_boundary()
    {
        const double first = 0.125;
        const double last = 0.5000000000005;
        var roundedAcross = Math.BitDecrement(last);
        var knots = new[] { first, first, first, first, last, last, last, last };
        var absolute = Cubic with { Start = first, End = last };
        var nearAbsolute = absolute with { End = roundedAcross };
        Assert.NotEqual(LivePartStructure.BSpline(absolute, Controls, knots, Sketch),
            LivePartStructure.BSpline(nearAbsolute, Controls, knots, Sketch));

        Assert.Equal(ReadProtectedPart(EquationCurve(curve: _ => NativeCurve(Controls, absolute, knots))),
            ReadProtectedPart(EquationCurve(curve: _ => NativeCurve(Controls, nearAbsolute, knots))));
    }

    [Theory]
    [InlineData("style", "not an Equation Driven Curve")]
    [InlineData("3D", "a 3D spline segment")]
    [InlineData("unreadable", "could not report the definition")]
    public void Protected_assembly_part_spline_refusals_name_the_part_and_sketch(string reason, string detail)
    {
        var segment = reason == "unreadable"
            ? EquationCurve(parameters: _ => throw new ComFailure(unchecked((int)0x80004005)))
            : EquationCurve(style: reason == "style");

        var error = Assert.Throws<IOException>(() => ReadProtectedPart(segment, is3D: reason == "3D"));

        Assert.Contains("Gear.sldprt", error.Message, StringComparison.Ordinal);
        Assert.Contains(Sketch, error.Message, StringComparison.Ordinal);
        Assert.Contains(detail, error.Message, StringComparison.Ordinal);
    }

    private static string ReadProtectedPart(SketchSegment segment, bool is3D = false) =>
        AgentDocuments.ReadAssemblyPartContent(PartWithSketch(segment, is3D), "Default", "Gear.sldprt", SplineRecord.Exact,
            CancellationToken.None);

    [Fact]
    public void A_spline_without_a_readable_equation_definition_is_refused()
    {
        Assert.Contains("not an Equation Driven Curve", Assert.Throws<IOException>(() =>
            LivePartStructure.Segment(EquationCurve(style: true), false, Sketch, SplineRecord.Exact)).Message, StringComparison.Ordinal);
        Assert.Contains("not an Equation Driven Curve", Assert.Throws<IOException>(() =>
            LivePartStructure.Segment(EquationCurve(parameters: args =>
            {
                // Typed out values, as COM returns them even when the call reports false.
                (args[0], args[1], args[2], args[3], args[4], args[5]) = (null, null, null, 0d, 0d, false);
                (args[6], args[7], args[8], args[9], args[10]) = (0d, 0d, 0d, false, false);
                return false;
            }), false, Sketch, SplineRecord.Exact)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Unexpected_late_bound_spline_data_fails_as_a_refusal_without_equation_text()
    {
        // A boxed or otherwise mistyped control point array, a failed or mistyped COM call: each is an ordinary refusal.
        IOException[] refusals =
        [
            Assert.Throws<IOException>(() => LivePartStructure.Segment(
                EquationCurve(controls: Controls.Select(value => (object)value).ToArray()), false, Sketch, SplineRecord.Exact)),
            Assert.Throws<IOException>(() => LivePartStructure.Segment(
                EquationCurve(controls: new double[2, 6]), false, Sketch, SplineRecord.Exact)),
            Assert.Throws<IOException>(() => LivePartStructure.Segment(
                EquationCurve(parameters: _ => throw new ComFailure(unchecked((int)0x80004005))), false, Sketch, SplineRecord.Exact)),
            Assert.Throws<IOException>(() => LivePartStructure.Segment(
                EquationCurve(curve: _ => throw new InvalidCastException()), false, Sketch, SplineRecord.Exact)),
            Assert.Throws<IOException>(() => LivePartStructure.Segment(
                EquationCurve(curve: _ => throw new SafeArrayTypeMismatchException()), false, Sketch, SplineRecord.Exact)),
            Assert.Throws<IOException>(() => LivePartStructure.Segment(
                EquationCurve(curve: _ => "not a curve"), false, Sketch, SplineRecord.Exact)),
        ];
        Assert.All(refusals, error =>
        {
            Assert.Contains(Sketch, error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("Base Radius", error.Message, StringComparison.Ordinal);
        });
        Assert.Contains("HRESULT 0x80004005", refusals[2].Message, StringComparison.Ordinal);
        Assert.IsAssignableFrom<COMException>(refusals[2].InnerException);
    }

    [Fact]
    public void A_lost_solidworks_is_not_mistaken_for_an_unverifiable_spline()
    {
        const int disconnected = unchecked((int)0x80010108);
        var error = Assert.ThrowsAny<COMException>(() => LivePartStructure.Segment(
            EquationCurve(parameters: _ => throw new ComFailure(disconnected)), false, Sketch, SplineRecord.Exact));
        Assert.Equal(disconnected, error.HResult);
    }

    private static ModelDoc2 PartWithFeature(object? state, bool suppressed, bool rolledBack = false)
    {
        var feature = StandIn.Create<Feature>(("get_Name", _ => "Cut1"), ("GetTypeName2", _ => "ICE"), ("IsSuppressed2", _ => state),
            ("IsSuppressed", _ => suppressed), ("IsRolledBack", _ => rolledBack), ("GetFirstSubFeature", _ => null),
            ("GetNextFeature", _ => null));
        return StandIn.Create<ModelDoc2>(("FirstFeature", _ => feature), ("FeatureByPositionReverse", _ => feature));
    }

    [Fact]
    public void A_suppressed_feature_is_recorded_only_when_the_capture_opts_in()
    {
        var live = LivePartStructure.Capture(PartWithFeature(Unsuppressed, suppressed: false), CancellationToken.None,
            recordSuppressed: true);
        var copy = LivePartStructure.Capture(PartWithFeature(OneSuppressed, suppressed: true), CancellationToken.None,
            recordSuppressed: true);

        Assert.Equal(["0|Cut1|ICE"], live.Features);
        Assert.Equal(["0|Cut1|ICE|suppressed"], copy.Features);
        Assert.False(live.SameAs(copy));
        var strict = Assert.Throws<IOException>(() =>
            LivePartStructure.Capture(PartWithFeature(OneSuppressed, suppressed: true), CancellationToken.None));
        Assert.Contains("suppressed feature 'Cut1'", strict.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_suppressed_feature_that_cannot_be_read_or_is_rolled_back_refuses()
    {
        var unreadable = Assert.Throws<IOException>(() => LivePartStructure.Capture(PartWithFeature(state: null, suppressed: true),
            CancellationToken.None, recordSuppressed: true));
        // Rolled back is refused whatever the feature says about suppression.
        var rolledBack = Assert.Throws<IOException>(() => LivePartStructure.Capture(
            PartWithFeature(Unsuppressed, suppressed: false, rolledBack: true), CancellationToken.None, recordSuppressed: true));
        var unknown = Assert.Throws<IOException>(() => LivePartStructure.Capture(StandIn.Create<ModelDoc2>(
            ("FirstFeature", _ => StandIn.Create<Feature>()), ("FeatureByPositionReverse", _ => null)), CancellationToken.None,
            recordSuppressed: true));

        Assert.Contains("cannot be read", unreadable.Message, StringComparison.Ordinal);
        Assert.Contains("rollback bar", rolledBack.Message, StringComparison.Ordinal);
        Assert.Contains("rollback state", unknown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unreadable_sketch_allows_a_weaker_backup_only_without_a_suppressed_feature()
    {
        var spline = StandIn.Create<ISplineSegment>(("get_ConstructionGeometry", _ => false),
            ("GetType", _ => (int)swSketchSegments_e.swSketchSPLINE));

        var plain = Assert.Throws<IOException>(() => LivePartStructure.Capture(PartWithSketch(spline), CancellationToken.None,
            recordSuppressed: true));
        var suppressed = Assert.Throws<IOException>(() => LivePartStructure.Capture(PartWithSketch(spline, suppressed: true),
            CancellationToken.None, recordSuppressed: true));

        Assert.True(LivePartStructure.IsUnverifiableGeometry(plain));
        Assert.False(LivePartStructure.IsUnverifiableGeometry(suppressed));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void A_sketch_met_before_a_suppressed_feature_keeps_its_waivable_rule(bool sketchFirst, bool waivable)
    {
        var block = StandIn.Create<Sketch>(("get_RelationManager", _ => null),
            ("get_ModelToSketchTransform", _ => StandIn.Create<MathTransform>(
                ("get_ArrayData", _ => new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 }))),
            ("GetSketchPoints2", _ => null), ("GetSketchSegments", _ => null),
            ("GetSketchBlockInstances", _ => new object[] { new object() }), ("GetSketchTextSegments", _ => null));
        Feature Row(string name, bool isSketch, bool suppressed, Feature? next) => StandIn.Create<Feature>(("get_Name", _ => name),
            ("GetTypeName2", _ => isSketch ? "ProfileFeature" : "ICE"), ("IsSuppressed2", _ => new[] { suppressed }),
            ("IsRolledBack", _ => false), ("GetSpecificFeature2", _ => block), ("GetFirstSubFeature", _ => null),
            ("GetNextFeature", _ => next));
        var first = sketchFirst
            ? Row("Sketch1", true, false, Row("Cut1", false, true, null))
            : Row("Cut1", false, true, Row("Sketch1", true, false, null));
        var model = StandIn.Create<ModelDoc2>(("FirstFeature", _ => first), ("FeatureByPositionReverse", _ => first));

        var refused = Assert.Throws<IOException>(() => LivePartStructure.Capture(model, CancellationToken.None,
            recordSuppressed: true));

        Assert.Equal(waivable, LivePartStructure.IsUnverifiableGeometry(refused));
    }

    [Fact]
    public void A_difference_in_suppression_is_named_and_the_checkpoint_states_the_gap()
    {
        const string live = """{"Features":[],"Structure":{"Features":["0|Cut1|ICE"],"Sketches":[]}}""";
        const string copy = """{"Features":[],"Structure":{"Features":["0|Cut1|ICE|suppressed"],"Sketches":[]}}""";

        Assert.Equal("feature tree: position 0 differs in suppression", AgentDocuments.FirstContentDifference(live, copy));
        Assert.Empty(AgentDocuments.SuppressedObservationGap(live));
        Assert.StartsWith("suppressed features: 1.", Assert.Single(AgentDocuments.SuppressedObservationGap(copy)),
            StringComparison.Ordinal);
    }

    private static readonly bool[] Unsuppressed = [false];
    private static readonly bool[] OneSuppressed = [true];

    // SPEC/12: a consumed sketch is met before its feature and again under it, and its geometry is read once when SolidWorks hands
    // out the same object. The recorded rows are the same either way.
    [Fact]
    public void A_consumed_sketch_is_read_once_and_recorded_at_both_visits()
    {
        var (shared, sharedReads) = Consumed(sameObject: true);
        var (twice, twiceReads) = Consumed(sameObject: false);

        var once = LivePartStructure.Capture(shared, CancellationToken.None);
        var again = LivePartStructure.Capture(twice, CancellationToken.None);

        Assert.True(once.SameAs(again));
        Assert.Equal(2, once.Sketches.Count(row => row == "sketch|" + Sketch));
        Assert.Equal((1, 2), (sharedReads(), twiceReads()));
    }

    private static (ModelDoc2 Model, Func<int> Reads) Consumed(bool sameObject)
    {
        var reads = 0;
        var relations = StandIn.Create<SketchRelationManager>(("GetRelations", _ => null), ("GetRelationsCount", _ => 0));
        var sketch = StandIn.Create<Sketch>(
            ("get_RelationManager", _ => relations),
            ("get_ModelToSketchTransform", _ => StandIn.Create<MathTransform>(
                ("get_ArrayData", _ => new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 }))),
            ("GetSketchPoints2", _ =>
            {
                reads++;
                return null;
            }),
            ("GetSketchSegments", _ => null), ("GetSketchBlockInstances", _ => null), ("GetSketchTextSegments", _ => null));
        Feature boss = null!;
        // The sketch's next sibling at the top level is its consumer.
        Feature SketchFeature() => StandIn.Create<Feature>(("get_Name", _ => Sketch), ("GetTypeName2", _ => "ProfileFeature"),
            ("IsSuppressed2", _ => Unsuppressed.ToArray()), ("GetSpecificFeature2", _ => sketch), ("GetFirstSubFeature", _ => null),
            ("GetNextSubFeature", _ => null), ("GetNextFeature", _ => boss));
        var consumed = SketchFeature();
        boss = StandIn.Create<Feature>(("get_Name", _ => "Boss-Extrude1"), ("GetTypeName2", _ => "Extrusion"),
            ("IsSuppressed2", _ => Unsuppressed.ToArray()), ("GetFirstSubFeature", _ => sameObject ? consumed : SketchFeature()),
            ("GetNextFeature", _ => null));
        return (StandIn.Create<ModelDoc2>(("FirstFeature", _ => consumed)), () => reads);
    }

    private static ModelDoc2 PartWithSketch(SketchSegment segment, bool is3D = false, bool suppressed = false)
    {
        var relations = StandIn.Create<SketchRelationManager>(("GetRelations", _ => null), ("GetRelationsCount", _ => 0));
        var properties = StandIn.Create<CustomPropertyManager>(("GetNames", _ => null), ("get_Count", _ => 0));
        var extension = StandIn.Create<ModelDocExtension>(("get_CustomPropertyManager", _ => properties));
        var sketch = StandIn.Create<Sketch>(
            ("get_RelationManager", _ => relations),
            ("get_ModelToSketchTransform", _ => StandIn.Create<MathTransform>(
                ("get_ArrayData", _ => new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 }))),
            ("GetSketchPoints2", _ => null), ("GetSketchSegments", _ => new object[] { segment }),
            ("GetSketchBlockInstances", _ => null), ("GetSketchTextSegments", _ => null));
        var feature = StandIn.Create<Feature>(("get_Name", _ => Sketch), ("GetTypeName2", _ => is3D ? "3DProfileFeature" : "ProfileFeature"),
            ("IsSuppressed2", _ => suppressed ? OneSuppressed : Unsuppressed.ToArray()), ("IsRolledBack", _ => false),
            ("GetSpecificFeature2", _ => sketch), ("GetFirstSubFeature", _ => null),
            ("GetNextFeature", _ => null), ("GetFirstDisplayDimension", _ => null));
        return StandIn.Create<ModelDoc2>(("FirstFeature", _ => feature), ("get_Extension", _ => extension),
            ("FeatureByPositionReverse", _ => feature));
    }
}
