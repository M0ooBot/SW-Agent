using System.Globalization;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes;

/// <summary>One top-level feature as the FeatureManager tree lists it.</summary>
public sealed record FeatureRow(string Name, string Type, bool? Suppressed);

/// <summary>
/// The cheap numbers DESIGN.md §8.2 and §12.8's freshness rule rest on (update stamp, feature count, save flag) and
/// the active configuration, read together. A member that fails reads as null.
/// </summary>
public sealed record DocStamp(int? UpdateStamp, int? FeatureCount, bool? Dirty, string? Configuration);

/// <summary>What differs between two reads of a top-level feature tree (a rename shows as one removed, one added).</summary>
public sealed record TreeDiff(IReadOnlyList<string> Added, IReadOnlyList<string> Removed, IReadOnlyList<string> SuppressionChanged)
{
    public bool Same => Added.Count == 0 && Removed.Count == 0 && SuppressionChanged.Count == 0;

    public static TreeDiff Of(IReadOnlyList<FeatureRow> before, IReadOnlyList<FeatureRow> after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        static string Key(FeatureRow f) => $"{f.Name} ({f.Type})";
        var b = before.Select(Key).ToList();
        var a = after.Select(Key).ToList();
        var suppression = before
            .Join(after, Key, Key, (x, y) => (x, y))
            .Where(p => p.x.Suppressed != p.y.Suppressed)
            .Select(p => $"{Key(p.x)}: {p.x.Suppressed} -> {p.y.Suppressed}")
            .ToList();
        return new TreeDiff(a.Except(b).ToList(), b.Except(a).ToList(), suppression);
    }
}

/// <summary>
/// Reads of one open document that the spikes compare before and after an edit. Every method runs on the session's
/// STA and releases every COM pointer it took (<see cref="ComScope"/>), so a read never keeps a document from closing.
/// </summary>
public static class ModelReads
{
    /// <summary>The top-level features in tree order (FirstFeature / GetNextFeature; fixtures are small).</summary>
    public static IReadOnlyList<FeatureRow> Tree(ModelDoc2 doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        using var com = new ComScope();
        var rows = new List<FeatureRow>();
        var f = com.Add(doc.FirstFeature() as Feature);
        while (f is not null)
        {
            bool? suppressed;
            try { suppressed = f.IsSuppressed(); }
            catch (COMException) { suppressed = null; }
            rows.Add(new FeatureRow(f.Name, f.GetTypeName2(), suppressed));
            f = com.Add(f.GetNextFeature() as Feature);
        }
        return rows;
    }

    public static DocStamp Stamp(ModelDoc2 doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        using var com = new ComScope();
        return new DocStamp(
            Try<int?>(() => doc.GetUpdateStamp()),
            Try<int?>(() => doc.GetFeatureCount()),
            Try<bool?>(() => doc.GetSaveFlag()),
            Try(() => com.Add(com.Add(doc.ConfigurationManager).ActiveConfiguration)?.Name));
    }

    /// <summary>A dimension's value in metres in the active configuration (<c>"D1@Boss-Extrude1"</c>), or null if
    /// the document has no such dimension.</summary>
    public static double? Dimension(ModelDoc2 doc, string fullName)
    {
        ArgumentNullException.ThrowIfNull(doc);
        using var com = new ComScope();
        if (com.Add(doc.Parameter(fullName)) is not Dimension dim) return null;
        return dim.GetSystemValue3((int)swInConfigurationOpts_e.swThisConfiguration, null) is double[] { Length: > 0 } values
            ? values[0]
            : null;
    }

    /// <summary>A file-level custom property's text, or null if it is not there.</summary>
    public static string? CustomProperty(ModelDoc2 doc, string name)
    {
        ArgumentNullException.ThrowIfNull(doc);
        using var com = new ComScope();
        var props = com.Add(com.Add(doc.Extension).get_CustomPropertyManager(""));
        int status = props.Get6(name, false, out string value, out _, out _, out _);
        return status == (int)swCustomInfoGetResult_e.swCustomInfoGetResult_NotPresent ? null : value;
    }

