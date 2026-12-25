using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>Canonical full-support ranges and the reopened copy's additional native length and sample proof.</summary>
public sealed class FullSupportOriginTests
{
    private const string Sketch = "Tooth Space Sketch";

    // One flank of the 26-tooth helical gear tooth space as SolidWorks 2026 reported it, live and in the reopened native
    // copy (2026-12-01): the same 31 knots and 26 control points, the live range [first knot, last knot] and the copy's
    // range [0, last knot - first knot]. The other flank is its mirror in y.
    private static readonly double[] HelicalKnots =
    [
        0.03125237545012703, 0.03125237545012703, 0.03125237545012703, 0.03125237545012703, 0.03125237545012703,
        0.04946845348310665, 0.07287663424111579, 0.10020176652001796, 0.12752670596277457, 0.154851391793542,
        0.18217630639308963, 0.20950126971624863, 0.2368260725007895, 0.26415086145783173, 0.29147577978866474,
        0.3188007099057511, 0.36543507514505597, 0.4200847664560433, 0.47473443971259094, 0.5293842362780338,
        0.5840338970309027, 0.6386835143554606, 0.6933331808741144, 0.7479829177794727, 0.8026325435607514,
        0.8572823074265769, 0.9119320386501176, 0.9119320386501176, 0.9119320386501176, 0.9119320386501176,
        0.9119320386501176,
    ];

    private static readonly double[] HelicalControls =
    [
        0.01890014621257053, 0.0011205268806425254, 0, 0.018920135737682232, 0.0011255316411670404, 0,
        0.01896432966063284, 0.0011370871792876786, 0, 0.01907127462117524, 0.0011664050766986057, 0,
        0.019170697932548428, 0.001198368854131161, 0, 0.019310546974254907, 0.001245006541223365, 0,
        0.01943518127911753, 0.0012920584663646888, 0, 0.01956979926093421, 0.001345119427786216, 0,
        0.01969647250275353, 0.0013993891659790192, 0, 0.019826048213808314, 0.0014574696458699453, 0,
        0.019951921840100726, 0.0015173773838028798, 0, 0.020078206511397377, 0.0015802382521184876, 0,
        0.020224226916576393, 0.001656316391189642, 0, 0.0204004151151447, 0.001753153526059145, 0,
        0.020602909865468776, 0.0018709894950563683, 0, 0.020833739717239667, 0.00201531963791167, 0,
        0.021065743378806862, 0.0021690249966412464, 0, 0.021298040422357084, 0.0023337406946316508, 0,
        0.021518538327968687, 0.0024971429617687444, 0, 0.021746781578624776, 0.0026780805399568373, 0,
        0.02195099232523618, 0.002844817994330202, 0, 0.022183462263677272, 0.003048674122738902, 0,
        0.02235797505726132, 0.0032041661420953195, 0, 0.022552501693530645, 0.0033901356637940807, 0,
        0.022638313088443017, 0.0034735527066605096, 0, 0.022682287885292873, 0.0035170048103785306, 0,
    ];

    // GetPoints2, as reported live and in the copy.
    private static readonly double[][] HelicalEnds =
        [[0.018900146212570527, 0.0011205268806425246, 0], [0.022682287885292887, 0.0035170048103785427, 0]];

    private const double First = 0.03125237545012703;
    private const double Last = 0.9119320386501176;
    private const double CopyEnd = 0.8806796631999906;

    private static readonly LivePartStructure.BSplineShape LiveShape = new(Identity: 3005, Start: First, End: Last,
        Closed: false, Periodic: false, Dimension: 3, Order: 5, PeriodicData: 0, ControlPoints: 26, Knots: 31);

    private static readonly LivePartStructure.BSplineShape CopyShape = LiveShape with { Start = 0, End = CopyEnd };

    private static readonly LivePartStructure.EquationDefinition Involute = new(
        "\"Base Radius\" * ( cos ( t + \"Flank Offset\" ) + t * sin ( t + \"Flank Offset\" ) )",
        "\"Base Radius\" * ( sin ( t + \"Flank Offset\" ) - t * cos ( t + \"Flank Offset\" ) )",
        "", 0, 0, false, 0, 0, 0, true, true);

    private static double[] Head(double[] controls) => controls[..3];

    private static double[] Tail(double[] controls) => controls[^3..];

    private static double[] Mirror(double[] values) => [.. values.Select((value, index) => index % 3 == 1 ? -value : value)];

    private static (double First, double Last)? Recognize(LivePartStructure.BSplineShape shape, double[]? controls = null,
        double[]? knots = null, IReadOnlyList<double[]?>? ends = null, double[]? atStart = null, double[]? atEnd = null)
    {
        controls ??= HelicalControls;
        var support = LivePartStructure.FullSupportOrigin(shape, controls, knots ?? HelicalKnots, ends ?? HelicalEnds,
            atStart ?? Head(controls), atEnd ?? Tail(controls));
        return support is { } range ? (range.First, range.Last) : null;
    }

    // ---- The measured reading --------------------------------------------------------------------------------------

    [Fact]
    public void The_measured_copy_range_is_exactly_the_knot_span_from_a_zero_origin()
    {
        Assert.Equal(First, HelicalKnots[0]);
        Assert.Equal(Last, HelicalKnots[^1]);
        Assert.Equal(CopyEnd, Last - First);
    }

