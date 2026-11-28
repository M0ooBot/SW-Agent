using System.Diagnostics;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Smoke;

/// <summary>The heavy part: its path and what one rebuild of it took.</summary>
/// <param name="Path">The saved part, left open (visibly) in Smoke's SolidWorks.</param>
/// <param name="PerSide">Pattern instances per side.</param>
/// <param name="RebuildSeconds">How long Smoke's own <c>ForceRebuild3</c> of it took.</param>
/// <param name="Tried">Every size tried, with its rebuild time.</param>
internal sealed record HeavyPart(string Path, int PerSide, double RebuildSeconds, IReadOnlyList<(int PerSide, double Seconds)> Tried);

/// <summary>
/// Smoke's heavy fixture (SPEC/02 §7.3 <c>busyCall</c>: "sized so the rebuild takes well over the job's deadline"),
/// spike 1's heavy part: a 1 m square plate with a square linear pattern of small bosses, made bigger until one
/// <c>ForceRebuild3</c> takes at least <see cref="TargetSeconds"/>. Spike 1 measured 3.1 s for 79 x 79 (6,241
/// instances) on this machine. Built through the API in Smoke's own SolidWorks, on its STA thread, and left open.
/// </summary>
internal static class SmokeHeavyPart
{
    /// <summary>A rebuild at least this long leaves seconds of "unresponsive" after a kill at a 2 s deadline.</summary>
    public const double TargetSeconds = 12;

    private const double Mm = 0.001;
    private const int FirstPerSide = 110;
    private const int MaxPerSide = 160; // 160 x 3 mm stays on the 500 mm half of the plate
    private const int Attempts = 3;

    /// <summary>Builds and sizes the heavy part in <paramref name="folder"/>; the chosen size stays open.</summary>
    /// <param name="sw">Smoke's own SolidWorks.</param>
    /// <param name="folder">The run's fixture folder.</param>
    /// <param name="say">Progress lines.</param>
    /// <returns>The part.</returns>
    public static async Task<HeavyPart> CreateAsync(OwnSolidWorks sw, string folder, Action<string> say)
    {
        var tried = new List<(int, double)>();
        var perSide = FirstPerSide;
        for (var attempt = 1; ; attempt++)
        {
            var path = System.IO.Path.Combine(folder, $"heavy-{perSide}x{perSide}.SLDPRT");
            var n = perSide;
            var seconds = await sw.RunAsync(app => Build(app, n, path, sw.Install.Template("Part.PRTDOT"))).ConfigureAwait(false);
            tried.Add((n, seconds));
            say($"heavy part {n} x {n}: one rebuild took {seconds:0.0} s");
            if (seconds >= TargetSeconds || n >= MaxPerSide || attempt >= Attempts)
                return new HeavyPart(path, n, seconds, tried);
            await sw.RunAsync(app =>
            {
                app.QuitDoc(path);
                return true;
            }).ConfigureAwait(false);
            // Rebuild time grows about linearly with the instance count, the square of the side.
            perSide = Math.Clamp((int)Math.Ceiling(n * Math.Sqrt(TargetSeconds * 1.2 / Math.Max(seconds, 0.1))), n + 1, MaxPerSide);
        }
    }

    private static double Build(ISldWorks app, int perSide, string path, string template)
    {
        var held = new List<object?>();
        T Hold<T>(T value)
        {
            held.Add(value);
            return value;
        }
        object? Keep(object? value) => Hold(value);
        try
        {
            var doc = Hold(SmokeFixtures.NewDocument(app, template, swDocumentTypes_e.swDocPART));
            var front = Hold(SmokeFixtures.FirstPlane(doc));
            var features = Hold(doc.FeatureManager);
            var plate = Extrude(doc, front, features, sm => sm.CreateCenterRectangle(0, 0, 0, 500 * Mm, 500 * Mm, 0), 5 * Mm, Keep);
            var seed = Extrude(doc, front, features, sm => sm.CreateCircleByRadius(1.5 * Mm, 1.5 * Mm, 0, 1 * Mm), 8 * Mm, Keep);

            doc.ClearSelection2(true);
            SelectEdge(doc, plate, (1, 0, 0), (0, -500 * Mm, 0), append: false, mark: 1, Keep);
            SelectEdge(doc, plate, (0, 1, 0), (-500 * Mm, 0, 0), append: true, mark: 2, Keep);
            if (!seed.Select2(true, 4))
                throw new InvalidOperationException("Could not select the heavy part's seed boss.");
            _ = Hold(features.FeatureLinearPattern5(perSide, 3 * Mm, perSide, 3 * Mm, false, false, "NULL", "NULL",
                false, false, false, false, false, false, false, false, false, false, 0, 0, false, false))
                ?? throw new InvalidOperationException($"The {perSide} x {perSide} pattern was not made.");

            var clock = Stopwatch.StartNew();
            doc.ForceRebuild3(false);
            var seconds = clock.Elapsed.TotalSeconds;
            SmokeFixtures.SaveAs(doc, path);
            return seconds;
        }
        finally
        {
            foreach (var item in held)
                SmokeFixtures.Release(item);
        }
    }

