#if HOLD_OFF_PROBE && CLOSED_RECIPE_PORT_CANDIDATE
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static partial class ClosedRecipePortProbe
{
    private const string OpenSplitDimension = "D1@Boss-Extrude1";
    private static readonly double[] SplitExtrusionBounds = [0, 0, 0, .04, .02, .020];

    private static string AuthorSimpleSplitSource(ISldWorks app, OutputDirectory directory, Func<bool> holding, CancellationToken cancel)
    {
        var template = app.GetDocumentTemplate((int)swDocumentTypes_e.swDocPART, "", 0, 0, 0);
        var templateState = LivePartWritePreflight.ReadFile(template);
        const string leaf = "single-extrusion.SLDPRT";
        var path = Path.Combine(directory.Path, leaf);
        using var ui = new UiDocumentScope();
        RequireHold();
        if (ui.Inventory(app).Length != 0 || directory.Find(leaf) is not null ||
            LivePartWritePreflight.ReadFile(template) != templateState)
            throw new IOException("The disposable template, destination or exact test generation changed.");
        var newDocument = app.NewDocument(template, 0, 0, 0);
        try
        {
            if (newDocument is not ModelDoc2 model || model is not PartDoc || !model.Visible)
                throw new IOException("The stock template did not create one visible part.");
            var original = ui.Identify(model);
            RequireOwned(original);
            if (original.Path.Length != 0 || ComObjects.AsStrings(model.GetConfigurationNames()) is not ["Default"])
                throw new IOException("The new disposable part is outside the stock Default profile.");
            MeasurementFixtureJob.Extrude(model, SplitExtrusionBounds);
            RequireOwned(original);
            if (!model.EditRebuild3() || !LivePartDimension.SameValue(ReadNamedDepth(model, "Default"), .020) ||
                directory.Find(leaf) is not null || Path.Exists(path))
                throw new IOException("The single extrusion or its vacant path could not be verified.");
            var extension = model.Extension;
            try
            {
                RequireOwned(original);
                if (directory.Find(leaf) is not null || Path.Exists(path))
                    throw new IOException("The exact fixture destination became occupied before saving.");
                int errors = 0, warnings = 0;
                if (!extension.SaveAs3(path, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                    (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref errors, ref warnings) ||
                    errors != 0 || warnings != 0)
                    throw new IOException($"The new simple fixture did not save cleanly ({errors}/{warnings}).");
            }
            finally { ComObjects.Release(extension); }
            var saved = ui.Identify(model);
            RequireOwned(saved);
            if (saved.Identity != original.Identity || !PathIdentity.Comparer.Equals(path, saved.Path) || model.GetSaveFlag() ||
                !LivePartDimension.SameValue(ReadNamedDepth(model, "Default"), .020) ||
                LivePartWritePreflight.ReadFile(template) != templateState)
                throw new IOException("The exact new simple fixture or its original template could not be verified.");
            var disk = LivePartWritePreflight.ReadFile(path);
            RequireOwned(saved);
            app.QuitDoc(path);
            if (ui.Inventory(app).Length != 0 || LivePartWritePreflight.ReadFile(path) != disk)
                throw new IOException("The exact simple fixture did not close cleanly with stable saved bytes.");
            return path;

            void RequireOwned(UiDocument expected)
            {
                RequireHold();
                if (ui.Inventory(app) is not [var sole] || sole != expected || ui.Active(app) != expected || ui.Identify(model) != expected)
                    throw new IOException("The exact new disposable part is no longer the sole owned active document.");
            }
        }
        finally { ComObjects.Release(newDocument); }

        void RequireHold()
        {
            cancel.ThrowIfCancellationRequested();
            directory.RequireCurrent();
            if (!holding())
                throw new IOException("Authoring the disposable simple split fixture requires held input.");
        }
    }

    private static JsonObject MeasureOpenMaster(ISldWorks app, string path, CancellationToken cancel)
    {
        using var ui = new UiDocumentScope();
        var candidate = app.GetOpenDocumentByName(path);
        try
        {
            if (candidate is not ModelDoc2 model || !model.Visible || model.IsOpenedReadOnly() ||
                ui.Inventory(app) is not [var only] || !PathIdentity.Comparer.Equals(only.Path, path) ||
                ui.Identify(model) != only || ui.Active(app) != only)
                throw new IOException("The independent measurement did not find the sole visible active disposable master.");
            var state = ReadModelState.Capture(model, full: true, cancel);
            var view = model.ActiveView as ModelView;
            long window;
            try { window = view?.GetViewHWndx64() ?? 0; }
            finally { ComObjects.Release(view); }
            if (window == 0)
                throw new IOException("The independent measurement did not establish the visible master viewport.");
            return new JsonObject
            {
                ["window"] = window,
                ["configuration"] = state.Configuration,
                ["stamp"] = state.Stamp,
                ["dirty"] = state.Dirty,
                ["contentSha256"] = ClosedPartEditAct.ReadSolidContentHash(model, cancel),
                ["defaultDepth"] = ReadNamedDepth(model, "Default"),
                ["longDepth"] = ReadNamedDepth(model, "Long"),
            };
        }
        finally { ComObjects.Release(candidate); }
    }

    internal static JsonObject VerifyRetainedSplitArchives(ISldWorks app, DataRoot data, JsonElement args,
        HiddenDoc<ModelDoc2> hidden, CancellationToken cancel)
    {
        var fixture = RequireSplit(args);
        var change = args.GetProperty("change").GetString();
        if (change?.StartsWith("c_", StringComparison.Ordinal) != true || !JobId.TryParse("j_" + change[2..], out _))
            throw new ArgumentException("The exact retained split change ID is required.");
        var before = MeasureOpenMaster(app, fixture.Master, cancel);
        using var group = ClosedFileSetRecovery.OpenGroup(data, change);
        var saved = Read("backup.SLDPRT", .020, .032, fixture.MasterDisk.Sha256);
        var live = Read("open-master-capture.SLDPRT", .024, .037, expectedHash: null);
        if (!JsonNode.DeepEquals(before, MeasureOpenMaster(app, fixture.Master, cancel)) ||
            LivePartWritePreflight.ReadFile(fixture.Master) != fixture.MasterDisk)
            throw new IOException("The exact visible and saved master did not survive independent archive reopen.");
        return new JsonObject { ["saved"] = saved, ["live"] = live };

        JsonObject Read(string leaf, double expectedDefault, double expectedLong, string? expectedHash)
        {
            using var pinned = group.OpenForBackup(leaf);
            if (expectedHash is not null && pinned.State.Sha256 != expectedHash)
                throw new IOException("The retained saved archive differs from the original master disk.");
            var depths = hidden.With(Path.Combine(group.Path, leaf), model =>
            {
                if (model.Visible || !model.IsOpenedReadOnly() || model.GetSaveFlag() ||
                    !ComObjects.AsStrings(model.GetConfigurationNames()).Order(StringComparer.Ordinal).SequenceEqual(fixture.Names.Order(StringComparer.Ordinal)))
                    throw new IOException("A retained split archive did not reopen as an independent clean read-only copy.");
                return (Default: ReadNamedDepth(model, "Default"), Long: ReadNamedDepth(model, "Long"));
            }, cancel, allowedOpenWarnings: 0);
            if (pinned.ReadCurrentState() != pinned.State || !LivePartDimension.SameValue(depths.Default, expectedDefault) ||
                !LivePartDimension.SameValue(depths.Long, expectedLong))
                throw new IOException("A retained split archive changed or did not reproduce both expected depths.");
            return new JsonObject { ["defaultDepth"] = depths.Default, ["longDepth"] = depths.Long, ["sha256"] = pinned.State.Sha256 };
        }
    }

    internal static JsonObject ProbeOpenSplit(ISldWorks app, JsonElement args, HiddenDoc<ModelDoc2> hidden,
        HiddenDoc<ModelDoc2> writable, Func<bool> holding, CancellationToken cancel)
    {
        var fixture = RequireSplit(args);
        var initial = SplitState(app, fixture, cancel);
        using var work = OutputDirectory.Pin(fixture.Work, fixture.WorkIdentity);
        using var stage = work.CreateChild("open-master-stage");
        var capturePath = Path.Combine(work.Path, "open-master-capture.SLDPRT");
        var outputs = ConfigurationSplitOutputs.Plan(Path.GetFileNameWithoutExtension(fixture.Master),
            ConfigurationSplitOutputs.DefaultFormat, fixture.Names);
        var evidence = new JsonObject { ["initial"] = initial, ["capture"] = capturePath, ["privateStage"] = stage.Path };
        using var ui = new UiDocumentScope();
        cancel.ThrowIfCancellationRequested();
        if (!holding())
            throw new IOException("The disposable open split requires held input for setup and teardown.");
        var errors = 0;
        var warnings = 0;
        var opened = app.OpenDoc6(fixture.Master, (int)swDocumentTypes_e.swDocPART,
            (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "Default", ref errors, ref warnings);
        try
        {
            if (opened is not ModelDoc2 model || model is not PartDoc || errors != 0 || warnings != 0 ||
                !model.Visible || model.IsOpenedReadOnly() || !PathIdentity.Comparer.Equals(model.GetPathName(), fixture.Master))
                throw new IOException($"Could not open the exact generated master ({errors}/{warnings}).");
            var identity = ui.Identify(model);
            if (ui.Active(app) != identity || ui.Inventory(app) is not [var sole] || sole != identity ||
                model.GetSaveFlag() || !LivePartDimension.SameValue(ReadNamedDepth(model, "Default"), .020) ||
                !LivePartDimension.SameValue(ReadNamedDepth(model, "Long"), .032))
                throw new IOException("The open split master does not match the exact closed 20/32 mm fixture.");
            using var unchangedDisk = FileWriteObservation.Arm([fixture.Master], cancel);
            unchangedDisk.CaptureBaseline(cancel);
            if (!SetNamedDepth(model, "Default", .024) || !SetNamedDepth(model, "Long", .037) || !model.EditRebuild3())
                throw new IOException("The exact disposable master did not acquire its two unsaved dimensions.");
            var baseline = ReadModelState.Capture(model, full: true, cancel);
            var expected = new Dictionary<string, double>(StringComparer.Ordinal) { ["Default"] = .024, ["Long"] = .037 };
            var visibleHash = ClosedPartEditAct.ReadSolidContentHash(model, cancel);
            if (!baseline.Dirty || baseline.Configuration != "Default")
                throw new IOException("The live configuration control did not keep Default active and dirty.");
            RequireMaster();
            evidence["liveConfiguration"] = baseline.Configuration;
            evidence["liveUpdateStamp"] = baseline.Stamp;
            evidence["liveContentSha256"] = visibleHash;
            evidence["liveDepths"] = JsonSerializer.SerializeToNode(expected, JsonSerializerOptions.Web);
            if (args.TryGetProperty("leaveOpenForPublicSplit", out var leaveOpen) && leaveOpen.ValueKind == JsonValueKind.True)
            {
                if (unchangedDisk.Verify(cancel).Count != 0)
                    throw new IOException("The original fixture file changed during public split setup.");
                evidence["masterState"] = JsonSerializer.SerializeToNode(fixture.MasterDisk, JsonSerializerOptions.Web);
                return evidence;
            }
            LiveStepSource.SaveNativeCopy(model, capturePath);
            var captured = LivePartWritePreflight.ReadFile(capturePath);
            RequireMaster();
            using var backup = work.OpenForBackup(Path.GetFileName(capturePath));
            if (StepOutputInventory.Wire(backup.State.Identity) != captured.Identity || backup.State.Sha256 != captured.Sha256 ||
                captured.Identity == fixture.MasterDisk.Identity)
                throw new IOException("The private master capture is not an independent exact file.");
            hidden.With(capturePath, copy =>
            {
                if (KitReader.ActiveConfigurationOf(copy, DocType.Part) != baseline.Configuration ||
                    ClosedPartEditAct.ReadSolidContentHash(copy, cancel) != visibleHash ||
                    expected.Any(item => !LivePartDimension.SameValue(ReadNamedDepth(copy, item.Key), item.Value)))
                    throw new IOException("The private native capture did not preserve the active and inactive unsaved dimensions.");
                return 0;
            }, cancel, allowedOpenWarnings: 0);
            evidence["captureVerified"] = true;
            evidence["captureState"] = JsonSerializer.SerializeToNode(captured, JsonSerializerOptions.Web);
            var parts = ClosedPartConfigurationSplit.Stage(capturePath, stage, outputs, hidden, writable, RequireMaster, cancel);
            var verified = new JsonObject();
            foreach (var part in parts)
            {
                var path = Path.Combine(stage.Path, part.Leaf);
                var depth = hidden.With(path, copy => ReadNamedDepth(copy, part.Configuration), cancel, allowedOpenWarnings: 0);
                if (!LivePartDimension.SameValue(depth, expected[part.Configuration]))
                    throw new IOException("A privately split configuration does not match its unsaved source value.");
                verified[part.Configuration] = depth;
            }
            RequireMaster();
            if (unchangedDisk.Verify(cancel).Count != 0 || LivePartWritePreflight.ReadFile(capturePath) != captured ||
                ui.Inventory(app) is not [var only] || only != identity ||
                ClosedPartEditAct.ReadSolidContentHash(model, cancel) != visibleHash)
                throw new IOException("The live master, capture or session changed before exact cleanup.");
            CreatedPartWrite.ResolveCloseTitle([identity], identity);
            RequireMaster();
            app.CloseDoc(identity.Title);
            if (ui.Inventory(app).Length != 0)
                throw new IOException("The exact test-owned master did not close.");
            evidence["verified"] = true;
            evidence["depths"] = verified;
            evidence["masterState"] = JsonSerializer.SerializeToNode(fixture.MasterDisk, JsonSerializerOptions.Web);
            evidence["after"] = SplitState(app, fixture, cancel);
            return evidence;

            void RequireMaster()
            {
                cancel.ThrowIfCancellationRequested();
                stage.RequireCurrent();
                var inventory = ui.Inventory(app);
                var active = ui.Active(app);
                if (!holding() || !inventory.Contains(identity) || inventory.Length > 2 ||
                    inventory.Any(item => item != identity && !IsPrivateFixture(item)) ||
                    (active != identity && (active is null || !inventory.Contains(active) || !IsPrivateFixture(active))) ||
                    !baseline.SameAs(ReadModelState.Capture(model, full: true, cancel)) ||
                    expected.Any(item => !LivePartDimension.SameValue(ReadNamedDepth(model, item.Key), item.Value)) ||
                    LivePartWritePreflight.ReadFile(fixture.Master) != fixture.MasterDisk)
                    throw new IOException("The original live master or exact private inventory changed.");
            }

            bool IsPrivateFixture(UiDocument candidate)
            {
                if (candidate.Path != capturePath && !outputs.Any(row => candidate.Path == Path.Combine(stage.Path, row.Leaf)))
                    return false;
                var doc = app.GetOpenDocumentByName(candidate.Path);
                try { return doc is ModelDoc2 item && !item.Visible && ui.Identify(item) == candidate; }
                finally { ComObjects.Release(doc); }
            }
        }
        catch (Exception error) when (error is IOException or COMException or InvalidOperationException or OperationCanceledException)
        {
            evidence["verified"] = false;
            evidence["failure"] = error.Message;
            evidence["retainedDocumentCount"] = app.GetDocumentCount();
            return evidence;
        }
        finally { ComObjects.Release(opened); }
    }

    private static double ReadNamedDepth(ModelDoc2 model, string configuration)
    {
        var parameter = model.Parameter(OpenSplitDimension);
        try
        {
            if (parameter is not Dimension dimension ||
                dimension.GetSystemValue3((int)swInConfigurationOpts_e.swSpecifyConfiguration, new[] { configuration })
                    is not double[] { Length: 1 } value || !double.IsFinite(value[0]))
                throw new IOException($"The exact depth in configuration '{configuration}' could not be measured without activating it.");
            return value[0];
        }
        finally { ComObjects.Release(parameter); }
    }

    private static bool SetNamedDepth(ModelDoc2 model, string configuration, double value)
    {
        var parameter = model.Parameter(OpenSplitDimension);
        try
        {
            return parameter is Dimension dimension &&
                dimension.SetSystemValue3(value, (int)swSetValueInConfiguration_e.swSetValue_InSpecificConfigurations,
                    new[] { configuration }) == 0;
        }
        finally { ComObjects.Release(parameter); }
    }
}
#endif