    [Fact]
    public void A_measured_copy_reading_of_either_flank_is_rebased_to_the_live_range_and_then_reads_as_the_live_row()
    {
        foreach (var (controls, ends) in new[]
        {
            (HelicalControls, HelicalEnds),
            (Mirror(HelicalControls), HelicalEnds.Select(point => Mirror(point)).ToArray()),
        })
        {
            var range = Recognize(CopyShape, controls, ends: ends);
            Assert.Equal((First, Last), range);
            var live = LivePartStructure.BSpline(LiveShape, controls, HelicalKnots, Sketch);
            Assert.NotEqual(live, LivePartStructure.BSpline(CopyShape, controls, HelicalKnots, Sketch));
            Assert.Equal(live, LivePartStructure.BSpline(CopyShape with { Start = range!.Value.First, End = range.Value.Last },
                controls, HelicalKnots, Sketch));
            Assert.Equal((First, Last), Recognize(LiveShape, controls, ends: ends));
        }
    }

    [Fact]
    public void A_flank_is_not_recognized_with_the_other_flank_end_points()
    {
        Assert.Null(Recognize(CopyShape, ends: HelicalEnds.Select(point => Mirror(point)).ToArray()));
        Assert.Null(Recognize(CopyShape, Mirror(HelicalControls), ends: HelicalEnds));
    }

    [Fact]
    public void The_test_curve_evaluator_reproduces_the_measured_solidworks_sample()
    {
        // SolidWorks 2026 Curve.Evaluate2 at the middle of the live range (sample 16 of 33).
        var middle = Evaluate(HelicalKnots, HelicalControls, 5, First + (Last - First) * 16 / 32);
        double[] measured = [0.020936014692770503, 0.0020838987695645495, 0];
        Assert.All(Enumerable.Range(0, 3), axis => Assert.True(Math.Abs(middle[axis] - measured[axis]) < 1e-16));
    }

    // ---- Partial, shifted and reversed ranges --------------------------------------------------------------------

    [Fact]
    public void A_partial_trim_stays_raw()
    {
        Assert.Null(Recognize(CopyShape with { End = CopyEnd * 0.999 }));
        Assert.Null(Recognize(CopyShape with { End = CopyEnd - 1e-9 }));
        Assert.Null(Recognize(CopyShape with { Start = 1e-9 }));
        Assert.Null(Recognize(CopyShape with { Start = 0.1, End = 0.5 }));
        Assert.Null(Recognize(CopyShape with { End = CopyEnd / 2 }));
    }

    [Fact]
    public void A_shifted_range_of_the_same_span_stays_raw()
    {
        Assert.Null(Recognize(CopyShape with { Start = 0.01, End = 0.01 + CopyEnd }));
        Assert.Null(Recognize(CopyShape with { Start = -0.01, End = -0.01 + CopyEnd }));
        Assert.Null(Recognize(CopyShape with { Start = First / 2, End = First / 2 + CopyEnd }));
    }

    [Fact]
    public void A_reversed_range_or_reversed_end_points_stay_raw()
    {
        Assert.Null(Recognize(CopyShape with { Start = CopyEnd, End = 0 }));
        Assert.Null(Recognize(CopyShape with { Start = -CopyEnd, End = 0 }));
        Assert.Null(Recognize(CopyShape, ends: [HelicalEnds[1], HelicalEnds[0]]));
        Assert.Null(Recognize(CopyShape, atStart: Tail(HelicalControls), atEnd: Head(HelicalControls)));
    }

    [Fact]
    public void The_range_matches_the_zero_origin_support_only_at_the_declared_precision()
    {
        Assert.Equal((First, Last), Recognize(CopyShape with { End = CopyEnd + 1e-15 }));
        Assert.Null(Recognize(CopyShape with { End = CopyEnd + 2e-12 }));
        Assert.Null(Recognize(CopyShape with { Start = 2e-12 }));
        Assert.Null(Recognize(CopyShape with { Start = -2e-12 }));
    }

    // ---- Knots ---------------------------------------------------------------------------------------------------

    [Fact]
    public void A_knot_vector_without_an_exact_clamped_nonzero_support_stays_raw()
    {
        var unclampedStart = HelicalKnots.ToArray();
        unclampedStart[0] -= 1e-6;
        Assert.Null(Recognize(CopyShape, knots: unclampedStart));

        var unclampedEnd = HelicalKnots.ToArray();
        unclampedEnd[^1] += 1e-6;
        Assert.Null(Recognize(CopyShape, knots: unclampedEnd));

        var overMultiplied = HelicalKnots.ToArray();
        overMultiplied[5] = overMultiplied[0];
        Assert.Null(Recognize(CopyShape, knots: overMultiplied));

        var overMultipliedEnd = HelicalKnots.ToArray();
        overMultipliedEnd[^6] = overMultipliedEnd[^1];
        Assert.Null(Recognize(CopyShape, knots: overMultipliedEnd));

        var decreasing = HelicalKnots.ToArray();
        (decreasing[8], decreasing[9]) = (decreasing[9], decreasing[8]);
        Assert.Null(Recognize(CopyShape, knots: decreasing));

        var infinite = HelicalKnots.ToArray();
        infinite[12] = double.PositiveInfinity;
        Assert.Null(Recognize(CopyShape, knots: infinite));

        // The same first and last knots and span, but an end multiplicity below the order: not a clamped full support.
        var openStart = HelicalKnots.ToArray();
        openStart[4] = (openStart[0] + openStart[5]) / 2;
        Assert.Null(Recognize(CopyShape, knots: openStart));
        var openEnd = HelicalKnots.ToArray();
        openEnd[^5] = (openEnd[^1] + openEnd[^6]) / 2;
        Assert.Null(Recognize(CopyShape, knots: openEnd));

        // A wider support of the same multiplicity no longer has the copy's span.
        var wider = HelicalKnots.ToArray();
        for (var index = 1; index <= 5; index++)
            wider[^index] += 1e-6;
        Assert.Null(Recognize(CopyShape, knots: wider));
    }

