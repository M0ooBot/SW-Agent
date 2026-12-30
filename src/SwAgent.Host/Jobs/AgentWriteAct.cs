using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Internal;
using SwAgent.Win32.Files;
using SwAgent.Core.Timing;

namespace SwAgent.Host.Jobs;

internal sealed partial class AgentWriteAct(AgentWriteActRequest request, AttachedInstance instance, DataRoot data,
    CallerContext caller, HiddenDoc<ModelDoc2> hidden, WorkerJournal journal, IWriteInputHold hold,
    Action<ChangeBoundary> boundary, Func<IKitRuntime, ModelDoc2?, ScriptParams, JsonNode?> execute,
    Action<JobFinding> report, CancellationToken cancel, Action<string>? checkpointPhase = null,
    CleanupTimingJournal? captureJournal = null, OwnedStageGuard? ownedStages = null)
{
    private readonly ISldWorks _app = (ISldWorks)instance.App;
    private readonly AgentWritePlan _plan = request.Plan;
    private readonly JsonObject _result = new();
    private readonly List<SafetyWaiver> _actWaivers = [];
    private readonly List<string> _warnings = [];
    private long? _noticeMark;

    // Test seams for the order of the act's checks: the whole-preflight recheck and the busy precheck need a running SolidWorks.
    internal Action<AgentDocumentState?>? RecheckWith { get; init; }
    // Stands in, inside the real repeated preflight, for the walk that asks every running SolidWorks who holds the target.
    internal Func<AgentDocument, (bool, ReparseIdentity?, LoadedPartEdit?)>? StandaloneWith { get; init; }
    internal Func<string?>? BusyWith { get; init; }
    // The job's compute time still unused; null when nothing limits it here. Only the repeat of a capture asks (SPEC/12).
    internal Func<TimeSpan>? ComputeLeft { get; init; }

    /// <summary>Takes each estimate a compute-time check made, and the time the verification took.</summary>
    internal Action<string>? TimeCheckLog { get; init; }

    /// <summary>The job runner's answer to whether a failure lost SolidWorks; unset, every disconnect has.</summary>
    internal Func<Exception, bool>? Lost { get; init; }
    // Where the clean-documents rule writes its line (SPEC/12); without it, or with its settings off, there is no rule.
    internal Action<string>? ShadowLog { get; init; }
    // How long the preflight a live assembly edit repeats at its start took.
    private TimeSpan _preflightTook;
    // The assembly as the repeated preflight read it, which a live assembly edit starts from (SPEC/12).
    internal AgentAssemblySnapshot? RecheckedAssembly { get; set; }
    // The same for the ownership walk before a publication, which asks every running SolidWorks.
    internal Action<string>? OutputClosedWith { get; init; }

    private void RequireOutputClosed(string path, IReadOnlyCollection<string>? allowedGaps)
    {
        if (OutputClosedWith is { } replaced)
            replaced(path);
        else
            WritePreflight.RequireSplitOutputClosed(path, instance, cancel, observeUntitledParts: true, allowedGaps: allowedGaps);
    }

    // A first save's destination check. A test standing in for the walk replaces this one too.
    private FirstSaveDestinationResult RequireFirstSaveClosed(string destination, ModelDoc2 source)
    {
        if (OutputClosedWith is not { } replaced)
            return WritePreflight.RequireFirstSaveDestination(destination, instance, new(source), cancel);
        replaced(destination);
        return new(!Path.Exists(destination), [], []);
    }

    /// <summary>
    /// The open-document paths a write observes on disk and must leave unchanged: every saved open document, except the target
    /// of a live save, which the route saves itself.
    /// </summary>
    /// <param name="inventory">The open documents.</param>
    /// <param name="liveSaveTarget">The live save's target, or null for every other route.</param>
    /// <returns>The distinct canonical paths.</returns>
    internal static string[] ProtectedPaths(IReadOnlyList<UiDocument> inventory, Guid? liveSaveTarget) =>
        [.. inventory.Where(document => document.Path.Length != 0 && document.Identity != liveSaveTarget)
            .Select(document => document.Path).Distinct(PathIdentity.Comparer)];

    // SPEC/11 §2.3 item 4: a waivable rule the act meets. Waived in preflight (or carried up front by priorChangeId) for the same
    // targets, it passes. Otherwise Auto's act waivable set records an act waiver and the act continues down the relaxed path; Ask's
    // empty set stops the act before its first write; Guarded refuses as before (false).
    private bool WaiveAtAct(string ruleId, IEnumerable<string> targets, string message)
    {
        string[] met = [.. targets.Where(target => target.Length is > 0 and <= SnippetWireLimits.PathLength)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
        if (_plan.Waives(ruleId, met))
            return true;
        if (!SafetyWaivers.Allows(_plan.Request.Waivable, ruleId))
            return false;
        var waiver = new SafetyWaiver(ruleId, [.. met.Take(SafetyWaiver.MaxTargets)], message.Length <= SnippetWireLimits.DetailLength
            ? message : string.Concat(message.AsSpan(0, SnippetWireLimits.DetailLength - 1), "…"));
        if (!SafetyWaivers.Allows(request.ActWaivable, ruleId))
            throw new WaiverFoundAtActException(waiver);
        _actWaivers.Add(waiver);
        report(new("actWaiver", string.Join(", ", waiver.Targets), waiver.Message));
        return true;
    }
    private static JsonSerializerOptions Wire => AgentWritePreflight.Wire;

    // The one way the snippet (or extension) runs, so it runs inside or outside the CommandInProgress hold as the job says.
    private JsonNode? RunSnippet(IKitRuntime runtime, ModelDoc2? model, ScriptParams parameters) =>
        JobCommandScope.Snippet(() => execute(runtime, model, parameters));

    // A snippet that changed another open document and then failed is reported like one that succeeded: the created document is
    // not a bystander (targetIdentity names it before the snippet runs), every other open one is (#60).
    internal static void InspectFailedCreation(Action requireBystanders, Action requireDiskUnchanged, Action<JobFinding> report)
    {
        ClosedStepAct.InspectFailedWrite("(session)", requireBystanders, report);
        ClosedStepAct.InspectFailedWrite("(saved files)", requireDiskUnchanged, report);
    }

    private void RecordOwnership(AgentDocumentArtifact artifact) => captureJournal?.RecordNewOwnership(artifact);

    internal JsonObject Run()
    {
        using var clean = ShadowLog is { } say && CleanDocumentSetting.Session(data, say) is var mode && mode != CleanDocumentMode.Off
            ? CleanDocuments.Enter(_app, hold, line => say($"{request.ChangeId} route={_plan.Route} {line}"), mode: mode)
            : null;
        try
        {
            var result = SessionTrace.Time("act." + _plan.Route, RunRoute);
            if (clean is { Unchanged.Count: > 0 })
                result["unchangedByNotices"] = new JsonArray([.. clean.Unchanged.Select(name => (JsonNode?)JsonValue.Create(name))]);
            return result;
        }
        catch (Exception error) when (AttachActWaivers(error))
        {
            throw; // AttachActWaivers never catches: it annotates the failure on its way out.
        }
        finally
        {
            // A failed write has no receipt of its own to say so.
            if (clean is { Unchanged.Count: > 0 })
            {
                var names = string.Join(", ", clean.Unchanged);
                report(new("documentsJudgedUnchanged", "(session)", names.Length <= SnippetWireLimits.DetailLength
                    ? names : string.Concat(names.AsSpan(0, SnippetWireLimits.DetailLength - 1), "…")));
            }
        }
    }

    // SPEC/11 §2.3 item 4: the act waivers recorded before a failure are part of the change's record on every outcome, so the
    // failure carries them (JobError.Waivers) and the bridge records them. A stop that already names its waiver keeps it.
    private bool AttachActWaivers(Exception error)
    {
        if (SafetyWaivers.Merge(_actWaivers) is { } recorded && error.Data[SafetyRules.WaiversKey] is null)
            error.Data[SafetyRules.WaiversKey] = recorded;
        return false;
    }

    private JsonObject RunRoute()
    {
        if (_plan.Route == AgentWritePlan.FirstSaveSet)
        {
            using var setWork = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
            return Complete(setWork, FirstSaveSet(setWork));
        }
        RequireHolding();
        // Every route that reaches the recheck below repeats the whole preflight there, after its backups and before Acting. Until
        // then it only reads the session and saves private copies, so here the busy check and the approved document's state are
        // enough to refuse a request that is already stale. A route that returns before that recheck takes the whole preflight here.
        if (ReturnsBeforeSecondRecheck())
        {
            var preflight = System.Diagnostics.Stopwatch.StartNew();
            Recheck();
            _preflightTook = preflight.Elapsed;
        }
        else
        {
            using var phase = JobMeasurements.Phase("recheck");
            RequireApprovedTarget(_app, BusyWith is null ? InteractivePrecheck.FindBusy(_app, instance.Pid) : BusyWith(),
                _plan.Document, _plan.Request);
        }
        using var work = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
        if (_plan.Route == AgentWritePlan.LiveAssemblyEdit)
            return Complete(work, EditAssembly(work));
#if DEBUG
        if (_plan.Route == AgentWritePlan.CreatePart && AgentAcceptanceFixture.R3HeavyLease(_plan.Request) is { } heavyLease)
            return Complete(work, CreateR3HeavyCleanupFixture(work, heavyLease));
#endif
        using var live = _plan.Document is null ? null :
            AgentDocuments.Resolve(_app, _plan.Document["documentRef"]!.GetValue<string>());
        using var ui = new UiDocumentScope();
        var targetIdentity = live is null ? (Guid?)null : ui.Identify(live.Model).Identity;
        // SPEC/11 §6.4: the assemblies that reference a part edited in place; they may turn dirty and are rebuilt once.
        var loadedPart = _plan.Route == AgentWritePlan.LiveEdit
            ? _plan.Evidence[AgentWritePreflight.LoadedPartEvidence]?.Deserialize<LoadedPartEdit>(Wire) : null;
        // SPEC/11 §6.4 item 3: what each referencing assembly, and each open document derived from the part (S6 finding 2), must keep
        // through the edit and its rebuild.
        var parents = new Dictionary<Guid, (AgentDocumentState State, LoadedPartEdit.ParentSnapshot Snapshot)>();
        foreach (var parent in loadedPart?.Referencing ?? [])
        {
            using var resolvedParent = AgentDocuments.Resolve(_app, parent.DocumentRef);
            if (resolvedParent.State != parent)
                throw SafetyRules.Attach(new IOException($"The referencing document '{parent.Title}' changed after preflight."), SafetyRules.PlumbingScopeDrift);
            parents.Add(ui.Identify(resolvedParent.Model).Identity, (parent, LoadedPartEdit.CaptureParent(resolvedParent.Model, cancel)));
        }
        // SPEC/11 §6.6 item 2: an owned artifact's notice count before this act, so only the act's own notices are attributed to it.
        if (_plan.Route is AgentWritePlan.LiveEdit or AgentWritePlan.LiveAssemblyEdit && _plan.Document?["documentRef"]?.GetValue<string>() is { } marked)
            _noticeMark = AgentDocuments.NoticeMark(marked);
        var inventory = ui.Inventory(_app);
        var initialActive = ui.Active(_app);
        // The documents this write is expected to change keep today's comparison, whatever the clean-documents rule.
        if (targetIdentity is { } edits)
            CleanDocuments.Current?.Exclude(edits);
        foreach (var parent in parents.Keys)
            CleanDocuments.Current?.Exclude(parent);
        foreach (var dependent in loadedPart?.Dependents ?? [])
            CleanDocuments.Current?.Exclude(dependent.Path, dependent.Title);
        var session = ClosedStepAct.CaptureSession(_app, ui, cancel, journal: journal);
        var createAssembly = _plan.Route == AgentWritePlan.CreateAssembly;
        using var assemblyGuard = createAssembly ? AgentAssemblyCreate.Bystanders.Capture(_app, ui, cancel) : null;
        var assemblyInputs = createAssembly ? AgentAssemblyCreate.Inputs(_plan) : [];
        // Taken before anything opens an input: a rewrite of the same bytes changes only the time.
        var inputTimes = assemblyInputs.ToDictionary(input => input.Path, input => File.GetLastWriteTimeUtc(input.Path), PathIdentity.Comparer);
        var openedInputs = new List<UiDocument>();
        ClosedStepAct.SessionState? inputSession = null;
        var presentedInputs = false;
        var protectedPaths = ProtectedPaths(inventory, _plan.Route == AgentWritePlan.LiveSave ? targetIdentity : null);
        // SPEC/11 §6.7 item 1: documents an oplock cannot observe are fingerprinted instead once the rule is waived. A document
        // opened after preflight that cannot be observed is an act-time rule (WaiveAtAct), met here before anything is written.
        var unobservable = ProtectedFileObservation.Unobservable(protectedPaths);
        var hashUnobservable = unobservable.Count != 0 && WaiveAtAct(SafetyRules.ProofWriteDiskObservation, unobservable.Select(item => item.Path),
            "These open documents cannot be observed by an oplock, so they are compared by size, modified time and hash instead: " +
            string.Join("; ", unobservable.Select(item => $"'{item.Path}' ({item.Reason})")));
        if (unobservable.Count != 0 && !hashUnobservable)
            throw SafetyRules.Attach(new IOException(unobservable[0].Reason), SafetyRules.ProofWriteDiskObservation);
        using var disk = ArmProtected();
        using (JobMeasurements.Phase("fileCheck"))
            disk?.CaptureBaseline(cancel);
        if (disk is { HashedPaths.Count: > 0 })
            _result["observedByHashOnly"] = new JsonArray([.. disk.HashedPaths.Select(path => (JsonNode?)JsonValue.Create(path))]);
        using var liveDiskBackup = _plan.Route != AgentWritePlan.LiveEdit || _plan.Source is not { Length: > 0 } path
            ? null
            : TakeDiskBackup(path, work.Path);
        if (liveDiskBackup is not null)
        {
            liveDiskBackup.VerifyCopies();
            report(new("backupRetained", liveDiskBackup.Backup, "The live part's separate saved-file baseline was verified."));
            _result["diskBackup"] = liveDiskBackup.Backup;
        }
        // SPEC/11 §6.3 item 4: the loaded-model export takes no checkpoint; it exports the loaded model itself. SPEC/11 §6.5: a plan
        // with a weaker recovery level takes what its level says instead (TakeWeakerRecovery).
        using var held = _plan.Route == AgentWritePlan.FirstSave ? new CheckpointBaseline() : null;
        AgentDocumentCheckpoint? checkpoint;
        try
        {
            checkpoint = live is null || IsLoadedExport || _plan.RecoveryLevel is not null ? null :
                AgentDocuments.CaptureCheckpoint(_app, live.State, work.Path, hidden, _ => RequireHolding(), saveCopy: null, cancel,
                    diskPath: Reparse?.Final, keep: held);
        }
        catch (IOException unverifiable) when (_plan.Route == AgentWritePlan.Export &&
            SafetyRules.RuleOf(unverifiable) == SafetyRules.BackupCheckpointUnverifiableGeometry)
        {
            // Only a single export of a standalone open part takes a checkpoint; a loaded export, and a batch, take none.
            throw AgentDocuments.WithoutWeakerCopy(unverifiable, "A single export of a standalone open part has no weaker copy to " +
                "export from, in any mode. Its saved file, closed, is exported without a live checkpoint. Ask the user before saving " +
                "or closing the part: saving overwrites their file with its unsaved edits. No open assembly or drawing may keep the " +
                "part loaded.");
        }
        var unverifiedCopy = live is null ? null : TakeWeakerRecovery(work, live.State, liveDiskBackup?.Backup);
        if (checkpoint is not null)
        {
            _result["checkpointId"] = checkpoint.CheckpointId;
            _result["checkpoint"] = JsonSerializer.SerializeToNode(checkpoint, Wire);
            report(new("checkpointRetained", checkpoint.CopyPath, checkpoint.CheckpointId));
        }
        Recheck(checkpointed: checkpoint?.Document);
        ClosedStepAct.RequireSession(_app, ui, session, cancel, journal);
        RequireDiskUnchanged();
        var runtime = new Runtime(_app, caller, cancel);
        var parameters = Parameters(_plan);
        var reportBody = _plan.Route switch
        {
            AgentWritePlan.CreatePart or AgentWritePlan.CreateAssembly => Create(),
            AgentWritePlan.LiveEdit => Edit(),
            AgentWritePlan.LiveSave => LiveSave(work, live!, checkpoint, runtime, parameters, RequireBystanders),
            AgentWritePlan.FirstSave => FirstSave(work, live!, checkpoint, held!, unverifiedCopy, runtime, parameters, RequireBystanders),
            AgentWritePlan.Export when _plan.Evidence[AgentWritePreflight.BatchEvidence] is not null =>
                FilesBatch(work, runtime, parameters, VerifyUnchangedSession),
            AgentWritePlan.ClosedEdit or AgentWritePlan.Export =>
                Files(work, live, checkpoint, runtime, parameters, VerifyUnchangedSession),
            _ => throw new IOException("The negotiated write route is unavailable."),
        };
        RequireDiskUnchanged();
        return Complete(work, reportBody);

        JsonObject Create()
        {
            var openedStates = new Dictionary<Guid, AgentDocumentState>();
            UiDocument? retainedAssembly = null;
            string? retainedArtifact = null;
            var ownershipCaptures = 0;
            try
            {
                return CreateCore();
            }
            catch
            {
                if (createAssembly)
                {
                    ClosedStepAct.InspectFailedWrite("(component inputs)", () =>
                        AgentAssemblyCreate.ReconcileFailedInputs(_app, ui, retainedAssembly, initialActive, openedInputs,
                            openedStates, assemblyInputs, () => hold.IsHolding, report), report);
                    if (retainedArtifact is not null && hold.IsHolding)
                        ClosedStepAct.InspectFailedWrite("(component inputs)", () =>
                        {
                            var hiddenPaths = AgentDocuments.Inventory(_app).Where(item => !item.Visible && !item.Dirty)
                                .Select(item => item.Path).ToHashSet(PathIdentity.Comparer);
                            AgentDocuments.BindAssemblyInputs(_app, retainedArtifact,
                                openedInputs.Where(input => hiddenPaths.Contains(input.Path)).Select(input => input.Path));
                        }, report);
                    if (openedInputs.Count == 0 && retainedAssembly is null)
                        ClosedStepAct.InspectFailedWrite("(session)", VerifyUnchangedSession, report);
                    ClosedStepAct.InspectFailedWrite("(saved files)", RequireDiskUnchanged, report);
                }
                throw;
            }

            JsonObject CreateCore()
            {
                var kind = createAssembly ? "assembly" : "part";
                var type = (int)(createAssembly ? swDocumentTypes_e.swDocASSEMBLY : swDocumentTypes_e.swDocPART);
                var template = _plan.Evidence["template"]!.GetValue<string>();
                using var pinned = OutputDirectory.Pin(Path.GetDirectoryName(template)!,
                    FileObjectIdentity.ReadDirectory(Path.GetDirectoryName(template)!));
                using var source = pinned.OpenForBackup(Path.GetFileName(template));
                var expected = _plan.Evidence["templateState"]!.Deserialize<WriteFileState>(Wire);
                var current = new WriteFileState(StepOutputInventory.Wire(source.State.Identity), source.State.Length, source.State.Sha256);
                if (expected != current)
                    throw new IOException($"The default {kind} template changed before creation.");
                Start();
                foreach (var input in assemblyInputs.Where(input => input.Live is null))
                {
                    RequireHolding();
                    try
                    {
                        AgentAssemblyCreate.OpenInput(_app, input, ui, openedInputs, report,
                            (document, state) => openedStates.Add(document.Identity, state));
                    }
                    catch
                    {
                        if (!openedInputs.Any(document => PathIdentity.Comparer.Equals(document.Path, input.Path)))
                            report(new("componentInputUnverified", input.Path, "SolidWorks did not return an exact opened input identity."));
                        throw;
                    }
                    RequireInput(input);
                }
                foreach (var document in openedInputs)
                    CleanDocuments.Current?.Opened(document.Identity);
                if (openedInputs.Count != 0)
                {
                    inputSession = ClosedStepAct.CaptureSession(_app, ui, cancel, journal: journal);
                    CompareBystanders(inputSession);
                    RequireDiskUnchanged();
                }
                var approvedInputs = createAssembly
                    ? ui.Inventory(_app).Where(item => assemblyInputs.Any(input => PathIdentity.Comparer.Equals(input.Path, item.Path)))
                        .ToDictionary(item => item.Path, item => item.Identity, PathIdentity.Comparer)
                    : null;
                if (createAssembly && approvedInputs!.Count != assemblyInputs.Length)
                    throw new IOException("The exact approved component inputs are unavailable.");
                RequireHolding();
#if DEBUG
                TraceFixtureCreation("NewDocument enter");
#endif
                var candidate = _app.NewDocument(template, 0, 0, 0);
#if DEBUG
                TraceFixtureCreation("NewDocument return");
#endif
                try
                {
                    if (candidate is not ModelDoc2 model || model.GetType() != type || !model.Visible ||
                        ui.Identify(model) is not { Path.Length: 0 } created || inventory.Any(item => item.Identity == created.Identity))
                        throw new IOException($"SolidWorks did not establish a new visible, untitled {kind}. Inspect the open documents.");
                    targetIdentity = created.Identity;
                    CleanDocuments.Current?.Opened(created.Identity);
                    CleanDocuments.Current?.Exclude(created.Identity);
                    if (createAssembly)
                        retainedAssembly = created;
#if DEBUG
                    TraceFixtureCreation("allocated visible assembly identified");
#endif
                    var initial = AgentDocuments.Observe(_app, model);
                    if (createAssembly && !AgentAssemblyCreate.HasSingleConfiguration(model, initial.Configuration))
                    {
                        try
                        {
                            AgentAssemblyCreate.CloseUntouchedUnsupportedTemplate(_app, ui, model, created, initial,
                                RequireHolding, () =>
                                {
                                    RequireBystanders();
                                    RequireDiskUnchanged();
                                }, cancel);
                        }
                        catch
                        {
                            if (hold.IsHolding)
                                ClosedStepAct.InspectFailedWrite(initial.Title, () =>
                                {
                                    using var exact = AgentDocuments.Resolve(_app, initial.DocumentRef);
                                    if (exact.State.Path.Length == 0)
                                    {
                                        retainedArtifact = AgentDocuments.Own(_app, request.ChangeId, exact.State,
                                            isHolding: () => hold.IsHolding, ownerSessionId: request.OwnerSessionId, recordOwnership: RecordOwnership);
                                        RecordCapture(retainedArtifact);
                                        report(new("unsupportedTemplateRetained", initial.Title,
                                            "The snippet did not run. Normal checkpoint cleanup requires a single assembly configuration."));
                                    }
                                }, report);
                            report(new("unsupportedTemplateCloseUnverified", initial.Title,
                                "The snippet did not run. Closure of the unsupported template's allocation could not be verified."));
                            throw;
                        }
                        retainedAssembly = null;
                        targetIdentity = null;
                        report(new("unsupportedTemplateClosed", initial.Title, "Closed the untouched allocation before executing a snippet."));
                        throw new IOException("The default assembly template has an unsupported configuration inventory. The untouched assembly was closed before the snippet ran.");
                    }
#if DEBUG
                    TraceFixtureCreation("capture ownership enter");
#endif
                    var artifact = AgentDocuments.Own(_app, request.ChangeId, initial, () => hold.IsHolding, request.OwnerSessionId, RecordOwnership, cancel);
#if DEBUG
                    TraceFixtureCreation("capture ownership return");
#endif
                    retainedArtifact = artifact;
                    ReportRetained(artifact, initial);
                    try
                    {
                        RequireBystanders();
                        if (ui.Active(_app) != created)
                            throw new IOException($"The new {kind} is not the active window.");
                        if (createAssembly)
                            AgentAssemblyCreate.RequireSingleConfiguration(model, initial.Configuration);
                        using (var monitoredInputs = openedInputs.Count == 0 ? null :
                            FileWriteObservation.Arm(openedInputs.Select(input => input.Path), cancel))
                        {
                            monitoredInputs?.CaptureBaseline(cancel);
#if DEBUG
                            TraceFixtureCreation("snippet enter");
#endif
                            try { _result["result"] = ExecuteInMemoryEdit(runtime, model, parameters, ui, created, requireCreatedPart: !createAssembly); }
                            finally
                            {
                                if (monitoredInputs is not null)
                                    LiveEditDiskVerification.RequireUnchanged([], monitoredInputs.Verify(CancellationToken.None), report);
                            }
                        }
#if DEBUG
                        TraceFixtureCreation("snippet return, verify enter");
#endif
                        Verify();
#if DEBUG
                        TraceFixtureCreation("verify return");
#endif
                        if (runtime.Denied)
                            throw new IOException("The snippet attempted a Kit operation outside the isolated creation scope.");
                        RequireBystanders();
                        if (createAssembly)
                            AgentAssemblyCreate.RequireSingleConfiguration(model, initial.Configuration);
                        if (createAssembly && AgentAssemblyCreate.ReadDeclaredOccurrences(model, assemblyInputs, ui, cancel, approvedInputs) is { } used &&
                            openedInputs.Count != 0)
                        {
                            AgentAssemblyCreate.PresentInputs(_app, ui, created, openedInputs, used, RequireHolding, report);
                            presentedInputs = true;
                            RequireBystanders();
                            if (!used.SetEquals(AgentAssemblyCreate.ReadDeclaredOccurrences(model, assemblyInputs, ui, cancel, approvedInputs)))
                                throw new IOException("The assembly references changed while presenting its loaded part inputs.");
                        }
                        var currentState = AgentDocuments.Observe(_app, model);
                        using var observed = AgentDocuments.Resolve(_app, currentState.DocumentRef);
                        if (observed.State != currentState || currentState.DocumentRef != initial.DocumentRef ||
                            currentState.Path.Length != 0 || !currentState.Visible || ui.Active(_app)?.Identity != created.Identity)
                            throw new IOException("The created study was remapped, hidden, or replaced after execution.");
                        artifact = AgentDocuments.Own(_app, request.ChangeId, currentState, () => hold.IsHolding, request.OwnerSessionId, RecordOwnership, cancel);
                        ReportRetained(artifact, currentState);
                        if (createAssembly && openedInputs.Count != 0)
                            AgentDocuments.BindAssemblyInputs(_app, artifact, openedInputs.Select(item => item.Path));
                        var result = new JsonObject
                        {
                            ["summary"] = $"Created and verified an isolated untitled {kind}.",
                            ["document"] = JsonSerializer.SerializeToNode(currentState, Wire),
                            ["artifacts"] = new JsonArray(JsonSerializer.SerializeToNode(new AgentDocumentArtifact(artifact,
                                request.ChangeId, currentState), Wire)),
                            ["verification"] = new JsonObject { ["bystandersPreserved"] = true, ["noNativeSave"] = true },
                        };
                        if (createAssembly)
                        {
                            result["openedComponentInputs"] = JsonSerializer.SerializeToNode(openedInputs.Select(input => input.Path), Wire);
                            result["componentInputVerification"] = new JsonObject
                            {
                                ["comparedIdentityAndBytesAcrossNativeOpen"] = true,
                                ["continuousDuringSnippet"] = true,
                            };
                        }
                        return result;
                    }
                    catch
                    {
                        InspectFailedCreation(RequireBystanders, RequireDiskUnchanged, report);
                        // Refresh ownership to the exact surviving study state only while input was reserved.
                        if (hold.IsHolding)
                            ClosedStepAct.InspectFailedWrite(initial.Title, () =>
                            {
                                using var retained = AgentDocuments.Resolve(_app, initial.DocumentRef);
                                if (retained.State.Path.Length == 0)
                                {
                                    var retainedRef = AgentDocuments.Own(_app, request.ChangeId, retained.State,
                                        isHolding: () => hold.IsHolding, ownerSessionId: request.OwnerSessionId, recordOwnership: RecordOwnership);
                                    retainedArtifact = retainedRef;
                                    if (createAssembly)
                                        retainedAssembly = ui.Identify(retained.Model);
                                    ReportRetained(retainedRef, retained.State);
                                }
                            }, report);
                        throw;
                    }
                }
                finally { ComObjects.Release(candidate); }

            }

            void ReportRetained(string reference, AgentDocumentState state)
            {
                report(new("artifactRetained", reference, $"{state.DocumentRef} {state.Title} (stamp {state.Stamp}, dirty {state.Dirty})"));
                // Every ownership record states its own proof, so a later record supersedes an earlier refusal.
                // Ownership stays recorded either way; cleanup refuses an unproven artifact for the stated reason.
                report(AgentDocuments.CleanupProofFinding(reference, AgentDocuments.CleanupProofRefusal(reference), state.Stamp));
                RecordCapture(reference);
            }

            void RecordCapture(string reference)
            {
                if (captureJournal is null)
                    return;
                ++ownershipCaptures;
                foreach (var entry in AgentDocuments.ArtifactCaptureTiming(reference))
                {
                    var callSite = FormattableString.Invariant($"{reference}.capture[{ownershipCaptures}].{entry.CallSite}");
                    captureJournal.Record(callSite, entry.Milliseconds);
                }
                if (AgentDocuments.CapturedArtifact(reference) is { } artifact)
                    captureJournal.RecordOwnedCapture(artifact, AgentDocuments.ArtifactCaptureMilliseconds(reference));
            }
        }

        JsonObject Edit()
        {
            // SPEC/11 §6.4 item 4: the health of the part and of every referencing assembly before the edit.
            var healthBefore = loadedPart is null ? null : ReadLoadedHealth(live!, loadedPart);
            Start();
            try
            {
                var model = live!.Model;
                _result["result"] = ExecuteInMemoryEdit(runtime, model, parameters, ui, ui.Identify(model),
                    allowHidden: loadedPart is not null && !live.State.Visible);
            }
            catch
            {
                ClosedStepAct.InspectFailedWrite("(session)", RequireBystanders, report);
                ClosedStepAct.InspectFailedWrite("(saved files)", RequireDiskUnchanged, report);
                throw;
            }
            // SPEC/11 §6.4 item 4: the part's own health right after the snippet, before any parent rebuild can change what it shows.
            var partHealthAfter = loadedPart is null ? null : LoadedPartEdit.ReadHealth(live!.Model, cancel);
            Verify();
            if (runtime.Denied)
                throw new IOException("The snippet attempted a Kit operation outside the live edit scope.");
            JsonArray? dirtied = null;
            if (loadedPart is not null)
            {
                // SPEC/11 §6.4 item 3: each referencing assembly, and each part derived from the edited one, is rebuilt once, with EditRebuild3.
                string[] failed;
                using (JobMeasurements.Phase("rebuild"))
                    failed = [.. loadedPart.RebuildParents(_app, RequireHolding)];
                using var verifying = JobMeasurements.Phase("verify");
                foreach (var parent in failed)
                    report(new("rebuildWarning", parent, "EditRebuild3 reported a failed rebuild of the referencing document."));
                LoadedPartEdit.Health[] healthAfter = [partHealthAfter!, .. ReadParentHealth(loadedPart)];
                var changes = healthBefore!.Zip(healthAfter).SelectMany(pair => LoadedPartEdit.HealthChanges(pair.First, pair.Second)).ToArray();
                if (changes.Length != 0)
                    throw new IOException("The edit left SolidWorks in a different state: " + string.Join("; ", changes) + ".");
                dirtied = new JsonArray([.. loadedPart.Referencing.Where(parent =>
                {
                    using var current = AgentDocuments.Resolve(_app, parent.DocumentRef);
                    return current.State.Dirty && (!parent.Dirty || current.State.Stamp != parent.Stamp);
                }).Select(parent => (JsonNode?)JsonValue.Create(LoadedPartEdit.NameOf(parent)))]);
                _result["referencingRebuilt"] = new JsonArray([.. loadedPart.Rebuilt
                    .Select(parent => (JsonNode?)JsonValue.Create(LoadedPartEdit.NameOf(parent)))]);
                _result["dirtiedReferencing"] = dirtied;
                // SPEC/11 §6.4 item 7: Guarded leaves the documents derived from the part as they were: SW-Agent neither rebuilds nor
                // dirties them, and they show the part's earlier geometry until the user rebuilds them (a warning, not an undo note).
                if (loadedPart.LeaveDependents)
                {
                    if (dirtied.Count != 0)
                        throw new IOException("The edit changed documents derived from the part, which Guarded leaves as they are: " +
                            string.Join(", ", dirtied.Select(item => item!.GetValue<string>())) + ".");
                    var stale = (loadedPart.Dependents ?? []).Select(LoadedPartEdit.NameOf).ToArray();
                    _result["staleReferencing"] = new JsonArray([.. stale.Select(name => (JsonNode?)JsonValue.Create(name))]);
                    _warnings.Add("These open documents derived from the part were not rebuilt and show its earlier geometry until rebuilt: " +
                        string.Join(", ", stale) + ".");
                }
                // The undo restores the part only; the documents derived from it that this edit rebuilt are not rebuilt again.
                else if (loadedPart.Dependents is { Length: > 0 } derived)
                    _result["undoNote"] = "sw_undo_change restores the part only and does not rebuild the documents derived from it: " +
                        string.Join(", ", derived.Select(LoadedPartEdit.NameOf)) + ".";
            }
            RequireBystanders();
            var state = AgentDocuments.Observe(_app, live.Model);
            using var observed = AgentDocuments.Resolve(_app, live.State.DocumentRef);
            if (state != observed.State || !PathIdentity.Comparer.Equals(state.Path, live.State.Path) ||
                state.Configuration != live.State.Configuration || state.Visible != live.State.Visible ||
                ui.Active(_app)?.Identity != initialActive?.Identity)
                throw new IOException("The approved live target changed identity, native path, configuration, visibility, or active window.");
            var verification = new JsonObject { ["bystandersPreserved"] = true, ["savedFilesPreserved"] = true };
            if (loadedPart is not null)
                verification["healthPreserved"] = true;
            return new JsonObject
            {
                ["summary"] = loadedPart is null ? "Ran the approved live edit and preserved the saved files."
                    : "Ran the approved live edit on the loaded part in place, rebuilt each referencing document once and preserved the saved files.",
                ["document"] = JsonSerializer.SerializeToNode(state, Wire),
                ["verification"] = verification,
            };
        }

        ProtectedFileObservation? ArmProtected()
        {
            using var phase = JobMeasurements.Phase("fileCheck");
            return protectedPaths.Length == 0 ? null : ProtectedFileObservation.Arm(protectedPaths, hashUnobservable, cancel);
        }

        void RequireDiskUnchanged()
        {
            using var phase = JobMeasurements.Phase("fileCheck");
            if (disk is not null)
                LiveEditDiskVerification.RequireUnchanged([], disk.Verify(CancellationToken.None), report);
            foreach (var input in assemblyInputs)
                RequireInput(input);
            liveDiskBackup?.VerifyCopies();
        }

        void RequireInput(AgentAssemblyCreate.Input input)
        {
            AgentAssemblyCreate.RequireInputDisk(input);
            if (File.GetLastWriteTimeUtc(input.Path) != inputTimes[input.Path])
                throw new IOException($"Input '{input.Path}' was written during assembly creation.");
        }

        void VerifyUnchangedSession()
        {
            ClosedStepAct.RequireSession(_app, ui, session, CancellationToken.None, journal);
            RequireDiskUnchanged();
        }

        void RequireBystanders() => CompareBystanders(captured: null);

        // captured: a capture taken this moment, compared instead of reading the session again.
        void CompareBystanders(ClosedStepAct.SessionState? captured)
        {
            using var phase = JobMeasurements.Phase("snapshotDiff");
            assemblyGuard?.RequireUnchanged(_app, ui, CancellationToken.None);
            // The target is filtered out below, so its content is not read.
            var after = captured ?? ClosedStepAct.CaptureSession(_app, ui, CancellationToken.None, journal: journal,
                withoutContent: targetIdentity);
            var current = ui.Inventory(_app).Where(document => document.Identity != targetIdentity).ToArray();
            if (!inventory.Where(document => document.Identity != targetIdentity).Concat(openedInputs).ToHashSet().SetEquals(current))
                throw new IOException("A pre-existing SolidWorks document changed during the negotiated write.");
            if (current.FirstOrDefault(document =>
                    !(parents.TryGetValue(document.Identity, out var parent)
                        ? ParentPreserved(parent.State, parent.Snapshot)
                        : Before(document).State.SameAs(after.Models[document.Identity].State)) ||
                    (Before(document).Visible && !(presentedInputs && openedInputs.Contains(document))) !=
                        after.Models[document.Identity].Visible ||
                    !Before(document).Selection.SameAs(after.Models[document.Identity].Selection) &&
                    !SelectionMatches(document)) is { } changed)
                throw new IOException($"A pre-existing SolidWorks document changed during the negotiated write: '{changed.Title}'.");

            bool ParentPreserved(AgentDocumentState parent, LoadedPartEdit.ParentSnapshot before)
            {
                using var resolved = AgentDocuments.Resolve(_app, parent.DocumentRef);
                var differences = before.Differences(LoadedPartEdit.CaptureParent(resolved.Model, CancellationToken.None));
                if (differences.Length != 0)
                    report(new("referencingChanged", parent.Path.Length != 0 ? parent.Path : "doc:" + parent.Title,
                        "The referencing document changed " + string.Join(", ", differences) + "."));
                return differences.Length == 0;
            }

            ClosedStepAct.SessionModel Before(UiDocument document) =>
                session.Models.GetValueOrDefault(document.Identity) ?? inputSession!.Models[document.Identity];

            bool SelectionMatches(UiDocument document)
            {
                using var resolved = AgentDocuments.Resolve(_app, document.Path.Length == 0 ? "doc:" + document.Title : document.Path);
                return Before(document).Selection.Matches(ui, after.Models[document.Identity].Selection, resolved.Model);
            }
        }
    }

    private JsonObject Complete(OutputDirectory work, JsonObject reportBody)
    {
        using var phase = JobMeasurements.Phase("report");
        // SPEC/11 §6.6 item 2: a verified edit of an owned artifact is SW-Agent's own change, which a later cleanup can tell from the
        // user's hand edits.
        if (_plan.Route is AgentWritePlan.LiveEdit or AgentWritePlan.LiveAssemblyEdit &&
            _plan.Document?["documentRef"]?.GetValue<string>() is { } edited)
            AgentDocuments.AttributeAgentChanges(_app, edited, _noticeMark, cancel);
        foreach (var property in reportBody)
            _result[property.Key] = property.Value?.DeepClone();
        if (SafetyWaivers.Merge(_actWaivers) is { } actWaivers)
            _result["actWaivers"] = JsonSerializer.SerializeToNode(actWaivers, Wire);
        if (_warnings.Count != 0)
            _result["warnings"] = new JsonArray([.. _warnings.Distinct(StringComparer.Ordinal).Select(warning => (JsonNode?)JsonValue.Create(warning))]);
        _result["changeId"] = request.ChangeId;
        _result["planHash"] = request.PlanHash;
        _result["stage"] = "verified";
        _result["route"] = _plan.Route;
        _result["revision"] = _plan.Revision;
        _result["recoveryPolicy"] = _plan.Request.RecoveryPolicy;
        _result["recoveryGuarantee"] = _plan.RecoveryGuarantee;
        _result["backupDir"] = work.Path;
        return _result;
    }

    internal JsonNode? ExecuteInMemoryEdit(Runtime runtime, ModelDoc2 model, ScriptParams parameters,
        UiDocumentScope ui, UiDocument target, bool requireCreatedPart = false, bool allowHidden = false)
    {
        const int inputDimensionToggle = (int)swUserPreferenceToggle_e.swInputDimValOnCreate;
        var prefs = new JournaledPreferences(new SldWorksSettings(_app), journal);
        var toggleGranted = AgentWriteRequest.DeclaresInputDimensionToggle(_plan.Request.Params);
        runtime.Preference = (type, id, value, action) =>
        {
            RequireHolding();
            if (type != PreferenceType.Toggle || id != inputDimensionToggle)
                throw runtime.Reject($"This edit only supports the {AgentWriteRequest.InputDimensionToggle} toggle.");
            if (!toggleGranted)
                throw runtime.Reject($"{AgentWriteRequest.InputDimensionToggle} was not declared in params.preferences.");
            if (HasPendingToggle())
                throw runtime.Reject($"{AgentWriteRequest.InputDimensionToggle} already has an active or unrestored journal entry.");
            try
            {
                prefs.With(type, id, value, () =>
                {
                    RequireHolding();
                    action();
                }, cancel);
            }
            finally
            {
                if (HasPendingToggle())
                {
                    runtime.Deny();
                    report(new("preferenceUnrestored", AgentWriteRequest.InputDimensionToggle,
                        "The original application preference is retained in the worker journal for replay, and SW-Agent goes on trying to set it back."));
                }
            }
        };

        JournaledPartBatch? batch = null;
        var batchStarted = false;
        var batchCompleted = false;
        runtime.Batch = document =>
        {
            RequireHolding();
            if ((requireCreatedPart && !ReferenceEquals(document, model)) || ui.Identify(document) != target)
                throw runtime.Reject("The batch requires the exact part supplied through ctx.Document.");
            if (batchStarted)
                throw runtime.Reject("The approved model supports one batch.");
            batchStarted = true;
            batch = JournaledPartBatch.BeginInMemoryEdit(_app, model, target.Title, journal, RequireOwned, RequireHolding, issues =>
            {
                foreach (var issue in issues)
                    report(new("rebuildWarning", target.Title, $"{issue.Feature} ({issue.Type}): {issue.Code}"));
                batchCompleted = true;
            }, cancel);
            return batch;
        };

        try
        {
            var result = SessionTrace.Time("act.snippet", () => RunSnippet(runtime, model, parameters));
            if (batchStarted && !batchCompleted)
                throw new IOException("The Kit.Batch scope must finish inside the snippet.");
            if (toggleGranted && HasPendingToggle())
                throw new IOException($"{AgentWriteRequest.InputDimensionToggle} was not restored. Its journal entry was retained for replay.");
            return result;
        }
#pragma warning disable CA1031 // Restore an escaped batch for every script failure without rebuilding.
        catch (Exception failure) when (CaptureAssemblyUnwinding(runtime))
#pragma warning restore CA1031
        {
            batch?.Abort(failure);
            throw;
        }

        // The snippet watch's own entry is not a pending scope.
        bool HasPendingToggle() => journal.Entries.OfType<PreferenceEntry>().Where(entry => !entry.Watch)
            .Any(entry => entry.ValueType == PreferenceType.Toggle && entry.Preference == inputDimensionToggle);

        void RequireOwned()
        {
            // Check the approved window and its exact COM identity, including
            // while restoring after cancellation, when checking the cancellation token would skip cleanup.
            var matches = ui.Inventory(_app).Where(document =>
                document.Identity == target.Identity).ToArray();
            if (matches is not [var match] || match != target || !model.Visible && !allowHidden ||
                (requireCreatedPart && ui.Active(_app) != target))
                throw runtime.Reject("The approved part is no longer the exact visible document held by this batch.");
        }
    }

    private void Start()
    {
        RequireHolding();
        if (_plan.Request.ExpectedState is { } expected)
        {
            using var phase = JobMeasurements.Phase("recheck");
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

    // Whether the approved plan exports a part from its loaded model (SPEC/11 §6.3 item 4).
    // SPEC/11 §6.7 item 2: the waived reparse identity preflight recorded for a live save, read at its final path.
    private ReparseIdentity? Reparse => _plan.Evidence["reparse"]?.Deserialize<ReparseIdentity>(Wire);

    private bool IsLoadedExport => _plan.Route == AgentWritePlan.Export && _plan.Evidence["loadedExport"] is JsonObject;

    // SPEC/12: an export compares the session only after the repeated preflight. When that preflight refuses, the snippet's own
    // change is often why, and its refusal is the one to report: "submit a fresh request" would have the agent run the same snippet
    // again. So compare then, and keep the preflight's refusal only when the comparison finds nothing. A passing export pays nothing.
    private void RecheckBeforePublishing(Action compare)
    {
        try { Recheck(); }
        catch (Exception refused) when (refused is not (OperationCanceledException or CleanupStageInterrupted or CleanupBudgetStop) &&
            !ComErrors.IsDisconnect(refused) && !ComErrors.IsServerFault(refused))
        {
            compare();
            throw;
        }
    }

    // SPEC/11 §5.2 item 4: the recheck runs the same preflight with the same waivable set, so it must reproduce the same
    // preflight waivers; a new one is scope drift.
    // checkpointed: the document this act holds a verified checkpoint of, in the state the checkpoint was taken.
    // restamped: the capture is being repeated after the target's update stamp moved, and perhaps our save-copy turned its save flag
    // on. The preflight must observe exactly this stamp and flag on the target, and everything else it observes must bind as
    // approved. Only the target document's two values are set back; the evidence is compared as observed.
    private void Recheck(AgentFirstSaveSetScope? set = null, Action<AgentFirstSaveSetTarget?>? observingMember = null,
        AgentDocumentState? checkpointed = null, (int Stamp, bool Dirty)? restamped = null)
    {
        using var phase = JobMeasurements.Phase("recheck");
        if (RecheckWith is { } replaced)
        {
            replaced(checkpointed);
            return;
        }
        var observed = SessionTrace.Time("act.recheck", () => AgentWritePreflight.Inspect(_plan.Request, instance, data, cancel, recheckSet: set,
            observingSetMember: observingMember, stepScope: new HiddenStepScopeProbe(hidden), checkpointed: checkpointed,
            observeAssembly: snapshot => RecheckedAssembly = snapshot, standalone: StandaloneWith));
        if (restamped is { } moved)
        {
            var current = observed.Document?.Deserialize<AgentDocumentState>(Wire);
            if (current?.Stamp != moved.Stamp || current.Dirty != moved.Dirty)
                throw ScopeDrift();
            var approved = _plan.Document!.Deserialize<AgentDocumentState>(Wire)!;
            observed = observed with
            {
                Document = (JsonObject)JsonSerializer.SerializeToNode(current with { Stamp = approved.Stamp, Dirty = approved.Dirty }, Wire)!,
            };
        }
        if (!observed.BindsAs(_plan))
            throw ScopeDrift();
    }

    // A file replaced since preflight is scope drift, which the recheck used to find before this copy was taken.
    private ClosedPartSnapshot TakeDiskBackup(string source, string work)
    {
        var approved = ClosedStepAct.Identity(_plan.Evidence["disk"]!.Deserialize<WriteFileState>(Wire)!.Identity);
        try { return ClosedPartSnapshot.Capture(source, approved, work, cancel); }
        catch (ClosedPartSnapshot.SourceReplacedException) { throw ScopeDrift(); }
    }

    private bool ReturnsBeforeSecondRecheck()
    {
        var returns = _plan.Route == AgentWritePlan.LiveAssemblyEdit;
#if DEBUG
        returns |= _plan.Route == AgentWritePlan.CreatePart && AgentAcceptanceFixture.R3HeavyLease(_plan.Request) is not null;
#endif
        return returns;
    }

    /// <summary>
    /// The cheap check that stands in for the first recheck on a route that repeats the whole preflight before Acting: the user is
    /// not busy, and the approved open document, when the plan has one, is in the state preflight observed. A request with an
    /// expected state is refused as stale, as the preflight refuses it.
    /// </summary>
    /// <param name="app">SolidWorks.</param>
    /// <param name="busy">What the busy precheck observed, or null.</param>
    /// <param name="approved">The plan's document state, or null when the plan targets no open document.</param>
    /// <param name="request">The approved request.</param>
    internal static void RequireApprovedTarget(ISldWorks app, string? busy, JsonObject? approved, AgentWriteRequest request)
    {
        if (busy is not null)
            throw new WritePreflight.BusyException($"SolidWorks cannot be inspected right now: {busy}");
        if (approved?.Deserialize<AgentDocumentState>(Wire) is not { } expected)
            return;
        using var current = ResolveApprovedTarget(app, expected.DocumentRef, request);
        if (request.ExpectedState is not null)
            AgentDocuments.RequireMeasurement(app, current, request);
        if (current.State != expected)
            throw ScopeDrift();
    }

    // A target that closed keeps the refusal the preflight gives it: stale for a measured edit, scope drift for a file path that
    // preflight would now read as a closed file, and the unavailable reference otherwise.
    private static AgentDocument ResolveApprovedTarget(ISldWorks app, string documentRef, AgentWriteRequest request)
    {
        try { return AgentDocuments.Resolve(app, documentRef); }
        catch (IOException gone) when (gone is AgentDocuments.UnavailableDocumentException or AgentDocuments.InconsistentMeasurementException)
        {
            if (request.ExpectedState is { } measured)
                throw new StaleMeasurementException(measured, null, "The target could not be resolved to one stable live part.");
            if (request.Targets is [var target] && Path.IsPathFullyQualified(target))
                throw ScopeDrift();
            throw;
        }
    }

    private static IOException ScopeDrift() => SafetyRules.Attach(
        new IOException("The approved scope changed after preflight. Submit a fresh request and obtain applicable approval again."),
        SafetyRules.PlumbingScopeDrift);

    private void RequireHolding() =>
        CleanupStageBudget.RequireAvailable(null, () => hold.IsHolding, () => hold.WasReleasedByUser, cancel);

    private static ScriptParams Parameters(AgentWritePlan plan)
    {
        using var json = JsonDocument.Parse(plan.Request.Params.ToJsonString());
        // A STEP export batch (SPEC/11 §6.3 item 5) names each target by its canonical saved path, which its export grant matches.
        var batch = plan.Evidence[AgentWritePreflight.BatchEvidence] as JsonObject;
        string[] targets = batch is not null
            ? [.. batch["targets"]!.AsArray().Select(item => ClosedStepInputs.Read(item!["files"]!)!.Source)]
            : plan.Route == AgentWritePlan.LiveAssemblyEdit || plan.Source is null ? plan.Request.Targets : [plan.Source];
        var parameters = new Dictionary<string, object?>(SnippetRequest.ParseParameters(json.RootElement), StringComparer.Ordinal)
        {
            ["targets"] = Array.AsReadOnly(targets),
        };
        if (plan.Destination is not null && plan.Request.OutputFolder is not null)
            parameters["output"] = Path.GetDirectoryName(plan.Destination)!;
        else if (batch?["outputFolder"]?.GetValue<string>() is { } folder)
            parameters["output"] = folder;
        return new ScriptParams(parameters);
    }

    internal static bool CaptureAssemblyUnwinding(IKitRuntime runtime)
    {
        if (runtime is Runtime write)
            write.AssemblyUnwind?.Invoke();
        return true;
    }

    internal sealed class Runtime(ISldWorks app, CallerContext caller, CancellationToken cancel)
        : IAgentNativeSaveRuntime, IDocumentExportRuntime, IFirstSavePartRuntime, IFirstSaveOwnedRuntime, ILivePartSaveRuntime, IPreferenceRuntime,
            IModelBatchRuntime, IAssemblyScopeRuntime
    {
        internal Action<ModelDoc2>? SaveNative { get; set; }
        internal Action<SwPath, SwPath>? ExportPart { get; set; }
        internal Action<SwPath>? SaveLive { get; set; }
        internal Action<string, SwPath>? FirstSavePart { get; set; }
        internal Action<string, SwPath>? SaveOwned { get; set; }
        internal Action<PreferenceType, int, JsonElement, Action>? Preference { get; set; }
        internal Func<ModelDoc2, IDisposable>? Batch { get; set; }
        internal Func<ModelDoc2, IDisposable>? AssemblyRestoring { get; set; }
        internal Action<ModelDoc2>? AssemblyMotion { get; set; }
        internal Action? AssemblyUnwind { get; set; }
        internal bool Denied { get; private set; }
        public ISldWorks App => app;
        public CallerContext Caller => caller;
        public CancellationToken Cancel => cancel;
        public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read) =>
            throw Reject("The negotiated write runtime cannot open arbitrary files through Kit.");
        // The grants that write documents run with the snippet's CommandInProgress hold lifted (SPEC/12).
        public void Save(ModelDoc2 document)
        {
            var save = SaveNative ?? throw Reject("The route does not grant a staged native save.");
            using var phase = JobMeasurements.Phase("save");
            using var write = JobCommandScope.Write();
            save(document);
        }
        public void Export(SwPath source, SwPath destination)
        {
            var export = ExportPart ?? throw Reject("The route does not grant STEP export.");
            using var phase = JobMeasurements.Phase("save");
            using var write = JobCommandScope.Write();
            export(source, destination);
        }
        public void FirstSaveOwned(string documentRef, SwPath destination)
        {
            var save = SaveOwned ?? throw Reject("The route does not grant first save of an owned document set.");
            using var phase = JobMeasurements.Phase("save");
            using var write = JobCommandScope.Write();
            save(documentRef, destination);
        }
        public void FirstSaveOpenPart(string title, SwPath destination)
        {
            var save = FirstSavePart ?? throw Reject("The route does not grant first native save.");
            using var phase = JobMeasurements.Phase("save");
            using var write = JobCommandScope.Write();
            save(title, destination);
        }
        public void SaveOpenPart(SwPath source)
        {
            var save = SaveLive ?? throw Reject("The route does not grant a native save of a live model.");
            using var phase = JobMeasurements.Phase("save");
            using var write = JobCommandScope.Write();
            save(source);
        }
        public void WithPreference(PreferenceType type, int id, JsonElement value, Action action) =>
            (Preference ?? throw Reject("The route does not grant changes to application preferences."))(type, id, value, action);
        public IDisposable BeginBatch(ModelDoc2 document) =>
            (Batch ?? throw Reject("The route does not grant a model batch."))(document);
        public IDisposable BeginRestoring(ModelDoc2 document) =>
            (AssemblyRestoring ?? throw Reject("The route does not grant an assembly restoring scope."))(document);
        public void ObserveMotion(ModelDoc2 document) =>
            (AssemblyMotion ?? throw Reject("The route does not grant assembly motion observations."))(document);
        internal IOException Reject(string reason)
        {
            Deny();
            return new(reason);
        }

        internal void Deny() => Denied = true;
    }
}
