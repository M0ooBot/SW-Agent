using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Internal;

internal static partial class KitReader
{
    public static MassPropertiesInfo MassProperties(SwPath path) => WithSolidBodies(path, (doc, _, configuration, cancel) =>
    {
        cancel.ThrowIfCancellationRequested();
        var extension = doc.Extension;
        try
        {
            // GetMassProperties2 returns SI values in model coordinates. UseSelected=false
            // scopes the calculation to the whole part without changing the UI selection.
            const int defaultAccuracy = 1;
            cancel.ThrowIfCancellationRequested();
            var values = extension.GetMassProperties2(defaultAccuracy, out var status, false);
            // SolidWorks returns center XYZ, volume, surface area and mass, followed by inertia.
            if (status != (int)swMassPropertiesStatus_e.swMassPropertiesStatus_OK ||
                values is not double[] result || result is not [var x, var y, var z, var volume, _, var mass, ..] ||
                !double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z) ||
                !double.IsFinite(volume) || volume <= 0 || !double.IsFinite(mass))
                throw new InvalidOperationException($"SolidWorks could not measure valid mass properties (status {status}).");

            return new MassPropertiesInfo(path, configuration, mass, volume, new PointMetres(x, y, z));
        }
        finally
        {
            ComObjects.Release(extension);
        }
    });

    public static BoundingBoxInfo BoundingBox(SwPath path) => WithSolidBodies(path, (_, bodies, configuration, cancel) =>
    {
        double[] min = [double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity];
        double[] max = [double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity];
        foreach (var item in bodies)
        {
            cancel.ThrowIfCancellationRequested();
            if (((Body2)item!).GetBodyBox() is not double[] { Length: 6 } box || !box.All(double.IsFinite))
                throw new InvalidOperationException("SolidWorks returned invalid bounds for a solid body.");

            for (var axis = 0; axis < 3; axis++)
            {
                min[axis] = Math.Min(min[axis], box[axis]);
                max[axis] = Math.Max(max[axis], box[axis + 3]);
            }
        }
        return new BoundingBoxInfo(path, configuration, new PointMetres(min[0], min[1], min[2]),
            new PointMetres(max[0], max[1], max[2]), Approximate: true);
    });

    private static T WithSolidBodies<T>(SwPath path, Func<ModelDoc2, object?[], string, CancellationToken, T> read)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!path.IsDocumentIdentity && DocTypes.FromPath(path.WindowsPath) != DocType.Part)
            throw new KitArgumentException($"'{path.Name}' is unsupported for part measurements. Use a SolidWorks part.", nameof(path));

        return WithDocument(path, (doc, runtime) =>
        {
            var cancel = runtime.Cancel;
            cancel.ThrowIfCancellationRequested();
            if (doc.GetType() != (int)swDocumentTypes_e.swDocPART || doc is not PartDoc part)
                throw new KitArgumentException($"'{path.Name}' is unsupported for part measurements. Use a SolidWorks part.", nameof(path));

            cancel.ThrowIfCancellationRequested();
            var configuration = ActiveConfigurationOf(doc, DocType.Part)
                ?? throw new InvalidOperationException("SolidWorks did not identify the part's active configuration.");

            cancel.ThrowIfCancellationRequested();
            var bodies = ComObjects.AsArray(part.GetBodies2((int)swBodyType_e.swSolidBody, false));
            try
            {
                if (bodies.Length == 0)
                    throw new InvalidOperationException($"Configuration '{configuration}' of '{path.Name}' has no solid bodies.");
                if (bodies.Any(body => body is not Body2))
                    throw new InvalidOperationException("SolidWorks returned an invalid solid body list.");

                return read(doc, bodies, configuration, cancel);
            }
            finally
            {
                foreach (var body in bodies)
                    ComObjects.Release(body);
            }
        });
    }
}