    /// <summary>The name of the first top-level feature of type <paramref name="typeName"/> ("Extrusion"), or null.</summary>
    public static string? FirstOfType(ModelDoc2 doc, string typeName) =>
        Tree(doc).FirstOrDefault(f => f.Type == typeName)?.Name;

    /// <summary>The rebuild errors and warnings SolidWorks lists (<c>GetWhatsWrong</c>): feature name and code each.</summary>
    public static IReadOnlyList<string> WhatsWrong(ModelDoc2 doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        using var com = new ComScope();
        var ext = com.Add(doc.Extension);
        if (ext.GetWhatsWrongCount() == 0) return [];
        if (!ext.GetWhatsWrong(out object features, out object codes, out object warnings)) return ["GetWhatsWrong returned false"];
        var list = new List<string>();
        if (features is object[] fs && codes is int[] cs)
        {
            bool[] ws = warnings as bool[] ?? [];
            for (int i = 0; i < fs.Length; i++)
            {
                string name = fs[i] is Feature f ? f.Name : "?";
                string kind = i < ws.Length && ws[i] ? "warning" : "error";
                list.Add(string.Create(CultureInfo.InvariantCulture, $"{name}: {kind} {(i < cs.Length ? cs[i] : -1)}"));
                Snap.Release(fs[i]);
            }
        }
        return list;
    }

    /// <summary>The files the document references (<c>GetDependencies2(traverse, no search, no read-only info)</c>), as
    /// "name | path" entries.</summary>
    public static IReadOnlyList<string> Dependencies(ModelDoc2 doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (doc.GetDependencies2(true, false, false) is not object[] pairs) return [];
        var list = new List<string>();
        for (int i = 0; i + 1 < pairs.Length; i += 2) list.Add($"{pairs[i]} | {pairs[i + 1]}");
        return list;
    }

    private static T? Try<T>(Func<T> read)
    {
        try { return read(); }
        catch (COMException) { return default; }
    }
}

/// <summary>
/// The small edits spikes 2 and 3 make on their own fixture documents (the ten-feature part of
/// <see cref="Fixtures"/>), through the API. Every method runs on the session's STA and releases every COM pointer it
/// took. None saves.
/// </summary>
public static class ModelEdits
{
    private const double Mm = 0.001;

    /// <summary>Renames a top-level feature; returns whether the name reads back.</summary>
    public static bool Rename(ModelDoc2 doc, string name, string newName)
    {
        using var com = new ComScope();
        var f = Find(doc, name, com) ?? throw new InvalidOperationException($"No feature {name}.");
        f.Name = newName;
        return f.Name == newName;
    }