    private static Feature Extrude(ModelDoc2 doc, Feature plane, FeatureManager features, Action<SketchManager> draw, double depth, Func<object?, object?> hold)
    {
        SmokeFixtures.Sketch(doc, plane, draw);
        var feature = features.FeatureExtrusion3(true, false, false, (int)swEndConditions_e.swEndCondBlind, 0,
            depth, 0, false, false, false, false, 0, 0, false, false, false, false, true, true, true,
            (int)swStartConditions_e.swStartSketchPlane, 0, false) ?? throw new InvalidOperationException("A heavy part extrusion was not made.");
        hold(feature);
        return feature;
    }

    // Spike 1's way (spikes/Common/Fixtures.cs SelectEdge): the straight edge of the feature's faces that runs along
    // the direction and passes nearest the point, selected as the entity itself (IEntity.Select4) with a mark.
    private static void SelectEdge(ModelDoc2 doc, Feature feature, (double X, double Y, double Z) along, (double X, double Y, double Z) near, bool append, int mark, Func<object?, object?> hold)
    {
        Edge? best = null;
        var bestDistance = double.PositiveInfinity;
        foreach (var face in Items<Face2>(feature.GetFaces(), hold))
        {
            foreach (var edge in Items<Edge>(face.GetEdges(), hold))
            {
                if (hold(edge.GetCurve()) is not Curve curve || !curve.IsLine())
                    continue;
                if (edge.GetCurveParams2() is not double[] { Length: >= 6 } p)
                    continue;
                var d = (X: p[3] - p[0], Y: p[4] - p[1], Z: p[5] - p[2]);
                var length = Math.Sqrt(Dot(d, d));
                if (length < 1e-9 || Math.Abs(Dot(d, along)) < 0.9999 * length * Math.Sqrt(Dot(along, along)))
                    continue;
                var t = Math.Clamp(Dot((near.X - p[0], near.Y - p[1], near.Z - p[2]), d) / (length * length), 0, 1);
                var gap = (X: near.X - (p[0] + t * d.X), Y: near.Y - (p[1] + t * d.Y), Z: near.Z - (p[2] + t * d.Z));
                var distance = Math.Sqrt(Dot(gap, gap));
                if (distance < bestDistance)
                    (best, bestDistance) = (edge, distance);
            }
        }
        if (best is null)
            throw new InvalidOperationException("The heavy part's plate has no straight edge along " + along + ".");
        var selection = (SelectionMgr)hold(doc.SelectionManager)!;
        var before = append ? selection.GetSelectedObjectCount2(-1) : 0;
        var data = (SelectData)hold(selection.CreateSelectData())!;
        data.Mark = mark;
        var ok = ((Entity)best).Select4(append, data);
        if (!ok || selection.GetSelectedObjectCount2(-1) != before + 1)
            throw new InvalidOperationException($"Could not select the heavy part's pattern direction edge (Select4 returned {ok}).");
    }

    private static List<T> Items<T>(object? array, Func<object?, object?> hold)
        where T : class =>
        array is object[] items ? [.. items.Select(i => (T)hold(i)!)] : [];

    private static double Dot((double X, double Y, double Z) a, (double X, double Y, double Z) b) => (a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z);
}
