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
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal sealed partial class AgentWriteAct
{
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
        var beforeSession = ClosedStepAct.CaptureSession(_app, ui, cancel);
        if (((AssemblyDoc)model).GetLightWeightComponentCount() > 0)
            throw new IOException(AgentAssemblyEditPreflight.ResolveLightweight);
        var baseline = AgentAssemblySnapshot.Read(model, cancel);
        if (AgentAssemblyEditPreflight.LightweightBlocker(baseline) is { } lightweight)
            throw new IOException(lightweight);
        var virtualBefore = baseline.Components.Where(item => item.Virtual && item.DocumentDirty is not null)
            .ToDictionary(item => item.Name, item => BindPart(item, captureEmbeddedContent: true), StringComparer.Ordinal);
        var embeddedIds = virtualBefore.Values.Select(binding => binding.Document.Identity).ToHashSet();
        if (!embeddedIds.IsSubsetOf(beforeSession.Models.Keys))
            throw new IOException("A loaded virtual component is absent from the protected live document inventory.");
        var watched = files.Select(file => file.Path).Concat(ui.Inventory(_app)
                .Where(doc => !embeddedIds.Contains(doc.Identity)).Select(doc => doc.Path))
            .Where(path => path.Length != 0).Distinct(PathIdentity.Comparer).ToArray();
        using var observer = watched.Length == 0 ? null : FileWriteObservation.Arm(watched, cancel);
        observer?.CaptureBaseline(cancel);
        var declared = inputs.Select(input => input.Path).ToHashSet(PathIdentity.Comparer);
        var protectedPartPaths = ProtectedPartPaths(baseline.Components.Where(item => !item.Virtual).Select(item => item.Path), inputs);
        // SPEC/11 §6.4 item 6 (review finding 5): a part with in-context references to this assembly may turn dirty when the assembly
        // edit moves or rebuilds what it refers to, without a change of its own content.
        var inContextPaths = live.State.Path.Length == 0 ? new HashSet<string>(PathIdentity.Comparer) :
            LoadedPartEdit.ReadDependencies(_app, cancel).Where(node => node.Dependencies.Contains(live.State.Path, PathIdentity.Comparer))
                .Select(node => node.State.Path).Where(path => path.Length != 0).ToHashSet(PathIdentity.Comparer);
        // The in-context parts the edit dirtied without changing their content, reported as dirtiedReferencing.
        var dirtiedInContext = new List<string>();
        // The restore pass runs once (review finding 6).
        var settled = false;
        ProtectedPartsOutcome? settledOutcome = null;
        var protectedContent = new Dictionary<Guid, ProtectedPart>();
        // The protected parts' content as the verification read it after the snippet, so the restore pass reads each part once.
        var postContent = new Dictionary<Guid, string>();
        CaptureProtectedPartContent();
        if (baseline.Fingerprint() != _plan.Evidence["assemblySnapshotSha256"]?.GetValue<string>())
            throw new IOException("The live assembly state changed after approval.");
        // SPEC/11 §6.4 item 6 (#64 reviews): a snippet the broad scan finds able to reach the parts' documents gets a live copy of every
        // loaded part with unsaved changes before it runs, in every mode, taken before the checkpoint so a failed copy costs nothing. A
        // part with unsaved changes cannot be reloaded to its state before the edit, so the copy is what the refusal names for recovery.
        // The plan bound each part's live state, which the copy checks before it saves.
        var componentCopies = new Dictionary<string, AgentUnverifiedCopy>(PathIdentity.Comparer);
        var reachesComponents = _plan.Evidence[AgentAssemblyEditPreflight.ComponentAccessEvidence] is JsonArray { Count: > 0 };
        foreach (var planned in _plan.Evidence[AgentAssemblyEditPreflight.ComponentCopiesEvidence]?.Deserialize<AgentDocumentState[]>(Wire) ?? [])
        {
            try
            {
                var copy = UnverifiedLiveCopy.Save(_app, planned, work.Path, RequireHolding);
                componentCopies.Add(planned.Path, copy);
                report(new("backupRetained", copy.CopyPath, $"A live copy of '{planned.Title}', which has unsaved changes, before the snippet ran."));
            }
            catch (Exception failed) when (!IsControlFailure(failed))
            {
                throw SafetyRules.Attach(new IOException($"The live assembly edit stopped before the snippet ran: the live copy of '{planned.Path}', " +
                    $"a loaded part with unsaved changes the snippet can reach, could not be saved ({failed.Message}). Nothing was changed.", failed),
                    SafetyRules.BackupAssemblyComponentCopy);
            }
        }
        if (componentCopies.Count != 0)
            _result["componentCopies"] = JsonSerializer.SerializeToNode(componentCopies.Values, Wire);
        var checkpoint = AgentAssemblyCheckpoint.Capture(_app, live, baseline, _plan.Request.Instance, work.Path, hidden,
            RequireHolding, options.TransformTolerance, cancel, allowUnprotectedChildRegen: true, phase: checkpointPhase, splines: splines);
        var checkpointFile = LivePartWritePreflight.ReadFile(checkpoint.CopyPath);
        ClosedStepAct.RequireSession(_app, ui, beforeSession, cancel);
        VerifyDisk();
        _result["checkpoint"] = JsonSerializer.SerializeToNode(checkpoint, Wire);
        _result["checkpointId"] = checkpoint.CheckpointId;
        report(new("checkpointRetained", checkpoint.CopyPath, checkpoint.CheckpointId));

        var opened = new List<UiDocument>();
        ClosedStepAct.SessionState? openedState = null;
        var parameters = Parameters(_plan);
        var scopes = new AssemblyRestoringScopes(model, target.Title, live.State.DocumentRef, options.TransformTolerance, report, cancel);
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
                AgentAssemblyCreate.OpenInput(_app, input, ui, opened, report);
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
            openedState = ClosedStepAct.CaptureSession(_app, ui, cancel);
            CaptureProtectedPartContent();
            Exception? bodyFailure = null;
#pragma warning disable CA1031 // Capture the snippet failure before reporting deferred scope exit failures.
            try
            {
                using (options.ExpectNoNetChange ? scopes.Begin() : null)
                    _result["result"] = ExecuteInMemoryEdit(runtime, model, parameters, ui, target);
            }
            catch (Exception error) when (CaptureAssemblyUnwinding(runtime)) { bodyFailure = error; }
#pragma warning restore CA1031
            scopes.VerifyCompleted(bodyFailure);
            if (runtime.Denied)
                throw new IOException("The snippet attempted a Kit operation outside the live assembly edit.");
            Verify();
        }
