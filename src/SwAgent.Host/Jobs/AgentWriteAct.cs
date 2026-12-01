using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal sealed partial class AgentWriteAct(AgentWriteActRequest request, AttachedInstance instance, DataRoot data,
    CallerContext caller, HiddenDoc<ModelDoc2> hidden, WorkerJournal journal, FrameInputHold hold,
    Action<ChangeBoundary> boundary, Func<IKitRuntime, ModelDoc2?, ScriptParams, JsonNode?> execute,
    Action<JobFinding> report, CancellationToken cancel)
{
    private readonly ISldWorks _app = (ISldWorks)instance.App;
    private readonly AgentWritePlan _plan = request.Plan;
    private readonly JsonObject _result = new();
    private static JsonSerializerOptions Wire => AgentWritePreflight.Wire;

    internal JsonObject Run()
    {
        RequireHolding();
        Recheck();
        using var work = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
        using var live = _plan.Document is null ? null :
            AgentDocuments.Resolve(_app, _plan.Document["documentRef"]!.GetValue<string>());
        using var ui = new UiDocumentScope();
        var targetIdentity = live is null ? (Guid?)null : ui.Identify(live.Model).Identity;
        var inventory = ui.Inventory(_app);
        var initialActive = ui.Active(_app);
        var session = ClosedStepAct.CaptureSession(_app, ui, cancel);
        var protectedPaths = inventory.Where(document => document.Path.Length != 0 &&
            (_plan.Route != AgentWritePlan.LiveSave || document.Identity != targetIdentity))
            .Select(document => document.Path).Distinct(PathIdentity.Comparer).ToArray();
        using var disk = protectedPaths.Length == 0 ? null : FileWriteObservation.Arm(protectedPaths, cancel);
        disk?.CaptureBaseline(cancel);
        using var liveDiskBackup = _plan.Route != AgentWritePlan.LiveEdit || _plan.Source is not { Length: > 0 } path
            ? null
            : ClosedPartSnapshot.Capture(path, ClosedStepAct.Identity(
                _plan.Evidence["disk"]!.Deserialize<WriteFileState>(Wire)!.Identity), work.Path, cancel);
        if (liveDiskBackup is not null)
        {
            liveDiskBackup.VerifyCopies();
            report(new("backupRetained", liveDiskBackup.Backup, "The live part's separate saved-file baseline was verified."));
            _result["diskBackup"] = liveDiskBackup.Backup;
        }
        var checkpoint = live is null ? null : AgentDocuments.CaptureCheckpoint(_app, live.State, work.Path, hidden,
            () => hold.IsHolding, saveCopy: null, cancel);
        if (checkpoint is not null)
        {
            _result["checkpointId"] = checkpoint.CheckpointId;
            _result["checkpoint"] = JsonSerializer.SerializeToNode(checkpoint, Wire);
            report(new("checkpointRetained", checkpoint.CopyPath, checkpoint.CheckpointId));
            AgentDocuments.ValidateCheckpoint(_app, checkpoint);
        }
        Recheck();
        ClosedStepAct.RequireSession(_app, ui, session, cancel);
        RequireDiskUnchanged();
        var runtime = new Runtime(_app, caller, cancel);
        var parameters = Parameters(_plan);
        var reportBody = _plan.Route switch
        {
            AgentWritePlan.CreatePart => Create(),
            AgentWritePlan.LiveEdit => Edit(),
            AgentWritePlan.LiveSave => LiveSave(work, live!, checkpoint!, runtime, parameters, RequireBystanders),
            AgentWritePlan.FirstSave => FirstSave(work, live!, checkpoint!, runtime, parameters, RequireBystanders),
            AgentWritePlan.ClosedEdit or AgentWritePlan.Export =>
                Files(work, live, checkpoint, runtime, parameters, VerifyUnchangedSession),
            _ => throw new IOException("The negotiated write route is unavailable."),
        };
        RequireDiskUnchanged();
        foreach (var property in reportBody)
            _result[property.Key] = property.Value?.DeepClone();
        _result["changeId"] = request.ChangeId;
        _result["planHash"] = request.PlanHash;
        _result["stage"] = "verified";
        _result["route"] = _plan.Route;
        _result["revision"] = _plan.Revision;
        _result["recoveryPolicy"] = _plan.Request.RecoveryPolicy;
        _result["recoveryGuarantee"] = _plan.RecoveryGuarantee;
        _result["backupDir"] = work.Path;
        return _result;

        JsonObject Create()
        {
            var template = _plan.Evidence["template"]!.GetValue<string>();
            using var pinned = OutputDirectory.Pin(Path.GetDirectoryName(template)!,
                FileObjectIdentity.ReadDirectory(Path.GetDirectoryName(template)!));
            using var source = pinned.OpenForBackup(Path.GetFileName(template));
            var expected = _plan.Evidence["templateState"]!.Deserialize<WriteFileState>(Wire);
            var current = new WriteFileState(StepOutputInventory.Wire(source.State.Identity), source.State.Length, source.State.Sha256);
            if (expected != current)
                throw new IOException("The default part template changed before creation.");
            Start();
            var candidate = _app.NewDocument(template, 0, 0, 0);
            try
            {
                if (candidate is not ModelDoc2 model || model is not PartDoc || !model.Visible ||
                    ui.Identify(model) is not { Path.Length: 0 } created || inventory.Any(item => item.Identity == created.Identity))
                    throw new IOException("SolidWorks did not establish a new visible, untitled part. Inspect the open documents.");
                targetIdentity = created.Identity;
                RequireBystanders();
                if (ui.Active(_app) != created)
                    throw new IOException("The new part is not the active window.");
                var initial = AgentDocuments.Observe(_app, model);
                var artifact = AgentDocuments.Own(_app, request.ChangeId, initial, () => hold.IsHolding, cancel);
                ReportRetained(artifact, initial);
                try
                {
                    _result["result"] = ExecuteCreation(runtime, model, parameters, ui, created);
                    Verify();
                    if (runtime.Denied)
                        throw new IOException("The snippet attempted a Kit operation outside the isolated creation scope.");
                    RequireBystanders();
                    var currentState = AgentDocuments.Observe(_app, model);
                    using var observed = AgentDocuments.Resolve(_app, currentState.DocumentRef);
                    if (observed.State != currentState || currentState.DocumentRef != initial.DocumentRef ||
                        currentState.Path.Length != 0 || !currentState.Visible || ui.Active(_app)?.Identity != created.Identity)
                        throw new IOException("The created study was remapped, hidden, or replaced after execution.");
                    artifact = AgentDocuments.Own(_app, request.ChangeId, currentState, () => hold.IsHolding, cancel);
                    ReportRetained(artifact, currentState);
                    return new JsonObject
                    {
                        ["summary"] = "Created and verified an isolated untitled part.",
                        ["document"] = JsonSerializer.SerializeToNode(currentState, Wire),
                        ["artifacts"] = new JsonArray(JsonSerializer.SerializeToNode(new AgentDocumentArtifact(artifact,
                            request.ChangeId, currentState), Wire)),
                        ["verification"] = new JsonObject { ["bystandersPreserved"] = true, ["noNativeSave"] = true },
                    };
                }
                catch
                {
                    // Refresh ownership to the exact surviving study state only while input was reserved.
                    if (hold.IsHolding)
                        ClosedStepAct.InspectFailedWrite(initial.Title, () =>
                        {
                            using var retained = AgentDocuments.Resolve(_app, initial.DocumentRef);
                            if (retained.State.Path.Length == 0)
                            {
                                var retainedRef = AgentDocuments.Own(_app, request.ChangeId, retained.State,
                                    isHolding: () => hold.IsHolding);
                                ReportRetained(retainedRef, retained.State);
                            }
                        }, report);
                    throw;
                }
            }
            finally { ComObjects.Release(candidate); }

            void ReportRetained(string reference, AgentDocumentState state) =>
                report(new("artifactRetained", reference, $"{state.DocumentRef} {state.Title} (stamp {state.Stamp}, dirty {state.Dirty})"));
        }

        JsonObject Edit()
        {
            Start();
            try { _result["result"] = execute(runtime, live!.Model, parameters); }
            catch
            {
                ClosedStepAct.InspectFailedWrite("(session)", RequireBystanders, report);
                ClosedStepAct.InspectFailedWrite("(saved files)", RequireDiskUnchanged, report);
                throw;
            }
            Verify();
            if (runtime.Denied)
                throw new IOException("The snippet attempted a Kit operation outside the live edit scope.");
            RequireBystanders();
            var state = AgentDocuments.Observe(_app, live.Model);
            using var observed = AgentDocuments.Resolve(_app, live.State.DocumentRef);
            if (state != observed.State || !PathIdentity.Comparer.Equals(state.Path, live.State.Path) ||
                state.Configuration != live.State.Configuration || !state.Visible ||
                ui.Active(_app)?.Identity != initialActive?.Identity)
                throw new IOException("The approved live target changed identity, native path, configuration, visibility, or active window.");
            return new JsonObject
            {
                ["summary"] = "Ran the approved live edit and preserved the saved files.",
                ["document"] = JsonSerializer.SerializeToNode(state, Wire),
                ["verification"] = new JsonObject { ["bystandersPreserved"] = true, ["savedFilesPreserved"] = true },
            };
        }

        void RequireDiskUnchanged()
        {
            if (disk is not null)
                LiveEditDiskVerification.RequireUnchanged([], disk.Verify(CancellationToken.None), report);
            liveDiskBackup?.VerifyCopies();
        }

        void VerifyUnchangedSession()
        {
            ClosedStepAct.RequireSession(_app, ui, session, CancellationToken.None);
            RequireDiskUnchanged();
        }

        void RequireBystanders()
        {
            var after = ClosedStepAct.CaptureSession(_app, ui, CancellationToken.None);
            var current = ui.Inventory(_app).Where(document => document.Identity != targetIdentity).ToArray();
            if (!inventory.Where(document => document.Identity != targetIdentity).ToHashSet().SetEquals(current) ||
                current.Any(document =>
                    !session.Models[document.Identity].State.SameAs(after.Models[document.Identity].State) ||
                    session.Models[document.Identity].Visible != after.Models[document.Identity].Visible ||
                    session.Models[document.Identity].Selection != after.Models[document.Identity].Selection &&
                    !SelectionMatches(document)))
                throw new IOException("A pre-existing SolidWorks document changed during the negotiated write.");

            bool SelectionMatches(UiDocument document)
            {
                using var resolved = AgentDocuments.Resolve(_app, document.Path.Length == 0 ? "doc:" + document.Title : document.Path);
                return session.Models[document.Identity].Selection.Matches(ui, after.Models[document.Identity].Selection, resolved.Model);
            }
        }
    }

    private JsonNode? ExecuteCreation(Runtime runtime, ModelDoc2 model, ScriptParams parameters,
        UiDocumentScope ui, UiDocument created)
    {
        const int inputDimensionToggle = (int)swUserPreferenceToggle_e.swInputDimValOnCreate;
        var prefs = new JournaledPreferences(new SldWorksSettings(_app), journal);
        var toggleGranted = AgentWriteRequest.DeclaresInputDimensionToggle(_plan.Request.Params);
        runtime.Preference = (type, id, value, action) =>
        {
            RequireHolding();
            if (type != PreferenceType.Toggle || id != inputDimensionToggle)
                throw runtime.Reject($"Isolated part creation only supports the {AgentWriteRequest.InputDimensionToggle} toggle.");
            if (!toggleGranted)
                throw runtime.Reject($"{AgentWriteRequest.InputDimensionToggle} was not declared in params.preferences.");
            if (HasPendingToggle())
                throw runtime.Reject($"{AgentWriteRequest.InputDimensionToggle} already has an active or unrestored journal entry.");
            prefs.With(type, id, value, action, cancel);
        };

        JournaledPartBatch? batch = null;
        var batchStarted = false;
        var batchCompleted = false;
        runtime.Batch = document =>
        {
            RequireHolding();
            if (ui.Identify(document) != created)
                throw runtime.Reject("The batch requires the exact part supplied through ctx.Document.");
            if (batchStarted)
                throw runtime.Reject("The created part supports one batch.");
            batchStarted = true;
            batch = JournaledPartBatch.BeginCreatedPart(_app, model, created.Title, journal, RequireOwned, RequireHolding, issues =>
            {
                foreach (var issue in issues)
                    report(new("rebuildWarning", created.Title, $"{issue.Feature} ({issue.Type}): {issue.Code}"));
                batchCompleted = true;
            }, cancel);
            return batch;
        };

        try
        {
            var result = execute(runtime, model, parameters);
            if (batchStarted && !batchCompleted)
                throw new IOException("The Kit.Batch scope must finish inside the snippet.");
            if (toggleGranted && HasPendingToggle())
                throw new IOException($"{AgentWriteRequest.InputDimensionToggle} was not restored. Its journal entry was retained for replay.");
            return result;
        }
#pragma warning disable CA1031 // Restore an escaped batch for every script failure without rebuilding.
        catch (Exception failure)
#pragma warning restore CA1031
        {
            batch?.Abort(failure);
            throw;
        }

        bool HasPendingToggle() => journal.Entries.OfType<PreferenceEntry>()
            .Any(entry => entry.ValueType == PreferenceType.Toggle && entry.Preference == inputDimensionToggle);

        void RequireOwned()
        {
            // Check the created window and its exact COM identity, including
            // while restoring after cancellation, when checking the cancellation token would skip cleanup.
            var matches = ui.Inventory(_app).Where(document =>
                string.Equals(document.Title, created.Title, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches is not [var match] || match != created || !model.Visible)
                throw runtime.Reject("The created part is no longer the exact visible untitled document owned by the batch.");
        }
    }

    private void Start()
    {
        RequireHolding();
        if (_plan.Request.ExpectedState is { } expected)
        {
            using var document = ResolveMeasuredTarget(expected);
            AgentDocuments.RequireMeasurement(_app, document, _plan.Request);
            RequireHolding();
        }
        boundary(ChangeBoundary.Acting);
        RequireHolding();
    }

    private AgentDocument ResolveMeasuredTarget(string expected)
    {
        try { return AgentDocuments.Resolve(_app, _plan.Document!["documentRef"]!.GetValue<string>()); }
        catch (AgentDocuments.UnavailableDocumentException)
        {
            throw new StaleMeasurementException(expected, null, "The measured part is no longer open.");
        }
    }

    private void Verify()
    {
        boundary(ChangeBoundary.Verifying);
        RequireHolding();
    }

    private void Recheck()
    {
        var observed = AgentWritePreflight.Inspect(_plan.Request, instance, data, cancel);
        if (!JsonNode.DeepEquals(observed.ToJson(), _plan.ToJson()))
            throw new IOException("The approved scope changed after preflight. Submit a fresh request and obtain applicable approval again.");
    }

    private void RequireHolding()
    {
        cancel.ThrowIfCancellationRequested();
        if (!hold.IsHolding)
            throw new IOException("SolidWorks input was released. The worker retained the observed artifacts for inspection.");
    }

    private static ScriptParams Parameters(AgentWritePlan plan)
    {
        using var json = JsonDocument.Parse(plan.Request.Params.ToJsonString());
        var parameters = new Dictionary<string, object?>(SnippetRequest.ParseParameters(json.RootElement), StringComparer.Ordinal)
        {
            ["targets"] = Array.AsReadOnly(plan.Source is null ? plan.Request.Targets : [plan.Source]),
        };
        if (plan.Destination is not null && plan.Request.OutputFolder is not null)
            parameters["output"] = Path.GetDirectoryName(plan.Destination)!;
        return new ScriptParams(parameters);
    }

    private sealed class Runtime(ISldWorks app, CallerContext caller, CancellationToken cancel)
        : IAgentNativeSaveRuntime, IDocumentExportRuntime, IFirstSavePartRuntime, ILivePartSaveRuntime, IPreferenceRuntime,
            IModelBatchRuntime
    {
        internal Action<ModelDoc2>? SaveNative { get; set; }
        internal Action<SwPath, SwPath>? ExportPart { get; set; }
        internal Action<SwPath>? SaveLive { get; set; }
        internal Action<string, SwPath>? FirstSavePart { get; set; }
        internal Action<PreferenceType, int, JsonElement, Action>? Preference { get; set; }
        internal Func<ModelDoc2, IDisposable>? Batch { get; set; }
        internal bool Denied { get; private set; }
        public ISldWorks App => app;
        public CallerContext Caller => caller;
        public CancellationToken Cancel => cancel;
        public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read) =>
            throw Reject("The negotiated write runtime cannot open arbitrary files through Kit.");
        public void Save(ModelDoc2 document) =>
            (SaveNative ?? throw Reject("The route does not grant a staged native save."))(document);
        public void Export(SwPath source, SwPath destination) =>
            (ExportPart ?? throw Reject("The route does not grant STEP export."))(source, destination);
        public void FirstSaveOpenPart(string title, SwPath destination) =>
            (FirstSavePart ?? throw Reject("The route does not grant first native save."))(title, destination);
        public void SaveOpenPart(SwPath source) =>
            (SaveLive ?? throw Reject("The route does not grant a native save of a live model."))(source);
        public void WithPreference(PreferenceType type, int id, JsonElement value, Action action) =>
            (Preference ?? throw Reject("The route does not grant changes to application preferences."))(type, id, value, action);
        public IDisposable BeginBatch(ModelDoc2 document) =>
            (Batch ?? throw Reject("The route does not grant a model batch."))(document);
        internal IOException Reject(string reason)
        {
            Denied = true;
            return new(reason);
        }
    }
}
