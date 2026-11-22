#if HOLD_OFF_PROBE
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

internal sealed class CreatedPartProbe(ISldWorks app, FixtureGeneration generation, CancellationToken cancel) : IDisposable
{
    private const int Part = (int)swDocumentTypes_e.swDocPART;
    private static CreatedPartProbe? _retained;
    private readonly UiDocumentScope _scope = new();
    private readonly List<ModelDoc2> _models = [];
    private readonly Dictionary<Guid, ModelDoc2> _open = [];
    private string? _folder;
    private CancellationToken _cancel = cancel;
    private readonly FixtureGeneration _generation = generation;
    private Guid _cleanupToken;
    private Dictionary<Guid, (UiDocument Document, int Stamp, bool Dirty)>? _cleanupState;
    private string _stage = "empty inventory";

    internal static JsonObject Run(ISldWorks app, JsonElement args, CancellationToken cancel)
    {
        var generation = FixtureGeneration.Read(app);
        Require(generation.Pid == args.GetProperty("pid").GetInt32() &&
            generation.Started.UtcTicks == args.GetProperty("utcStartTicks").GetInt64(),
            "A matching disposable SolidWorks generation is required.");
        if (args.TryGetProperty("cleanupToken", out var token))
        {
            var retained = _retained ?? throw new InvalidOperationException("No retained fixture lease exists.");
            return retained.Cleanup(generation, token.GetGuid(), cancel);
        }
        Require(_retained is null, "A previous fixture lease requires scoped cleanup.");
        var probe = new CreatedPartProbe(app, generation, cancel);
        try
        {
            var result = probe.Trial();
            probe.Dispose();
            return result;
        }
        catch (Exception error) when (error is InvalidOperationException or COMException or IOException or OperationCanceledException)
        {
            try
            {
                probe.Retain();
                _retained = probe;
                return new JsonObject
                {
                    ["passed"] = false, ["error"] = error.Message, ["cleanupToken"] = probe._cleanupToken,
                    ["artifactDirectory"] = probe._folder, ["stage"] = probe._stage,
                };
            }
            catch (Exception retention) when (retention is InvalidOperationException or COMException or OperationCanceledException)
            {
                probe.Dispose();
                throw new InvalidOperationException($"{error.Message} Fixture retention stopped: {retention.Message}", error);
            }
        }
        catch
        {
            probe.Dispose();
            throw;
        }
    }

    private void Retain()
    {
        _cancel = CancellationToken.None;
        _cleanupState = Inventory().ToDictionary(doc => doc.Identity, doc =>
            (doc, _open[doc.Identity].GetUpdateStamp(), _open[doc.Identity].GetSaveFlag()));
        _cleanupToken = Guid.NewGuid();
    }

    private JsonObject Cleanup(FixtureGeneration current, Guid token, CancellationToken cancellation)
    {
        Require(_cleanupToken == token && current == _generation && _cleanupState is not null,
            "The cleanup token does not match this exact disposable generation.");
        _cancel = cancellation;
        var inventory = Inventory();
        Require(inventory.All(doc => CleanupStateMatches(doc) && CloseCandidate(doc.Identity) is not null),
            "A retained model changed or has an ambiguous title. Preserve the current windows.");
        foreach (var doc in inventory.Reverse())
            Close(doc.Identity, CleanupStateMatches);
        _retained = null;
        Dispose();
        return new JsonObject { ["cleanupPassed"] = true, ["openDocuments"] = 0 };
    }

    private bool CleanupStateMatches(UiDocument doc) => _cleanupState!.TryGetValue(doc.Identity, out var saved) &&
        saved == (doc, _open[doc.Identity].GetUpdateStamp(), _open[doc.Identity].GetSaveFlag());

    public void Dispose()
    {
        _scope.Dispose();
        foreach (var model in _models)
            ComObjects.Release(model);
    }

