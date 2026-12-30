using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Win32.Files;
using SwAgent.Core.Timing;

namespace SwAgent.Host.Jobs;

internal sealed partial class AgentWriteAct
{
    /// <summary>Says which of a part's sketch relations the edit's comparison of it could not read.</summary>
    internal static void ReportUnreadRelations(string part, string? content, Action<JobFinding> report)
    {
        foreach (var gap in LivePartStructure.UnreadRelationGap(content ?? ""))
            report(new("sketchRelationNotRead", part, gap));
    }

    private JsonObject EditAssembly(OutputDirectory work)
    {
        const SplineRecord splines = SplineRecord.Exact;
        var options = AssemblyEditOptions.Read(_plan.Request.Params);
        var allowedMoves = (_plan.Evidence["assemblyAllowedMoves"]?.Deserialize<string[]>(Wire) ?? []).ToHashSet(StringComparer.Ordinal);
        var inputs = AgentAssemblyCreate.Inputs(_plan);
        var files = _plan.Evidence["assemblyFiles"]!.Deserialize<AssemblyEditFile[]>(Wire)!;
        using var live = AgentDocuments.Resolve(_app, _plan.Document!["documentRef"]!.GetValue<string>());
        using var ui = new UiDocumentScope();
        var model = live.Model;
        var target = ui.Identify(model);
        CleanDocuments.Current?.Exclude(target.Identity);
        var beforeSession = ClosedStepAct.CaptureSession(_app, ui, cancel, journal: journal);
        if (((AssemblyDoc)model).GetLightWeightComponentCount() > 0)
            throw new IOException(AgentAssemblyEditPreflight.ResolveLightweight);
        // SPEC/12: the repeated preflight read the assembly moments ago, and passed only if it matched what was approved. A change
        // since then is refused before Acting by the checkpoint's comparison of the source with this read.
        var baseline = RecheckedAssembly ?? AgentAssemblySnapshot.Read(model, cancel);
        if (AgentAssemblyEditPreflight.LightweightBlocker(baseline) is { } lightweight)
            throw new IOException(lightweight);
        var virtualBefore = baseline.Components.Where(item => item.Virtual && item.DocumentDirty is not null)
            .ToDictionary(item => item.Name, item => BindPart(item, captureEmbeddedContent: true), StringComparer.Ordinal);
        // Embedded parts have no saved path, so their findings name the occurrence.
        foreach (var (name, binding) in virtualBefore)
            ReportUnreadRelations(name, binding.EmbeddedContent, report);
        var embeddedIds = virtualBefore.Values.Select(binding => binding.Document.Identity).ToHashSet();
        if (!embeddedIds.IsSubsetOf(beforeSession.Models.Keys))
            throw new IOException("A loaded virtual component is absent from the protected live document inventory.");
        // The inputs this act opens itself are watched apart: SolidWorks' own open breaks a file's observation.
        var workerOpenedPaths = inputs.Where(input => input.Live is null).Select(input => input.Path).ToHashSet(PathIdentity.Comparer);
        // That watch covers the listed files only.
        if (workerOpenedPaths.Any(path => !files.Any(file => PathIdentity.Comparer.Equals(file.Path, path))))
            throw new IOException("A component input the edit has to open is not among its protected files.");
        var watched = files.Select(file => file.Path).Concat(ui.Inventory(_app)
                .Where(doc => !embeddedIds.Contains(doc.Identity)).Select(doc => doc.Path))
            .Where(path => path.Length != 0 && !workerOpenedPaths.Contains(path)).Distinct(PathIdentity.Comparer).ToArray();
        var observer = watched.Length == 0 ? null : FileWriteObservation.Arm(watched, cancel);
        // Replaced when the checkpoint capture is repeated, so whichever is current is disposed.
        using var observing = new Deferred(() => observer?.Dispose());
        observer?.CaptureBaseline(cancel);
        // Keeps the modification times of its first arming when it is suspended and resumed.
        using var inputWatch = OpenedInputWatch.Arm(files.Where(file => workerOpenedPaths.Contains(file.Path)), cancel);
        // The target's state as the checkpoint holds it: its stamp and save flag change only if the capture is repeated.
        var source = live.State;
        // What the user had before any copy of ours, for what the receipt says the edit did.
        var unsavedBefore = source.Dirty;
        var declared = inputs.Select(input => input.Path).ToHashSet(PathIdentity.Comparer);
        var protectedPartPaths = ProtectedPartPaths(baseline.Components.Where(item => !item.Virtual).Select(item => item.Path), inputs);
        // A declared input the worker opened is protected while the assembly holds it; closed again because the assembly does not
        // keep it, it is skipped (review findings 1 and B).
        // SPEC/11 §6.4 item 6 (review finding 5): a part with in-context references to this assembly may turn dirty when the assembly
        // edit moves or rebuilds what it refers to, without a change of its own content.
        var dependencies = LoadedPartEdit.ReadDependencies(_app, cancel);
        var inContextPaths = live.State.Path.Length == 0 ? new HashSet<string>(PathIdentity.Comparer) :
            dependencies.Where(node => node.Dependencies.Contains(live.State.Path, PathIdentity.Comparer))
                .Select(node => node.State.Path).Where(path => path.Length != 0).ToHashSet(PathIdentity.Comparer);
        foreach (var path in inContextPaths)
            CleanDocuments.Current?.Exclude(path);
        // The components' parts and everything they load, a base part held only through a reference among them: what an edit that
        // removes a component can close.
        var unloadable = Unloadable(baseline.Components.Where(item => !item.Virtual).Select(item => item.Path),
            dependencies.Select(node => (node.State.Path, node.Dependencies)));
        // The documents hidden or without a model view before the edit: only these can be closed by it. A document can be reported
        // visible and have no view, and the view count of a loaded hidden part is not recorded anywhere, so either counts. Only a
        // shown document the edit could close is asked for its view count.
        var windowless = beforeSession.Models.Where(item => !item.Value.Visible).Select(item => item.Key).ToHashSet();
        var shown = beforeSession.Models.Where(item => item.Value.Visible && unloadable.Contains(item.Value.Selection.Document.Path))
            .Select(item => item.Key).ToHashSet();
        if (shown.Count != 0)
            foreach (var document in AgentDocuments.OpenDocuments(_app, (_, candidate) => shown.Contains(ui.Identify(candidate).Identity)))
                using (document)
                {
                    var extension = document.Model.Extension;
                    try
                    {
                        if (extension.GetModelViewCount() == 0)
                            windowless.Add(ui.Identify(document.Model).Identity);
                    }
                    finally { ComObjects.Release(extension); }
                }
        // The unsaved changes the edit dropped, and the components read after it; each is read once.
        DroppedPart[]? dropped = null;
        (string Path, int Suppression)[]? occurrencesNow = null;
        // The in-context parts the edit dirtied without changing their content, reported as dirtiedReferencing.
        var dirtiedInContext = new List<string>();
        // The restore pass runs once (review finding 6).
        var settled = false;
        ProtectedPartsOutcome? settledOutcome = null;
        var protectedContent = new Dictionary<Guid, ProtectedPart>();
        // The protected parts' content as the verification read it after the snippet, so the restore pass reads each part once.
        var postContent = new Dictionary<Guid, PartRead>();
        // SPEC/12 "clean documents", its own setting: may the second read of a protected part's content be left out?
        using var parts = ShadowLog is { } tell && CleanDocumentSetting.ProtectedParts(data, tell) is var partsMode &&
            partsMode != CleanDocumentMode.Off
            ? CleanDocuments.ForParts(_app, hold, line => tell($"{request.ChangeId} route={_plan.Route} protected-parts {line}"), partsMode)
            : null;
        // What the edit rebuilds: a part built from the assembly, or holding references into it, is read in full.
        parts?.Exclude(target.Identity);
        parts?.Exclude(live.State.Path, live.State.Title);
        foreach (var path in inContextPaths)
            parts?.Exclude(path);
        var reading = Stopwatch.StartNew();
        CaptureProtectedPartContent();
        // What the same pass costs again after the snippet, for the compute-time checks of a repeated capture.
        var protectedPass = reading.Elapsed;
        if (baseline.Fingerprint() != _plan.Evidence["assemblySnapshotSha256"]?.GetValue<string>())
            throw new IOException(ChangedAfterApproval + ".");
        // SPEC/11 §6.4 item 6 (#64 reviews): every loaded part with unsaved changes and no window, and with a snippet the broad scan finds
        // able to reach the parts' documents every loaded part with unsaved changes, gets a live copy before the snippet runs, in every
        // mode, taken before the checkpoint so a failed copy costs nothing. A part with unsaved changes cannot be reloaded to its state
        // before the edit, and a windowless one is closed when its last occurrence goes, so the copy is what recovery uses.
        // The plan bound each part's live state, which the copy checks before it saves.
        var componentCopies = new Dictionary<string, ComponentCopy>(PathIdentity.Comparer);
        // The broad scan's hit (SPEC/11 §6.4 item 6): a snippet that can reach the parts' documents gets no in-context excuse.
        var reachesComponents = _plan.Evidence[AgentAssemblyEditPreflight.ComponentAccessEvidence] is JsonArray { Count: > 0 };
        // The loaded parts whose saved file refused a deny-write open when the edit was planned (RestoreBlocker). The probe is not
        // repeated here: it would break the oplocks the act observes those files with.
        var heldAtPlan = (_plan.Evidence[AgentAssemblyEditPreflight.HeldComponentsEvidence]?.Deserialize<string[]>(Wire) ?? [])
            .ToHashSet(PathIdentity.Comparer);
        var copying = Stopwatch.StartNew();
        foreach (var planned in _plan.Evidence[AgentAssemblyEditPreflight.ComponentCopiesEvidence]?.Deserialize<AgentDocumentState[]>(Wire) ?? [])
        {
            var name = planned.Path.Length != 0 ? planned.Path : planned.Title;
            CopyBeforeSnippet(name, () =>
            {
                using var document = AgentDocuments.Resolve(_app, planned.DocumentRef);
                return new(planned.Path, planned.Title, ui.Identify(document.Model).Identity,
                    UnverifiedLiveCopy.Save(_app, planned, work.Path, RequireHolding, named: true));
            });
        }
        // Unlisted parts are not in the session read, so their state is kept here for a repeated capture to compare.
        var unlisted = new List<(string Path, (int Stamp, bool Dirty) State)>();
        foreach (var path in _plan.Evidence[AgentAssemblyEditPreflight.UnlistedCopiesEvidence]?.Deserialize<string[]>(Wire) ?? [])
            CopyBeforeSnippet(path, () => WithComponentModel(path, model =>
                {
                    var copy = new ComponentCopy(path, model.GetTitle() ?? "", null,
                        UnverifiedLiveCopy.SaveUnlisted(model, path, work.Path, RequireHolding));
                    unlisted.Add((path, (model.GetUpdateStamp(), model.GetSaveFlag())));
                    return copy;
                }) ?? throw new IOException("No component holds its model."));
        var skipped = _plan.Evidence[AgentAssemblyEditPreflight.SkippedCopiesEvidence]?.GetValue<int>() ?? 0;
        if (componentCopies.Count != 0 || skipped != 0)
            _result["componentCopyReport"] = new JsonObject
            {
                ["made"] = componentCopies.Count,
                ["skipped"] = skipped,
                ["seconds"] = Math.Round(copying.Elapsed.TotalSeconds, 1),
            };
        if (componentCopies.Count != 0)
            _result["componentCopies"] = JsonSerializer.SerializeToNode(componentCopies.Values.Select(entry => entry.Copy), Wire);
        AgentDocumentCheckpoint checkpoint;
        var capturing = Stopwatch.StartNew();
        // How long the last capture took, hidden open and all, and whether it was a repeat.
        var captureTook = TimeSpan.Zero;
        var repeated = false;
        try
        {
            try { checkpoint = CaptureFrom(live, mayRepeat: !_plan.RequiresApproval); }
            // A second movement is not caught here: it refuses like any other failed capture. A plan the user confirmed is not
            // repeated: the same request sent again would ask them again.
            catch (AgentAssemblyCheckpoint.StampMovedException moved) when (!_plan.RequiresApproval)
            {
                checkpoint = CaptureAgain(moved, capturing.Elapsed);
            }
        }
        catch (IOException refused) when (!refused.Message.Contains(ChangedAfterApproval, StringComparison.Ordinal))
        {
            // The checkpoint compares against the preflight's read, so a change since approval fails it in whatever it differs
            // first. Read the assembly once more, on this failure only, to name the cause as such.
            if (ChangedSinceApproval())
                throw new IOException($"{ChangedAfterApproval}. {refused.Message}", refused);
            throw;
        }
        var checkpointFile = LivePartWritePreflight.ReadFile(checkpoint.CopyPath);
        var comparing = Stopwatch.StartNew();
        ClosedStepAct.RequireSession(_app, ui, beforeSession, cancel, journal);
        var sessionCompare = comparing.Elapsed;
        VerifyDisk();
        _result["checkpoint"] = JsonSerializer.SerializeToNode(checkpoint, Wire);
        _result["checkpointId"] = checkpoint.CheckpointId;
        report(new("checkpointRetained", checkpoint.CopyPath, checkpoint.CheckpointId));
        if (TimeShortfall("before-snippet", VerificationNeed(captureTook, sessionCompare)) is { } tooLittle)
            throw new IOException($"The snippet was not run{(repeated ? " after the repeated capture" : "")}: too little time to verify it, which would " +
                $"{tooLittle}");
        // What the check was for, measured: up to the snippet, the snippet, and what follows it, however the write ends.
        var sinceCheck = Stopwatch.StartNew();
        TimeSpan? snippetStarted = null, snippetEnded = null;
        var completed = false;
        using var measured = new Deferred(() =>
        {
            var end = sinceCheck.Elapsed;
            var started = snippetStarted ?? end;
            var ended = snippetEnded ?? started;
            TimeCheckLog?.Invoke(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{request.ChangeId} took checkToSnippetSeconds={started.TotalSeconds:F1} snippetSeconds={(ended - started).TotalSeconds:F1} " +
                $"verificationSeconds={(end - ended).TotalSeconds:F1} outcome={(completed ? "completed" : "failed")}"));
        });

