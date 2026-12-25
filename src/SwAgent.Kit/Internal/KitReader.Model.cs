using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Internal;

// Kit.Read.Model and Kit.Docs.ReadModel (SPEC/12): one pass, so that a snippet does not walk the model itself.
internal static partial class KitReader
{
    private const int MaxModelRows = 500;
    private const int MaxModelBodies = 100;
    private const string ComponentType = "Reference";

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
            var partial = new List<string>();
            bool Matches(string? text) => string.IsNullOrEmpty(filter) || (text?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false);

            var readFeatures = parts.HasFlag(ModelParts.Features);
            var readDimensions = parts.HasFlag(ModelParts.Dimensions);
            if (readFeatures || readDimensions)
            {
                var shown = new ShownDimensions(doc, runtime, Matches, dimensions);
                var stopped = false;
                WalkFeatures(doc, runtime, details: () => readFeatures && !features.Full, visit: (feature, row) =>
                {
                    if (readFeatures && (Matches(row.Name) || Matches(row.Type)))
                        features.Add(row);
                    if (readDimensions)
                        shown.ReadTopLevel(feature, row);
                    stopped = (!readFeatures || features.Cut) && (!readDimensions || dimensions.Cut);
                    return !stopped;
                });
                if (readFeatures && stopped)
                    partial.Add(nameof(ModelInfo.Features));
                if (dimensions.Cut)
                    partial.Add(nameof(ModelInfo.Dimensions));
            }
            // Without a filter a total is the length of the array SolidWorks gave; with one, reading stops at the first match past the limit.
            if (parts.HasFlag(ModelParts.Bodies) && doc is PartDoc part && type == DocType.Part)
            {
                ReadBodies(part, runtime, Matches, bodies);
                if (bodies.Cut && !Matches(null))
                    partial.Add(nameof(ModelInfo.Bodies));
            }
            if (parts.HasFlag(ModelParts.Components) && doc is AssemblyDoc assembly && type == DocType.Assembly)
            {
                ReadComponents(assembly, runtime, Matches, components);
                if (components.Cut && !Matches(null))
                    partial.Add(nameof(ModelInfo.Components));
            }