    private JsonObject Trial()
    {
        Inventory();
        var folder = Path.Combine(@"C:\SwAgentSpikes", "created-part-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        _folder = folder;
        var template = app.GetDocumentTemplate(Part, "", 0, 0, 0);
        Require(File.Exists(template), "A configured default part template is required.");
        var displaced = Path.Combine(folder, "displaced.sldprt");
        var recoveryTemplate = Path.Combine(folder, "recover.prtdot");
        _stage = "create fixture parts";
        var decoy = New(template);
        AddSketch(decoy, "DecoySketch", 0.011);
        var decoyState = Observe(decoy, ["DecoySketch"]);
        var created = New(template);
        var original = _scope.Identify(created);
        AddSketch(created, "InitialSketch", 0.020);

        var decoyTitle = decoy.GetTitle();
        var rename = created.SetTitle2(decoyTitle);
        var collisionTitle = created.GetTitle();
        var collision = StringComparer.OrdinalIgnoreCase.Equals(collisionTitle, decoyTitle);
        var collisionRefused = collision && CloseCandidate(original.Identity) is null;
        Require(!collision || collisionRefused, "A duplicate title unexpectedly authorized a close.");
        Require(created.SetTitle2(original.Title + "-renamed") && created.GetTitle() != original.Title,
            "The owned untitled part did not accept a unique rename.");
        AddSketch(created, "LaterSketch", 0.035);
        var renamed = _scope.Identify(created);
        string[] names = ["InitialSketch", "LaterSketch"];
        double[] lengths = [0.020, 0.035];
        var expected = Observe(created, names);
        Require(renamed.Identity == original.Identity && renamed.Path.Length == 0 && expected.Dirty &&
            expected.Geometry == Geometry(lengths),
            "The renamed part did not retain its original identity and later dirty edit.");
        _stage = "capture and reopen native part";
        Capture(created, displaced, names, expected);
        var displacedFingerprint = VerifyNative(displaced, names, lengths);
        _stage = "capture and rehearse recovery template";
        // Saving as a template renames its source even with Copy on 2026 SP0.
        // Restrict that conversion to a second, already verified native open.
        var stagingPart = OpenNative(displaced, names, lengths);
        SaveCopy(stagingPart, recoveryTemplate);
        Close(_scope.Identify(stagingPart).Identity);
        Require(FileFingerprint.Read(displaced) == displacedFingerprint, "Template conversion changed the native backup.");
        var recoveryFingerprint = FileFingerprint.Read(recoveryTemplate);

        // Verify the artifact can produce an untitled copy before allowing the source close.
        var rehearsal = New(recoveryTemplate);
        Require(Observe(rehearsal, names).Geometry == Geometry(lengths) &&
            FileFingerprint.Read(recoveryTemplate) == recoveryFingerprint, "Recovery template failed independent rehearsal.");
        Close(_scope.Identify(rehearsal).Identity);
        _stage = "close captured creation";
        Require(FileFingerprint.Read(displaced) == displacedFingerprint &&
            FileFingerprint.Read(recoveryTemplate) == recoveryFingerprint, "A recovery artifact changed before close.");
        Require(Observe(decoy, ["DecoySketch"]) == decoyState, "The decoy changed before restore.");
        Close(original.Identity, candidate => candidate == renamed && Observe(created, names) == expected);
        Require(Observe(decoy, ["DecoySketch"]) == decoyState, "Restore changed or closed the decoy.");

        _stage = "reject same-title replacement";
        var replacement = New(template);
        Require(replacement.SetTitle2(renamed.Title) && replacement.GetTitle() == renamed.Title,
            "The replacement did not reuse the closed creation's title.");
        var replacementId = _scope.Identify(replacement).Identity;
        Require(replacementId != original.Identity && CloseCandidate(original.Identity) is null,
            "The old lease resolved to a same-title replacement.");
        Close(replacementId);

        _stage = "recover displaced untitled state";
        Require(FileFingerprint.Read(recoveryTemplate) == recoveryFingerprint, "The recovery template changed.");
        var recovered = New(recoveryTemplate);
        var recoveredIdentity = _scope.Identify(recovered);
        if (expected.Dirty && !recovered.GetSaveFlag())
            recovered.SetSaveFlag();
        var recoveredState = Observe(recovered, names);
        Require(recoveredIdentity.Identity != original.Identity && recoveredState.Geometry == Geometry(lengths) &&
            recoveredState.Dirty == expected.Dirty &&
            FileFingerprint.Read(recoveryTemplate) == recoveryFingerprint &&
            Observe(decoy, ["DecoySketch"]) == decoyState, "Template recovery changed the displaced geometry or decoy.");
        Close(recoveredIdentity.Identity);
        Close(_scope.Identify(decoy).Identity);
        Inventory();
        return JsonSerializer.SerializeToNode(new
        {
            passed = true, artifactDirectory = folder, displaced, recoveryTemplate, original, renamed, replacementId, recoveredIdentity,
            recoveredDirty = recoveredState.Dirty, originalDirty = expected.Dirty, duplicateTitleAccepted = rename,
            collisionTitle, decoyTitle, collision, collisionRefused, lengths, decoyPreserved = true, openDocuments = 0
        }, JsonSerializerOptions.Web)!.AsObject();
    }

    private UiDocument[] Inventory()
    {
        _cancel.ThrowIfCancellationRequested();
        Require(FixtureGeneration.Read(app) == _generation, "The SolidWorks generation changed.");
        var current = _scope.Inventory(app);
        Require(current.Length == _open.Count && current.All(doc => _open.ContainsKey(doc.Identity)) &&
            _open.Values.All(model => model.Visible), "An unexpected or invisible document is open. Preserve the windows.");
        return current;
    }

    private ModelDoc2 New(string template)
    {
        Inventory();
        var model = Track(app.NewDocument(template, 0, 0, 0) as ModelDoc2);
        var identity = _scope.Identify(model);
        Require(identity.Path.Length == 0 && _scope.Active(app) == identity, "Creation did not return an active untitled part.");
        Inventory();
        return model;
    }

    private ModelDoc2 Track(ModelDoc2? model)
    {
        if (model is null)
            throw new InvalidOperationException("SolidWorks did not return a part.");
        _models.Add(model);
        Require(model.GetType() == Part && model.Visible && _open.TryAdd(_scope.Identify(model).Identity, model),
            "SolidWorks did not return a distinct visible part.");
        return model;
    }

    private UiDocument? CloseCandidate(Guid identity)
    {
        var inventory = Inventory();
        var candidate = inventory.SingleOrDefault(doc => doc.Identity == identity);
        if (candidate is null || string.IsNullOrWhiteSpace(candidate.Title))
            return null;
        var name = Path.GetFileNameWithoutExtension(candidate.Title);
        return inventory.Count(doc => StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileNameWithoutExtension(doc.Title), name)) == 1
            ? candidate : null;
    }

