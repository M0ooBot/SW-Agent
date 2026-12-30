using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Internal;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Documents;

/// <summary>
/// Holds an independent temporary solid on the worker STA and proves that a later solid occupies the same
/// material region in the same part coordinates.
/// </summary>
/// <remarks>
/// Every route accepts the identity coincidence transform. For unchanged solids, SolidWorks may instead return
/// a non-identity rotation (a 25-tooth gear on SolidWorks 2024) or false with no transform (a 40-tooth gear on
/// SolidWorks 2026). Owned artifact cleanup and its checkpoint can prove the same material region in both cases
/// with native regularized Booleans on fresh temporary copies, without applying any transform. Both directed cuts
/// must be empty, with a solid intersection as a positive control. A false coincidence answer additionally requires
/// that both directed intersections each produce one solid with the original topology counts. Unrecognised or
/// contradictory Boolean results make the proof unavailable. Owned cleanup also requires every value of a reported
/// transform to be finite. The Boolean proof inherits the modeler's linear tolerance.
/// </remarks>
internal sealed class LiveStepGeometry : IDisposable
{
    private const int NoError = (int)swBodyOperationError_e.swBodyOperationNoError;
    private const int EmptyBody = (int)swBodyOperationError_e.swBodyOperationEmptyBody;
    private const int DisjointBodies = (int)swBodyOperationError_e.swBodyOperationDisjointBodies;
    private const int NoIntersect = (int)swBodyOperationError_e.swBodyOperationNoIntersect;

    private readonly Body2 _body;

    private LiveStepGeometry(Body2 body, string? originalName)
    {
        _body = body;
        OriginalName = originalName;
    }

    internal string? OriginalName { get; }

    private enum Region
    {
        Empty,
        Material,
    }

    internal static LiveStepGeometry Capture(PartDoc part, bool compareName = false)
    {
        using var reads = JobCommandScope.Reads();
        object?[] bodies = [], visible = [], sheets = [];
        try
        {
            bodies = ComObjects.AsArray(part.GetBodies2((int)swBodyType_e.swSolidBody, false));
            visible = ComObjects.AsArray(part.GetBodies2((int)swBodyType_e.swSolidBody, true));
            sheets = ComObjects.AsArray(part.GetBodies2((int)swBodyType_e.swSheetBody, false));
            if (bodies is not [Body2 body] || visible.Length != 1 || sheets.Length != 0)
                throw new IOException("The native geometry proof requires one solid body, which must be visible, and no sheet bodies " +
                    $"(found {bodies.Length} solid, {visible.Length} visible, {sheets.Length} sheet).");
            var name = compareName ? body.Name : null;
            if (compareName && string.IsNullOrWhiteSpace(name))
                throw new IOException("The exact solid body name could not be captured.");
            if (body.Copy() is not Body2 copy)
                throw new IOException("The exact solid body could not be copied for native comparison.");
            return new(copy, name);
        }
        finally
        {
            foreach (var item in bodies)
                ComObjects.Release(item);
            foreach (var item in visible)
                ComObjects.Release(item);
            foreach (var item in sheets)
                ComObjects.Release(item);
        }
    }

    /// <summary>Whether the part's solid coincides with the captured solid under the identity transform.</summary>
    /// <exception cref="IOException">The current solid could not be captured.</exception>
    internal bool Matches(PartDoc part) => Matches(part, allowBooleanProof: false);

    /// <summary>Whether the part's solid is the captured material region in the same coordinates. Only the owned
    /// artifact cleanup proof and its checkpoint set <paramref name="allowBooleanProof"/>.</summary>
    /// <exception cref="IOException">The solid could not be captured or the native comparison was unavailable.</exception>
    internal bool Matches(PartDoc part, bool allowBooleanProof, StageTiming? timing = null, CleanupStageGuard? requireBudget = null,
        Action<CoincidenceObservation>? observeCoincidence = null)
    {
        using var reads = JobCommandScope.Reads();
        using var elapsed = timing?.Measure("matchGeometry");
        using var current = timing.Time("captureCurrentGeometry", () => Capture(part, compareName: OriginalName is not null));
        if (OriginalName != current.OriginalName || !SameTopology(_body, current._body))
            return false;
        var coincidence = timing.Time("coincidence",
            () =>
            {
                requireBudget?.Invoke("coincidence", CleanupNativeOperation.Coincidence);
                return ReadCoincidence(_body, current._body, requireFiniteArray: allowBooleanProof, observeCoincidence);
            });
        if (coincidence == Coincidence.Identity)
            return true;
        if (!allowBooleanProof || coincidence == Coincidence.Malformed)
            return false;

        // Each direction alone proves only containment; both together prove the same region.
        var requireFullIntersection = coincidence == Coincidence.NotCoincident;
        if (timing.Time("storedMinusCurrent",
                () => Operate(_body, current._body, swBodyOperationType_e.SWBODYCUT, requireFullIntersection,
                    requireBudget, "storedMinusCurrent")) != Region.Empty ||
            timing.Time("currentMinusStored",
                () => Operate(current._body, _body, swBodyOperationType_e.SWBODYCUT, requireFullIntersection,
                    requireBudget, "currentMinusStored")) != Region.Empty)
            return false;
        if (requireFullIntersection)
        {
            using (timing?.Measure("storedIntersectCurrentWithTopology"))
                Operate(_body, current._body, swBodyOperationType_e.SWBODYINTERSECT, requireFullIntersection,
                    requireBudget, "storedIntersectCurrentWithTopology");
            using (timing?.Measure("currentIntersectStoredWithTopology"))
                Operate(current._body, _body, swBodyOperationType_e.SWBODYINTERSECT, requireFullIntersection,
                    requireBudget, "currentIntersectStoredWithTopology");
        }
        else if (timing.Time("storedIntersectCurrent",
            () => Operate(_body, current._body, swBodyOperationType_e.SWBODYINTERSECT,
                requireBudget: requireBudget, stage: "storedIntersectCurrent")) != Region.Material)
        {
            throw new IOException("The native Boolean comparison contradicted itself: both differences were empty but " +
                "the intersection was not a solid.");
        }
        return true;
    }