    [Fact]
    public void A_support_that_already_starts_at_zero_is_not_rebased()
    {
        double[] knots = [.. HelicalKnots.Select(knot => knot - First)];
        Assert.Equal(0, knots[0]);
        Assert.Null(Recognize(CopyShape with { End = knots[^1] }, knots: knots));
    }

    [Fact]
    public void An_interior_knot_or_control_change_is_recognized_but_still_differs_from_the_live_row()
    {
        var live = LivePartStructure.BSpline(LiveShape, HelicalControls, HelicalKnots, Sketch);

        var knots = HelicalKnots.ToArray();
        knots[12] += 1e-9;
        Assert.Equal((First, Last), Recognize(CopyShape, knots: knots));
        Assert.NotEqual(live, LivePartStructure.BSpline(LiveShape, HelicalControls, knots, Sketch));

        var controls = HelicalControls.ToArray();
        controls[30] += 1e-9;
        Assert.Equal((First, Last), Recognize(CopyShape, controls));
        Assert.NotEqual(live, LivePartStructure.BSpline(LiveShape, controls, HelicalKnots, Sketch));
    }

    // ---- End point membership --------------------------------------------------------------------------------------

    [Fact]
    public void Both_sketch_end_points_must_lie_on_the_end_control_points()
    {
        Assert.Null(Recognize(CopyShape, ends: []));
        Assert.Null(Recognize(CopyShape, ends: [HelicalEnds[0]]));
        Assert.Null(Recognize(CopyShape, ends: [HelicalEnds[0], HelicalEnds[1], HelicalEnds[1]]));
        Assert.Null(Recognize(CopyShape, ends: [HelicalEnds[0], null]));
        Assert.Null(Recognize(CopyShape, ends: [HelicalEnds[0], HelicalEnds[1][..2]]));
        Assert.Null(Recognize(CopyShape, ends: [HelicalEnds[0], [HelicalEnds[1][0], HelicalEnds[1][1], 2e-12]]));
        Assert.Null(Recognize(CopyShape, ends: [[HelicalEnds[0][0] + 2e-12, HelicalEnds[0][1], 0], HelicalEnds[1]]));
        Assert.Null(Recognize(CopyShape, ends: [[double.NaN, HelicalEnds[0][1], 0], HelicalEnds[1]]));
        // A sketch whose plane does not coincide with model space reports its end points elsewhere.
        Assert.Null(Recognize(CopyShape, ends: [[HelicalEnds[0][1], -HelicalEnds[0][0], 0], [HelicalEnds[1][1], -HelicalEnds[1][0], 0]]));
    }

    [Fact]
    public void The_curve_evaluated_at_both_ends_of_its_own_range_must_be_the_end_control_points()
    {
        // The reported range covers a different piece of the curve even though it has the knot span.
        var inside = Evaluate(HelicalKnots, HelicalControls, 5, First + 1e-3);
        Assert.Null(Recognize(CopyShape, atStart: inside));
        Assert.Null(Recognize(CopyShape, atEnd: Evaluate(HelicalKnots, HelicalControls, 5, Last - 1e-3)));
        Assert.Null(Recognize(CopyShape, atStart: [Head(HelicalControls)[0] + 2e-12, Head(HelicalControls)[1], 0]));
        Assert.Null(LivePartStructure.FullSupportOrigin(CopyShape, HelicalControls, HelicalKnots, HelicalEnds, null,
            Tail(HelicalControls)));
        Assert.Null(LivePartStructure.FullSupportOrigin(CopyShape, HelicalControls, HelicalKnots, HelicalEnds,
            Head(HelicalControls), null));
        Assert.Null(Recognize(CopyShape, atEnd: [Tail(HelicalControls)[0], Tail(HelicalControls)[1]]));
    }

    // ---- Native descriptor applicability ---------------------------------------------------------------------------

    [Fact]
    public void Only_an_open_non_periodic_non_rational_complete_descriptor_is_recognized()
    {
        Assert.Null(Recognize(CopyShape with { Closed = true }));
        Assert.Null(Recognize(CopyShape with { Periodic = true }));
        Assert.Null(Recognize(CopyShape with { PeriodicData = 1 }));
        Assert.Null(Recognize(CopyShape with { Dimension = 4 }));
        Assert.Null(Recognize(CopyShape with { Order = 1 }));
        Assert.Null(Recognize(CopyShape with { Knots = 30 }));
        Assert.Null(Recognize(CopyShape with { ControlPoints = 25 }));
        Assert.Null(Recognize(CopyShape with { Start = double.NaN }));
        Assert.Null(Recognize(CopyShape with { End = double.PositiveInfinity }));
        Assert.Null(Recognize(CopyShape, HelicalControls[..^3]));
        Assert.Null(LivePartStructure.FullSupportOrigin(CopyShape, null, HelicalKnots, HelicalEnds, Head(HelicalControls),
            Tail(HelicalControls)));
        Assert.Null(LivePartStructure.FullSupportOrigin(CopyShape, HelicalControls.Select(value => (object)value).ToArray(),
            HelicalKnots, HelicalEnds, Head(HelicalControls), Tail(HelicalControls)));
        Assert.Null(LivePartStructure.FullSupportOrigin(CopyShape, HelicalControls, new object(), HelicalEnds,
            Head(HelicalControls), Tail(HelicalControls)));
        var invalid = HelicalControls.ToArray();
        invalid[40] = double.NaN;
        Assert.Null(Recognize(CopyShape, invalid));
    }