    private void Close(Guid identity, Func<UiDocument, bool>? stateMatches = null)
    {
        var candidate = CloseCandidate(identity) ??
            throw new InvalidOperationException("The exact open model could not be uniquely resolved for close.");
        Require(stateMatches is null || stateMatches(candidate), "The exact document state changed before close.");
        app.CloseDoc(candidate.Title);
        Require(_scope.Inventory(app).All(document => document.Identity != identity),
            "SolidWorks kept the requested model open after CloseDoc.");
        _open.Remove(identity);
        Inventory();
    }

    private void Capture(ModelDoc2 model, string path, string[] features, SketchState expected)
    {
        Inventory();
        Require(Observe(model, features) == expected, "The source changed before capture.");
        SaveCopy(model, path);
        Require(Observe(model, features) == expected, $"Capture at {path} changed the source.");
    }

    private static void SaveCopy(ModelDoc2 model, string path)
    {
        Require(!Path.Exists(path), "The capture destination is occupied.");
        var extension = model.Extension;
        int errors = 0, warnings = 0;
        try
        {
            var options = swSaveAsOptions_e.swSaveAsOptions_Copy | swSaveAsOptions_e.swSaveAsOptions_Silent;
            Require(extension.SaveAs3(path, 0, (int)options, null, null, ref errors, ref warnings) &&
                errors == 0 && warnings == 0 && File.Exists(path), $"Native capture {path} failed ({errors}/{warnings}).");
        }
        finally { ComObjects.Release(extension); }
    }

