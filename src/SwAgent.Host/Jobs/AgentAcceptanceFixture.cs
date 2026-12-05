#if DEBUG
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Disposable input preparation and independent reopen observations for Phase E acceptance.</summary>
internal static partial class AgentAcceptanceFixture
{
    internal const string Job = "phaseEFixture";

    internal static JsonObject Run(AttachedInstance instance, InstanceState state, HiddenDoc<ModelDoc2> hidden,
        string fixtureInstance, JsonElement payload, Func<string, Func<FrameInputHold, JsonObject>, JsonObject> withHold, CancellationToken cancel)
    {
        var args = new Payload(payload, Job);
        var action = args.RequiredString("action");
        var pid = args.RequiredInt("pid", 1, int.MaxValue);
        var started = DateTimeOffset.Parse(args.RequiredString("started"), CultureInfo.InvariantCulture);
        var path = args.RequiredString("path");
        var feature = args.OptionalString("feature");
        var sha256 = args.OptionalString("sha256");
        args.RejectUnknown();
        if (instance.Pid != pid || instance.Started != started || instance.App is not ISldWorks app)
            throw new ArgumentException("The acceptance fixture requires the exact pinned SolidWorks process generation.");
        if (InteractivePrecheck.FindBusy(app, pid) is { } busy)
            throw new WritePreflight.BusyException($"SolidWorks cannot be inspected right now: {busy}");
        cancel.ThrowIfCancellationRequested();
        return action switch
        {
            "openBystander" when feature is null && sha256 is null => withHold(path, hold => OpenBystander(app, path, hold, cancel)),
            "importReference" when feature is null && sha256 is null =>
                withHold(path, hold => ImportReference(app, state.Journal, path, hold, cancel)),
            "sampleOpen" when feature is null && sha256 is null => SampleOpen(app, path),
            "observeSaveSetGearDrift" when feature is null && sha256 is null => ObserveSaveSetGearDrift(app, fixtureInstance, path),
            "showFixture" when feature is null && sha256 is null =>
                withHold(path, hold => ShowFixture(app, path, hold)),
            "inspectLoft" when !string.IsNullOrWhiteSpace(feature) && sha256 is null => InspectLoft(app, hidden, path, feature, cancel),
            "inspectCoordinate" when !string.IsNullOrWhiteSpace(feature) && sha256 is null =>
                InspectCoordinate(app, hidden, path, feature, cancel),
            "reopenSavedAssembly" when feature is { Length: > 0 } && sha256 is { Length: 64 } && sha256.All(char.IsAsciiHexDigit) =>
                withHold(path, hold => ReopenSavedAssembly(app, hidden, fixtureInstance, path, sha256, feature, hold, cancel)),
            "stageU2AssemblyInputs" when feature is null && sha256 is null =>
                withHold(path, hold => StageU2AssemblyInputs(app, fixtureInstance, path, hold, cancel)),
            "populateU2Assembly" when feature is { Length: > 0 } && sha256 is { Length: 64 } && sha256.All(char.IsAsciiHexDigit) =>
                withHold(path, hold => PopulateU2Assembly(app, hidden, fixtureInstance, path, sha256, feature, hold, cancel)),
            "prepareR3HeavyTemplates" when feature is { Length: > 0 } && sha256 is null =>
                withHold(path, hold => PrepareR3HeavyTemplates(app, instance, fixtureInstance, path, feature, hold, cancel)),
            "prepareU2StyleAssembly" when feature is null && sha256 is null =>
                withHold(path, hold => PrepareU2StyleAssembly(app, fixtureInstance, path, pid, started, hold, cancel)),
            "observeU2StyleAssembly" when feature is null && sha256 is null =>
                withHold(path, hold => ObserveU2StyleAssembly(app, fixtureInstance, path, hold, cancel)),
            "measureProtectedAssembly" when feature is { Length: > 0 } && sha256 is { Length: 64 } && sha256.All(char.IsAsciiHexDigit) =>
                withHold(path, hold => MeasureProtectedAssembly(app, fixtureInstance, path, sha256, feature, hold, cancel)),
            "observeProtectedAssembly" when feature is { Length: > 0 } && sha256 is { Length: 64 } && sha256.All(char.IsAsciiHexDigit) =>
                withHold(path, hold => MeasureProtectedAssembly(app, fixtureInstance, path, sha256, feature, hold, cancel, observeOnly: true)),
            "closeSaveSetPart" when feature is null && sha256 is { Length: 64 } && sha256.All(char.IsAsciiHexDigit) =>
                withHold(path, hold => CloseSaveSetPart(app, fixtureInstance, path, sha256, hold)),
            "measureOwnedSplineSave" when feature is { Length: > 0 } && sha256 is null =>
                withHold(path, hold => MeasureOwnedSplineSave(app, fixtureInstance, feature, path, hold, cancel)),
            "closeSavedStudy" when feature is null && sha256 is { Length: 64 } && sha256.All(char.IsAsciiHexDigit) =>
                withHold(path, hold => CloseSavedStudy(app, path, sha256, hold)),
            _ => throw new ArgumentException("Unknown Phase E acceptance fixture action or unexpected feature argument."),
        };
    }