        var opened = new List<UiDocument>();
        ClosedStepAct.SessionState? openedState = null;
        var parameters = Parameters(_plan);
        var scopes = new AssemblyRestoringScopes(model, target.Title, source.DocumentRef, options.TransformTolerance, report, cancel);
        var runtime = new Runtime(_app, caller, cancel);
        runtime.AssemblyRestoring = document => { RequireAssembly(document); return scopes.Begin(); };
        runtime.AssemblyMotion = document => { RequireAssembly(document); scopes.Observe(); };
        runtime.AssemblyUnwind = scopes.CaptureUnwinding;
        Start();
        Exception? failure = null;
        try
        {
            foreach (var input in inputs.Where(input => input.Live is null))
            {
                RequireHolding();
                inputWatch.BeforeOpen(input.Path, report);
                AgentAssemblyCreate.OpenInput(_app, input, ui, opened, report);
                inputWatch.AfterOpen(input.Path, report, cancel);
            }
            foreach (var document in opened)
            {
                CleanDocuments.Current?.Opened(document.Identity);
                parts?.Opened(document.Identity);
            }
            Activate(target);
            foreach (var input in opened)
            {
                RequireHolding();
                var inventory = ui.Inventory(_app);
                using var part = AgentDocuments.Resolve(_app, input.Path);
                if (ui.Identify(part.Model) != input || part.State.Dirty || !part.Model.IsOpenedReadOnly())
                    throw new IOException($"The worker-opened input '{input.Path}' could not be hidden safely.");
                part.Model.Visible = false;
                if (part.Model.Visible || ui.Active(_app) != target || !inventory.ToHashSet().SetEquals(ui.Inventory(_app)))
                    throw new IOException($"SolidWorks did not keep the exact worker-opened input '{input.Path}' loaded.");
            }
            // Only the starting state of the inputs this worker opened is ever taken from here; every other document has its own
            // from beforeSession.
            if (opened.Count != 0)
                openedState = ClosedStepAct.CaptureSession(_app, ui, cancel, journal: journal,
                    only: opened.Select(document => document.Identity).ToHashSet());
            CaptureProtectedPartContent();
            Exception? bodyFailure = null;
#pragma warning disable CA1031 // Capture the snippet failure before reporting deferred scope exit failures.
            snippetStarted = sinceCheck.Elapsed;
            try
            {
                using (options.ExpectNoNetChange ? scopes.Begin() : null)
                    _result["result"] = ExecuteInMemoryEdit(runtime, model, parameters, ui, target);
            }
            catch (Exception error) when (CaptureAssemblyUnwinding(runtime)) { bodyFailure = error; }
#pragma warning restore CA1031
            snippetEnded = sinceCheck.Elapsed;
            scopes.VerifyCompleted(bodyFailure);
            if (runtime.Denied)
                throw new IOException("The snippet attempted a Kit operation outside the live assembly edit.");
            Verify();
        }
#pragma warning disable CA1031 // A failed snippet still needs independent post-act evidence and a retained cleanup receipt.
        catch (Exception error) { failure = error; }
#pragma warning restore CA1031

        // Issue #64: a part the assembly loads that the snippet changed is restored on every way out of the verification, and the
        // failure is classified (SettleProtectedParts). The route never keeps such a change.
        try
        {
            try
            {
                var observations = new AssemblyObjectObservations();
                AgentAssemblySnapshot after;
                AssemblyDifference difference;
                try
                {
                    after = AgentAssemblySnapshot.Read(model, CancellationToken.None, observations);
                    difference = baseline.Compare(model, after, options.TransformTolerance);
                }
                catch (Exception unread)
                {
                    RetainCreated(observations.CreatedSince(model, baseline, options.TransformTolerance,
                        error => report(new("assemblyCleanupEvidenceUnavailable", target.Path, error.Message))));
                    var saved = files.SingleOrDefault(file => PathIdentity.Comparer.Equals(file.Path, source.Path));
                    var copies = baseline.Components.Where(item => componentCopies.ContainsKey(item.Path))
                        .ToDictionary(item => item.Name, item => componentCopies[item.Path].Copy.CopyPath, StringComparer.Ordinal);
                    if (SuppressedFailure(unread, baseline.Components, observations.Components, VerifyDisk,
                            () => LivePartWritePreflight.ReadFile(checkpoint.CopyPath) == checkpointFile,
                            saved is null ? null : () => LivePartWritePreflight.ReadFile(saved.Path) == saved.State,
                            checkpoint.CopyPath, source.Dirty, copies) is { } said)
                        throw said;
                    throw;
                }
                var artifact = RetainCreated(difference.Created);
                var published = AssemblyObjectReference.Publish(source.DocumentRef, difference);
                report(new("assemblyDifference", target.Path, JsonSerializer.Serialize(published, Wire)));
                ValidateAssemblyDelta(difference, declared);
                VerifyExactCreatedBindings(difference.Created.Components);
                var current = AgentDocuments.Observe(_app, model);
                if (current.Path != source.Path || current.Configuration != source.Configuration || !current.Visible ||
                    current.DocumentRef != source.DocumentRef)
                    throw new IOException("The approved assembly identity, path, configuration or visibility changed.");
                var dirtyParts = after.Components.Where(component => component.DocumentDirty == true &&
                    baseline.Components.All(before => before.Name != component.Name || before.DocumentDirty != true))
                    .Select(component => component.Name).ToArray();
                foreach (string name in dirtyParts)
                    report(new("assemblyComponentDirty", target.Path, name));
                RequireHolding();
                RestoreSession(after, difference);
                RequireHolding();
                VerifyDisk();
                if (after.VerifiedStructureBlocker() is { } blocker)
                    throw new AssemblyVerificationException(blocker);
                AddedAssemblyEquation[] addedEquations = [];
                var equationBlocker = options.PreserveExisting && difference.EquationsChanged && failure is null
                    ? AssemblyEquationPreservation.FindBlocker(baseline, after,
                        () => AssemblyEquationPreservation.ReadNewMateDimensions(model, after, difference.Created.Mates, cancel),
                        out addedEquations)
                    : null;
                if (equationBlocker is not null)
                    report(new("assemblyEquationPreservation", target.Path, equationBlocker));
                var verified = AgentAssemblySnapshot.Read(model, cancel);
                if (AgentDocuments.Observe(_app, model) != current || !after.Compare(model, verified, options.TransformTolerance).IsEmpty)
                    throw new AssemblyVerificationException("The target changed while the assembly edit was verified.");
                RequireHolding();
                if (failure is not null)
                    ExceptionDispatchInfo.Capture(failure).Throw();
                if (options.PreserveExisting && (difference.Removed.Components.Length != 0 || difference.Removed.Mates.Length != 0 ||
                    difference.ChangedComponents.Length != 0 || difference.ChangedMates.Length != 0 ||
                    difference.FeaturesChanged is not null || difference.ConfigurationsChanged ||
                    difference.Moved.Any(motion => !allowedMoves.Contains(motion.Before.Identity)) || equationBlocker is not null))
                    throw new IOException("The live assembly edit did not preserve the protected existing state; see the recorded differences.");

                // SPEC/11 §6.4 item 6 (review finding 5): an in-context part the edit dirtied without changing what the read covers is
                // accepted, but nothing checked it for changes the read cannot see.
                if (dirtiedInContext.Count != 0)
                    _warnings.Add("Accepted as in-context updates, and not checked for changes the content read cannot see: " +
                        string.Join(", ", dirtiedInContext.Distinct(PathIdentity.Comparer).Select(path => $"'{Path.GetFileName(path)}'")) + ".");

                var receipt = JsonSerializer.SerializeToNode(new
                {
                    summary = "Ran the live assembly edit and verified saved files.",
                    document = current,
                    published.Created,
                    published.Removed,
                    occurrences = after.Components.Select(item => AssemblyObjectReference.Publish(current.DocumentRef, item)).ToArray(),
                    changed = new { components = published.ChangedComponents, mates = published.ChangedMates,
                        equations = published.EquationsChanged, features = published.FeaturesChanged, configurations = published.ConfigurationsChanged },
                    nativeRebuildSamples = scopes.NativeRebuildSamples,
                    published.Moved,
                    returned = scopes.Returned.Select(item => AssemblyObjectReference.Publish(current.DocumentRef, item)).ToArray(),
                    unprotected = baseline.Components.Where(component => component.DocumentDirty == true).Select(component => component.Name).ToArray(),
                    dirtyComponents = dirtyParts,
                    saveFlagSet = !unsavedBefore && current.Dirty,
                    artifacts = artifact is null ? Array.Empty<AgentDocumentArtifact>() : [artifact],
                }, Wire)!.AsObject();
                if (!options.ExpectNoNetChange && addedEquations.Length != 0)
                    receipt["addedEquations"] = JsonSerializer.SerializeToNode(addedEquations, Wire);
                var lost = Dropped();
                if (lost.Length != 0)
                {
                    receipt["droppedUnsavedChanges"] = DroppedRows(lost);
                    foreach (var part in lost)
                        _warnings.Add(DroppedMessage(part));
                }
                if (dirtiedInContext.Count != 0)
                    receipt["dirtiedReferencing"] = new JsonArray([.. dirtiedInContext.Distinct(PathIdentity.Comparer).Select(path => (JsonNode?)JsonValue.Create(path))]);
                ForgetUnneededCopies(lost);
                if (parts is { Unchanged.Count: > 0 })
                    receipt["protectedPartsUnchangedByNotices"] =
                        new JsonArray([.. parts.Unchanged.Select(name => (JsonNode?)JsonValue.Create(name))]);
                completed = true;
                return receipt;
            }
            catch (Exception verification) when (failure is not null && !ReferenceEquals(failure, verification))
            {
                report(new("assemblyVerificationFailure", target.Path, verification.Message));
                throw new AssemblyVerificationException($"The live assembly edit and its verification failed. {verification.Message}",
                    verification, failure);
            }
        }
#pragma warning disable CA1031 // Restore a changed loaded part whatever ended the verification, then report it with the original failure.
        catch (Exception error)
#pragma warning restore CA1031
        {
            ProtectedPartsOutcome? outcome = null;
#pragma warning disable CA1031 // The restore pass is best effort on top of a failure; the failure itself always stands.
            try { outcome = SettleProtectedParts(); }
            catch (Exception pass) { report(new("protectedPartUnverified", target.Path, "The restore pass failed: " + pass.Message)); }
#pragma warning restore CA1031
            // Every failure says which unsaved changes the edit dropped, and where their copies are.
            string said;
#pragma warning disable CA1031 // Failing to establish the loss must not replace the failure.
            try { said = string.Join(" ", Dropped().Select(DroppedMessage)); }
            catch (Exception unknown)
            {
                report(new("componentCopyUnchecked", target.Path, unknown.Message));
                said = componentCopies.Count == 0 ? "" : "Whether the edit dropped unsaved changes could not be established. Copies taken " +
                    "before it: " + string.Join(", ", componentCopies.Values.Select(entry => $"'{entry.Copy.CopyPath}'")) + ".";
            }
#pragma warning restore CA1031
            // Every copy is kept after a failure.
            foreach (var entry in componentCopies.Values)
                report(new("backupRetained", entry.Copy.CopyPath, $"A live copy of '{entry.Title}' from before the edit."));
            // Review finding 2: a control failure (cancelled, interrupted, input released, SolidWorks lost) keeps its own classification;
            // what the restore pass did is in its events.
            var reported = outcome is null || outcome.Quiet || IsControlFailure(error)
                ? error : LoadedPartRefusal(outcome, error, _plan.Request.Waivable);
            // Added to the message where the failure is classified, so its type and error code stay what they were.
            if (said.Length != 0)
                reported.Data[DroppedChangesKey] = said;
            if (ReferenceEquals(reported, error))
                throw;
            throw reported;
        }