    private FileFingerprint VerifyNative(string path, string[] names, double[] lengths)
    {
        var fingerprint = FileFingerprint.Read(path);
        var model = OpenNative(path, names, lengths);
        Close(_scope.Identify(model).Identity);
        Require(FileFingerprint.Read(path) == fingerprint, "Independent reopening changed the backup.");
        return fingerprint;
    }

    private ModelDoc2 OpenNative(string path, string[] names, double[] lengths)
    {
        Inventory();
        int errors = 0, warnings = 0;
        var options = swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly;
        var model = Track(app.OpenDoc6(path, Part, (int)options, "", ref errors, ref warnings));
        Require(StringComparer.OrdinalIgnoreCase.Equals(model.GetPathName(), path) && errors == 0 && warnings == 0 &&
            !model.GetSaveFlag() && Observe(model, names).Geometry == Geometry(lengths),
            $"Independent reopen {path} did not yield the captured geometry ({errors}/{warnings}).");
        return model;
    }

    internal static void AddSketch(ModelDoc2 model, string name, double length)
    {
        model.ClearSelection2(true);
        var manager = model.SketchManager;
        try
        {
            manager.Insert3DSketch(true);
            try
            {
                manager.AddToDB = true;
                try
                {
                    var line = manager.CreateLine(0, length, 0, length, length, 0);
                    Require(line is not null, "Could not create the fixture sketch segment.");
                    ComObjects.Release(line);
                }
                finally { manager.AddToDB = false; }
            }
            finally { manager.Insert3DSketch(true); }
        }
        finally { ComObjects.Release(manager); }
        var feature = model.FeatureByPositionReverse(0) as Feature ??
            throw new InvalidOperationException("The fixture sketch did not appear in the feature tree.");
        try
        {
            Require(feature.GetTypeName2() == "3DProfileFeature", "The last fixture feature is not a 3D sketch.");
            feature.Name = name;
        }
        finally { ComObjects.Release(feature); }
        Require(Observe(model, [name]).Geometry == Geometry([length]), $"Fixture sketch {name} has unexpected geometry.");
    }

    private static string Geometry(IEnumerable<double> lengths) => string.Join(",", lengths.Select(length =>
        Math.Round(length, 10).ToString("R", System.Globalization.CultureInfo.InvariantCulture)));

    private static SketchState Observe(ModelDoc2 model, string[] names)
    {
        var extension = model.Extension;
        try
        {
            Require(ComObjects.AsStrings(extension.GetDependencies(false, false, false, true, false)).Length == 0,
                "The trial requires a reference-free standalone part.");
            var geometry = Geometry(names.Select(name => SketchLength(model, name)));
            return new(model.GetPathName(), model.GetTitle(), model.GetSaveFlag(), model.GetUpdateStamp(), geometry);
        }
        finally { ComObjects.Release(extension); }
    }

    internal static double SketchLength(ModelDoc2 model, string name)
    {
        var feature = ((PartDoc)model).FeatureByName(name) as Feature ??
            throw new InvalidOperationException($"Missing fixture feature {name}.");
        try
        {
            var sketch = feature.GetSpecificFeature2() as Sketch;
            try
            {
                var segments = ComObjects.AsArray(sketch?.GetSketchSegments());
                try
                {
                    if (segments is not [SketchSegment segment] || feature.GetTypeName2() != "3DProfileFeature")
                        throw new InvalidOperationException($"Unexpected geometry in {name}: {feature.GetTypeName2()}, {segments.Length} segments.");
                    return segment.GetLength();
                }
                finally
                {
                    foreach (var item in segments)
                        ComObjects.Release(item);
                }
            }
            finally { ComObjects.Release(sketch); }
        }
        finally { ComObjects.Release(feature); }
    }

    private sealed record SketchState(string Path, string Title, bool Dirty, int Stamp, string Geometry);

    private static void Require(bool condition, string error)
    {
        if (!condition)
            throw new InvalidOperationException(error);
    }
}
#endif