    private static JsonObject ShowFixture(ISldWorks app, string target, FrameInputHold hold)
    {
        using var live = AgentDocuments.Resolve(app, target);
        var expected = live.State;
        var title = Path.GetFileNameWithoutExtension(expected.Title);
        var inventory = AgentDocuments.Inventory(app);
        if (live.Model is not PartDoc || inventory is not [var only] || only != expected ||
            !title.StartsWith("swagent-phase-e-", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Showing a fixture requires the sole exact disposable Phase E scratch part.");
        var folder = Path.Combine(Path.GetTempPath(), title);
        var native = Path.Combine(folder, title + ".sldprt");
        var step = Path.Combine(folder, title + ".step");
        var stp = Path.Combine(folder, title + ".stp");
        if (expected.Path.Length == 0 ? !File.Exists(step) && !File.Exists(stp) :
            !new[] { native, step, stp }.Any(path => PathIdentity.Comparer.Equals(path, expected.Path) && File.Exists(path)))
            throw new IOException("The imported or saved fixture cannot be traced to a worker scratch file.");

        if (!hold.IsHolding)
            throw new IOException("SolidWorks input was released before showing the scratch fixture.");
        app.Visible = true;
        app.DocumentVisible(true, (int)swDocumentTypes_e.swDocPART);
        live.Model.Visible = true;
        var after = AgentDocuments.Observe(app, live.Model);
        if (!hold.IsHolding || !app.Visible || !after.Visible || after != expected with { Visible = true })
            throw new IOException($"The dedicated frame or fixture visibility could not be verified. Frame visible={app.Visible}, " +
                $"document visible={after.Visible}, identity unchanged={after.DocumentRef == expected.DocumentRef}.");
        return SampleOpen(app, after.DocumentRef);
    }

    private static JsonObject OpenBystander(ISldWorks app, string source, FrameInputHold hold, CancellationToken cancel)
    {
        ClosedNeutralImport.RequireEmpty(app);
        source = WritePreflight.ResolveDeclaredPath(source, "The disposable native bystander source");
        if (!ClosedStepPlan.IsPartLeaf(Path.GetFileName(source)))
            throw new ArgumentException("The bystander source must be a local native SolidWorks part.");
        var copy = MakeScratchCopy(source);
        cancel.ThrowIfCancellationRequested();
        if (!hold.IsHolding)
            throw new IOException("SolidWorks input was released before opening the scratch bystander.");
        int errors = 0, warnings = 0;
        var opened = app.OpenDoc6(copy, (int)swDocumentTypes_e.swDocPART, (int)swOpenDocOptions_e.swOpenDocOptions_Silent,
            "", ref errors, ref warnings);
        try
        {
            if (errors != 0 || opened is not ModelDoc2 model)
                throw new IOException($"SolidWorks could not open the disposable bystander ({errors}/{warnings}).");
            var observed = AgentDocuments.Observe(app, model);
            if (!observed.Visible && PathIdentity.Comparer.Equals(observed.Path, copy))
            {
                _ = ShowFixture(app, observed.DocumentRef, hold);
                observed = AgentDocuments.Observe(app, model);
            }
            if (observed.Dirty && PathIdentity.Comparer.Equals(observed.Path, copy) && AgentDocuments.Inventory(app).Length == 1)
            {
                SaveScratchBystander(model, copy, hold, cancel);
                observed = AgentDocuments.Observe(app, model);
            }
            var count = AgentDocuments.Inventory(app).Length;
            if (observed.Dirty || !observed.Visible || !PathIdentity.Comparer.Equals(observed.Path, copy) || count != 1)
                throw new IOException($"Bystander did not open as the sole clean visible scratch part. Actual path '{observed.Path}', " +
                    $"expected '{copy}', dirty={observed.Dirty}, visible={observed.Visible}, open count={count}, errors={errors}, warnings={warnings}.");
            _ = AgentDocuments.Own(app, "development-bystander", observed, () => hold.IsHolding, cancel);
            return new JsonObject
            {
                ["document"] = JsonSerializer.SerializeToNode(observed, JsonSerializerOptions.Web),
                ["copyPath"] = copy,
                ["diskSha256"] = FileFingerprint.Read(copy).Sha256,
                ["warnings"] = warnings,
            };
        }
        finally { ComObjects.Release(opened); }
    }

    private static void SaveScratchBystander(ModelDoc2 model, string path, FrameInputHold hold, CancellationToken cancel)
    {
        var original = FileFingerprint.Read(path);
        var archive = Path.Combine(Path.GetDirectoryName(path)!, "before-upgrade.sldprt");
        ClosedPartSnapshot.Copy(path, archive);
        if (FileFingerprint.Read(archive).Sha256 != original.Sha256 || FileFingerprint.Read(path) != original)
            throw new IOException("The scratch bystander's native backup could not be verified.");
        cancel.ThrowIfCancellationRequested();
        if (!hold.IsHolding || !PathIdentity.Comparer.Equals(model.GetPathName(), path))
            throw new IOException("The scratch bystander changed before the native save. Both copies were retained.");
        int errors = 0, warnings = 0;
        if (!model.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings) || errors != 0 ||
            model.GetSaveFlag() || FileFingerprint.Read(path).Length == 0 || FileFingerprint.Read(archive).Sha256 != original.Sha256)
            throw new IOException($"The scratch bystander could not be saved and verified ({errors}/{warnings}).");
    }

    private static JsonObject CloseSavedStudy(ISldWorks app, string target, string sha256, FrameInputHold hold)
    {
        using var live = AgentDocuments.Resolve(app, target);
        var expected = live.State;
        if (live.Model is not PartDoc || !expected.Visible || expected.Dirty || expected.Path.Length == 0 ||
            !AgentDocuments.IsOriginatingDocument(expected.DocumentRef))
            throw new IOException("Close requires a worker-owned saved visible part with no unsaved changes.");
        var disk = FileFingerprint.Read(expected.Path);
        if (!StringComparer.OrdinalIgnoreCase.Equals(disk.Sha256, sha256))
            throw new IOException("The saved study no longer matches the expected disk SHA-256.");
        var inventory = AgentDocuments.Inventory(app);
        if (inventory.Any(document => document.Type != (int)swDocumentTypes_e.swDocPART))
            throw new IOException("The fixture tool cannot exclude assembly or drawing dependencies.");
        AgentDocuments.RequireUniqueCloseAlias(inventory, expected);
        if (!hold.IsHolding || AgentDocuments.Observe(app, live.Model) != expected)
            throw new IOException("The saved study changed before the close and was retained.");
        app.CloseDoc(expected.Title);
        if (!inventory.Where(document => document.DocumentRef != expected.DocumentRef).ToHashSet()
                .SetEquals(AgentDocuments.Inventory(app)) || FileFingerprint.Read(expected.Path) != disk)
            throw new IOException("SolidWorks did not verify the exact saved fixture close.");
        return new JsonObject { ["closed"] = expected.DocumentRef, ["nativePath"] = expected.Path, ["diskSha256"] = disk.Sha256 };
    }

    private static JsonObject ImportReference(ISldWorks app, WorkerJournal journal, string source,
        FrameInputHold hold, CancellationToken cancel)
    {
        ClosedNeutralImport.RequireEmpty(app);
        source = WritePreflight.ResolveDeclaredPath(source, "The disposable STEP reference source");
        if (!ClosedStepPlan.IsStepLeaf(Path.GetFileName(source)))
            throw new ArgumentException("The reference source must be a local STEP file.");
        var copy = MakeScratchCopy(source);
        var before = FileFingerprint.Read(copy);
        var preferences = new JournaledPreferences(new SldWorksSettings(app), journal);
        const int interconnect = (int)swUserPreferenceToggle_e.swMultiCAD_Enable3DInterconnect;
        const int maintainLinks = (int)swUserPreferenceToggle_e.swMultiCAD_3DInterconnectMaintainLinks;
        var disabled = PreferenceEntry.ToJson(false);
        ModelDoc2? model = null;
        try
        {
            preferences.With(PreferenceType.Toggle, interconnect, disabled, () =>
                preferences.With(PreferenceType.Toggle, maintainLinks, disabled, LoadReference, cancel), cancel);
            var observed = AgentDocuments.Observe(app, model!);
            var inventory = AgentDocuments.Inventory(app);
            var unsaved = observed.Path.Length == 0 || PathIdentity.Comparer.Equals(observed.Path, copy);
            if (!hold.IsHolding || model is not PartDoc || !unsaved || !observed.Visible ||
                inventory is not [var only] || only != observed || FileFingerprint.Read(copy) != before)
                throw new IOException($"STEP import did not leave the exact visible unsaved reference open. " +
                    $"Opened: {JsonSerializer.Serialize(observed, JsonSerializerOptions.Web)}. " +
                    $"Inventory: {JsonSerializer.Serialize(inventory, JsonSerializerOptions.Web)}. Scratch source: '{copy}'. Input held: {hold.IsHolding}.");
            if (!observed.Dirty)
                model.SetSaveFlag();
            var sample = SampleOpen(app, observed.DocumentRef);
            if (sample["document"]?["dirty"]?.GetValue<bool>() != true)
                throw new IOException("The imported reference did not report unsaved work.");
            sample["sourceCopy"] = copy;
            sample["sourceSha256"] = before.Sha256;
            return sample;
        }
        finally { ComObjects.Release(model); }

        void LoadReference()
        {
            ClosedNeutralImport.RequireEmpty(app);
            if (!hold.IsHolding)
                throw new IOException("SolidWorks input was released before importing the reference.");
            var data = app.GetImportFileData(copy);
            try
            {
                if (data is not ImportStepData options)
                    throw new IOException("SolidWorks did not supply STEP import settings.");
                options.MapConfigurationData = false;
                var errors = 0;
                model = app.LoadFile4(copy, "r", data, ref errors) as ModelDoc2;
                if (model is null || errors != 0)
                    throw new IOException($"SolidWorks could not import the disposable STEP reference ({errors}).");
            }
            finally { ComObjects.Release(data); }
        }
    }

    private static JsonObject SampleOpen(ISldWorks app, string target)
    {
        using var live = AgentDocuments.Resolve(app, target);
        var evidence = ReadGeometry(live.Model);
        if (AgentDocuments.Observe(app, live.Model) != live.State)
            throw new IOException("The open fixture changed while it was sampled.");
        evidence["document"] = JsonSerializer.SerializeToNode(live.State, JsonSerializerOptions.Web);
        return evidence;
    }

    private static JsonObject InspectLoft(ISldWorks app, HiddenDoc<ModelDoc2> hidden, string path,
        string featureName, CancellationToken cancel)
    {
        path = WritePreflight.ResolveDeclaredPath(path, "The closed loft result");
        if (!ClosedStepPlan.IsPartLeaf(Path.GetFileName(path)))
            throw new ArgumentException("The loft result must be a saved native SolidWorks part.");
        var disk = FileFingerprint.Read(path);
        var inventory = AgentDocuments.Inventory(app);
        var result = hidden.With(path, model =>
        {
            if (model is not PartDoc part)
                throw new IOException("The reopened loft result is not a native part.");
            var feature = part.FeatureByName(featureName);
            try
            {
                if (feature is not Feature loft || loft.GetTypeName2() != "Blend")
                    throw new IOException($"The reopened native part does not contain a solid loft named '{featureName}'.");
                var definition = loft.GetDefinition();
                try
                {
                    if (definition is null)
                        throw new IOException($"SolidWorks did not expose feature data for the native loft '{featureName}'.");
                    var evidence = ReadGeometry(model);
                    if (evidence["solidCount"]!.GetValue<int>() != 1 || evidence["sheetCount"]!.GetValue<int>() != 0)
                        throw new IOException("The reopened native loft does not have exactly one solid and no sheets.");
                    evidence["feature"] = loft.Name;
                    evidence["featureType"] = loft.GetTypeName2();
                    evidence["featureDataAvailable"] = true;
                    return evidence;
                }
                finally { ComObjects.Release(definition); }
            }
            finally { ComObjects.Release(feature); }
        }, cancel);
        if (!inventory.ToHashSet().SetEquals(AgentDocuments.Inventory(app)) || FileFingerprint.Read(path) != disk)
            throw new IOException("The native reopen changed the visible document inventory or the saved result.");
        result["nativePath"] = path;
        result["diskSha256"] = disk.Sha256;
        return result;
    }

    private static JsonObject InspectCoordinate(ISldWorks app, HiddenDoc<ModelDoc2> hidden,
        string path, string name, CancellationToken cancel)
    {
        path = WritePreflight.ResolveDeclaredPath(path, "The coordinate system fixture");
        var disk = FileFingerprint.Read(path);
        var inventory = AgentDocuments.Inventory(app);
        var open = inventory.SingleOrDefault(state => PathIdentity.Comparer.Equals(state.Path, path));
        JsonObject result;
        if (open is null)
            result = hidden.With(path, Read, cancel);
        else
        {
            using var live = AgentDocuments.Resolve(app, open.DocumentRef);
            result = Read(live.Model);
            result["document"] = JsonSerializer.SerializeToNode(live.State, JsonSerializerOptions.Web);
        }
        if (!inventory.ToHashSet().SetEquals(AgentDocuments.Inventory(app)) || FileFingerprint.Read(path) != disk)
            throw new IOException("Inspecting the coordinate system changed the document inventory or disk state.");
        result["diskSha256"] = disk.Sha256;
        return result;

        JsonObject Read(ModelDoc2 model)
        {
            cancel.ThrowIfCancellationRequested();
            if (model is not PartDoc part)
                throw new IOException("Coordinate system inspection requires a native part.");
            var evidence = ReadGeometry(model);
            var depth = model.Parameter("D1@Boss-Extrude1");
            try
            {
                if ((depth as Dimension)?.GetSystemValue3((int)swInConfigurationOpts_e.swThisConfiguration, null)
                    is double[] { Length: > 0 } values)
                    evidence["depthMetres"] = values[0];
            }
            finally { ComObjects.Release(depth); }
            var feature = part.FeatureByName(name);
            var extension = model.Extension;
            MathTransform? transform = null;
            try
            {
                if (feature is Feature coordinate)
                {
                    evidence["feature"] = coordinate.Name;
                    evidence["featureType"] = coordinate.GetTypeName2();
                    transform = extension.GetCoordinateSystemTransformByName(coordinate.Name);
                    evidence["transform"] = JsonSerializer.SerializeToNode(transform?.ArrayData as double[]);
                }
                return evidence;
            }
            finally
            {
                ComObjects.Release(transform);
                ComObjects.Release(extension);
                ComObjects.Release(feature);
            }
        }
    }

    private static JsonObject ReadGeometry(ModelDoc2 model)
    {
        if (model is not PartDoc part)
            throw new IOException("Geometry evidence requires a native part.");
        var solids = ComObjects.AsArray(part.GetBodies2((int)swBodyType_e.swSolidBody, false));
        var sheets = ComObjects.AsArray(part.GetBodies2((int)swBodyType_e.swSheetBody, false));
        var extension = model.Extension;
        try
        {
            var mass = extension.GetMassProperties2(1, out var status, false) as double[];
            var volume = mass is { Length: > 3 } && status == (int)swMassPropertiesStatus_e.swMassPropertiesStatus_OK
                ? mass[3] : (double?)null;
            var bounds = solids is [Body2 solid] ? solid.GetBodyBox() as double[] : null;
            return new JsonObject
            {
                ["solidCount"] = solids.Length,
                ["sheetCount"] = sheets.Length,
                ["volumeM3"] = volume,
                ["boundsM"] = JsonSerializer.SerializeToNode(bounds),
                ["featureCount"] = model.GetFeatureCount(),
            };
        }
        finally
        {
            ComObjects.Release(extension);
            foreach (var body in solids.Concat(sheets))
                ComObjects.Release(body);
        }
    }

    private static string MakeScratchCopy(string source)
    {
        var before = FileFingerprint.Read(source);
        var folder = Directory.CreateTempSubdirectory("swagent-phase-e-");
        var copy = Path.Combine(folder.FullName, folder.Name + Path.GetExtension(source));
        ClosedPartSnapshot.Copy(source, copy);
        var scratch = FileFingerprint.Read(copy);
        if (scratch.Identity == before.Identity || scratch.Sha256 != before.Sha256 || FileFingerprint.Read(source) != before)
            throw new IOException("The disposable scratch file does not match its source.");
        return copy;
    }
}
#endif
