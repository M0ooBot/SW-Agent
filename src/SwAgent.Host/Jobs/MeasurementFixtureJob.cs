#if DEBUG
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Owns the disposable two-solid measurement fixture on the worker STA.</summary>
internal static class MeasurementFixtureJob
{
    private static PreparedFixtureAuthority? _authority;
    private static string? _path;
    private const string Material = "Plain Carbon Steel";
    private static readonly double[][] Bounds = [[0, 0, 0, .04, .02, .01], [.05, 0, 0, .06, .01, .01]];

#if HOLD_OFF_PROBE
    internal static T WithProbeDecoy<T>(ISldWorks app, Func<ModelDoc2, T> inspect)
    {
        var path = _path ?? throw new InvalidOperationException("Prepare the independent measurement fixture first.");
        var active = app.ActiveDoc;
        try
        {
            if (!(_authority is { } authority && active is ModelDoc2 model))
                throw new InvalidOperationException("The worker-owned decoy is not active.");
            return authority.Act(FixtureGeneration.Read(app), path, model, () => inspect(model));
        }
        finally { ComObjects.Release(active); }
    }
#endif

    internal static JsonObject Run(ISldWorks app, JsonElement payload)
    {
        var action = payload.GetProperty("action").GetString();
        var generation = FixtureGeneration.Read(app);
        Require(generation == new FixtureGeneration(payload.GetProperty("pid").GetInt32(),
            DateTimeOffset.ParseExact(payload.GetProperty("started").GetString()!, "O", CultureInfo.InvariantCulture)),
            "The measurement fixture requires the pinned SolidWorks generation.");
        if (action == "inventory")
            return Inventory(app);
        if (action == "prepare")
            return Prepare(app, generation, payload.GetProperty("library").GetString()!);

        var path = _path ?? throw new InvalidOperationException("No measurement fixture is open.");
        var active = app.ActiveDoc;
        try
        {
            Require(app.GetDocumentCount() == 1 && active is ModelDoc2, "The fixture must be the only open and active model.");
            var doc = (ModelDoc2)active;
            return _authority!.Act(generation, path, doc, () =>
            {
                switch (action)
                {
                    case "sample":
                    case "select":
                        return Sample(app, doc, action == "select");
                    case "close":
                        Require(!doc.GetSaveFlag(), "The fixture was modified and is still open for inspection.");
                        app.QuitDoc(path);
                        Require(app.GetDocumentCount() == 0, "The fixture remained open.");
                        _authority.Dispose();
                        _authority = null;
                        _path = null;
                        return Inventory(app);
                    default:
                        throw new InvalidOperationException("Unknown measurement fixture action.");
                }
            });
        }
        finally { ComObjects.Release(active); }
    }

    private static JsonObject Inventory(ISldWorks app) => new()
    {
        ["revision"] = app.RevisionNumber(),
        ["openDocuments"] = app.GetDocumentCount(),
        ["partVisible"] = app.GetDocumentVisible((int)swDocumentTypes_e.swDocPART),
        ["assemblyVisible"] = app.GetDocumentVisible((int)swDocumentTypes_e.swDocASSEMBLY),
        ["drawingVisible"] = app.GetDocumentVisible((int)swDocumentTypes_e.swDocDRAWING),
    };