        AgentDocumentArtifact? RetainCreated(AssemblyObjectSet created)
        {
            var artifact = AgentAssemblyEditCleanup.Retain(work.Path, request.ChangeId, request.OwnerSessionId, _plan.Request.Instance,
                _plan.Request.WorkerGeneration, source, files.SingleOrDefault(file => PathIdentity.Comparer.Equals(file.Path, source.Path))?.State,
                created, options.TransformTolerance, OpenedInputs());
            if (artifact is not null)
                report(new("artifactRetained", artifact.ArtifactRef, "Created assembly occurrences and mates can be inspected for cleanup."));
            return artifact;
        }

        // The inputs this act opened and that are open now, for the cleanup of what it created.
        AgentAssemblyEditCleanup.OpenedInput[] OpenedInputs()
        {
            var left = new List<AgentAssemblyEditCleanup.OpenedInput>();
            foreach (var input in opened)
            {
#pragma warning disable CA1031 // The receipt for the created objects must be kept whatever this read does.
                try
                {
                    using var part = AgentDocuments.Resolve(_app, input.Path);
                    if (files.SingleOrDefault(file => PathIdentity.Comparer.Equals(file.Path, input.Path)) is { } file)
                        left.Add(new(part.State.DocumentRef, input.Path, file.State));
                }
                catch (Exception error)
                {
                    report(new("assemblyCleanupEvidenceUnavailable", input.Path, error.Message));
                }
#pragma warning restore CA1031
            }
            return [.. left];
        }

        void RequireAssembly(ModelDoc2 document)
        {
            RequireHolding();
            if (ui.Identify(document) != target)
                throw runtime.Reject("The restoring scope requires the exact live assembly supplied through ctx.Document.");
        }

        void Activate(UiDocument document)
        {
            RequireHolding();
            if (ui.Active(_app) == document)
                return;
            if (!ui.Inventory(_app).Contains(document))
                throw new IOException("The target window no longer belongs to the approved instance.");
            int errors = 0;
            var activated = _app.ActivateDoc3(document.Title, false,
                (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors);
            try
            {
                if (activated is not ModelDoc2 current || ui.Identify(current) != document || ui.Active(_app) != document)
                    throw new IOException($"Could not activate the expected model '{document.Title}' ({errors}).");
            }
            finally { ComObjects.Release(activated); }
        }

        // By the edit's own comparison, not the fingerprint: our copy may have nudged a position within the tolerance or set a save
        // flag, which is no reason to call an unrelated failure a change since approval. Those two, as they were before the copy,
        // are refused under that name by the checkpoint itself (SourceDrift).
        // A job over its compute limit loses its worker, which after the snippet leaves the edit unverified. The verification reads
        // about twice what a capture does, the protected parts once more and the open documents against their state before, with a
        // quarter to spare. To that come allowances for what no read stands for: a fixed one, and one for each declared part the
        // worker has still to open.
        TimeSpan VerificationNeed(TimeSpan capture, TimeSpan session) => (capture * 2 + protectedPass + session) * 1.25 +
            UnscaledAllowance + InputOpenAllowance * inputs.Count(input => input.Live is null);

        // Why the job has not the compute time needed, or null when it has; the estimate and what was left are logged either way.
        string? TimeShortfall(string check, TimeSpan need)
        {
            if (ComputeLeft?.Invoke() is not { } left)
                return null;
            TimeCheckLog?.Invoke(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{request.ChangeId} {check} needSeconds={need.TotalSeconds:F1} leftSeconds={left.TotalSeconds:F1}"));
            return left >= need ? null : string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"need about {need.TotalSeconds:F1} s and {left.TotalSeconds:F1} s of the job's compute time were left. Send the " +
                $"request again, with a larger timeoutMinutes.");
        }

        AgentDocumentCheckpoint CaptureFrom(AgentDocument from, bool mayRepeat)
        {
            var clock = Stopwatch.StartNew();
            var captured = AgentAssemblyCheckpoint.Capture(_app, from, baseline, _plan.Request.Instance, work.Path, hidden, RequireHolding,
                options.TransformTolerance, cancel, allowUnprotectedChildRegen: true, phase: checkpointPhase, splines: splines,
                unchangedSince: true, turnedOnByCopy: () => report(new("assemblyMarkedUnsaved",
                    from.State.Path.Length != 0 ? from.State.Path : from.State.Title,
                    "The assembly's save flag was off before SW-Agent's backup save-copy and first seen on after it. SolidWorks has no " +
                    "call that clears the flag without saving the file or reloading it, so the assembly stays marked unsaved even if " +
                    "this change is refused or undone.")), mayRepeat: mayRepeat, discard: DiscardCopy);
            captureTook = clock.Elapsed;
            return captured;
        }

        // A copy no capture vouches for is removed, and one that cannot be is never offered as a backup.
        void DiscardCopy(string directory)
        {
            try
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                report(new("discardedCopyUnverified", directory,
                    "A discarded checkpoint copy could not be removed. It is not vouched for and is not a backup of anything: " +
                    error.Message));
            }
        }

        // The capture stopped for the stamp alone, or the stamp and the save flag our save-copy turned on, before Acting: at once
        // after the save-copy, or after the full verification where the stamp was first seen moved elsewhere. The copy is
        // discarded, the whole preflight is repeated against the same approval, and one more capture runs from its read. Only the
        // target's stamp and that flag may differ from what was approved and from the session read before the first capture, by
        // exactly the change already seen: at least as strict as the same request sent again, which would approve whatever it found.
        // took: the first capture, as far as it ran.
        AgentDocumentCheckpoint CaptureAgain(AgentAssemblyCheckpoint.StampMovedException moved, TimeSpan took)
        {
            if (!moved.Unopened)
                DiscardCopy(moved.Directory);
            RequireHolding();
            VerifyFiles();
            var models = beforeSession.Models.ToDictionary();
            var entry = models[target.Identity];
            var dirty = source.Dirty || moved.FlagTurnedOn;
            models[target.Identity] = entry with { State = entry.State with { Stamp = moved.To, Dirty = dirty } };
            var restamped = beforeSession with { Models = models };
            var session = Stopwatch.StartNew();
            try { ClosedStepAct.RequireSession(_app, ui, restamped, cancel, journal); }
            catch (ClosedStepAct.SessionChangedException changed)
            {
                throw new IOException($"{moved.Message} The open document '{changed.Model}' changed as well, so the capture was not repeated.",
                    changed);
            }
            // The repeat is run only with room for itself and for what the check before the snippet will ask after it, as far as
            // that can be estimated here; a slower hidden open is still refused there, which is safe. A capture that ended at its save-copy left out the hidden open of the copy and the
            // read-back of the source, each about one assembly read, as the preflight is, so twice the preflight stands for them.
            var whole = moved.Unopened ? took + _preflightTook * 2 : took;
            var repeat = _preflightTook + whole + session.Elapsed;
            if (TimeShortfall("before-repeat", repeat + VerificationNeed(whole, session.Elapsed)) is { } shortfall)
                throw new IOException($"{moved.Message} The capture was not repeated: the repeat and the verification {shortfall}");
            beforeSession = restamped;
            var why = $"{moved.Message} The new stamp was first read after {moved.Step}. " +
                (moved.FlagTurnedOn ? "The save flag, off before SW-Agent's save-copy, was first seen on after it. " : "") +
                (moved.Unopened
                    ? "The copy was discarded unopened; the preflight is repeated and the capture run once more, and those make the " +
                        "comparisons."
                    : "The comparisons found nothing else different, so the copy was discarded, the preflight repeated and the capture " +
                        "run once more.");
            report(new("checkpointRepeated", source.Path.Length != 0 ? source.Path : source.Title, why));
            _result["checkpointRepeated"] = new JsonObject
            {
                ["reason"] = why,
                ["stampBefore"] = moved.From,
                ["stampAfter"] = moved.To,
                ["movedAt"] = moved.Step,
                ["saveFlagBefore"] = source.Dirty,
                ["saveFlagAfter"] = dirty,
            };
            // The preflight probes and hashes the saved files, which would break these observations. What it reads is compared with
            // the approved files, and they are observed again from there. The other open documents' files are not among those, so
            // all that are watched are compared across the gap here.
            // Read before the verification, so that a write between the two shows in the comparison afterwards.
            var onDisk = watched.Select(OnDisk).ToArray();
            VerifyFiles();
            inputWatch.Suspend(report);
            observer?.Dispose();
            observer = null;
            checkpointPhase?.Invoke("repeat");
            Recheck(restamped: (moved.To, dirty));
            if (watched.Length != 0)
                observer = FileWriteObservation.Arm(watched, cancel);
            observer?.CaptureBaseline(cancel);
            inputWatch.Resume(report, cancel);
            VerifyFiles();
            for (var index = 0; index < watched.Length; index++)
                if (OnDisk(watched[index]) != onDisk[index])
                    throw new IOException($"The saved file '{watched[index]}' changed while the capture was repeated.");
            baseline = RecheckedAssembly ?? AgentAssemblySnapshot.Read(model, cancel);
            // The preflight does not read virtual parts and the discarded capture read none of them back from its copy, so they are
            // compared with what was read when the act began.
            foreach (var (name, before) in virtualBefore)
            {
                var now = BindPart(baseline.Components.Single(item => item.Name == name), captureEmbeddedContent: true);
                if (now.Document.Identity != before.Document.Identity || now.EmbeddedContent != before.EmbeddedContent)
                    throw new IOException($"The loaded virtual component '{name}' changed while the capture was repeated.");
            }
            using var again = AgentDocuments.Resolve(_app, source.DocumentRef);
            if (again.State.Stamp != moved.To || again.State.Dirty != dirty)
                throw ScopeDrift();
            source = again.State;
            var captured = CaptureFrom(again, mayRepeat: false);
            repeated = true;
            foreach (var (path, state) in unlisted)
                if (WithComponentModel<(int, bool)?>(path, child => (child.GetUpdateStamp(), child.GetSaveFlag())) != state)
                    throw new IOException($"The loaded part '{path}' changed while the capture was repeated.");
            return captured;
        }