    public void Dispose() => ComObjects.Release(_body);

    private enum Coincidence
    {
        Identity,
        OtherTransform,
        NotCoincident,
        Malformed,
    }

    internal sealed record CoincidenceObservation(string Classification, double[]? Transform);

    private static Coincidence ReadCoincidence(Body2 stored, Body2 current, bool requireFiniteArray,
        Action<CoincidenceObservation>? observe)
    {
        MathTransform? transform = null;
        try
        {
            if (!stored.GetCoincidenceTransform2(current, out transform))
                return Observe(transform is null ? Coincidence.NotCoincident : Coincidence.Malformed);
            if (transform?.ArrayData is not double[] { Length: 16 } data ||
                (requireFiniteArray && !data.All(double.IsFinite)))
                return Observe(Coincidence.Malformed);
            return Observe(IsIdentity(data) ? Coincidence.Identity : Coincidence.OtherTransform, data);
        }
        finally { ComObjects.Release(transform); }

        Coincidence Observe(Coincidence result, double[]? data = null)
        {
            observe?.Invoke(new(result.ToString(), data));
            return result;
        }
    }

    private static bool SameTopology(Body2 expected, Body2 actual) =>
        expected.GetFaceCount() == actual.GetFaceCount() && expected.GetEdgeCount() == actual.GetEdgeCount() &&
        expected.GetVertexCount() == actual.GetVertexCount();

    /// <summary>The identity check every route has always used: rotation, translation and scale only.</summary>
    private static bool IsIdentity(double[] actual)
    {
        ReadOnlySpan<double> identity = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1];
        for (var index = 0; index < identity.Length; index++)
        {
            if (!double.IsFinite(actual[index]) || Math.Abs(actual[index] - identity[index]) > 1e-12)
                return false;
        }
        return true;
    }

    /// <summary>One regularized Boolean on fresh temporary copies, so neither held solid is ever an operand.</summary>
    /// <remarks>SolidWorks 2024 consumes the operands: after a cut the target copy reported no faces, and after an
    /// intersection the tool copy reported none, so a copy is never reused.</remarks>
    private static Region Operate(Body2 target, Body2 tool, swBodyOperationType_e operation,
        bool requireFullIntersection = false, CleanupStageGuard? requireBudget = null, string stage = "")
    {
        object? targetCopy = null, toolCopy = null;
        object?[] results = [];
        try
        {
            targetCopy = target.Copy();
            toolCopy = tool.Copy();
            if (targetCopy is not Body2 operand || toolCopy is not Body2 other)
                throw new IOException("The exact solid body could not be copied for the native Boolean comparison.");
            requireBudget?.Invoke(stage, CleanupNativeOperation.Boolean);
            var nativeResult = operand.Operations2((int)operation, other, out var code);
            results = ComObjects.AsArray(nativeResult);
            if (requireFullIntersection && nativeResult is not (null or Array { Rank: 1 }))
                throw new IOException("The native Boolean comparison returned a malformed body array.");
            var region = Classify(operation, code, results);
            if (requireFullIntersection && operation == swBodyOperationType_e.SWBODYINTERSECT &&
                (region != Region.Material || results is not [Body2 solid] || !SameTopology(target, solid)))
            {
                throw new IOException("The native Boolean comparison contradicted itself: both differences were empty but " +
                    "the intersection did not return one solid with matching topology.");
            }
            return region;
        }
        finally
        {
            foreach (var item in results)
                ComObjects.Release(item);
            ComObjects.Release(targetCopy);
            ComObjects.Release(toolCopy);
        }
    }

    private static Region Classify(swBodyOperationType_e operation, int code, object?[] results)
    {
        var solids = results.Length != 0 && results.All(item => item is Body2 body && body.GetType() == (int)swBodyType_e.swSolidBody);
        var region = (operation, code, results.Length) switch
        {
            (_, NoError or EmptyBody, 0) => Region.Empty,
            (swBodyOperationType_e.SWBODYINTERSECT, NoIntersect or DisjointBodies, 0) => Region.Empty,
            // A cut that removes nothing leaves the nonempty target: the solids differ.
            (swBodyOperationType_e.SWBODYCUT, DisjointBodies, _) => Region.Material,
            (_, NoError, > 0) when solids => Region.Material,
            _ => (Region?)null,
        };
        return region ?? throw new IOException($"The native Boolean comparison was unavailable: {operation} returned error " +
            $"{code} ({(Enum.IsDefined((swBodyOperationError_e)code) ? ((swBodyOperationError_e)code).ToString() : "unrecognised")}) " +
            $"with {results.Length} result(s){(results.Length == 0 || solids ? "" : " that were not all solid bodies")}.");
    }
}