#pragma warning disable CA1031 // A failed snippet still needs independent post-act evidence and a retained cleanup receipt.
        catch (Exception error) { failure = error; }
#pragma warning restore CA1031

        // Issue #64: a part the assembly loads that the snippet changed is restored on every way out of the verification, and the
        // failure is classified (RestoreChangedParts). The route never keeps such a change.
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
                catch
                {
                    RetainCreated(observations.CreatedSince(model, baseline, options.TransformTolerance,
                        error => report(new("assemblyCleanupEvidenceUnavailable", target.Path, error.Message))));
                    throw;
                }
                var artifact = RetainCreated(difference.Created);
                var published = AssemblyObjectReference.Publish(live.State.DocumentRef, difference);
                report(new("assemblyDifference", target.Path, JsonSerializer.Serialize(published, Wire)));
                ValidateAssemblyDelta(difference, declared);
                VerifyExactCreatedBindings(difference.Created.Components);
                var current = AgentDocuments.Observe(_app, model);
                if (current.Path != live.State.Path || current.Configuration != live.State.Configuration || !current.Visible ||
                    current.DocumentRef != live.State.DocumentRef)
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

                // SPEC/11 §6.4 item 6: a snippet that can reach component documents leaves no change in a clean part the assembly loads,
                // even one the checks cannot see: each is reloaded from its saved file, then the assembly is rebuilt once and must
                // still match what was verified.
                string[] reloadedComponents = [];
                if (reachesComponents && SettleProtectedParts() is { } pass)
                {
                    if (!pass.Quiet)
                        throw LoadedPartRefusal(pass, new IOException("A part the assembly loads changed when it was reloaded after the edit."),
                            _plan.Request.Waivable);
                    reloadedComponents = pass.Reloaded;
                    if (reloadedComponents.Length != 0)
                    {
                        // The restore pass rebuilt the assembly once after the reloads.
                        if (pass.Rebuild?.Failure is { } rebuildFailure)
                            report(new("rebuildWarning", target.Path, "After its parts were reloaded, " + rebuildFailure + "."));
                        if (!verified.Compare(model, AgentAssemblySnapshot.Read(model, cancel), options.TransformTolerance).IsEmpty)
                            throw new AssemblyVerificationException("Reloading the parts the snippet could reach changed the verified assembly.");
                        current = AgentDocuments.Observe(_app, model);
                        _warnings.Add("The snippet can reach the documents of the parts the assembly loads, so SW-Agent reloaded the clean ones " +
                            $"({string.Join(", ", reloadedComponents)}) from their saved files after it: the live assembly edit never keeps a change to them." +
                            (pass.OtherHolders.Length == 0 ? "" : $" Also loaded by {string.Join(", ", pass.OtherHolders.Select(title => $"'{title}'"))}, which may need a rebuild."));
                    }
                    if (pass.NotChecked.Length != 0)
                        _warnings.Add("Not checked for changes the content read cannot see (Guarded reloads only a part provably loaded from its " +
                            $"unchanged saved file): {string.Join("; ", pass.NotChecked)}.");
                }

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
                    saveFlagSet = !live.State.Dirty && current.Dirty,
                    artifacts = artifact is null ? Array.Empty<AgentDocumentArtifact>() : [artifact],
                }, Wire)!.AsObject();
                if (!options.ExpectNoNetChange && addedEquations.Length != 0)
                    receipt["addedEquations"] = JsonSerializer.SerializeToNode(addedEquations, Wire);
                if (reloadedComponents.Length != 0)
                    receipt["reloadedComponents"] = new JsonArray([.. reloadedComponents.Select(title => (JsonNode?)JsonValue.Create(title))]);
                if (dirtiedInContext.Count != 0)
                    receipt["dirtiedReferencing"] = new JsonArray([.. dirtiedInContext.Distinct(PathIdentity.Comparer).Select(path => (JsonNode?)JsonValue.Create(path))]);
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
            // Review finding 2: a control failure (cancelled, interrupted, input released, SolidWorks lost) keeps its own classification;
            // what the restore pass did is in its events.
            if (outcome is null || outcome.Quiet || IsControlFailure(error))
                throw;
            throw LoadedPartRefusal(outcome, error, _plan.Request.Waivable);
        }

        AgentDocumentArtifact? RetainCreated(AssemblyObjectSet created)
        {
            var artifact = AgentAssemblyEditCleanup.Retain(work.Path, request.ChangeId, request.OwnerSessionId, _plan.Request.Instance,
                _plan.Request.WorkerGeneration, live.State, files.SingleOrDefault(file => PathIdentity.Comparer.Equals(file.Path, live.State.Path))?.State,
                created, options.TransformTolerance);
            if (artifact is not null)
                report(new("artifactRetained", artifact.ArtifactRef, "Created assembly occurrences and mates can be inspected for cleanup."));
            return artifact;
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

        void VerifyDisk()
        {
            if (observer is not null)
                LiveEditDiskVerification.RequireUnchanged([], observer.Verify(CancellationToken.None), report);
            foreach (var file in files)
                if (LivePartWritePreflight.ReadFile(file.Path) != file.State)
                    throw new IOException($"The saved file '{file.Path}' changed during the live assembly edit.");
            if (checkpointFile.Sha256 != checkpoint.Sha256 || LivePartWritePreflight.ReadFile(checkpoint.CopyPath) != checkpointFile)
                throw new IOException("The saved assembly checkpoint changed during the live edit.");
        }

        void CaptureProtectedPartContent()
        {
            foreach (var part in ui.Inventory(_app).Where(document => protectedPartPaths.Contains(document.Path)))
            {
                using var current = AgentDocuments.Resolve(_app, part.Path);
                if (current.Model is PartDoc && !protectedContent.ContainsKey(part.Identity))
                    protectedContent.Add(part.Identity, new(part.Path, part.Title, current.State.Dirty, current.Model.IsOpenedReadOnly(),
                        ReadProtectedPart(current), inContextPaths.Contains(part.Path)));
            }
        }

        // Issue #64 and its reviews (SPEC/11 §6.4 item 6): the snippet reached a part the assembly loads (Component2.GetModelDoc2, say)
        // and changed it. The route never keeps that change, in any mode. On every way out of the verification each protected part is
        // checked: its content against the read before the snippet, and its save flag (a part that was clean and now has unsaved changes
        // was changed, even where the content read cannot see it), except a part with in-context references to this assembly, which an
        // assembly edit may dirty without changing its content. A changed part is reloaded from its saved file only when that file is
        // provably what SolidWorks has loaded (RestoreBlocker), proven by the same read, and read again after the one assembly rebuild.
        // In Guarded, a snippet that names a call handing back another document also gets every clean part reloaded that way, for
        // changes no check sees; in Ask and Auto only parts with a detected change are reloaded. Cancellation stops between parts: a
        // part is either reloaded and checked, or not touched. It runs once (the success path's result is kept for the failure path).
        // Returns what it found, or null when every protected part is as it was and nothing was reloaded.
        ProtectedPartsOutcome? SettleProtectedParts()
        {
            if (settled)
                return settledOutcome;
            settled = true;
            var guarded = _plan.Request.Waivable is not { Length: > 0 };
            var reloaded = new List<(ProtectedPart Part, string Name)>();
            var notChecked = new List<string>();
            var changed = new List<string>();
            var restored = new List<(ProtectedPart Part, string Name)>();
            var kept = new List<string>();
            var unread = new List<string>();
            var ownRouteRefuses = false;
            foreach (var (identity, part) in protectedContent)
            {
                string? difference;
                try
                {
                    using var document = AgentDocuments.Resolve(_app, part.Path);
                    var now = postContent.TryGetValue(identity, out var read) ? read : ReadProtectedPart(document);
                    difference = ProtectedPartDifference(part.Content, now, part.Dirty, document.State.Dirty, part.InContext);
                }
#pragma warning disable CA1031 // A part that cannot be read after the act is named in the refusal; it never drops out.
                catch (Exception unreadable)
#pragma warning restore CA1031
                {
                    unread.Add($"'{part.Title}' ({unreadable.Message})");
                    report(new("protectedPartUnverified", part.Path, unreadable.Message));
                    continue;
                }
                if (difference is null)
                {
                    // Guarded, with a snippet that can reach component documents: a change no check sees (a document setting such as
                    // the unit system leaves the content and the save flag as they were) is discarded by reloading the clean part.
                    if (!guarded || !reachesComponents || part.Dirty || part.InContext)
                        continue;
                    var blocked = cancel.IsCancellationRequested ? "the job was cancelled before it was reloaded" : RestoreProtectedPart(part);
                    if (blocked is null)
                        reloaded.Add((part, part.Title));
                    else
                    {
                        notChecked.Add($"'{part.Title}' ({blocked})");
                        report(new("protectedPartUnverified", part.Path, "Not checked for changes the content read cannot see: " + blocked + "."));
                    }
                    continue;
                }
                changed.Add($"'{part.Title}' ({difference})");
                // The part's own route refuses a read-only part with no relaxed path, so no mode makes this change possible there.
                ownRouteRefuses |= part.ReadOnly;
                var reason = cancel.IsCancellationRequested ? "the job was cancelled before it was reloaded" : RestoreProtectedPart(part);
                if (reason is null)
                    restored.Add((part, $"'{part.Title}'"));
                else
                {
                    var copy = componentCopies.GetValueOrDefault(part.Path);
                    kept.Add($"'{part.Title}' ({reason}{(copy is null ? "" : $"; its state before the edit is in the live copy '{copy.CopyPath}'")})");
                    report(new("protectedPartChanged", part.Path, "Not restored: " + reason + "."));
                }
            }
            if (changed.Count == 0 && unread.Count == 0 && reloaded.Count == 0 && notChecked.Count == 0)
                return settledOutcome = null;
            string? rebuild = null;
            if (restored.Count != 0 || reloaded.Count != 0)
            {
#pragma warning disable CA1031 // The rebuild's outcome is part of the refusal; it never hides the restore.
                try
                {
                    RequireHolding();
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
                            "The part the assembly loads was reloaded from its unchanged saved file and matches its content before the edit."));
                foreach (var (part, name) in reloaded.ToArray())
                    if (AfterRebuild(part) is { } after)
                    {
                        reloaded.Remove((part, name));
                        changed.Add($"'{name}' ({after})");
                        kept.Add($"'{name}' ({after})");
                        report(new("protectedPartChanged", part.Path, "After the reload: " + after + "."));
                    }
            }
            bool? assemblyDirtied = null;
#pragma warning disable CA1031 // The assembly's own state is reported when it can be read.
            try { assemblyDirtied = !live.State.Dirty && AgentDocuments.Observe(_app, model).Dirty; }
            catch (Exception) { }
#pragma warning restore CA1031
            return settledOutcome = new([.. changed], [.. restored.Select(item => item.Name)], [.. kept], [.. unread],
                restored.Count == 0 && reloaded.Count == 0 && rebuild is null ? null : new(rebuild, assemblyDirtied == true),
                OtherHolders([.. restored.Concat(reloaded).Select(item => item.Part.Path)]), ownRouteRefuses)
            {
                Reloaded = [.. reloaded.Select(item => item.Name)],
                NotChecked = [.. notChecked],
            };

            string? AfterRebuild(ProtectedPart part)
            {
                try
                {
                    using var document = AgentDocuments.Resolve(_app, part.Path);
                    var now = ReadProtectedPart(document);
                    return now != part.Content ? "the assembly rebuild changed it again: " +
                        AgentDocuments.FirstContentDifference(part.Content, now, includeSketchName: true) :
                        document.State.Dirty ? "the assembly rebuild left it with unsaved changes" : null;
                }
#pragma warning disable CA1031 // A part that cannot be read after the rebuild is not claimed as restored.
                catch (Exception unreadable) { return "it could not be read after the assembly rebuild: " + unreadable.Message; }
#pragma warning restore CA1031
            }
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
                    .Where(node => node.State.Type == (int)swDocumentTypes_e.swDocASSEMBLY && node.State.DocumentRef != live.State.DocumentRef &&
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
                if (RestoreBlocker(part.Dirty, part.ReadOnly, saved?.State, saved is null ? null : LivePartWritePreflight.ReadFile(part.Path),
                        hold.IsHolding) is { } blocker)
                    return blocker;
                // Review finding 7: a worker killed during the reload leaves this mark of a part that may be half restored.
                report(new("protectedPartRestoring", part.Path, "Reloading the part from its unchanged saved file to discard the edit's change."));
                int code;
                using (var document = AgentDocuments.Resolve(_app, part.Path))
                {
                    var extension = document.Model.Extension;
                    // Spike 3 (docs/spikes/03-saveas-copy-replace.md, DESIGN §12.8): a component-loaded part reloads in place with the
                    // assembly open; discard drops the in-memory change. A worker-opened input stays read-only.
                    try { code = extension.ReloadOrReplace(part.ReadOnly, part.Path, true, true); }
                    finally { ComObjects.Release(extension); }
                }
                if (code != (int)swComponentReloadError_e.swReloadOkay)
                    return $"SolidWorks did not reload it (swComponentReloadError_e {code})";
                // A reload may hand back a new document object: resolve it again by its path.
                using var reloaded = AgentDocuments.Resolve(_app, part.Path);
                if (reloaded.State.Dirty)
                    return "it was reloaded but still has unsaved changes";
                var now = ReadProtectedPart(reloaded);
                if (now != part.Content)
                    return "it was reloaded but still differs: " + AgentDocuments.FirstContentDifference(part.Content, now, includeSketchName: true);
                if (LivePartWritePreflight.ReadFile(part.Path) != saved!.State)
                    return "its saved file changed during the reload";
                return null;
            }
#pragma warning disable CA1031 // A failed restore is reported in the refusal; it never hides the change.
            catch (Exception failed)
#pragma warning restore CA1031
            {
                return "restoring it failed: " + failed.Message;
            }
        }

        static string ReadProtectedPart(AgentDocument document)
        {
            if (document.Model is not PartDoc || document.State.Configuration is not { } config)
                throw new IOException($"The protected component document '{document.State.Title}' cannot be verified.");
            return AgentDocuments.ReadAssemblyPartContent(document.Model, config, document.State.Title, splines, CancellationToken.None);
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
            var current = ClosedStepAct.CaptureSession(_app, ui, CancellationToken.None);
            var expected = beforeSession.Models.Keys.Concat(opened.Where(doc => heldPaths.Contains(doc.Path)).Select(doc => doc.Identity)).ToHashSet();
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
                throw new IOException("The live assembly edit changed the open document inventory outside its declared component inputs.");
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
            foreach (var identity in expected.Where(identity => identity != target.Identity && !admitted.Contains(identity)))
            {
                var previous = beforeSession.Models.GetValueOrDefault(identity) ??
                    openedState?.Models.GetValueOrDefault(identity) ??
                    throw new IOException("The worker-opened input lacks a verified starting state.");
                var observed = current.Models[identity];
                var doc = previous.Selection.Document;
                using var bystander = AgentDocuments.Resolve(_app, doc.Path.Length == 0 ? "doc:" + doc.Title : doc.Path);
                var state = observed.State;
                if (protectedContent.TryGetValue(identity, out var protectedPart))
                {
                    var actualContent = ReadProtectedPart(bystander);
                    postContent[identity] = actualContent;
                    if (actualContent != protectedPart.Content)
                    {
                        var contentDifference = AgentDocuments.FirstContentDifference(protectedPart.Content, actualContent, includeSketchName: true);
                        throw SafetyRules.Attach(new IOException($"The live assembly edit changed the protected document '{doc.Title}': {contentDifference}."),
                            SafetyRules.ScopeAssemblyEditLoadedPart);
                    }
                    // Review finding 1: the content read covers features, the active configuration's dimensions and properties, not
                    // material, appearance, document settings or other configurations. A part that was clean and now has unsaved changes
                    // was changed, whatever the read shows.
                    if (!previous.State.Dirty && state.Dirty)
                    {
                        // Review finding 5: a part with in-context references to this assembly may turn dirty with its content unchanged
                        // when the edit moves or rebuilds what it refers to; it is reported as dirtiedReferencing, not refused.
                        if (!protectedPart.InContext)
                            throw SafetyRules.Attach(new IOException($"The live assembly edit left unsaved changes in the protected document '{doc.Title}'."),
                                SafetyRules.ScopeAssemblyEditLoadedPart);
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

    // A part the live assembly edit protects, as it was before the snippet (issue #64): what RestoreChangedParts compares and restores.
    private sealed record ProtectedPart(string Path, string Title, bool Dirty, bool ReadOnly, string Content, bool InContext);

    /// <summary>
    /// How a protected part changed through a live assembly edit, in words, or null when it did not (SPEC/11 §6.4 item 6): any change
    /// of its content; or a part that was clean and now has unsaved changes, which the content read cannot always explain (material,
    /// settings, other configurations), unless the part has in-context references to this assembly, which the edit may dirty by moving
    /// or rebuilding what they refer to (review finding 5: top-down assemblies).
    /// </summary>
    /// <param name="before">Its content before the snippet.</param>
    /// <param name="now">Its content now.</param>
    /// <param name="dirtyBefore">Whether it had unsaved changes before the snippet.</param>
    /// <param name="dirtyNow">Whether it has them now.</param>
    /// <param name="inContext">Whether it has in-context references to the edited assembly.</param>
    /// <returns>The change, or null.</returns>
    internal static string? ProtectedPartDifference(string before, string now, bool dirtyBefore, bool dirtyNow, bool inContext) =>
        now != before ? AgentDocuments.FirstContentDifference(before, now, includeSketchName: true)
        : !dirtyBefore && dirtyNow && !inContext ? "SolidWorks marked it changed, in something the content read does not cover" : null;

    /// <summary>
    /// The saved parts a live assembly edit protects (issue #64): the assembly's saved components and the declared inputs that were
    /// already open. A declared input the worker opens itself is not a user document: it is opened read-only and closed again when the
    /// assembly does not keep it, so it is checked as a new occurrence, not as a protected part (review of PR #65, finding 1).
    /// </summary>
    /// <param name="components">The saved paths of the assembly's components before the edit.</param>
    /// <param name="inputs">The declared component inputs.</param>
    /// <returns>The protected paths.</returns>
    internal static HashSet<string> ProtectedPartPaths(IEnumerable<string> components, IEnumerable<AgentAssemblyCreate.Input> inputs) =>
        components.Concat(inputs.Where(input => input.Live is not null).Select(input => input.Path))
            .Where(path => path.Length != 0).ToHashSet(PathIdentity.Comparer);

    /// <summary>
    /// Why a part the assembly loads, which the live assembly edit changed, cannot be reloaded to its state before the edit; null when
    /// it can (issue #64). Only a part whose state before the edit was its saved file can: it was clean, SolidWorks loaded it writable
    /// (so the file is the version loaded: spike 3 found such a file refuses writes and deletes by other processes), and the file is as
    /// preflight recorded it. A reload never replaces what the user has loaded with a different file (SPEC/11 §6.4 item 6).
    /// </summary>
    /// <param name="dirtyBefore">Whether the part had unsaved changes before the edit.</param>
    /// <param name="loadedReadOnly">Whether SolidWorks has the part loaded read-only.</param>
    /// <param name="recorded">Its saved file as preflight recorded it, or null when none was recorded.</param>
    /// <param name="current">Its saved file now.</param>
    /// <param name="holding">Whether SW-Agent still holds SolidWorks input.</param>
    /// <returns>The reason, in words, or null.</returns>
    internal static string? RestoreBlocker(bool dirtyBefore, bool loadedReadOnly, WriteFileState? recorded, WriteFileState? current, bool holding) =>
        dirtyBefore ? "it had unsaved changes before the edit, which no saved file holds, and a reload would discard those too" :
        // Spike 3: SolidWorks holds a part it loaded writable with a share mode that refuses writes and deletes, so its saved file is
        // the version it loaded; a read-only load leaves the file writable by others, so the file may be a newer version.
        loadedReadOnly ? "it is loaded read-only, so its saved file may be a different version from the one loaded, which SW-Agent does not replace" :
        recorded is null ? "its saved file was not recorded before the edit" :
        current != recorded ? "its saved file changed too, so it no longer holds the state before the edit" :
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
        /// <summary>The unchanged clean parts reloaded anyway because the snippet could reach component documents (SPEC/11 §6.4 item 6).</summary>
        internal string[] Reloaded { get; init; } = [];

        /// <summary>The clean parts Guarded's reload left alone, each with the reason: a read-only load, a cancelled job, a failed reload.</summary>
        internal string[] NotChecked { get; init; } = [];

        /// <summary>Whether nothing was found: only unchanged parts were reloaded or left unchecked, which refuses nothing by itself.</summary>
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
                "before the edit, also after the assembly rebuild.";
        if (outcome.Rebuild is { } rebuild)
            message += " The assembly was rebuilt once" + (rebuild.Failure is { } failure ? $", but {failure}" : "") +
                (rebuild.AssemblyDirtied ? "; it now has unsaved changes it did not have before the edit." : ".");
        if (outcome.OtherHolders.Length != 0)
            message += $" Also loaded by {string.Join(", ", outcome.OtherHolders.Select(title => $"'{title}'"))}, which may need a rebuild.";
        if (outcome.Kept.Length != 0)
            message += $" Not restored, still holding the change: {string.Join("; ", outcome.Kept)}.";
        if (outcome.Unread.Length != 0)
            message += $" Could not be checked after the edit: {string.Join("; ", outcome.Unread)}.";
        if (outcome.NotChecked.Length != 0)
            message += $" Not checked for changes the content read cannot see: {string.Join("; ", outcome.NotChecked)}.";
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