        static (FileObjectIdentity Identity, long Length, DateTime Modified) OnDisk(string path) =>
            (FileObjectIdentity.Read(path), new FileInfo(path).Length, File.GetLastWriteTimeUtc(path));

        bool ChangedSinceApproval()
        {
            try { return !baseline.Compare(model, AgentAssemblySnapshot.Read(model, cancel), options.TransformTolerance).IsEmpty; }
            catch (Exception unread) when (unread is IOException or InvalidOperationException or InvalidCastException or
                System.Runtime.InteropServices.COMException or System.Runtime.InteropServices.InvalidComObjectException)
            {
                return false; // The checkpoint's own refusal stands.
            }
        }

        void VerifyFiles()
        {
            if (observer is not null)
                LiveEditDiskVerification.RequireUnchanged([], observer.Verify(CancellationToken.None), report);
            inputWatch.Verify(report);
            foreach (var file in files)
                if (LivePartWritePreflight.ReadFile(file.Path) != file.State)
                    throw new IOException($"The saved file '{file.Path}' changed during the live assembly edit.");
        }

        void VerifyDisk()
        {
            VerifyFiles();
            if (checkpointFile.Sha256 != checkpoint.Sha256 || LivePartWritePreflight.ReadFile(checkpoint.CopyPath) != checkpointFile)
                throw new IOException("The saved assembly checkpoint changed during the live edit.");
        }

        void CaptureProtectedPartContent()
        {
            using var phase = JobMeasurements.PhaseUnlessInPhase("protectedParts");
            // One read section over the whole pass instead of two or three per part (SPEC/12): it only reads.
            using var flag = JobCommandScope.Reads();
            foreach (var part in ui.Inventory(_app).Where(document => protectedPartPaths.Contains(document.Path)))
            {
                // A part already held is not looked up again.
                if (protectedContent.ContainsKey(part.Identity))
                    continue;
                using var current = AgentDocuments.Resolve(_app, part.Path);
                if (current.Model is PartDoc)
                {
                    var inContext = inContextPaths.Contains(part.Path);
                    // Subscribed before the first read of its content, as the rule needs.
                    parts?.WatchPart(ui, current.Model);
                    var first = ReadProtectedPart(current, ReadsSketchArrays(current.State.Dirty, inContext));
                    ReportUnreadRelations(part.Path, first.Content, report);
                    protectedContent.Add(part.Identity, new(part.Path, part.Title, current.State.Dirty, first, inContext,
                        workerOpenedPaths.Contains(part.Path)));
                }
            }
        }

        // Issue #64 and its reviews (SPEC/11 §6.4 item 6): the snippet reached a part the assembly loads (Component2.GetModelDoc2, say)
        // and changed it. The route never keeps that change, in any mode. On every way out of the verification each protected part is
        // checked: what the read covers (content, unit preferences, materials, appearance) against the read before the snippet, and its
        // save flag (a part that was clean and now has unsaved changes was changed, even where the read cannot see it), except an
        // in-context part when the snippet names no way to reach a part's document. Only a part with a detected change is reloaded, and
        // only when its saved file is provably the version SolidWorks has loaded (RestoreBlocker); it is read again after the reload and
        // after the one assembly rebuild. A worker-opened input the assembly no longer holds was closed, discarding what the snippet did
        // to it, and is skipped. Cancellation stops between parts: a part is either reloaded and checked, or not touched. It runs once.
        // Returns what it found, or null when every protected part is as it was.
        ProtectedPartsOutcome? SettleProtectedParts()
        {
            if (settled)
                return settledOutcome;
            settled = true;
            var notChecked = new List<string>();
            var changed = new List<string>();
            var restored = new List<(ProtectedPart Part, string Name)>();
            var kept = new List<string>();
            var unread = new List<string>();
            var ownRouteRefuses = false;
            var openPaths = ui.Inventory(_app).Select(document => document.Path).ToHashSet(PathIdentity.Comparer);
            foreach (var (identity, part) in protectedContent)
            {
                if (part.WorkerOpened && !openPaths.Contains(part.Path))
                    continue;
                // A part the edit unloaded as SolidWorks does is not a part that could not be checked.
                if (!openPaths.Contains(part.Path) && Unloaded(identity))
                    continue;
                string? difference;
                bool dirtiedOnly, readOnlyNow;
                try
                {
                    using var document = AgentDocuments.Resolve(_app, part.Path);
                    readOnlyNow = document.Model.IsOpenedReadOnly();
                    var now = postContent.TryGetValue(identity, out var read) ? read : ReadProtectedPart(document, part.Read.Arrays);
                    var excused = part.InContext && !reachesComponents;
                    difference = ProtectedPartDifference(part.Read, now, part.Dirty, document.State.Dirty, excused);
                    dirtiedOnly = difference is null && excused && !part.Dirty && document.State.Dirty;
                }
#pragma warning disable CA1031 // A part that cannot be read after the act is named in the refusal; it never drops out.
                catch (Exception unreadable)
#pragma warning restore CA1031
                {
                    unread.Add($"'{part.Title}' ({unreadable.Message})");
                    report(new("protectedPartUnverified", part.Path, unreadable.Message));
                    continue;
                }
                if (dirtiedOnly)
                    notChecked.Add($"'{part.Title}' (accepted as an in-context update)");
                if (difference is null)
                    continue;
                changed.Add($"'{part.Title}' ({difference})");
                // The part's own route refuses a part open read-only with no relaxed path, so no mode makes this change possible there.
                ownRouteRefuses |= readOnlyNow;
                // A part the edit already loaded again from disk holds none of the unsaved changes; the failure says so, with its copy.
                var gone = componentCopies.GetValueOrDefault(part.Path) is { } held && Lost(held) == true;
                var reason = gone ? "it was loaded again from disk, so its unsaved changes from before the edit cannot be put back"
                    : cancel.IsCancellationRequested ? "the job was cancelled before it was reloaded" : RestoreProtectedPart(part);
                if (reason is null)
                    restored.Add((part, $"'{part.Title}'"));
                else
                {
                    var copy = gone ? null : componentCopies.GetValueOrDefault(part.Path)?.Copy;
                    kept.Add($"'{part.Title}' ({reason}{(copy is null ? "" : $"; an unverified copy of its state before the edit is at '{copy.CopyPath}'")})");
                    report(new("protectedPartChanged", part.Path, "Not restored: " + reason + "."));
                }
            }
            if (changed.Count == 0 && unread.Count == 0)
                return settledOutcome = notChecked.Count == 0 ? null : new([], [], [], [], null, [], false) { NotChecked = [.. notChecked] };
            string? rebuild = null;
            if (restored.Count != 0)
            {
#pragma warning disable CA1031 // The rebuild's outcome is part of the refusal; it never hides the restore.
                try
                {
                    RequireHolding();
                    using var phase = JobMeasurements.Phase("rebuild");
                    rebuild = model.EditRebuild3() ? null : "SolidWorks reported the rebuild as failed";
                }
                catch (Exception failed) { rebuild = "the rebuild failed: " + failed.Message; }
#pragma warning restore CA1031
                // The rebuild can change a reloaded part again (in-context features): read each one once more.
                foreach (var (part, name) in restored.ToArray())
                    if (AfterRebuild(part) is { } after)
                    {
                        restored.Remove((part, name));
                        kept.Add($"{name} ({after})");
                        report(new("protectedPartChanged", part.Path, "Not restored: " + after + "."));
                    }
                    else
                        report(new("protectedPartRestored", part.Path,
                            "The part the assembly loads was reloaded from its unchanged saved file and matches its state before the edit."));
            }
            bool? assemblyDirtied = null;
#pragma warning disable CA1031 // The assembly's own state is reported when it can be read.
            try { assemblyDirtied = !unsavedBefore && AgentDocuments.Observe(_app, model).Dirty; }
            catch (Exception) { }
#pragma warning restore CA1031
            return settledOutcome = new([.. changed], [.. restored.Select(item => item.Name)], [.. kept], [.. unread],
                restored.Count == 0 && rebuild is null ? null : new(rebuild, assemblyDirtied == true),
                OtherHolders([.. restored.Select(item => item.Part.Path)]), ownRouteRefuses)
            {
                NotChecked = [.. notChecked],
            };

            string? AfterRebuild(ProtectedPart part)
            {
                try
                {
                    using var document = AgentDocuments.Resolve(_app, part.Path);
                    var now = ReadProtectedPart(document, part.Read.Arrays);
                    return ProtectedPartDifference(part.Read, now, dirtyBefore: false, document.State.Dirty, excused: false) is { } again
                        ? "the assembly rebuild changed it again: " + again : null;
                }
#pragma warning disable CA1031 // A part that cannot be read after the rebuild is not claimed as restored.
                catch (Exception unreadable) { return "it could not be read after the assembly rebuild: " + unreadable.Message; }
#pragma warning restore CA1031
            }
        }

        // Whether a document of the session before the snippet is gone only because the edit unloaded it (MayHaveUnloaded).
        bool Unloaded(Guid identity)
        {
            if (!beforeSession.Models.TryGetValue(identity, out var gone))
                return false;
            var path = gone.Selection.Document.Path;
            if (occurrencesNow is null)
            {
#pragma warning disable CA1031 // Without the occurrences the document is not shown to have been unloaded, and is reported as before.
                try
                {
                    using var reads = new AssemblyReads();
                    var raw = ComObjects.AsArray(((AssemblyDoc)model).GetComponents(false));
                    reads.KeepAll(raw);
                    occurrencesNow = [.. raw.Cast<Component2>().Select(item => (item.GetPathName() ?? "", item.GetSuppression2()))];
                }
                catch (Exception) { return false; }
#pragma warning restore CA1031
            }
            return MayHaveUnloaded(windowless.Contains(identity), gone.Selection.Picks.Count, gone.State.Dirty,
                componentCopies.ContainsKey(path), path, unloadable, occurrencesNow);
        }