    // ---- Whole-part reads ------------------------------------------------------------------------------------------

    /// <summary>A copy that reports its range from a zero origin and evaluates its own parameter from that origin, as the
    /// reopened native copy does.</summary>
    private static Curve CopyCurve(double[]? controls = null, LivePartStructure.BSplineShape? shape = null,
        Func<double, double[]>? evaluate = null, double? length = null)
    {
        controls ??= HelicalControls;
        var reported = shape ?? CopyShape;
        return NativeCurve(controls, reported, evaluate ?? (parameter => Evaluate(HelicalKnots, controls, 5, parameter + First)),
            length);
    }

    private static Curve LiveCurve(double[]? controls = null) =>
        NativeCurve(controls ?? HelicalControls, LiveShape, parameter => Evaluate(HelicalKnots, controls ?? HelicalControls, 5, parameter));

    private static LivePartStructure Read(Curve curve, LivePartStructure.NativeCurveEvidence? evidence = null,
        double[][]? ends = null) =>
        LivePartStructure.Capture(PartWithSketch(EquationCurve(curve, ends ?? HelicalEnds)), CancellationToken.None,
            compareRelations: true, splines: SplineRecord.Exact, evidence: evidence);

    [Fact]
    public void A_whole_copy_read_with_evidence_matches_the_live_part_exactly_with_equal_traces()
    {
        Assert.True(Read(LiveCurve()).SameAs(Read(CopyCurve())));

        var live = new LivePartStructure.NativeCurveEvidence(copy: false);
        var copy = new LivePartStructure.NativeCurveEvidence(copy: true);
        var liveRead = Read(LiveCurve(), live);
        Assert.True(liveRead.SameAs(Read(LiveCurve())));
        Assert.True(liveRead.SameAs(Read(CopyCurve(), copy)));
        Assert.False(liveRead.SameAs(copy.RawStructure!));
        Assert.Equal(0, live.Rebased);
        // The spline row and the relation that embeds it read the same curve: one rebased curve.
        Assert.Equal(1, copy.Rebased);
        Assert.Null(LivePartStructure.NativeCurveEvidence.Difference(live, copy));
    }

    [Fact]
    public void A_copy_first_read_captures_raw_rows_and_counts_rebasing_without_collecting_the_trace()
    {
        var copy = new LivePartStructure.NativeCurveEvidence(copy: true, collectTrace: false);
        var evaluations = new List<double>();
        var observed = Read(CopyCurve(evaluate: parameter =>
        {
            evaluations.Add(parameter);
            return Evaluate(HelicalKnots, HelicalControls, 5, parameter + First);
        }, length: 0), copy);

        // The segment and its relation each evaluate the two reported endpoints.
        Assert.Equal([0, CopyEnd, 0, CopyEnd], evaluations);
        Assert.True(observed.SameAs(Read(LiveCurve())));
        Assert.False(observed.SameAs(copy.RawStructure!));
        Assert.Equal(1, copy.Rebased);
    }

    [Fact]
    public void The_live_zero_origin_reading_is_canonical_but_only_the_copy_can_count_rebasing()
    {
        var live = new LivePartStructure.NativeCurveEvidence(copy: false);
        var structure = Read(CopyCurve(), live);
        Assert.Equal(0, live.Rebased);
        Assert.True(structure.SameAs(Read(LiveCurve())));
    }

    [Fact]
    public void A_copy_with_a_shifted_range_or_moved_control_does_not_match()
    {
        var live = Read(LiveCurve(), new(copy: false));

        var shifted = new LivePartStructure.NativeCurveEvidence(copy: true);
        Assert.False(live.SameAs(Read(CopyCurve(shape: CopyShape with { Start = 0.01, End = 0.01 + CopyEnd },
            evaluate: parameter => Evaluate(HelicalKnots, HelicalControls, 5, parameter - 0.01 + First)), shifted)));
        Assert.Equal(0, shifted.Rebased);

        var controls = HelicalControls.ToArray();
        controls[30] += 1e-9;
        var moved = new LivePartStructure.NativeCurveEvidence(copy: true);
        Assert.False(live.SameAs(Read(CopyCurve(controls), moved)));
        Assert.Equal(1, moved.Rebased);
    }

    [Fact]
    public void A_copy_that_traces_another_curve_is_named_by_its_first_trace_difference()
    {
        var live = new LivePartStructure.NativeCurveEvidence(copy: false);
        var liveRead = Read(LiveCurve(), live);

        // The same descriptor, but the curve SolidWorks evaluates bulges in the middle.
        var bulged = new LivePartStructure.NativeCurveEvidence(copy: true);
        Assert.True(liveRead.SameAs(Read(CopyCurve(evaluate: parameter =>
        {
            var point = Evaluate(HelicalKnots, HelicalControls, 5, parameter + First);
            return Math.Abs(parameter - CopyEnd / 2) < 1e-9 ? [point[0] + 1e-6, point[1], point[2]] : point;
        }), bulged)));
        Assert.Equal("native sample 16 differs by 1E-06",
            LivePartStructure.NativeCurveEvidence.Difference(live, bulged));

        var longer = new LivePartStructure.NativeCurveEvidence(copy: true);
        Assert.True(liveRead.SameAs(Read(CopyCurve(length: MeasuredLength + 1e-9), longer)));
        Assert.Equal("native length differs by 1E-09",
            LivePartStructure.NativeCurveEvidence.Difference(live, longer));
    }

