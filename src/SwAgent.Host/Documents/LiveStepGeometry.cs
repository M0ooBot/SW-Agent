using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Internal;

namespace SwAgent.Host.Documents;

/// <summary>Holds an independent temporary solid on the worker STA.</summary>
internal sealed class LiveStepGeometry : IDisposable
{
    private readonly Body2 _body;

    private LiveStepGeometry(Body2 body, string? originalName)
    {
        _body = body;
        OriginalName = originalName;
    }

    internal string? OriginalName { get; }

    internal static LiveStepGeometry Capture(PartDoc part, bool compareName = false)
    {
        object?[] bodies = [], visible = [], sheets = [];
        try
        {
            bodies = ComObjects.AsArray(part.GetBodies2((int)swBodyType_e.swSolidBody, false));
            visible = ComObjects.AsArray(part.GetBodies2((int)swBodyType_e.swSolidBody, true));
            sheets = ComObjects.AsArray(part.GetBodies2((int)swBodyType_e.swSheetBody, false));
            if (bodies is not [Body2 body] || visible.Length != 1 || sheets.Length != 0)
                throw new IOException("Open STEP export requires exactly one visible solid and no sheet bodies.");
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

    internal bool Matches(PartDoc part)
    {
        using var current = Capture(part, compareName: OriginalName is not null);
        if (OriginalName != current.OriginalName || _body.GetFaceCount() != current._body.GetFaceCount() ||
            _body.GetEdgeCount() != current._body.GetEdgeCount() ||
            _body.GetVertexCount() != current._body.GetVertexCount())
            return false;
        var coincident = _body.GetCoincidenceTransform2(current._body, out var transform);
        try
        {
            if (!coincident || transform?.ArrayData is not double[] { Length: 16 } actual)
                return false;
            ReadOnlySpan<double> identity = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1];
            for (var index = 0; index < identity.Length; index++)
            {
                if (!double.IsFinite(actual[index]) || Math.Abs(actual[index] - identity[index]) > 1e-12)
                    return false;
            }
            return true;
        }
        finally { ComObjects.Release(transform); }
    }

    public void Dispose() => ComObjects.Release(_body);
}