        // Saves the copy of one document before the snippet; a failure refuses the edit, naming the document.
        void CopyBeforeSnippet(string name, Func<ComponentCopy> save)
        {
            try
            {
                var entry = save();
                componentCopies.Add(entry.Path.Length != 0 ? entry.Path : "doc:" + entry.Title, entry);
                // The folder, not the file: a successful edit removes the copies it turns out not to need.
                report(new("backupRetained", work.Path, $"A live copy of '{name}', which has unsaved changes, was saved here before the snippet ran."));
            }
            catch (Exception failed) when (!IsControlFailure(failed))
            {
                throw SafetyRules.Attach(new IOException($"The live assembly edit stopped before the snippet ran: the live copy of '{name}', " +
                    $"a loaded document with unsaved changes, could not be saved ({failed.Message}). Nothing was changed.", failed),
                    SafetyRules.BackupAssemblyComponentCopy);
            }
        }

        // What work reads from the model of a component of this path, or default when no component holds one.
        T? WithComponentModel<T>(string path, Func<ModelDoc2, T> work)
        {
            using var reads = new AssemblyReads();
            var raw = ComObjects.AsArray(((AssemblyDoc)model).GetComponents(false));
            reads.KeepAll(raw);
            foreach (var component in raw.Cast<Component2>())
                if (PathIdentity.Comparer.Equals(component.GetPathName() ?? "", path) &&
                    reads.Keep(component.GetModelDoc2()) is ModelDoc2 child)
                    return work(child);
            return default;
        }

        // Whether the document no longer holds the unsaved changes it had: closed, loaded again from disk (suppressing and
        // unsuppressing in one snippet does that) or no longer marked changed. Null when SolidWorks cannot be read.
        bool? Lost(ComponentCopy entry)
        {
#pragma warning disable CA1031 // A document that cannot be read is claimed neither kept nor dropped.
            try
            {
                if (entry.Identity is not { } identity)
                    return WithComponentModel(entry.Path, child => child.GetSaveFlag()) != true;
                var found = AgentDocuments.OpenDocuments(_app, (_, candidate) => ui.Identify(candidate).Identity == identity);
                using var release = new Releasing(found);
                return found.Length != 1 || !found[0].State.Dirty;
            }
            catch (Exception) { return null; }
#pragma warning restore CA1031
        }

        // Whether the copy, opened hidden and read-only, holds the part as it was read before the snippet.
        bool CopyHolds(ComponentCopy entry)
        {
            var before = protectedContent.Values.FirstOrDefault(part => PathIdentity.Comparer.Equals(part.Path, entry.Path));
            if (before is null)
                return false;
#pragma warning disable CA1031 // A copy that cannot be opened and compared is reported as unverified.
            try
            {
                RequireHolding();
                return hidden.With(entry.Copy.CopyPath, copy =>
                {
                    var configuration = KitReader.ActiveConfigurationOf(copy, DocTypes.FromSolidWorks(copy.GetType())) ?? "";
                    var read = new PartRead(AgentDocuments.ReadAssemblyPartContent(copy, configuration, entry.Title, splines, CancellationToken.None,
                        before.Read.Arrays), ProtectedPartSettings.Read(copy));
                    return ProtectedPartDifference(before.Read, read, dirtyBefore: false, dirtyNow: false, excused: false) is null;
                }, CancellationToken.None, retainLoadedDependencies: true);
            }
            catch (Exception failed)
            {
                report(new("componentCopyUnchecked", entry.Copy.CopyPath, failed.Message));
                return false;
            }
#pragma warning restore CA1031
        }

        // The unsaved changes the edit dropped, established once, after the edit.
        DroppedPart[] Dropped()
        {
            if (dropped is null)
            {
                dropped = [.. componentCopies.Values.Select(entry => (Entry: entry, Gone: Lost(entry))).Where(item => item.Gone != false)
                    .Select(item => new DroppedPart(item.Entry.Path.Length != 0 ? item.Entry.Path : item.Entry.Title,
                        item.Entry.Copy.CopyPath, item.Gone == true && CopyHolds(item.Entry), item.Gone == true))];
                if (dropped.Length != 0)
                    _result["droppedUnsavedChanges"] = DroppedRows(dropped);
                foreach (var part in dropped)
                    report(new("componentUnsavedChangesDropped", part.Path, DroppedMessage(part)));
            }
            return dropped;
        }

        // After a successful edit the copy of a document shown to be still open and unchanged serves nothing: the session checks
        // passed for every listed document. A copy of an unlisted one is kept, since nothing showed it unchanged. The files are
        // removed once the act has ended (RemoveUnneededCopies); the result no longer names them.
        void ForgetUnneededCopies(DroppedPart[] lost)
        {
            foreach (var (key, entry) in componentCopies.Where(item => item.Value.Identity is not null &&
                         !lost.Any(part => part.Copy == item.Value.Copy.CopyPath)).ToArray())
            {
                _unneededCopies.Add(entry.Copy.CopyPath);
                componentCopies.Remove(key);
            }
            foreach (var entry in componentCopies.Values)
                report(new("backupRetained", entry.Copy.CopyPath, $"A live copy of '{entry.Title}' from before the edit."));
            if (_result.ContainsKey("componentCopies"))
                _result["componentCopies"] = JsonSerializer.SerializeToNode(componentCopies.Values.Select(entry => entry.Copy), Wire);
        }

        // Review finding 9: the open assemblies other than the target that load a restored part, which may need a rebuild of their own.
        string[] OtherHolders(string[] paths)
        {
            if (paths.Length == 0)
                return [];
#pragma warning disable CA1031 // A note for the user; the restore stands without it.
            try
            {
                return [.. LoadedPartEdit.ReadDependencies(_app, CancellationToken.None)
                    .Where(node => node.State.Type == (int)swDocumentTypes_e.swDocASSEMBLY && node.State.DocumentRef != source.DocumentRef &&
                        node.Dependencies.Any(dependency => paths.Contains(dependency, PathIdentity.Comparer)))
                    .Select(node => node.State.Title)];
            }
            catch (Exception) { return []; }
#pragma warning restore CA1031
        }

        // Null when the part was reloaded and proven unchanged; otherwise why it was left as the edit left it.
        string? RestoreProtectedPart(ProtectedPart part)
        {
            var saved = files.SingleOrDefault(file => PathIdentity.Comparer.Equals(file.Path, part.Path));
            try
            {
                string? blocker;
                using (var document = AgentDocuments.Resolve(_app, part.Path))
                    blocker = RestoreBlocker(part.Dirty, document.Model.IsOpenedReadOnly(), heldAtPlan.Contains(part.Path), saved?.State,
                        saved is null ? null : LivePartWritePreflight.ReadFile(part.Path), ProtectedPartReload.SaveTimeMismatch(document.Model, part.Path),
                        hold.IsHolding);
                if (blocker is not null)
                    return "it still holds the change: not reloaded because " + blocker;
                // Review finding 7: a worker killed during the reload leaves this mark of a part that may be half restored.
                report(new("protectedPartRestoring", part.Path, "Reloading the part from its unchanged saved file to discard the edit's change."));
                int code;
                using (var document = AgentDocuments.Resolve(_app, part.Path))
                {
                    var extension = document.Model.Extension;
                    // Spike 3 (docs/spikes/03-saveas-copy-replace.md, DESIGN §12.8): a component-loaded part reloads in place with the
                    // assembly open; discard drops the in-memory change. Only a writable load is reloaded (RestoreBlocker).
                    try { code = extension.ReloadOrReplace(false, part.Path, true, true); }
                    finally { ComObjects.Release(extension); }
                }
                if (code != (int)swComponentReloadError_e.swReloadOkay)
                    return $"it still holds the change: SolidWorks did not reload it (swComponentReloadError_e {code})";
                // A reload may hand back a new document object: resolve it again by its path.
                using var reloaded = AgentDocuments.Resolve(_app, part.Path);
                if (ProtectedPartDifference(part.Read, ReadProtectedPart(reloaded, part.Read.Arrays), dirtyBefore: false, reloaded.State.Dirty, excused: false) is { } still)
                    // Fourth review, finding 3: the part now holds its saved version; a setting the user had changed without marking the part
                    // changed (a unit system, say) is gone with the edit's change.
                    return "it was reloaded and now holds the version on disk, which still differs from its state before the edit (" + still +
                        "); any unsaved setting that had not marked it changed was discarded";
                if (LivePartWritePreflight.ReadFile(part.Path) != saved!.State)
                    return "it was reloaded, but its saved file changed during the reload, so it may hold a different version";
                return null;
            }
#pragma warning disable CA1031 // A failed restore is reported in the refusal; it never hides the change.
            catch (Exception failed)
#pragma warning restore CA1031
            {
                return "restoring it failed, so it may still hold the change: " + failed.Message;
            }
        }

        static PartRead ReadProtectedPart(AgentDocument document, bool sketchArrays)
        {
            // Its own name in every pass: the second one runs inside restoreSession and would otherwise be counted there.
            using var phase = JobMeasurements.Phase("protectedParts");
            if (document.Model is not PartDoc || document.State.Configuration is not { } config)
                throw new IOException($"The protected component document '{document.State.Title}' cannot be verified.");
            // Every later read of a part reads as its first one did, so their rows compare.
            return new(AgentDocuments.ReadAssemblyPartContent(document.Model, config, document.State.Title, splines, CancellationToken.None,
                sketchArrays), ProtectedPartSettings.Read(document.Model), sketchArrays);
        }

        void VerifyExactCreatedBindings(AssemblyOccurrence[] created)
        {
            using var reads = new AssemblyReads();
            var extension = reads.Keep(model.Extension);
            foreach (var occurrence in created)
            {
                var input = inputs.Single(value => PathIdentity.Comparer.Equals(value.Path, occurrence.Path));
                if (AgentAssemblySnapshot.ResolveOccurrence((AssemblyDoc)model, extension, occurrence.Identity, reads) is not Component2 native ||
                    reads.Keep(native.GetModelDoc2() as ModelDoc2) is not (ModelDoc2 child and PartDoc) ||
                    !PathIdentity.Comparer.Equals(child.GetPathName(), input.Path) ||
                    LivePartWritePreflight.ReadFile(input.Path) != input.Disk)
                    throw new IOException($"The new occurrence '{occurrence.Name}' did not bind the exact approved saved part.");
                using var selected = AgentDocuments.Resolve(_app, input.Path);
                if (ui.Identify(child) != ui.Identify(selected.Model))
                    throw new IOException($"The new occurrence '{occurrence.Name}' was resolved to a different live document.");
            }
        }