    [Fact]
    public void A_curve_that_traces_differently_when_read_again_is_never_identical()
    {
        var reads = 0;
        var live = new LivePartStructure.NativeCurveEvidence(copy: false);
        Read(LiveCurve(), live);
        // The relation row reads the curve a second time; that reading reports another length.
        var drifting = new LivePartStructure.NativeCurveEvidence(copy: true);
        Read(NativeCurve(HelicalControls, CopyShape, parameter => Evaluate(HelicalKnots, HelicalControls, 5, parameter + First),
            lengthOf: () => MeasuredLength + (reads++ == 0 ? 0 : 1e-9)), drifting);
        Assert.Equal(2, reads);
        Assert.Equal("a curve traced differently when it was read again",
            LivePartStructure.NativeCurveEvidence.Difference(live, drifting));
    }

    [Fact]
    public void A_curve_read_on_one_side_only_is_named()
    {
        var live = new LivePartStructure.NativeCurveEvidence(copy: false);
        Read(LiveCurve(), live);
        var unrecognized = new LivePartStructure.NativeCurveEvidence(copy: true);
        Read(CopyCurve(shape: CopyShape with { End = CopyEnd / 2 },
            evaluate: parameter => Evaluate(HelicalKnots, HelicalControls, 5, parameter + First)), unrecognized);
        Assert.Equal("a curve read only in the live part",
            LivePartStructure.NativeCurveEvidence.Difference(live, unrecognized));
        Assert.Equal("a curve read only in the copy",
            LivePartStructure.NativeCurveEvidence.Difference(new(copy: false), unrecognized));
    }

    [Fact]
    public void Evidence_is_read_only_with_exact_equation_curves()
    {
        Assert.Throws<InvalidOperationException>(() => LivePartStructure.Capture(null!, CancellationToken.None,
            compareRelations: true, evidence: new(copy: true)));
    }

    [Fact]
    public void An_unreadable_trace_is_a_refusal_naming_only_the_sketch()
    {
        var error = Assert.Throws<IOException>(() => Read(CopyCurve(evaluate: _ => [double.NaN, 0, 0]), new(copy: true)));
        Assert.Contains(Sketch, error.Message, StringComparison.Ordinal);
        Assert.Contains("could not be evaluated", error.Message, StringComparison.Ordinal);
        Assert.Contains("native length", Assert.Throws<IOException>(() =>
            Read(CopyCurve(length: 0), new(copy: true))).Message, StringComparison.Ordinal);
        // Exact reads still evaluate the ends when no full trace was requested.
        Assert.Contains("could not be evaluated", Assert.Throws<IOException>(() =>
            Read(CopyCurve(evaluate: _ => [double.NaN, 0, 0]))).Message, StringComparison.Ordinal);
    }

    // ---- The comparison verdict ------------------------------------------------------------------------------------

    private sealed record ObservedContent(string Canonical, string Raw, LivePartStructure.NativeCurveEvidence Evidence);

    private static ObservedContent Observe(Curve curve, bool copy)
    {
        var evidence = new LivePartStructure.NativeCurveEvidence(copy);
        var canonical = Content(Read(curve, evidence));
        return new(canonical, Content(evidence.RawStructure!), evidence);
    }

    private static string Content(LivePartStructure structure) =>
        System.Text.Json.JsonSerializer.Serialize(new { Features = Array.Empty<string>(), Structure = structure });

    private static (string? Mismatch, int Rebased) Verdict(ObservedContent live, ObservedContent copy,
        string? baseline = null, string? firstRawLive = null, string? firstRawCopy = null) =>
        AgentDocuments.FullSupportVerdict(baseline ?? live.Canonical, live.Canonical, live.Evidence,
            firstRawLive ?? live.Raw, live.Raw, firstRawCopy ?? copy.Raw, copy.Raw, copy.Canonical, copy.Evidence);

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void Opposite_raw_range_origins_require_matching_traces_and_count_only_a_rebased_copy(bool zeroOriginCopy,
        int rebased)
    {
        var live = zeroOriginCopy ? LiveCurve() : CopyCurve();
        Curve MakeCopy(double length) => zeroOriginCopy ? CopyCurve(length: length) :
            NativeCurve(HelicalControls, LiveShape, parameter => Evaluate(HelicalKnots, HelicalControls, 5, parameter), length);

        var model = PartWithSketch(EquationCurve(live, HelicalEnds));
        var expected = new AgentDocumentState("owned", "", "Gear.sldprt", "Default", true, 1,
            (int)swDocumentTypes_e.swDocPART, true);
        var baseline = AgentDocuments.ReadCheckpointContent(model, "Default", CancellationToken.None, ownedArtifact: true);

        AgentDocuments.CopyComparison Compare(Curve curve) => AgentDocuments.CompareCheckpointCopy(model,
            PartWithSketch(EquationCurve(curve, HelicalEnds)), expected, 0, null, baseline, ownedArtifact: true,
            CancellationToken.None);

        var equal = Compare(MakeCopy(MeasuredLength));
        Assert.Empty(equal.Mismatches);
        Assert.Equal(rebased, equal.Rebased);

        var longer = Compare(MakeCopy(MeasuredLength + 1e-9));
        Assert.Equal(0, longer.Rebased);
        Assert.Contains("native curve trace: native length differs by 1E-09", Assert.Single(longer.Mismatches),
            StringComparison.Ordinal);
    }

