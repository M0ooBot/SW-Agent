using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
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
        var protectedPartPaths = baseline.Components.Where(item => !item.Virtual).Select(item => item.Path).Concat(declared)
            .Where(path => path.Length != 0).ToHashSet(PathIdentity.Comparer);
        var protectedContent = new Dictionary<Guid, ProtectedPart>();
        CaptureProtectedPartContent();
        if (baseline.Fingerprint() != _plan.Evidence["assemblySnapshotSha256"]?.GetValue<string>())
            throw new IOException("The live assembly state changed after approval.");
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
            if (RestoreChangedParts(error) is { } refusal)
                throw refusal;
            throw;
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
                        ReadProtectedPart(current)));
            }
        }

        // Issue #64: the snippet reached a part the assembly loads (Component2.GetModelDoc2, say) and changed it. The route never keeps
        // that change, in any mode. A part whose pre-edit state was its saved file (clean before, saved file unchanged) is reloaded from
        // that file, discarding the change, and proven by the same content comparison that found it; the assembly is then rebuilt once
        // (EditRebuild3, gotcha 93) so it agrees with the restored part. A part that had unsaved changes before the edit is not reloaded:
        // no copy holds its pre-edit state, and a reload would discard the user's earlier changes as well. Returns the classified
        // refusal, or null when no protected part changed (the original failure then stands as it is).
        IOException? RestoreChangedParts(Exception error)
        {
            var restored = new List<string>();
            var kept = new List<string>();
            var changed = new List<string>();
            foreach (var part in protectedContent.Values)
            {
                string difference;
                try
                {
                    using var document = AgentDocuments.Resolve(_app, part.Path);
                    var now = ReadProtectedPart(document);
                    if (now == part.Content)
                        continue;
                    difference = AgentDocuments.FirstContentDifference(part.Content, now, includeSketchName: true);
                }
#pragma warning disable CA1031 // A part that cannot be read after the act is reported; the failure that ended the act still stands.
                catch (Exception unreadable)
#pragma warning restore CA1031
                {
                    report(new("protectedPartUnverified", part.Path, unreadable.Message));
                    continue;
                }
                changed.Add($"'{part.Title}' ({difference})");
                var reason = RestoreProtectedPart(part);
                if (reason is null)
                {
                    restored.Add($"'{part.Title}'");
                    report(new("protectedPartRestored", part.Path,
                        "The part the assembly loads was reloaded from its unchanged saved file and matches its content before the edit."));
                }
                else
                {
                    kept.Add($"'{part.Title}' ({reason})");
                    report(new("protectedPartChanged", part.Path, "Not restored: " + reason + "."));
                }
            }
            if (changed.Count == 0)
                return null;
            if (restored.Count != 0)
            {
#pragma warning disable CA1031 // The rebuild is reported; the refusal below states what was restored either way.
                try
                {
                    RequireHolding();
                    if (!model.EditRebuild3())
                        report(new("rebuildWarning", target.Path, "EditRebuild3 reported a failed rebuild of the assembly after the restore."));
                }
                catch (Exception rebuild) { report(new("assemblyRebuildAfterRestore", target.Path, rebuild.Message)); }
#pragma warning restore CA1031
            }
            return LoadedPartRefusal(changed, restored, kept, error, _plan.Request.Waivable);
        }

        // Null when the part was reloaded and proven unchanged; otherwise why it was left as the edit left it.
        string? RestoreProtectedPart(ProtectedPart part)
        {
            var saved = files.SingleOrDefault(file => PathIdentity.Comparer.Equals(file.Path, part.Path));
            try
            {
                if (RestoreBlocker(part.Dirty, saved?.State, saved is null ? null : LivePartWritePreflight.ReadFile(part.Path), hold.IsHolding) is { } blocker)
                    return blocker;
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
                if (dirtyLoadedParts.Contains(identity) && !previous.State.Dirty && state.Dirty)
                    state = state with { Dirty = false, Stamp = previous.State.Stamp };
                if (protectedContent.TryGetValue(identity, out var protectedPart))
                {
                    var actualContent = ReadProtectedPart(bystander);
                    if (actualContent != protectedPart.Content)
                    {
                        var contentDifference = AgentDocuments.FirstContentDifference(protectedPart.Content, actualContent, includeSketchName: true);
                        throw SafetyRules.Attach(new IOException($"The live assembly edit changed the protected document '{doc.Title}': {contentDifference}."),
                            SafetyRules.ScopeAssemblyEditLoadedPart);
                    }
                }
                if (observed.Visible != previous.Visible || !previous.State.SameAs(state) ||
                    !previous.Selection.Matches(ui, observed.Selection, bystander.Model))
                    throw new IOException($"The live assembly edit changed the protected document '{doc.Title}'.");
            }
        }
    }

    // A part the live assembly edit protects, as it was before the snippet (issue #64): what RestoreChangedParts compares and restores.
    private sealed record ProtectedPart(string Path, string Title, bool Dirty, bool ReadOnly, string Content);

    /// <summary>
    /// Why a part the assembly loads, which the live assembly edit changed, cannot be reloaded to its state before the edit; null when
    /// it can (issue #64). Only a part whose state before the edit was its saved file can: it was clean, and the file is as recorded.
    /// </summary>
    /// <param name="dirtyBefore">Whether the part had unsaved changes before the edit.</param>
    /// <param name="recorded">Its saved file as preflight recorded it, or null when none was recorded.</param>
    /// <param name="current">Its saved file now.</param>
    /// <param name="holding">Whether SW-Agent still holds SolidWorks input.</param>
    /// <returns>The reason, in words, or null.</returns>
    internal static string? RestoreBlocker(bool dirtyBefore, WriteFileState? recorded, WriteFileState? current, bool holding) =>
        dirtyBefore ? "it had unsaved changes before the edit, which no copy holds, and a reload would discard those too" :
        recorded is null ? "its saved file was not recorded before the edit" :
        current != recorded ? "its saved file changed too, so it no longer holds the state before the edit" :
        !holding ? "SolidWorks input was handed back to the user before the part could be reloaded" :
        null;

    /// <summary>
    /// The refusal of a live assembly edit that changed parts the assembly loads (issue #64): <c>scope.assembly-edit-loaded-part</c>,
    /// naming what changed, what was restored and what was not, and the failure that ended the act when it was another one. Where the
    /// request's waivable set allows the rule (Ask, Auto), its relaxed path is the part's own live edit, not this route, so the refusal
    /// is marked as having none here (SPEC/11 §2.2 item 4).
    /// </summary>
    /// <param name="changed">Each changed part and its first difference.</param>
    /// <param name="restored">The parts reloaded and proven unchanged.</param>
    /// <param name="kept">The parts left as the edit left them, each with its reason.</param>
    /// <param name="error">The failure that ended the act.</param>
    /// <param name="waivable">The request's waivable classes.</param>
    /// <returns>The refusal, wrapping <paramref name="error"/>.</returns>
    internal static IOException LoadedPartRefusal(IReadOnlyList<string> changed, IReadOnlyList<string> restored, IReadOnlyList<string> kept,
        Exception error, IReadOnlyCollection<string>? waivable)
    {
        var message = $"The live assembly edit changed {string.Join(", ", changed)}, which the assembly loads. The live assembly edit " +
            "never keeps a change to a part the assembly loads: only the part's own live edit may change it (SPEC/11 §6.4).";
        if (restored.Count != 0)
            message += $" Restored: {string.Join(", ", restored)}, reloaded from the unchanged saved file and verified to match the state " +
                "before the edit; the assembly was rebuilt once.";
        if (kept.Count != 0)
            message += $" Not restored: {string.Join("; ", kept)}. Its saved file is unchanged unless its reason says otherwise.";
        if (SafetyRules.RuleOf(error) != SafetyRules.ScopeAssemblyEditLoadedPart)
            message += " Also: " + error.Message;
        var refusal = SafetyRules.Attach(new IOException(message, error), SafetyRules.ScopeAssemblyEditLoadedPart);
        return SafetyWaivers.Allows(waivable, SafetyRules.ScopeAssemblyEditLoadedPart) ? SafetyRules.MarkNoRelaxedPath(refusal) : refusal;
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