            return new ModelInfo(KitPaths.FromSolidWorks(doc.GetPathName()), doc.GetTitle() ?? string.Empty, type,
                ActiveConfigurationOf(doc, type), features.Kept, features.Total, dimensions.Kept, dimensions.Total,
                bodies.Kept, bodies.Total, components.Kept, components.Total,
                features.Cut || dimensions.Cut || bodies.Cut || components.Cut, partial);
        });

    // The display dimensions of a feature and of its sub-features (a mate group's distance and angle mates are sub-features),
    // each dimension once.
    private sealed class ShownDimensions(ModelDoc2 doc, IKitRuntime runtime, Func<string?, bool> matches, Rows<DimensionInfo> rows)
    {
        private const int MaxDepth = 64;
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private int? _configurations;
        private readonly HashSet<string> _topLevel = new(StringComparer.Ordinal);

        // A consumed sketch comes before its consumer in the tree and again under it: it is read once, at top level. A
        // component's sub-features are another document's, whose names can repeat this one's, so nothing below a component,
        // however deep the component is, is skipped.
        public void ReadTopLevel(Feature feature, FeatureInfo row)
        {
            _topLevel.Add(row.Name);
            Read(feature, row.Name, skipTopLevel: row.Type != ComponentType, depth: 0);
        }

        private void Read(Feature feature, string featureName, bool skipTopLevel, int depth)
        {
            if (depth >= MaxDepth)
                throw new InvalidOperationException($"The features under '{featureName}' nest more than {MaxDepth} deep.");
            ReadOwn(feature, featureName);
            var current = rows.Cut ? null : feature.GetFirstSubFeature();
            while (current is not null)
            {
                object? next = null;
                try
                {
                    runtime.Cancel.ThrowIfCancellationRequested();
                    if (current is Feature child)
                    {
                        var name = child.Name ?? string.Empty;
                        if (!skipTopLevel || !_topLevel.Contains(name))
                            Read(child, name, skipTopLevel && child.GetTypeName2() != ComponentType, depth + 1);
                        next = rows.Cut ? null : child.GetNextSubFeature();
                    }
                }
                finally
                {
                    ComObjects.Release(current);
                }
                current = next;
            }
        }

        private void ReadOwn(Feature feature, string featureName)
        {
            var display = rows.Cut ? null : feature.GetFirstDisplayDimension();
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
                            if (_seen.Add(name) && matches(WithoutDocument(name)))
                            {
                                if (rows.Full)
                                    rows.Count();
                                else
                                    rows.Add(Row(dimension, name, featureName));
                            }
                        }
                        finally
                        {
                            ComObjects.Release(dimension);
                        }
                    }
                    next = rows.Cut ? null : feature.GetNextDisplayDimension(display);
                }
                finally
                {
                    ComObjects.Release(display);
                }
                display = next;
            }
        }

        // "D1@Sketch1@gear.Part" without its document.
        private static string WithoutDocument(string name)
        {
            var last = name.LastIndexOf('@');
            return last > name.IndexOf('@', StringComparison.Ordinal) ? name[..last] : name;
        }

        private DimensionInfo Row(Dimension dimension, string name, string featureName)
        {
            var kind = ((IDimension)dimension).GetType() switch
            {
                (int)swDimensionParamType_e.swDimensionParamTypeDoubleLinear => "length",
                (int)swDimensionParamType_e.swDimensionParamTypeDoubleAngular => "angle",
                (int)swDimensionParamType_e.swDimensionParamTypeInteger => "count",
                _ => "unknown",
            };
            // IDimension.SystemValue can give another configuration's value (GOTCHAS §110), so read the active one's. A
            // configuration with no value of its own reads 0, which in a document with several cannot be told from a real 0.
            double? value = dimension.GetSystemValue3((int)swInConfigurationOpts_e.swThisConfiguration, null)
                is double[] { Length: 1 } values && double.IsFinite(values[0]) ? values[0] : null;
            if (value == 0 && (_configurations ??= doc.GetConfigurationCount()) != 1)
                value = null;
            return new DimensionInfo(name, featureName, kind, value);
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
                if (item is not Body2 body)
                    continue;
                if (rows.Full && matches(null)) // no filter: a row past the limit costs no SolidWorks call
                {
                    rows.Count();
                    continue;
                }
                var name = body.Name ?? string.Empty;
                if (!matches(name))
                    continue;
                if (rows.Full)
                {
                    rows.Count();
                    break;
                }
                var box = body.GetBodyBox() as double[] is { Length: 6 } corners ? corners : null;
                rows.Add(new BodyInfo(name, body.GetType() == (int)swBodyType_e.swSolidBody, body.Visible,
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
                    break;
                }
                SwPath? file = null;
                string? unreadable = null;
                try
                {
                    file = KitPaths.FromSolidWorks(path);
                }
                catch (InvalidOperationException)
                {
                    unreadable = path; // one component's odd path does not fail the whole read
                }
                rows.Add(new ComponentInfo(name, file, component.ReferencedConfiguration, Suppression(component.GetSuppression2()),
                    component.IsFixed(), component.IsHidden(false), unreadable));
            }
        }
        finally
        {
            foreach (var component in components)
                ComObjects.Release(component);
        }
    }

    private static string Suppression(int state) => state switch
    {
        (int)swComponentSuppressionState_e.swComponentSuppressed => "suppressed",
        (int)swComponentSuppressionState_e.swComponentLightweight => "lightweight",
        (int)swComponentSuppressionState_e.swComponentFullyLightweight => "fullyLightweight",
        (int)swComponentSuppressionState_e.swComponentResolved => "resolved",
        (int)swComponentSuppressionState_e.swComponentFullyResolved => "fullyResolved",
        _ => "unknown",
    };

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