    [Fact]
    public void A_tilted_sketch_preserves_raw_live_ranges_and_the_old_checked_copy_rule()
    {
        var controls = HelicalControls.ToArray();
        controls[1] = 0;
        controls[^2] = 0;
        // Both endpoints lie on the rotation axis. Their coordinates agree across the two frames even for a tilted plane.
        double[][] ends = [Head(controls), Tail(controls)];
        var absolute = NativeCurve(controls, LiveShape, parameter => Evaluate(HelicalKnots, controls, 5, parameter));
        var zeroOrigin = CopyCurve(controls);
        var live = PartWithSketch(EquationCurve(absolute, ends), tilted: true);
        var copy = PartWithSketch(EquationCurve(zeroOrigin, ends), tilted: true);
        var expected = new AgentDocumentState("owned", "", "Gear.sldprt", "Default", true, 1,
            (int)swDocumentTypes_e.swDocPART, true);

        string ContentOf(ModelDoc2 model) =>
            AgentDocuments.ReadCheckpointContent(model, "Default", CancellationToken.None, ownedArtifact: true);

        Assert.NotEqual(ContentOf(live), ContentOf(copy));
        Assert.Equal(ContentOf(PartWithSketch(EquationCurve(absolute, ends))),
            ContentOf(PartWithSketch(EquationCurve(zeroOrigin, ends))));

        var rebased = AgentDocuments.CompareCheckpointCopy(live, copy, expected, 0, null, ContentOf(live),
            ownedArtifact: true, CancellationToken.None);
        Assert.Empty(rebased.Mismatches);
        Assert.Equal(1, rebased.Rebased);

        var longer = PartWithSketch(EquationCurve(CopyCurve(controls, length: MeasuredLength + 1e-9), ends), tilted: true);
        var refused = AgentDocuments.CompareCheckpointCopy(live, longer, expected, 0, null, ContentOf(live),
            ownedArtifact: true, CancellationToken.None);
        Assert.Contains("native length differs", Assert.Single(refused.Mismatches), StringComparison.Ordinal);
        Assert.Equal(0, refused.Rebased);

        // Matching raw reads still match without applying the tilted-copy candidate or reading the full trace.
        var sameRaw = PartWithSketch(EquationCurve(CopyCurve(controls, length: 0), ends), tilted: true);
        var exact = AgentDocuments.CompareCheckpointCopy(copy, sameRaw, expected, 0, null, ContentOf(copy),
            ownedArtifact: true, CancellationToken.None);
        Assert.Empty(exact.Mismatches);
        Assert.Equal(0, exact.Rebased);
    }

