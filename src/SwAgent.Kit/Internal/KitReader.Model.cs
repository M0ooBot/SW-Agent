using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Internal;

// Kit.Read.Model and Kit.Docs.ReadModel (SPEC/12): one pass, so that a snippet does not walk the model itself.
internal static partial class KitReader
{
    private const int MaxModelRows = 500;
    private const int MaxModelBodies = 100;

    public static ModelInfo Model(SwPath path, ModelParts parts, string? filter)
    {
        ArgumentNullException.ThrowIfNull(path);
        return WithDocument(path, (doc, runtime) => ReadModel(doc, runtime, parts, filter));
    }

    public static ModelInfo Model(ModelDoc2 document, ModelParts parts, string? filter)
    {
        var runtime = KitRuntime.Required;
        runtime.Cancel.ThrowIfCancellationRequested();
        if (runtime is not IScopedKitRuntime scoped)
            return ReadModel(document, runtime, parts, filter);
        // A scoped job reads only what it verified, which it knows by path.
        var path = KitPaths.FromSolidWorks(document.GetPathName())
            ?? throw new InvalidOperationException("This job reads verified targets only, and the document has no path.");
        return scoped.WithDocument(path, doc => ReadModel(doc, runtime, parts, filter));
    }

    // The caller's wrapper stays theirs: only what is obtained here is released.
    private static ModelInfo ReadModel(ModelDoc2 doc, IKitRuntime runtime, ModelParts parts, string? filter) =>
        KitMeasurements.Measure(nameof(Model), () =>
        {
            runtime.Cancel.ThrowIfCancellationRequested();
            var type = DocTypes.FromSolidWorks(doc.GetType());
            var features = new Rows<FeatureInfo>(MaxModelRows);
            var dimensions = new Rows<DimensionInfo>(MaxModelRows);
            var bodies = new Rows<BodyInfo>(MaxModelBodies);
            var components = new Rows<ComponentInfo>(MaxModelRows);
            bool Matches(string? text) => string.IsNullOrEmpty(filter) || (text?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false);

            var readFeatures = parts.HasFlag(ModelParts.Features);
            var readDimensions = parts.HasFlag(ModelParts.Dimensions);
            if (readFeatures || readDimensions)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var tree = WalkFeatures(doc, runtime, details: readFeatures,
                    visit: readDimensions ? (feature, name) => ReadDimensions(feature, name, runtime, seen, Matches, dimensions) : null);
                if (readFeatures)
                    foreach (var row in tree.Where(row => Matches(row.Name) || Matches(row.Type)))
                        features.Add(row);
            }
            if (parts.HasFlag(ModelParts.Bodies) && doc is PartDoc part && type == DocType.Part)
                ReadBodies(part, runtime, Matches, bodies);
            if (parts.HasFlag(ModelParts.Components) && doc is AssemblyDoc assembly && type == DocType.Assembly)
                ReadComponents(assembly, runtime, Matches, components);

            return new ModelInfo(KitPaths.FromSolidWorks(doc.GetPathName()), doc.GetTitle() ?? string.Empty, type,
                ActiveConfigurationOf(doc, type), features.Kept, features.Total, dimensions.Kept, dimensions.Total,
                bodies.Kept, bodies.Total, components.Kept, components.Total,
                features.Cut || dimensions.Cut || bodies.Cut || components.Cut);
        });

    private static void ReadDimensions(Feature feature, string featureName, IKitRuntime runtime, HashSet<string> seen,
        Func<string?, bool> matches, Rows<DimensionInfo> rows)
    {
        var display = feature.GetFirstDisplayDimension();
        while (display is not null)
        {
            object? next = null;
            try
            {
                runtime.Cancel.ThrowIfCancellationRequested();
                if (display is DisplayDimension shown && shown.GetDimension2(0) is { } dimension)
                {
                    try
                    {
                        var name = dimension.FullName ?? string.Empty;
                        if (seen.Add(name) && matches(name))
                            rows.Add(new DimensionInfo(name, featureName, dimension.SystemValue));
                    }
                    finally
                    {
                        ComObjects.Release(dimension);
                    }
                }
                next = feature.GetNextDisplayDimension(display);
            }
            finally
            {
                ComObjects.Release(display);
            }
            display = next;
        }
    }

    private static void ReadBodies(PartDoc part, IKitRuntime runtime, Func<string?, bool> matches, Rows<BodyInfo> rows)
    {
        runtime.Cancel.ThrowIfCancellationRequested();
        var bodies = ComObjects.AsArray(part.GetBodies2((int)swBodyType_e.swAllBodies, false));
        try
        {
            foreach (var item in bodies)
            {
                runtime.Cancel.ThrowIfCancellationRequested();
                if (item is not Body2 body || body.Name is var name && !matches(name))
                    continue;
                if (rows.Full)
                {
                    rows.Count();
                    continue;
                }
                var box = body.GetBodyBox() as double[] is { Length: 6 } corners ? corners : null;
                rows.Add(new BodyInfo(name ?? string.Empty, body.GetType() == (int)swBodyType_e.swSolidBody, body.Visible,
                    body.GetFaceCount(), box is null ? null : new PointMetres(box[0], box[1], box[2]),
                    box is null ? null : new PointMetres(box[3], box[4], box[5])));
            }
        }
        finally
        {
            foreach (var body in bodies)
                ComObjects.Release(body);
        }
    }

    private static void ReadComponents(AssemblyDoc assembly, IKitRuntime runtime, Func<string?, bool> matches, Rows<ComponentInfo> rows)
    {
        runtime.Cancel.ThrowIfCancellationRequested();
        var components = ComObjects.AsArray(assembly.GetComponents(false));
        try
        {
            foreach (var item in components)
            {
                runtime.Cancel.ThrowIfCancellationRequested();
                if (item is not Component2 component)
                    continue;
                if (rows.Full && matches(null)) // no filter: a row past the limit costs no SolidWorks call
                {
                    rows.Count();
                    continue;
                }
                var name = component.Name2 ?? string.Empty;
                var path = component.GetPathName();
                if (!matches(name) && !matches(path))
                    continue;
                if (rows.Full)
                {
                    rows.Count();
                    continue;
                }
                rows.Add(new ComponentInfo(name, KitPaths.FromSolidWorks(path), component.ReferencedConfiguration,
                    component.GetSuppression2() == (int)swComponentSuppressionState_e.swComponentSuppressed,
                    component.IsFixed(), component.IsHidden(false)));
            }
        }
        finally
        {
            foreach (var component in components)
                ComObjects.Release(component);
        }
    }

    // The first rows up to a limit, and how many there were.
    private sealed class Rows<T>(int limit)
    {
        private readonly List<T> _kept = [];

        public IReadOnlyList<T> Kept => _kept;

        public int Total { get; private set; }

        public bool Full => _kept.Count == limit;

        public bool Cut => Total > _kept.Count;

        public void Count() => Total++;

        public void Add(T row)
        {
            if (!Full)
                _kept.Add(row);
            Total++;
        }
    }
}
