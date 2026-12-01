using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Internal;

namespace SwAgent.Host.Documents;

/// <summary>
/// Holds an independent temporary solid on the worker STA and proves that a later solid occupies the same
/// material region in the same part coordinates.
/// </summary>
/// <remarks>
/// Every route accepts the identity coincidence transform as that proof, and by default nothing else.
/// A rotationally symmetric solid such as a gear is congruent to itself under non-identity rotations, and
/// <c>GetCoincidenceTransform2</c> may report any of them for two exact copies (86.4 degrees for a 25-tooth
/// spur gear on SolidWorks 2024), while a moved asymmetric solid is congruent under its displacement. So a
/// non-identity answer is refused unless the caller opts into the symmetry fallback, which only the owned
/// artifact cleanup proof and its checkpoint do. The fallback proof is the native regularized Boolean on
/// fresh temporary copies, which involves no transform at all: the stored solid minus the current one and
/// the current one minus the stored one must both be empty, and their intersection must be a nonempty solid
/// as the positive control that the modeler really compared them. With the fallback, a false result is
/// evidence that the solids differ; a native outcome outside the recognised codes, or one that contradicts
/// itself, is unavailable evidence and throws <see cref="IOException"/>, so the caller fails closed either
/// way. The fallback inherits the modeler's linear tolerance: a change smaller than that tolerance is not
/// detected.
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
        object?[] bodies = [], visible = [], sheets = [];
        try
        {
            bodies = ComObjects.AsArray(part.GetBodies2((int)swBodyType_e.swSolidBody, false));
            visible = ComObjects.AsArray(part.GetBodies2((int)swBodyType_e.swSolidBody, true));
            sheets = ComObjects.AsArray(part.GetBodies2((int)swBodyType_e.swSheetBody, false));
            if (bodies is not [Body2 body] || visible.Length != 1 || sheets.Length != 0)
                throw new IOException("Open STEP export requires exactly one visible solid and no sheet bodies " +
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
    internal bool Matches(PartDoc part) => Matches(part, symmetryFallback: false);

    /// <summary>Whether the part's solid is the captured material region in the same coordinates. Only the owned
    /// artifact cleanup proof and its checkpoint set <paramref name="symmetryFallback"/>.</summary>
    /// <exception cref="IOException">The solid could not be captured or the native comparison was unavailable.</exception>
    internal bool Matches(PartDoc part, bool symmetryFallback)
    {
        using var current = Capture(part, compareName: OriginalName is not null);
        if (OriginalName != current.OriginalName || _body.GetFaceCount() != current._body.GetFaceCount() ||
            _body.GetEdgeCount() != current._body.GetEdgeCount() ||
            _body.GetVertexCount() != current._body.GetVertexCount())
            return false;
        var coincidence = Coincidence(_body, current._body);
        if (coincidence is null)
            return false;
        if (IsIdentity(coincidence))
            return true;
        // A congruent solid under any other transform is the same region only if both differences are empty.
        if (!symmetryFallback || !coincidence.All(double.IsFinite))
            return false;
        // Each direction alone proves only containment; both together prove the same region.
        if (Operate(_body, current._body, swBodyOperationType_e.SWBODYCUT) != Region.Empty ||
            Operate(current._body, _body, swBodyOperationType_e.SWBODYCUT) != Region.Empty)
            return false;
        if (Operate(_body, current._body, swBodyOperationType_e.SWBODYINTERSECT) != Region.Material)
            throw new IOException("The native Boolean comparison contradicted itself: both differences were empty but " +
                "the intersection was not a solid.");
        return true;
    }

    public void Dispose() => ComObjects.Release(_body);

    /// <summary>The native coincidence transform, or null when the solids are not congruent or it is malformed.</summary>
    private static double[]? Coincidence(Body2 stored, Body2 current)
    {
        var coincident = stored.GetCoincidenceTransform2(current, out var transform);
        try
        {
            return coincident && transform?.ArrayData is double[] { Length: 16 } data ? data : null;
        }
        finally { ComObjects.Release(transform); }
    }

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
    private static Region Operate(Body2 target, Body2 tool, swBodyOperationType_e operation)
    {
        object? targetCopy = null, toolCopy = null;
        object?[] results = [];
        try
        {
            targetCopy = target.Copy();
            toolCopy = tool.Copy();
            if (targetCopy is not Body2 operand || toolCopy is not Body2 other)
                throw new IOException("The exact solid body could not be copied for the native Boolean comparison.");
            results = ComObjects.AsArray(operand.Operations2((int)operation, other, out var code));
            return Classify(operation, code, results);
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