        (UiDocument Document, string? EmbeddedContent) BindPart(AssemblyOccurrence occurrence, bool captureEmbeddedContent,
            bool verifyIndependent = false)
        {
            using var flag = JobCommandScope.Reads();
            using var reads = new AssemblyReads();
            var extension = reads.Keep(model.Extension);
            var native = AgentAssemblySnapshot.ResolveOccurrence((AssemblyDoc)model, extension, occurrence.Identity, reads);
            if (native is null || !AgentAssemblySnapshot.SameIdentity(extension, occurrence.Identity,
                    AgentAssemblySnapshot.Token(extension, native)) ||
                native.Name2 != occurrence.Name || native.IsVirtual != occurrence.Virtual || native.GetSuppression2() != occurrence.Suppression ||
                native.ReferencedConfiguration != occurrence.Configuration ||
                !PathIdentity.Comparer.Equals(native.GetPathName() ?? "", occurrence.Path) ||
                reads.Keep(native.GetModelDoc2()) is not (ModelDoc2 child and PartDoc) ||
                child.GetSaveFlag() != occurrence.DocumentDirty ||
                !occurrence.Virtual && !PathIdentity.Comparer.Equals(child.GetPathName(), occurrence.Path))
                throw new IOException($"The exact loaded part of occurrence '{occurrence.Name}' could not be verified.");
            if (verifyIndependent)
            {
                var childExtension = reads.Keep(child.Extension);
                if (childExtension.ListExternalFileReferencesCount() != 0 ||
                    AgentAssemblySnapshot.ReadNativeArray(childExtension.GetDependencies(false, false, false, true, false),
                        $"dependencies of '{occurrence.Name}'").Length != 0)
                    throw new IOException($"The newly resolved occurrence '{occurrence.Name}' has external dependencies.");
            }
            if (captureEmbeddedContent)
            {
                var activeConfiguration = reads.Keep(child.GetActiveConfiguration() as Configuration);
                if (activeConfiguration?.Name != occurrence.Configuration)
                    throw new IOException($"The active configuration of virtual component '{occurrence.Name}' does not match its referenced configuration.");
            }
            var document = ui.Identify(child);
            return (document, captureEmbeddedContent
                ? AgentDocuments.ReadAssemblyPartContent(child, occurrence.Configuration, occurrence.Name, splines, CancellationToken.None)
                : null);
        }