    /// <summary>Sets a dimension (metres, this configuration) and, if asked, rebuilds with <c>EditRebuild3</c>
    /// (GOTCHAS §58: its return is not "did not run"). Returns <c>SetSystemValue3</c>'s status.</summary>
    public static int SetDimension(ModelDoc2 doc, string fullName, double metres, bool rebuild)
    {
        ArgumentNullException.ThrowIfNull(doc);
        using var com = new ComScope();
        if (com.Add(doc.Parameter(fullName)) is not Dimension dim) throw new InvalidOperationException($"No dimension {fullName}.");
        int status = dim.SetSystemValue3(metres, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
        if (rebuild) doc.EditRebuild3();
        return status;
    }

    /// <summary>Adds or replaces a file-level text custom property; returns <c>Add3</c>'s status.</summary>
    public static int SetCustomProperty(ModelDoc2 doc, string name, string value)
    {
        ArgumentNullException.ThrowIfNull(doc);
        using var com = new ComScope();
        var props = com.Add(com.Add(doc.Extension).get_CustomPropertyManager(""));
        return props.Add3(name, (int)swCustomInfoType_e.swCustomInfoText, value, (int)swCustomPropertyAddOption_e.swCustomPropertyReplaceValue);
    }

    /// <summary>Suppresses (or unsuppresses) a top-level feature in this configuration; returns SetSuppression2's answer.</summary>
    public static bool Suppress(ModelDoc2 doc, string name, bool suppress)
    {
        using var com = new ComScope();
        var f = Find(doc, name, com) ?? throw new InvalidOperationException($"No feature {name}.");
        return f.SetSuppression2(
            (int)(suppress ? swFeatureSuppressionAction_e.swSuppressFeature : swFeatureSuppressionAction_e.swUnSuppressFeature),
            (int)swInConfigurationOpts_e.swThisConfiguration, null);
    }

    /// <summary>A closed sketch with one circle on the first reference plane (Front); returns its feature name.</summary>
    public static string AddSketch(ModelDoc2 doc, double xMm, double yMm, double rMm)
    {
        ArgumentNullException.ThrowIfNull(doc);
        using var com = new ComScope();
        var plane = FirstPlane(doc, com);
        var sm = com.Add(doc.SketchManager);
        doc.ClearSelection2(true);
        if (!plane.Select2(false, 0)) throw new InvalidOperationException("Could not select the sketch plane.");
        sm.InsertSketch(true);
        sm.AddToDB = true;
        try { com.Add(sm.CreateCircle(xMm * Mm, yMm * Mm, 0, (xMm + rMm) * Mm, yMm * Mm, 0)); }
        finally { sm.AddToDB = false; }
        sm.InsertSketch(true);
        doc.ClearSelection2(true);
        var last = com.Add(doc.FeatureByPositionReverse(0) as Feature) ?? throw new InvalidOperationException("The new sketch is not in the tree.");
        return last.GetTypeName2() == "ProfileFeature"
            ? last.Name
            : throw new InvalidOperationException($"The last feature is a {last.GetTypeName2()}, not the sketch just made.");
    }

    /// <summary>A sketch (as <see cref="AddSketch"/>) extruded blind as a boss; returns the sketch's and the boss's
    /// names.</summary>
    public static (string Sketch, string Boss) AddSketchAndBoss(ModelDoc2 doc, double xMm, double yMm, double rMm, double depthMm)
    {
        string sketch = AddSketch(doc, xMm, yMm, rMm);
        using var com = new ComScope();
        var made = Find(doc, sketch, com) ?? throw new InvalidOperationException($"No feature {sketch}.");
        doc.ClearSelection2(true);
        if (!made.Select2(false, 0)) throw new InvalidOperationException("Could not select the new sketch.");
        var boss = com.Add(com.Add(doc.FeatureManager).FeatureExtrusion3(true, false, false, (int)swEndConditions_e.swEndCondBlind, 0,
            depthMm * Mm, 0, false, false, false, false, 0, 0, false, false, false, false, true, true, true,
            (int)swStartConditions_e.swStartSketchPlane, 0, false));
        doc.ClearSelection2(true);
        return boss is null ? throw new InvalidOperationException("The boss was not made.") : (sketch, boss.Name);
    }

    /// <summary>The top-level feature called <paramref name="name"/> (exact), added to <paramref name="com"/>, or null.</summary>
    public static Feature? Find(ModelDoc2 doc, string name, ComScope com)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(com);
        var f = com.Add(doc.FirstFeature() as Feature);
        while (f is not null && f.Name != name) f = com.Add(f.GetNextFeature() as Feature);
        return f;
    }

    private static Feature FirstPlane(ModelDoc2 doc, ComScope com)
    {
        var f = com.Add(doc.FirstFeature() as Feature);
        while (f is not null && f.GetTypeName2() != "RefPlane") f = com.Add(f.GetNextFeature() as Feature);
        return f ?? throw new InvalidOperationException("The document has no reference plane.");
    }
}