    [Theory]
    [InlineData("readLiveCopyBaselineContent")]
    [InlineData("fullSupportIdentity.readLiveContent")]
    public void A_live_reread_mismatch_identifies_the_live_part(string changeAt)
    {
        var liveSketch = Sketch;
        var live = PartWithSketch(EquationCurve(LiveCurve(), HelicalEnds), sketchName: () => liveSketch);
        var copy = PartWithSketch(EquationCurve(CopyCurve(), HelicalEnds));
        var expected = new AgentDocumentState("owned", "", "Gear.sldprt", "Default", true, 1,
            (int)swDocumentTypes_e.swDocPART, true);
        var baseline = AgentDocuments.ReadCheckpointContent(live, "Default", CancellationToken.None, ownedArtifact: true);
        var timing = new StageTiming(started: (_, stage) =>
        {
            if (stage == changeAt)
                liveSketch = "Changed live sketch";
        });

        var error = Assert.Throws<AgentDocuments.CheckpointLiveMismatch>(() => AgentDocuments.CompareCheckpointCopy(live, copy, expected, 0,
            null, baseline, ownedArtifact: true, CancellationToken.None, timing));

        Assert.StartsWith("The live document 'Gear.sldprt'", error.Message, StringComparison.Ordinal);
        Assert.Contains("sketch", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("reopened", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_checkpoint_copy_must_match_on_its_first_canonical_read()
    {
        var evaluations = 0;
        var traceRead = false;
        var copyCurve = NativeCurve(HelicalControls, CopyShape, parameter =>
        {
            // The segment classifies immediately, but the first relation read sees the wrong endpoint.
            return ++evaluations == 3 ? [0, 0, 0] : Evaluate(HelicalKnots, HelicalControls, 5, parameter + First);
        }, lengthOf: () =>
        {
            traceRead = true;
            return MeasuredLength;
        });
        var live = PartWithSketch(EquationCurve(LiveCurve(), HelicalEnds));
        var copy = PartWithSketch(EquationCurve(copyCurve, HelicalEnds));
        var expected = new AgentDocumentState("owned", "", "Gear.sldprt", "Default", true, 1,
            (int)swDocumentTypes_e.swDocPART, true);
        var baseline = AgentDocuments.ReadCheckpointContent(live, "Default", CancellationToken.None, ownedArtifact: true);

        var verdict = AgentDocuments.CompareCheckpointCopy(live, copy, expected, 0, null, baseline, ownedArtifact: true,
            CancellationToken.None);

        Assert.Equal(0, verdict.Rebased);
        Assert.StartsWith("content mismatch:", Assert.Single(verdict.Mismatches), StringComparison.Ordinal);
        Assert.False(traceRead);
    }

    [Fact]
    public void The_verdict_refuses_either_side_changing_between_raw_and_trace_captures()
    {
        var live = Observe(LiveCurve(), copy: false);
        var copy = Observe(CopyCurve(), copy: true);
        Assert.NotEqual(live.Raw, copy.Raw);
        Assert.Equal(("the live part reported different native ranges when read again", 0),
            Verdict(live, copy, firstRawLive: copy.Raw));
        Assert.Equal(("the reopened copy read differently when read again", 0),
            Verdict(live, copy, firstRawCopy: live.Raw));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void The_verdict_refuses_subprecision_and_signed_zero_native_coefficients(bool changeKnot, bool signedZero)
    {
        if (changeKnot && signedZero)
        {
            // The full-support fixture has no zero knot. Use two valid knot vectors to isolate the signed-zero change.
            double[] knots = [0, 0, 0, 0, 0, .. HelicalKnots[5..]];
            var before = LivePartStructure.BSpline(LiveShape, HelicalControls, knots, Sketch);
            knots[0] = -0.0;
            Assert.NotEqual(before, LivePartStructure.BSpline(LiveShape, HelicalControls, knots, Sketch));
            return;
        }

        var controls = HelicalControls.ToArray();
        var knotsWithChange = HelicalKnots.ToArray();
        if (changeKnot)
            knotsWithChange[5] = Math.BitIncrement(knotsWithChange[5]);
        else if (signedZero)
            controls[32] = -0.0;
        else
            controls[30] = Math.BitIncrement(controls[30]);

        // The returned native trace is unchanged, so only the exact coefficient or knot comparison can refuse.
        var copyCurve = NativeCurve(controls, CopyShape, parameter => Evaluate(HelicalKnots, HelicalControls, 5,
            parameter + First), knots: knotsWithChange);
        var live = Observe(LiveCurve(), copy: false);
        var copy = Observe(copyCurve, copy: true);
        Assert.Equal(1, copy.Evidence.Rebased);
        var verdict = Verdict(live, copy);
        Assert.Equal(0, verdict.Rebased);
        Assert.EndsWith(changeKnot ? "native knots differs" : "native control points differs", verdict.Mismatch,
            StringComparison.Ordinal);
    }

    [Fact]
    public void The_verdict_names_the_first_failed_condition()
    {
        var live = Observe(LiveCurve(), copy: false);
        var copy = Observe(CopyCurve(), copy: true);
        var reread = Verdict(live, copy, baseline: Content(Read(LiveCurve(Mirror(HelicalControls)),
            ends: [.. HelicalEnds.Select(point => Mirror(point))])));
        Assert.Equal(0, reread.Rebased);
        Assert.StartsWith("the live part read differently when read again: sketch geometry and relations", reread.Mismatch,
            StringComparison.Ordinal);

        var shifted = Observe(CopyCurve(shape: CopyShape with { Start = 0.01, End = 0.01 + CopyEnd },
            evaluate: parameter => Evaluate(HelicalKnots, HelicalControls, 5, parameter - 0.01 + First)), copy: true);
        var shiftedVerdict = Verdict(live, shifted);
        Assert.Equal(0, shiftedVerdict.Rebased);
        Assert.Contains("(spline): native start parameter differs", shiftedVerdict.Mismatch, StringComparison.Ordinal);

        var controls = HelicalControls.ToArray();
        controls[30] += 1e-9;
        var moved = Observe(CopyCurve(controls), copy: true);
        var verdict = Verdict(live, moved);
        Assert.Equal(0, verdict.Rebased);
        Assert.StartsWith("with the native ranges at their canonical full clamped knot support: sketch geometry and relations: " +
            "sketch row", verdict.Mismatch, StringComparison.Ordinal);
        Assert.EndsWith("(spline): native control points differs", verdict.Mismatch, StringComparison.Ordinal);
    }

    [Fact]
    public void A_rebased_copy_is_reported_as_an_observation_and_none_adds_nothing()
    {
        Assert.Empty(AgentDocuments.FullSupportObservation(0));
        var line = Assert.Single(AgentDocuments.FullSupportObservation(2));
        Assert.StartsWith("the copy reported the native parameter range of 2 Equation Driven Curve(s) as [0, last knot - " +
            "first knot]", line, StringComparison.Ordinal);
        Assert.Contains("33 evaluated points", line, StringComparison.Ordinal);
    }

    // ---- Stand-ins -------------------------------------------------------------------------------------------------

    private const double MeasuredLength = 0.004524909271868712;

    private static Curve NativeCurve(double[] controls, LivePartStructure.BSplineShape shape, Func<double, double[]> evaluate,
        double? length = null, Func<double>? lengthOf = null, double[]? knots = null) => StandIn.Create<Curve>(
        ("Identity", _ => shape.Identity),
        ("GetEndParams", args =>
        {
            (args[0], args[1], args[2], args[3]) = (shape.Start, shape.End, shape.Closed, shape.Periodic);
            return true;
        }),
        ("GetLength3", _ => lengthOf?.Invoke() ?? length ?? MeasuredLength),
        ("Evaluate2", args => evaluate((double)args[0]!)),
        ("GetBCurveParams5", _ => StandIn.Create<SplineParamData>(
            ("get_Dimension", _ => shape.Dimension), ("get_Order", _ => shape.Order), ("get_Periodic", _ => shape.PeriodicData),
            ("get_ControlPointsCount", _ => shape.ControlPoints), ("get_KnotPointsCount", _ => shape.Knots),
            ("GetControlPoints", args =>
            {
                args[0] = controls.ToArray();
                return true;
            }),
            ("GetKnotPoints", args =>
            {
                args[0] = (knots ?? HelicalKnots).ToArray();
                return true;
            }))));

    /// <summary>The point of a clamped non-rational B-spline at a parameter, by de Boor's algorithm.</summary>
    private static double[] Evaluate(double[] knots, double[] controls, int order, double parameter)
    {
        var degree = order - 1;
        var count = controls.Length / 3;
        var span = degree;
        if (parameter >= knots[count])
            span = count - 1;
        else
        {
            while (!(knots[span] <= parameter && parameter < knots[span + 1]))
                span++;
        }
        var points = Enumerable.Range(span - degree, order).Select(index => controls.AsSpan(index * 3, 3).ToArray()).ToArray();
        for (var level = 1; level <= degree; level++)
        {
            for (var index = degree; index >= level; index--)
            {
                var knot = span - degree + index;
                var alpha = (parameter - knots[knot]) / (knots[knot + order - level] - knots[knot]);
                for (var axis = 0; axis < 3; axis++)
                    points[index][axis] = (1 - alpha) * points[index - 1][axis] + alpha * points[index][axis];
            }
        }
        return points[degree];
    }

    private static LivePartStructureTests.ISplineSegment EquationCurve(Curve curve, double[][] ends) =>
        StandIn.Create<LivePartStructureTests.ISplineSegment>(
            ("get_ConstructionGeometry", _ => false),
            ("GetType", _ => (int)swSketchSegments_e.swSketchSPLINE),
            ("get_IsStyleSpline", _ => false),
            ("GetEquationParameters2", args =>
            {
                (args[0], args[1], args[2]) = (Involute.X, Involute.Y, Involute.Z);
                (args[3], args[4], args[5], args[6]) = (Involute.RangeStart, Involute.RangeEnd, Involute.AngleRange,
                    Involute.Rotation);
                (args[7], args[8], args[9], args[10]) = (Involute.XOffset, Involute.YOffset, Involute.LockStart,
                    Involute.LockEnd);
                return true;
            }),
            ("GetPoints2", _ => ends.Select(point => (object)SketchPoint(point)).ToArray()),
            ("GetSplineHandleCount", _ => 0),
            ("GetID", _ => SegmentId.ToArray()),
            ("GetCurve", _ => curve));

    private static readonly int[] SegmentId = [7, 9];

    private static SketchPoint SketchPoint(double[] point) =>
        StandIn.Create<SketchPoint>(("get_X", _ => point[0]), ("get_Y", _ => point[1]), ("get_Z", _ => point[2]));

    private static readonly bool[] Unsuppressed = [false];

    public interface IPartModel : ModelDoc2, PartDoc;

    private static ModelDoc2 PartWithSketch(SketchSegment segment, bool tilted = false, Func<string>? sketchName = null)
    {
        // A tangent relation on the curve, so the relation row reads the same curve again.
        var relation = StandIn.Create<SketchRelation>(("GetRelationType", _ => (int)swConstraintType_e.swConstraintType_TANGENT),
            ("GetEntities", _ => new object[] { segment }), ("GetEntitiesCount", _ => 1), ("get_Suppressed", _ => false));
        var manager = StandIn.Create<SketchRelationManager>(("GetRelations", _ => new object[] { relation }),
            ("GetRelationsCount", _ => 1));
        var sketch = StandIn.Create<Sketch>(
            ("get_ModelToSketchTransform", _ => StandIn.Create<MathTransform>(
                ("get_ArrayData", _ => tilted
                    ? new double[] { 1, 0, 0, 0, 0, 1, 0, -1, 0, 0, 0, 0, 1, 0, 0, 0 }
                    : new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 }))),
            ("GetSketchPoints2", _ => null), ("GetSketchSegments", _ => new object[] { segment }),
            ("GetSketchBlockInstances", _ => null), ("GetSketchTextSegments", _ => null),
            ("get_RelationManager", _ => manager));
        var feature = StandIn.Create<Feature>(("get_Name", _ => sketchName?.Invoke() ?? Sketch), ("GetTypeName2", _ => "ProfileFeature"),
            ("IsSuppressed2", _ => Unsuppressed.ToArray()), ("GetSpecificFeature2", _ => sketch), ("GetFirstSubFeature", _ => null),
            ("GetNextFeature", _ => null), ("GetFirstDisplayDimension", _ => null));
        var last = StandIn.Create<Feature>(("IsRolledBack", _ => false));
        var configuration = StandIn.Create<Configuration>(("get_Name", _ => "Default"));
        var configurationManager = StandIn.Create<ConfigurationManager>(("get_ActiveConfiguration", _ => configuration));
        var properties = StandIn.Create<CustomPropertyManager>(("GetNames", _ => null), ("get_Count", _ => 0));
        var extension = StandIn.Create<ModelDocExtension>(("get_CustomPropertyManager", _ => properties));
        return StandIn.Create<IPartModel>(("FirstFeature", _ => feature), ("FeatureByPositionReverse", _ => last), ("GetBodies2", _ => null),
            ("get_ConfigurationManager", _ => configurationManager), ("get_Extension", _ => extension));
    }
}