    private static JsonObject Prepare(ISldWorks app, FixtureGeneration generation, string library)
    {
        Require(_authority is null && app.GetDocumentCount() == 0, "The dedicated SolidWorks session must start empty.");
        Require(Path.IsPathFullyQualified(library) && File.Exists(library), "The material library is missing.");
        var template = app.GetDocumentTemplate((int)swDocumentTypes_e.swDocPART, "", 0, 0, 0);
        Require(File.Exists(template), "A configured part template is required.");
        var directory = Directory.CreateTempSubdirectory("swagent-measurement-");
        var path = Path.Combine(directory.FullName, directory.Name + ".SLDPRT");
        var created = app.NewDocument(template, 0, 0, 0);
        try
        {
            Require(app.GetDocumentCount() == 1 && created is ModelDoc2, "The template did not create the sole model.");
            var doc = (ModelDoc2)created;
            var extension = doc.Extension;
            try
            {
                Require(KitReader.ActiveConfigurationOf(doc, DocType.Part) == "Default", "The template must use the Default configuration.");
                Require(extension.SetUserPreferenceInteger((int)swUserPreferenceIntegerValue_e.swUnitSystem, 0,
                    (int)swUnitSystem_e.swUnitSystem_IPS), "Could not set inch-pound fixture units.");
                foreach (var bounds in Bounds)
                    Extrude(doc, bounds);
                var part = (PartDoc)doc;
                part.SetMaterialPropertyName2("", library, Material);
                Require(part.GetMaterialPropertyName2("", out _) == Material, "Fixture material readback did not match.");
                WithBodies(part, bodies =>
                {
                    VerifyBody(extension, bodies[0], Bounds[0], 8e-6);
                    VerifyBody(extension, bodies[1], Bounds[1], 1e-6);
                    return true;
                });
                doc.ClearSelection2(true);
                Require(!File.Exists(path), "The scratch destination already exists.");
                int errors = 0, warnings = 0;
                Require(extension.SaveAs3(path, 0, (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref errors, ref warnings)
                    && errors == 0 && File.Exists(path) && !doc.GetSaveFlag(), $"Saving the fixture failed ({errors}/{warnings}).");
                var authority = new PreparedFixtureAuthority(generation,
                    new Dictionary<string, FileObjectIdentity> { [path] = FileObjectIdentity.Read(path) });
                try { authority.RecordOpen(generation, path, doc); }
                catch { authority.Dispose(); throw; }
                _authority = authority;
                _path = path;
                return new JsonObject { ["path"] = path };
            }
            catch
            {
                var active = app.ActiveDoc;
                try
                {
                    if (ReferenceEquals(active, doc) && app.GetDocumentCount() == 1)
                        app.QuitDoc(doc.GetTitle());
                }
                finally { ComObjects.Release(active); }
                throw;
            }
            finally { ComObjects.Release(extension); }
        }
        finally { ComObjects.Release(created); }
    }

    private static JsonObject Sample(ISldWorks app, ModelDoc2 doc, bool select) =>
        WithBodies((PartDoc)doc, bodies =>
        {
            var manager = (SelectionMgr)doc.SelectionManager;
            try
            {
                if (select)
                    Require(bodies[1].Select2(false, null), "Selecting the smaller fixture body failed.");
                var count = manager.GetSelectedObjectCount2(-1);
                var selected = count == 1 ? manager.GetSelectedObject6(1, -1) : null;
                try
                {
                    return new JsonObject
                    {
                        ["openDocuments"] = app.GetDocumentCount(),
                        ["selectionCount"] = count,
                        ["selectedSmaller"] = selected is Body2 body && body.Name == bodies[1].Name,
                        ["dirty"] = doc.GetSaveFlag(),
                        ["stamp"] = doc.GetUpdateStamp(),
                        ["configuration"] = KitReader.ActiveConfigurationOf(doc, DocType.Part),
                        ["visible"] = doc.Visible,
                    };
                }
                finally { ComObjects.Release(selected); }
            }
            finally { ComObjects.Release(manager); }
        });

    private static T WithBodies<T>(PartDoc part, Func<Body2[], T> use)
    {
        var raw = ComObjects.AsArray(part.GetBodies2((int)swBodyType_e.swSolidBody, false));
        try
        {
            var bodies = raw.OfType<Body2>().OrderBy(body => ((double[])body.GetBodyBox())[0]).ToArray();
            Require(bodies.Length == 2, "The fixture must have exactly two solid bodies.");
            return use(bodies);
        }
        finally
        {
            foreach (var body in raw)
                ComObjects.Release(body);
        }
    }

    private static void VerifyBody(ModelDocExtension extension, Body2 body, double[] bounds, double volume)
    {
        var actual = (double[])body.GetBodyBox();
        Require(actual.Length == bounds.Length && actual.Zip(bounds).All(axis => Math.Abs(axis.First - axis.Second) <= .00075),
            "The extrusion bounds did not match the fixture oracle.");
        var properties = (IMassProperty2)extension.CreateMassProperty2();
        try
        {
            properties.SelectedItems = new[] { new DispatchWrapper(body) };
            properties.UseSystemUnits = true;
            Require(properties.Recalculate() && Math.Abs(properties.Density - 7800) < .0001 &&
                Math.Abs(properties.Volume - volume) <= volume * .001, "Fixture body density or volume did not match the oracle.");
        }
        finally { ComObjects.Release(properties); }
    }

    internal static void Extrude(ModelDoc2 doc, double[] bounds)
    {
        var plane = (Feature)((PartDoc)doc).FeatureByName("Front Plane");
        var sketches = doc.SketchManager;
        var features = doc.FeatureManager;
        try
        {
            Require(plane.Select2(false, 0), "Could not select Front Plane.");
            sketches.InsertSketch(true);
            var prior = sketches.AddToDB;
            try
            {
                sketches.AddToDB = true;
                foreach (var segment in ComObjects.AsArray(sketches.CreateCornerRectangle(bounds[0], 0, 0, bounds[3], bounds[4], 0)))
                    ComObjects.Release(segment);
            }
            finally { sketches.AddToDB = prior; }
            sketches.InsertSketch(true);
            var sketch = (Feature)doc.FeatureByPositionReverse(0);
            try
            {
                Require(sketch.GetTypeName2() == "ProfileFeature" && sketch.Select2(false, 0), "Could not select the fixture sketch.");
                var boss = features.FeatureExtrusion3(true, false, false, 0, 0, bounds[5], 0, false, false, false, false,
                    0, 0, false, false, false, false, false, true, true, 0, 0, false);
                try { Require(boss is not null, "Could not extrude a fixture solid."); }
                finally { ComObjects.Release(boss); }
                doc.ClearSelection2(true);
            }
            finally { ComObjects.Release(sketch); }
        }
        finally
        {
            ComObjects.Release(features);
            ComObjects.Release(sketches);
            ComObjects.Release(plane);
        }
    }

    private static void Require(bool ok, string message)
    {
        if (!ok)
            throw new InvalidOperationException(message);
    }
}
#endif
