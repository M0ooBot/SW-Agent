using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes;

namespace SwAgent.Spikes.Spike13;

/// <summary>What the experiments read, as plain values that can be logged and compared. Runs on the STA.</summary>
internal static class Reads
{
    public static string Json(object? value) => value is null ? "null" : JsonLog.Serialize(value);

    /// <summary>A read that may fail: its value, or the failure's text.</summary>
    public static object? Try(Func<object?> read)
    {
        try { return read(); }
        catch (Exception ex) { return "error: " + ex.GetType().Name + ": " + ex.Message; }
    }

    public static List<Feature> Features(ModelDoc2 doc)
    {
        var features = new List<Feature>();
        for (var f = doc.FirstFeature() as Feature; f is not null; f = f.GetNextFeature() as Feature)
            features.Add(f);
        return features;
    }

    public static List<Feature> MateFeatures(ModelDoc2 doc)
    {
        var mates = new List<Feature>();
        foreach (var group in Features(doc).Where(f => f.GetTypeName2() == "MateGroup"))
            for (var f = group.GetFirstSubFeature() as Feature; f is not null; f = f.GetNextSubFeature() as Feature)
                mates.Add(f);
        return mates;
    }

    public static List<double> Dimensions(Feature feature)
    {
        var values = new List<double>();
        for (var shown = feature.GetFirstDisplayDimension() as DisplayDimension; shown is not null && values.Count < 64;
             shown = feature.GetNextDisplayDimension(shown) as DisplayDimension)
            if (shown.GetDimension2(0) is Dimension dimension)
                values.Add(Math.Round(dimension.SystemValue, 10));
        return values;
    }

    public static List<Component2> Components(ModelDoc2 doc) =>
        ((AssemblyDoc)doc).GetComponents(false) is object[] all ? [.. all.OfType<Component2>()] : [];

    public static Component2 Component(ModelDoc2 doc, string name) =>
        Components(doc).Find(c => c.Name2 == name) ?? throw new InvalidOperationException($"No component {name}.");

    public static object ComponentRow(Component2 c) => new
    {
        name = c.Name2,
        path = c.GetPathName(),
        suppression = c.GetSuppression2(),
        isVirtual = Try(() => c.IsVirtual),
        isFixed = Try(() => c.IsFixed()),
        loaded = Try(() => c.GetModelDoc2() is ModelDoc2),
        transform = Try(() => c.Transform2 is MathTransform t && t.ArrayData is double[] a
            ? a.Select(v => Math.Round(v, 9)).ToArray() : null),
    };

    /// <summary>One mate as SolidWorks reports it: the feature, the definition and each end.</summary>
    public static object MateRow(ModelDoc2 doc, Feature feature)
    {
        var mate = feature.GetSpecificFeature2() as Mate2;
        var ends = new List<object>();
        int count = mate?.GetMateEntityCount() ?? 0;
        for (int i = 0; i < count; i++)
        {
            var end = mate!.MateEntity(i);
            if (end is null)
            {
                ends.Add(new { end = i, entity = "null" });
                continue;
            }
            var owner = Try(() => end.ReferenceComponent) as Component2;
            ends.Add(new
            {
                end = i,
                component = owner?.Name2,
                componentSuppression = owner?.GetSuppression2(),
                reference = Try(() => end.Reference is null ? "null" : "resolved"),
                type = Try(() => end.ReferenceType2),
                geometry = Try(() => end.EntityParams is double[] p ? p.Select(v => Math.Round(v, 9)).ToArray() : null),
            });
        }
        return new
        {
            name = feature.Name,
            type = feature.GetTypeName2(),
            suppressed = feature.IsSuppressed(),
            error = Try(() => { int code = feature.GetErrorCode2(out bool warning); return new { code, warning }; }),
            mateType = mate?.Type,
            alignment = mate?.Alignment,
            distance = Try(() => (feature.GetDefinition() as IDistanceMateFeatureData)?.Distance),
            dimensions = Try(() => Dimensions(feature)),
            ends,
        };
    }

    public static byte[] Identity(ModelDoc2 doc, object item) =>
        doc.Extension.GetPersistReference3(item) as byte[] ?? throw new InvalidOperationException("No persistent reference.");

    /// <summary>The status SolidWorks returns for a stored identity, and whether it returned an object.</summary>
    public static (int Status, bool Found) Resolve(ModelDoc2 doc, byte[] identity)
    {
        var found = doc.Extension.GetObjectByPersistReference3(identity, out int status);
        return (status, found is not null);
    }

    /// <summary>Everything the experiments compare of an assembly: features, mates, components and their documents, dimensions,
    /// equations, custom properties and configurations. The update stamp is not part of it.</summary>
    public static Dictionary<string, string> Assembly(ModelDoc2 doc)
    {
        var rows = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["features"] = Json(Features(doc).Select(f => new
            {
                name = f.Name, type = f.GetTypeName2(), suppressed = f.IsSuppressed(), dimensions = Dimensions(f),
            }).ToList()),
            ["mates"] = Json(MateFeatures(doc).Select(f => new
            {
                row = MateRow(doc, f),
                identity = Try(() => Convert.ToBase64String(Identity(doc, f))),
            }).ToList()),
            ["components"] = Json(Components(doc).Select(c => new
            {
                row = ComponentRow(c),
                identity = Try(() => Convert.ToBase64String(Identity(doc, c))),
                document = Try(() => c.GetModelDoc2() is ModelDoc2 m
                    ? new { stamp = m.GetUpdateStamp(), dirty = m.GetSaveFlag() } : null),
            }).ToList()),
            ["equations"] = Json(Try(() =>
            {
                var equations = doc.GetEquationMgr();
                return Enumerable.Range(0, equations.GetCount()).Select(i => equations.get_Equation(i)).ToList();
            })),
            ["properties"] = Json(Try(() => doc.Extension.get_CustomPropertyManager("").GetNames() as string[])),
            ["configurations"] = Json(Try(() => doc.GetConfigurationNames() as string[])),
            ["needsRebuild"] = Json(Try(() => doc.Extension.NeedsRebuild2)),
        };
        return rows;
    }

    public static string[] Differences(Dictionary<string, string> before, Dictionary<string, string> after) =>
        [.. before.Keys.Where(key => after[key] != before[key])];
}
