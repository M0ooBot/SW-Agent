using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Smoke;

/// <summary>The files a worker smoke run reads, built through the API in Smoke's own SolidWorks.</summary>
/// <param name="Folder">The fresh folder they are in.</param>
/// <param name="Part">A part: two boss extrusions and a cut.</param>
/// <param name="Assembly">An assembly holding the part.</param>
internal sealed record SmokeFixtureSet(string Folder, string Part, string Assembly);

/// <summary>
/// Builds the fixtures (SPEC/01 §13: through the API, as the spike harness does) from SolidWorks
/// 2026's own templates named explicitly, in millimetres (GOTCHAS §25), into a fresh folder, and
/// closes every document it made. Runs on Smoke's STA thread, in the SolidWorks Smoke started.
/// </summary>
internal static class SmokeFixtures
{
    private const double Mm = 0.001;
    private const string Templates = @"C:\ProgramData\SOLIDWORKS\SOLIDWORKS 2026\templates";

    public static SmokeFixtureSet Create(ISldWorks app, string folder)
    {
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
            throw new InvalidOperationException($"{folder} is not empty; fixtures are made fresh per run.");
        Directory.CreateDirectory(folder);
        var part = Path.Combine(folder, "part.SLDPRT");
        var assembly = Path.Combine(folder, "assembly.SLDASM");

        var partDoc = NewDocument(app, Template("Part.PRTDOT"), swDocumentTypes_e.swDocPART);
        try
        {
            var front = FirstPlane(partDoc);
            var features = partDoc.FeatureManager;
            try
            {
                Sketch(partDoc, front, sm => sm.CreateCenterRectangle(0, 0, 0, 50 * Mm, 30 * Mm, 0));
                Release(features.FeatureExtrusion3(true, false, false, (int)swEndConditions_e.swEndCondBlind, 0,
                    20 * Mm, 0, false, false, false, false, 0, 0, false, false, false, false, true, true, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0, false) ?? throw new InvalidOperationException("The extrusion was not made."));
                // A second boss, standing 15 mm proud of the block: SolidWorks 2026 calls every
                // extrude after the first "ICE" in GetTypeName2, and the tree must still say Extrusion.
                Sketch(partDoc, front, sm => sm.CreateCircle(-15 * Mm, 0, 0, -11 * Mm, 0, 0));
                Release(features.FeatureExtrusion3(true, false, false, (int)swEndConditions_e.swEndCondBlind, 0,
                    35 * Mm, 0, false, false, false, false, 0, 0, false, false, false, false, true, true, true,
                    (int)swStartConditions_e.swStartSketchPlane, 0, false) ?? throw new InvalidOperationException("The second extrusion was not made."));
                Sketch(partDoc, front, sm => sm.CreateCircle(0, 0, 0, 5 * Mm, 0, 0));
                Release(features.FeatureCut4(true, false, false, (int)swEndConditions_e.swEndCondMidPlane, 0,
                    200 * Mm, 0, false, false, false, false, 0, 0, false, false, false, false, false, true, true, false, false, false,
                    (int)swStartConditions_e.swStartSketchPlane, 0, false, false) ?? throw new InvalidOperationException("The cut was not made."));
            }
            finally
            {
                Release(features);
                Release(front);
            }
            partDoc.EditRebuild3();
            SaveAs(partDoc, part);

            // The part stays open: an assembly inserts only open parts (GOTCHAS §99).
            var asmDoc = NewDocument(app, Template("Assembly.ASMDOT"), swDocumentTypes_e.swDocASSEMBLY);
            try
            {
                Release(((AssemblyDoc)asmDoc).AddComponent5(part, 0, string.Empty, false, string.Empty, 0, 0, 0)
                    ?? throw new InvalidOperationException($"AddComponent5 returned nothing for {part}."));
                asmDoc.EditRebuild3();
                SaveAs(asmDoc, assembly);
            }
            finally
            {
                Release(asmDoc);
            }
        }
        finally
        {
            Release(partDoc);
        }

        app.QuitDoc(assembly);
        app.QuitDoc(part);
        var left = OwnSolidWorks.Documents(app).Where(d => d.Path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) || d.Path.Length == 0).ToList();
        if (left.Count > 0)
            throw new InvalidOperationException("The fixtures did not close: " + string.Join(", ", left.Select(d => d.Title)));
        return new SmokeFixtureSet(folder, part, assembly);
    }

    /// <summary>
    /// Whether a tree's type column shows the part's features as made: two <c>Extrusion</c>s, one
    /// <c>Cut</c>, and no <c>ICE</c> (what SolidWorks 2026's <c>GetTypeName2</c> calls the second
    /// extrude and the cut).
    /// </summary>
    public static bool HasPartFeatureTypes(IReadOnlyCollection<string?> types) =>
        types.Count(t => t == "Extrusion") == 2 && types.Count(t => t == "Cut") == 1 && !types.Contains("ICE");

    internal static string Template(string name)
    {
        var path = Path.Combine(Templates, name);
        return File.Exists(path) ? path : throw new FileNotFoundException("A SolidWorks 2026 template the fixtures name explicitly is missing.", path);
    }

    internal static ModelDoc2 NewDocument(ISldWorks app, string template, swDocumentTypes_e type)
    {
        var doc = app.NewDocument(template, 0, 0, 0) as ModelDoc2 ?? throw new InvalidOperationException($"NewDocument made nothing from {template}.");
        if (doc.GetType() != (int)type)
            throw new InvalidOperationException($"{template} made a document of type {doc.GetType()}, not {type}.");
        var extension = doc.Extension;
        try
        {
            const int unitsLinear = (int)swUserPreferenceIntegerValue_e.swUnitsLinear;
            if (extension.GetUserPreferenceInteger(unitsLinear, 0) != (int)swLengthUnit_e.swMM)
                extension.SetUserPreferenceInteger((int)swUserPreferenceIntegerValue_e.swUnitSystem, 0, (int)swUnitSystem_e.swUnitSystem_MMGS);
        }
        finally
        {
            Release(extension);
        }
        return doc;
    }

    /// <summary>The first reference plane in tree order (Front, in any template language).</summary>
    internal static Feature FirstPlane(ModelDoc2 doc)
    {
        var feature = doc.FirstFeature() as Feature;
        while (feature is not null)
        {
            if (feature.GetTypeName2() == "RefPlane")
                return feature;
            var next = feature.GetNextFeature() as Feature;
            Release(feature);
            feature = next;
        }
        throw new InvalidOperationException("The part has no reference plane.");
    }

    internal static void Sketch(ModelDoc2 doc, Feature plane, Action<SketchManager> draw)
    {
        var sketches = doc.SketchManager;
        try
        {
            doc.ClearSelection2(true);
            if (!plane.Select2(false, 0))
                throw new InvalidOperationException("Could not select the sketch plane.");
            sketches.InsertSketch(true);
            sketches.AddToDB = true;
            try
            {
                draw(sketches);
            }
            finally
            {
                sketches.AddToDB = false;
            }
            sketches.InsertSketch(true);
            var sketch = doc.FeatureByPositionReverse(0) as Feature ?? throw new InvalidOperationException("The sketch just made is not in the tree.");
            try
            {
                doc.ClearSelection2(true);
                if (!sketch.Select2(false, 0))
                    throw new InvalidOperationException("Could not select the sketch.");
            }
            finally
            {
                Release(sketch);
            }
        }
        finally
        {
            Release(sketches);
        }
    }

    internal static void SaveAs(ModelDoc2 doc, string path)
    {
        if (File.Exists(path))
            throw new IOException($"{path} exists; SaveAs3 would overwrite it silently (GOTCHAS §34).");
        var errors = 0;
        var warnings = 0;
        var extension = doc.Extension;
        try
        {
            var saved = extension.SaveAs3(path, (int)swSaveAsVersion_e.swSaveAsCurrentVersion, (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref errors, ref warnings);
            if (!saved || !File.Exists(path))
                throw new InvalidOperationException($"SaveAs3 to {path} failed (errors {errors}, warnings {warnings}).");
        }
        finally
        {
            Release(extension);
        }
    }

    internal static void Release(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
            Marshal.ReleaseComObject(comObject);
    }
}