        void RestoreSession(AgentAssemblySnapshot after, AssemblyDifference difference)
        {
            var heldPaths = after.Components.Select(component => component.Path).ToHashSet(PathIdentity.Comparer);
            // Timed around the capture below, which keeps its own phase.
            using (JobMeasurements.PhaseUnlessInPhase("restoreSession"))
            {
                foreach (var input in opened.Where(doc => !heldPaths.Contains(doc.Path)))
                {
                    var inventory = AgentDocuments.Inventory(_app);
                    using var part = AgentDocuments.Resolve(_app, input.Path);
                    if (ui.Identify(part.Model) != input || part.State.Dirty || !part.Model.IsOpenedReadOnly())
                        throw new IOException($"The worker-opened input '{input.Path}' changed and was retained.");
                    foreach (var holder in ui.Inventory(_app).Where(doc => doc.Identity != input.Identity))
                    {
                        using var borrower = AgentDocuments.Resolve(_app, holder.Path.Length == 0 ? "doc:" + holder.Title : holder.Path);
                        if (AgentAssemblyReferences.CloseBlocker(borrower.Model, input, ui, CancellationToken.None) is { } reason)
                            throw new IOException($"The worker-opened input '{input.Path}' was retained because '{holder.Title}' may hold it: {reason}.");
                    }
                    AgentDocuments.RequireUniqueCloseAlias(inventory, part.State);
                    RequireHolding();
                    _app.CloseDoc(input.Title);
                    RequireHolding();
                    if (ui.Inventory(_app).Contains(input))
                        throw new IOException($"The unreferenced worker-opened input '{input.Path}' could not be closed.");
                }
                if (beforeSession.Active is { } active)
                    Activate(active);
            }
            // From here to the end nothing closes, activates, shows, saves or rebuilds: one read section (SPEC/12).
            using var flag = JobCommandScope.Reads();
            var current = ClosedStepAct.CaptureSession(_app, ui, CancellationToken.None, journal: journal);
            using var compared = JobMeasurements.PhaseUnlessInPhase("restoreSession");
            var expected = beforeSession.Models.Keys.Concat(opened.Where(doc => heldPaths.Contains(doc.Path)).Select(doc => doc.Identity)).ToHashSet();
            // Suppressing, deleting or replacing the last loaded occurrence of a part closes its document (checked-write-refusals.md
            // section 4 and experiment 3b).
            expected.RemoveWhere(identity => !current.Models.ContainsKey(identity) && Unloaded(identity));
            var admitted = new HashSet<Guid>();
            foreach (var change in difference.ChangedComponents)
            {
                if (change.Before.DocumentDirty is null && change.After.DocumentDirty is not null)
                {
                    var loaded = BindPart(change.After, captureEmbeddedContent: change.After.Virtual, verifyIndependent: true).Document;
                    if (change.After.Virtual && !current.Models.ContainsKey(loaded.Identity))
                        throw new IOException($"The loaded virtual occurrence '{change.After.Name}' has no exact live document inventory entry.");
                    if (expected.Contains(loaded.Identity))
                        continue;
                    if (change.After.DocumentDirty == true ||
                        (!change.After.Virtual && !files.Any(file => PathIdentity.Comparer.Equals(file.Path, loaded.Path))))
                        throw new IOException($"The newly loaded occurrence '{change.After.Name}' is dirty or lacks an approved file identity.");
                    if (!current.Models.TryGetValue(loaded.Identity, out var state))
                        continue; // Some assembly-held parts do not appear in the application document inventory.
                    if (state.Visible || state.State.Dirty || state.Selection.Picks.Count != 0)
                        throw new IOException($"The newly loaded occurrence '{change.After.Name}' did not establish an exact clean component document.");
                    expected.Add(loaded.Identity);
                    admitted.Add(loaded.Identity);
                }
                else if (change.Before.Virtual && change.Before.DocumentDirty is not null && change.After.DocumentDirty is null &&
                    virtualBefore.TryGetValue(change.Before.Name, out var embedded))
                {
                    if (current.Models.ContainsKey(embedded.Document.Identity))
                        continue;
                    var previous = beforeSession.Models[embedded.Document.Identity];
                    if (previous.Visible || previous.State.Dirty || previous.Selection.Picks.Count != 0 || change.Before.DocumentDirty == true ||
                        after.Components.Any(item => item.Virtual && item.DocumentDirty is not null &&
                            BindPart(item, captureEmbeddedContent: false).Document.Identity == embedded.Document.Identity))
                        throw new IOException($"The unloaded virtual occurrence '{change.Before.Name}' did not preserve its existing document.");
                    expected.Remove(embedded.Document.Identity);
                }
            }
            if (!expected.SetEquals(current.Models.Keys))
            {
                // A document closed under the edit is named, and what that leaves: the assembly changed in memory.
                var closed = expected.Where(identity => !current.Models.ContainsKey(identity) && beforeSession.Models.ContainsKey(identity))
                    .Select(identity => $"'{ui.NameOf(identity)}'").ToArray();
                throw new IOException("The live assembly edit changed the open document inventory outside its declared component inputs." +
                    (closed.Length == 0 ? "" : $" {string.Join(", ", closed)} was closed during the edit. " +
                        (AgentDocuments.Observe(_app, model).Dirty ? $"'{Path.GetFileName(source.Path)}' stays changed and unsaved; " : "") +
                        $"the checkpoint '{checkpoint.CopyPath}' holds it as it was before the edit."));
            }
            // What the edit loaded and unloaded, and was just accepted, is its own doing for the clean-documents rule as well.
            foreach (var identity in admitted)
            {
                CleanDocuments.Current?.Opened(identity);
                parts?.Opened(identity);
            }
            foreach (var identity in beforeSession.Models.Keys.Where(identity => !current.Models.ContainsKey(identity)))
            {
                CleanDocuments.Current?.Closed(identity);
                parts?.Closed(identity);
            }
            using (var reads = new AssemblyReads())
            {
                var extension = reads.Keep(model.Extension);
                var assembly = (AssemblyDoc)model;
                var byName = after.Components.ToDictionary(item => item.Name, StringComparer.Ordinal);
                OccurrenceIdentityIndex<Component2>? suppressed = null;
                foreach (var before in baseline.Components.Where(item => item.Virtual && item.DocumentDirty is not null))
                {
                    var previous = virtualBefore[before.Name];
                    var native = AgentAssemblySnapshot.ResolveOccurrence(assembly, extension, before.Identity, reads, FindSuppressed);
                    if (!byName.TryGetValue(native?.Name2 ?? before.Name, out var item) || item.DocumentDirty is null ||
                        !AgentAssemblySnapshot.SameIdentity(extension, before.Identity, item.Identity))
                    {
                        if (before.DocumentDirty == true && !current.Models.ContainsKey(previous.Document.Identity))
                            throw new IOException($"The edited assembly did not preserve dirty virtual component '{before.Name}'.");
                        continue;
                    }
                    var binding = BindPart(item, captureEmbeddedContent: true);
                    if (!current.Models.ContainsKey(binding.Document.Identity) ||
                        binding.Document.Identity != previous.Document.Identity || previous.EmbeddedContent != binding.EmbeddedContent)
                        throw new IOException($"The live assembly edit changed the protected virtual component '{item.Name}'.");
                }

                Component2? FindSuppressed(string identity) =>
                    (suppressed ??= AgentAssemblySnapshot.SuppressedOccurrences(assembly, extension, reads)).Find(identity);
            }

            var dirtyLoadedParts = after.Components.Where(item => item.DocumentDirty == true)
                .Select(item => BindPart(item, captureEmbeddedContent: false).Document.Identity).ToHashSet();
            // One listing finds every document to compare, instead of one lookup for each.
            var compare = expected.Where(identity => identity != target.Identity && !admitted.Contains(identity)).ToArray();
            var wanted = compare.ToHashSet();
            var open = AgentDocuments.OpenDocuments(_app, (_, candidate) => wanted.Contains(ui.Identify(candidate).Identity));
            using var release = new Releasing(open);
            var byIdentity = open.ToDictionary(document => ui.Identify(document.Model).Identity);
            foreach (var identity in compare)
            {
                var previous = beforeSession.Models.GetValueOrDefault(identity) ??
                    openedState?.Models.GetValueOrDefault(identity) ??
                    throw new IOException("The worker-opened input lacks a verified starting state.");
                var observed = current.Models[identity];
                var doc = previous.Selection.Document;
                var bystander = byIdentity.GetValueOrDefault(identity) ??
                    throw new IOException($"The protected document '{doc.Title}' is no longer open.");
                var state = observed.State;
                if (protectedContent.TryGetValue(identity, out var protectedPart))
                {
                    var question = parts?.AskPart(ui, bystander.Model);
                    PartRead actual;
                    if (parts?.Skip(question) == true)
                        // Only the content read is left out. Units, materials and appearance can change with no sign at all, or with
                        // one no spike tried, so they are read as before. Nothing is kept for the restore pass, which reads in full.
                        actual = protectedPart.Read with { Settings = ProtectedPartSettings.Read(bystander.Model) };
                    else
                    {
                        var clock = Stopwatch.StartNew();
                        actual = ReadProtectedPart(bystander, protectedPart.Read.Arrays);
                        postContent[identity] = actual;
                        parts?.Read(question, actual.Content != protectedPart.Read.Content, clock.Elapsed.TotalMilliseconds);
                    }
                    // The content read (features, the active configuration's dimensions and properties, the unit preferences, every
                    // configuration's material, the appearance), and the save flag: a part that was clean and now has unsaved changes was
                    // changed, unless it has in-context references to this assembly and the snippet names no way to reach its document.
                    if (ProtectedPartDifference(protectedPart.Read, actual, previous.State.Dirty, state.Dirty,
                            excused: protectedPart.InContext && !reachesComponents) is { } partChange)
                        throw SafetyRules.Attach(new IOException($"The live assembly edit changed the protected document '{doc.Title}': {partChange}."),
                            SafetyRules.ScopeAssemblyEditLoadedPart);
                    if (!previous.State.Dirty && state.Dirty)
                    {
                        dirtiedInContext.Add(protectedPart.Path);
                        state = state with { Dirty = false, Stamp = previous.State.Stamp };
                    }
                }
                else if (dirtyLoadedParts.Contains(identity) && !previous.State.Dirty && state.Dirty)
                    state = state with { Dirty = false, Stamp = previous.State.Stamp };
                if (observed.Visible != previous.Visible || !previous.State.SameAs(state) ||
                    !previous.Selection.Matches(ui, observed.Selection, bystander.Model))
                    throw new IOException($"The live assembly edit changed the protected document '{doc.Title}'.");
            }
        }
    }

    /// <summary>
    /// Whether an open document may have been closed by the edit unloading it: a component's part, or a document one loads,
    /// without a window or selection, with no occurrence left that is not suppressed, and whose unsaved changes, if it had any,
    /// have a live copy.
    /// </summary>
    /// <param name="windowless">Whether it had no model view before the edit.</param>
    /// <param name="picks">Its selection count before the edit.</param>
    /// <param name="dirty">Whether it had unsaved changes before the edit.</param>
    /// <param name="copied">Whether a live copy of it was taken.</param>
    /// <param name="path">Its saved path.</param>
    /// <param name="unloadable">The paths of the components before the edit and of what they load.</param>
    /// <param name="now">The components' paths and suppression states now.</param>
    /// <returns>Whether it may.</returns>
    internal static bool MayHaveUnloaded(bool windowless, int picks, bool dirty, bool copied, string path,
        IReadOnlyCollection<string> unloadable, IEnumerable<(string Path, int Suppression)> now) =>
        windowless && picks == 0 && (!dirty || copied) && path.Length != 0 && unloadable.Contains(path, PathIdentity.Comparer) &&
        now.Where(item => PathIdentity.Comparer.Equals(item.Path, path))
            .All(item => item.Suppression == (int)swComponentSuppressionState_e.swComponentSuppressed);

    /// <summary>The components' paths and, transitively, everything they depend on.</summary>
    /// <param name="components">The components' saved paths.</param>
    /// <param name="dependencies">The open documents' paths with their immediate dependencies.</param>
    /// <returns>The paths.</returns>
    internal static HashSet<string> Unloadable(IEnumerable<string> components, IEnumerable<(string Path, string[] Dependencies)> dependencies)
    {
        var found = components.Where(path => path.Length != 0).ToHashSet(PathIdentity.Comparer);
        var nodes = dependencies.ToArray();
        for (var added = true; added;)
        {
            added = false;
            foreach (var (path, needs) in nodes)
                if (found.Contains(path))
                    foreach (var need in needs)
                        added |= found.Add(need);
        }
        return found;
    }

    /// <summary>The key under which a failure carries what unsaved changes the edit dropped.</summary>
    internal const string DroppedChangesKey = "SwAgent.DroppedUnsavedChanges";

    // The copies of the last successful assembly edit that nothing needs.
    private readonly List<string> _unneededCopies = [];

    /// <summary>Deletes the copies a successful edit did not need. Called only once the whole act has succeeded.</summary>
    internal void RemoveUnneededCopies()
    {
        foreach (var path in _unneededCopies)
        {
#pragma warning disable CA1031 // A copy that cannot be deleted stays on disk; the edit succeeded.
            try
            {
                File.Delete(path);
                File.Delete(path + AgentUnverifiedCopy.RecordSuffix);
            }
            catch (Exception) { }
#pragma warning restore CA1031
        }
        _unneededCopies.Clear();
    }

    private static string DroppedMessage(DroppedPart part) =>
        (part.Established
            ? $"The edit dropped the unsaved changes of '{part.Path}': SolidWorks closed it or loaded it again from disk. "
            : $"Whether the edit dropped the unsaved changes of '{part.Path}' could not be established. ") +
        (part.Verified ? $"The part as it was is in '{part.Copy}' (reopened and compared with the part as read before the edit)."
            : $"An unverified copy of it is at '{part.Copy}'.");

    private static JsonArray DroppedRows(DroppedPart[] parts) => new([.. parts.Select(part => (JsonNode?)new JsonObject
    {
        ["path"] = part.Path,
        ["copy"] = part.Copy,
        ["copyVerified"] = part.Verified,
        ["established"] = part.Established,
    })]);

    // A live copy taken before the snippet: of a listed document by its identity, or of an unlisted component's model.
    private sealed record ComponentCopy(string Path, string Title, Guid? Identity, AgentUnverifiedCopy Copy);

    internal sealed record DroppedPart(string Path, string Copy, bool Verified, bool Established);

    /// <summary>The components the edit suppressed: suppressed now and not before.</summary>
    /// <param name="before">The components before the edit.</param>
    /// <param name="after">The components read after it, which may be incomplete.</param>
    /// <returns>Their names.</returns>
    internal static string[] NewlySuppressed(IEnumerable<AssemblyOccurrence> before, IEnumerable<AssemblyOccurrence> after)
    {
        const int suppressed = (int)swComponentSuppressionState_e.swComponentSuppressed;
        var loaded = before.Where(item => item.Suppression != suppressed).Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        return [.. after.Where(item => item.Suppression == suppressed && loaded.Contains(item.Name)).Select(item => item.Name)];
    }

    /// <summary>The failure to report when an edit suppressed components and a mate could then not be read: the edit took effect,
    /// so say that rather than name a mate alone.</summary>
    /// <param name="unread">Why the assembly could not be read.</param>
    /// <param name="before">The components before the edit.</param>
    /// <param name="after">The components read after it.</param>
    /// <param name="verifyDisk">Checks the saved files the edit watches and its backup copy.</param>
    /// <param name="copyUnchanged">Whether the copy taken before the edit is still the verified one.</param>
    /// <param name="fileUnchanged">Whether the assembly's saved file is as it was, or null when it has none.</param>
    /// <param name="checkpoint">The copy taken before the edit.</param>
    /// <param name="dirtyBefore">Whether the assembly had unsaved changes before the edit.</param>
    /// <param name="copies">The live copy taken of each component's part before the edit, by component name.</param>
    /// <returns>The failure, or null when this is some other failure.</returns>
    internal static AssemblyVerificationException? SuppressedFailure(Exception unread, AssemblyOccurrence[] before,
        IReadOnlyList<AssemblyOccurrence> after, Action verifyDisk, Func<bool> copyUnchanged, Func<bool>? fileUnchanged,
        string checkpoint, bool dirtyBefore, IReadOnlyDictionary<string, string>? copies = null)
    {
        if (unread is not UnresolvedMateEndpointException end || NewlySuppressed(before, after) is not { Length: > 0 } suppressed)
            return null;
        string? disk = null;
        var copyIntact = true;
        var fileIntact = fileUnchanged is not null;
#pragma warning disable CA1031 // The checks' outcomes are part of the message; the unreadable assembly stays the failure.
        try { verifyDisk(); }
        catch (Exception changed)
        {
            disk = changed.Message;
            copyIntact = Holds(copyUnchanged);
            fileIntact = fileUnchanged is not null && Holds(fileUnchanged);
        }
#pragma warning restore CA1031
        // A suppressed part with a copy is not one to save: what happened to it is added to the failure with its copy (Dropped).
        var copied = suppressed.Where(name => copies?.ContainsKey(name) == true).ToArray();
        var unsaved = before.Concat(after).Where(item => item.DocumentDirty == true).Select(item => item.Name)
            .Distinct(StringComparer.Ordinal).Except(copied, StringComparer.Ordinal).ToArray();
        var message = SuppressedUnreadableMessage(suppressed, end, disk, checkpoint, copyIntact, fileIntact, unsaved, dirtyBefore);
        return new AssemblyVerificationException(message, end);

        static bool Holds(Func<bool> check)
        {
#pragma warning disable CA1031 // A file that cannot be read is not claimed to be unchanged.
            try { return check(); }
            catch (Exception) { return false; }
#pragma warning restore CA1031
        }
    }

    private static string SuppressedUnreadableMessage(string[] suppressed, UnresolvedMateEndpointException unread, string? disk,
        string checkpoint, bool copyIntact, bool fileIntact, string[] unsaved, bool dirtyBefore)
    {
        var names = string.Join(", ", suppressed.Select(name => $"'{name}'"));
        var one = suppressed.Length == 1;
        var elsewhere = unread.Component is { } owner && !suppressed.Contains(owner, StringComparer.Ordinal);
        var end = elsewhere
            ? $"That end belongs to '{unread.Component}', which the edit did not suppress, so the mate may be damaged. "
            : (unread.Component is null ? "SW-Agent could not tell which component that end belongs to. " : "") +
              "A mate end on a suppressed component has no geometry to read, so this alone does not mean the mate is damaged. ";
        var ways = new List<string>();
        if (!elsewhere)
            ways.Add($"unsuppress {names} in SolidWorks by hand");
        if (fileIntact && unsaved.Length == 0)
            ways.Add("close the assembly without saving to return to its saved file" +
                (dirtyBefore ? " (this also discards the unsaved changes it had before the edit)" : ""));
        return $"The edit ran and was not undone: {names} {(one ? "is" : "are")} now suppressed in the open assembly and " +
            $"{(one ? "stays" : "stay")} suppressed, with anything else the edit changed. SW-Agent could not verify the result: " +
            $"{unread.Message} {end}" +
            (disk is null ? "The saved files the edit watches were checked again and are unchanged. "
                : $"The check of the saved files failed as well: {disk} ") +
            "The active document was not restored, and other open documents were not compared (the parts the assembly loads are " +
            "still checked for changes). While a mate cannot be read, checked edits of this assembly are refused. " +
            (ways.Count == 0 ? "" : $"You can {string.Join(", or ", ways)}. ") +
            (unsaved.Length == 0 ? ""
                : $"Closing the assembly can discard unsaved changes of the parts it loads ({string.Join(", ", unsaved.Select(name => $"'{name}'"))}), " +
                  "so save those first. ") +
            (copyIntact ? $"The checked copy from before the edit is '{checkpoint}'."
                : $"The copy taken before the edit, '{checkpoint}', changed or cannot be read, so do not rely on it.");
    }

    private sealed class Releasing(AgentDocument[] documents) : IDisposable
    {
        public void Dispose()
        {
            foreach (var document in documents)
                document.Dispose();
        }
    }

    // The bridge reports a refusal before Acting that says "changed after" as scope-drift.
    internal const string ChangedAfterApproval = "The live assembly state changed after approval";

    // SPEC/12: the allowances of the compute-time checks. They are allowances, not measurements.
    private static readonly TimeSpan UnscaledAllowance = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan InputOpenAllowance = TimeSpan.FromSeconds(5);

    private sealed class Deferred(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    // A part the live assembly edit protects, as it was before the snippet (issue #64): what SettleProtectedParts compares and restores.
    private sealed record ProtectedPart(string Path, string Title, bool Dirty, PartRead Read, bool InContext, bool WorkerOpened);

    /// <summary>What the live assembly edit reads of a protected part (issue #64): the content read and the document settings.</summary>
    /// <param name="Content">The features, the active configuration's dimensions and the custom properties (AgentDocuments.ReadAssemblyPartContent).</param>
    /// <param name="Settings">The unit preferences, every configuration's material and the appearance (ProtectedPartSettings).</param>
    /// <param name="Arrays">Whether the sketches were read from SolidWorks' arrays where those cover them.</param>
    internal sealed record PartRead(string Content, string Settings, bool Arrays = false);

    /// <summary>
    /// Whether a protected part is read from SolidWorks' sketch arrays, decided at its first read. A part that already has
    /// unsaved changes may hold one that was not rebuilt, which the arrays are not shown to reflect; and a part with in-context
    /// references can turn unsaved with its content as the only check. Both are read object by object.
    /// </summary>
    internal static bool ReadsSketchArrays(bool dirty, bool inContext) =>
        !dirty && !inContext && CheaperReads.Uses(CheaperRead.SketchArrays);

    /// <summary>
    /// How a protected part changed through a live assembly edit, in words, or null when it did not (SPEC/11 §6.4 item 6): a change of
    /// what the read covers (content, then document settings); or a part that was clean and now has unsaved changes, unless that is
    /// excused: the part has in-context references to this assembly, which the edit may dirty by moving or rebuilding what they refer
    /// to (review finding 5: top-down assemblies), and the snippet names no way to reach a part's document (third review, finding C).
    /// </summary>
    /// <param name="before">The read before the snippet.</param>
    /// <param name="now">The read now.</param>
    /// <param name="dirtyBefore">Whether it had unsaved changes before the snippet.</param>
    /// <param name="dirtyNow">Whether it has them now.</param>
    /// <param name="excused">Whether a clean part turning dirty is excused as an in-context update.</param>
    /// <returns>The change, or null.</returns>
    internal static string? ProtectedPartDifference(PartRead before, PartRead now, bool dirtyBefore, bool dirtyNow, bool excused) =>
        now.Content != before.Content ? AgentDocuments.FirstContentDifference(before.Content, now.Content, includeSketchName: true)
        : ProtectedPartSettings.FirstDifference(before.Settings, now.Settings) is { } setting ? setting
        : !dirtyBefore && dirtyNow && !excused ? "SolidWorks marked it changed, in something the read does not cover" : null;

    /// <summary>
    /// The saved parts a live assembly edit protects (issue #64): the assembly's saved components and every declared input. A declared
    /// input the worker opens itself is protected while the assembly holds it after the edit; one the assembly does not keep is closed
    /// again, which discards whatever the snippet did to it, and is skipped (third review, finding B).
    /// </summary>
    /// <param name="components">The saved paths of the assembly's components before the edit.</param>
    /// <param name="inputs">The declared component inputs.</param>
    /// <returns>The protected paths.</returns>
    internal static HashSet<string> ProtectedPartPaths(IEnumerable<string> components, IEnumerable<AgentAssemblyCreate.Input> inputs) =>
        components.Concat(inputs.Select(input => input.Path))
            .Where(path => path.Length != 0).ToHashSet(PathIdentity.Comparer);

    /// <summary>
    /// Why a part the assembly loads, which the live assembly edit changed, is not reloaded to its state before the edit; null when it
    /// is (issue #64, third and fourth reviews). A reload replaces what SolidWorks has loaded with the saved file, so it is done only
    /// where SW-Agent can show the file is the version loaded: the part was clean; it is loaded writable; when the edit was planned, it
    /// was loaded writable and its saved file refused a deny-write open, so this SolidWorks held it against other writers (spike 3; a
    /// read-only load, a file share or drive that does not enforce share modes fail this); the file is still as preflight recorded it;
    /// and the save time SolidWorks recorded for the part parses and matches the file (a load made writable after another version was
    /// saved fails this). It never replaces what the user has loaded with a different file (SPEC/11 §6.4 item 6).
    /// </summary>
    /// <param name="dirtyBefore">Whether the part had unsaved changes before the edit.</param>
    /// <param name="loadedReadOnly">Whether SolidWorks has the part loaded read-only now.</param>
    /// <param name="heldAtPlan">Whether, when the edit was planned, it was loaded writable and its saved file refused a deny-write open.</param>
    /// <param name="recorded">Its saved file as preflight recorded it, or null when none was recorded.</param>
    /// <param name="current">Its saved file now.</param>
    /// <param name="saveTime">Why the recorded save time does not match the file, or null when it does or SolidWorks exposes none.</param>
    /// <param name="holding">Whether SW-Agent still holds SolidWorks input.</param>
    /// <returns>The reason, in words, or null.</returns>
    internal static string? RestoreBlocker(bool dirtyBefore, bool loadedReadOnly, bool heldAtPlan, WriteFileState? recorded, WriteFileState? current,
        string? saveTime, bool holding) =>
        dirtyBefore ? "it had unsaved changes before the edit, which no saved file holds, and a reload would discard those too" :
        loadedReadOnly ? "it is loaded read-only, so its saved file on disk may differ from the version loaded" :
        !heldAtPlan ? "SolidWorks did not hold its saved file against other writers when the edit was planned (a read-only load, or a " +
            "file share or drive that does not enforce file locks), so the file on disk may differ from the version loaded" :
        recorded is null ? "its saved file was not recorded before the edit, so the file on disk may differ from the version loaded" :
        current != recorded ? "its saved file changed after the edit was planned, so it no longer matches the version loaded" :
        saveTime is not null ? saveTime + ", so the file on disk may differ from the version loaded" :
        !holding ? "SolidWorks input was handed back to the user before the part could be reloaded" :
        null;

    /// <summary>The assembly rebuild after a restore: its failure, if any, and whether it left a clean assembly with unsaved changes.</summary>
    /// <param name="Failure">Why the rebuild failed, or null.</param>
    /// <param name="AssemblyDirtied">Whether the assembly was clean before the edit and has unsaved changes now.</param>
    internal sealed record RestoreRebuild(string? Failure, bool AssemblyDirtied);

    /// <summary>What the restore pass found (issue #64): every changed part, those restored, those not (with the reason), those it
    /// could not check, the assembly rebuild, the other open assemblies that load a restored part, and whether the part's own route
    /// would refuse a changed part in every mode (a read-only part).</summary>
    internal sealed record ProtectedPartsOutcome(string[] Changed, string[] Restored, string[] Kept, string[] Unread, RestoreRebuild? Rebuild,
        string[] OtherHolders, bool OwnRouteRefuses)
    {
        /// <summary>The parts accepted without a full check (an in-context part the edit dirtied), each with the reason.</summary>
        internal string[] NotChecked { get; init; } = [];

        /// <summary>Whether nothing was found: at most parts accepted without a full check, which refuses nothing by itself.</summary>
        internal bool Quiet => Changed.Length == 0 && Unread.Length == 0 && Kept.Length == 0;
    }

    /// <summary>
    /// Whether a failure is about the job rather than the edit (review finding 2): cancelled, interrupted at a stage budget, the user's
    /// input or a waiver found at act, SolidWorks lost or failing inside a call. It keeps its own classification.
    /// </summary>
    /// <param name="error">The failure.</param>
    /// <returns>Whether it is a control failure.</returns>
    internal static bool IsControlFailure(Exception error)
    {
        var inner = error is AggregateException { InnerExceptions.Count: 1 } aggregate ? aggregate.InnerExceptions[0] : error;
        return inner is OperationCanceledException or CleanupStageInterrupted or WaiverFoundAtActException or UserBusyException or
            WritePreflight.BusyException || ComErrors.IsDisconnect(inner) || ComErrors.IsServerFault(error);
    }

    /// <summary>
    /// The refusal of a live assembly edit that changed parts the assembly loads (issue #64): an <see cref="AssemblyVerificationException"/>
    /// (<c>verify_failed</c>) carrying <c>scope.assembly-edit-loaded-part</c>, naming what changed, what was restored, what was not and
    /// what could not be checked, the assembly rebuild, the other assemblies that load a restored part, and the failure that ended the
    /// act when it was another one. Where the request's waivable set allows the rule (Ask, Auto), or the part's own route would refuse
    /// the part in every mode, it is marked as having no relaxed path here (SPEC/11 §2.2 item 4).
    /// </summary>
    /// <param name="outcome">What the restore pass found.</param>
    /// <param name="error">The failure that ended the act.</param>
    /// <param name="waivable">The request's waivable classes.</param>
    /// <returns>The refusal, wrapping <paramref name="error"/>.</returns>
    internal static AssemblyVerificationException LoadedPartRefusal(ProtectedPartsOutcome outcome, Exception error, IReadOnlyCollection<string>? waivable)
    {
        var message = outcome.Changed.Length != 0
            ? $"The live assembly edit changed {string.Join(", ", outcome.Changed)}, which the assembly loads."
            : "The live assembly edit failed, and parts the assembly loads could not be checked afterwards.";
        message += " The live assembly edit never keeps a change to a part the assembly loads: only the part's own live edit may change it (SPEC/11 §6.4).";
        if (outcome.Restored.Length != 0)
            message += $" Restored: {string.Join(", ", outcome.Restored)}, reloaded from the unchanged saved file and verified to match the state " +
                "before the edit, also after the assembly rebuild. The reload discards the part's undo history and its display state (view, " +
                "shown and hidden items, selection).";
        if (outcome.Rebuild is { } rebuild)
            message += " The assembly was rebuilt once" + (rebuild.Failure is { } failure ? $", but {failure}" : "") +
                (rebuild.AssemblyDirtied ? "; it now has unsaved changes it did not have before the edit." : ".");
        if (outcome.OtherHolders.Length != 0)
            message += $" Also loaded by {string.Join(", ", outcome.OtherHolders.Select(title => $"'{title}'"))}, which may need a rebuild.";
        if (outcome.Kept.Length != 0)
            message += $" Not restored: {string.Join("; ", outcome.Kept)}.";
        if (outcome.Unread.Length != 0)
            message += $" Could not be checked after the edit: {string.Join("; ", outcome.Unread)}.";
        if (outcome.NotChecked.Length != 0)
            message += $" Not checked for changes the read cannot see: {string.Join("; ", outcome.NotChecked)}.";
        if (outcome.OwnRouteRefuses)
            message += " A changed part is open read-only, so the part's own live edit refuses it too.";
        if (SafetyRules.RuleOf(error) != SafetyRules.ScopeAssemblyEditLoadedPart)
            message += " Also: " + error.Message;
        var refusal = SafetyRules.Attach(new AssemblyVerificationException(message, error), SafetyRules.ScopeAssemblyEditLoadedPart);
        return outcome.OwnRouteRefuses || SafetyWaivers.Allows(waivable, SafetyRules.ScopeAssemblyEditLoadedPart)
            ? SafetyRules.MarkNoRelaxedPath(refusal) : refusal;
    }

    internal static void ValidateAssemblyDelta(AssemblyDifference difference, IReadOnlySet<string> declared)
    {
        foreach (var occurrence in difference.Created.Components)
            if (occurrence.Virtual || occurrence.Name.Contains('/') || !Path.IsPathFullyQualified(occurrence.Path) ||
                !ClosedStepPlan.IsPartLeaf(Path.GetFileName(occurrence.Path)) || !declared.Contains(occurrence.Path))
                throw new IOException($"The edit introduced an unauthorized saved, virtual or nested occurrence '{occurrence.Name}'.");
        foreach (var change in difference.ChangedComponents)
            if (!PathIdentity.Comparer.Equals(change.Before.Path, change.After.Path) ||
                change.Before.Virtual != change.After.Virtual)
                throw new IOException($"The edit rebound existing occurrence '{change.Before.Name}' to a different reference.");
    }
}
