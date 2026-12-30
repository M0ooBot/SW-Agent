using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;
using SwAgent.Core.Timing;

namespace SwAgent.Host.Jobs;

internal sealed partial class AgentWriteAct
{
    internal static bool IsSaveSetGateRefusal(Exception failure, JobError? known, bool cancelled, bool holding) =>
        known is null && !cancelled && holding && failure is not StaleMeasurementException &&
        failure is IOException or JsonException or UnauthorizedAccessException or COMException or Win32Exception;

    // SPEC/11 §6.5: an unverified save-set member's copy and the evidence its reduced verification compares.
    private sealed record UnverifiedMember(AgentUnverifiedCopy Copy, int BodyCount, LiveStepGeometry? Geometry);

    internal static void RequireSaveSetBystander(string title, ClosedStepAct.SessionModel before, ClosedStepAct.SessionModel after,
        Func<bool> sameSelection)
    {
        if (!before.State.SameAs(after.State) || before.Visible != after.Visible || !sameSelection())
            throw new IOException($"The open bystander '{title}' changed during first save.");
    }

    internal static string SaveSetMemberFailureMessage(AgentFirstSaveSetTarget target, string detail) =>
        $"Save-set member {target.Document.DocumentRef} ('{target.Document.Title}'): {detail}";

    private JsonObject FirstSaveSet(OutputDirectory work)
    {
        var scope = AgentFirstSaveSetScope.Read(_plan, requirePartEvidence: true);
        var order = scope.SaveOrder().ToArray();
        var assemblyTarget = scope.Targets.SingleOrDefault(item => item.Document.Type == 2);
        var assembly = _plan.Evidence["assemblySnapshot"]?.Deserialize<AgentAssemblySnapshot>(Wire);
        var components = _plan.Evidence["assemblyComponents"]?.Deserialize<AgentFirstSaveSet.Component[]>(Wire) ?? [];
        var targetRefs = scope.Targets.Select(item => item.Document.DocumentRef).ToHashSet(StringComparer.Ordinal);
        var files = new Dictionary<string, JsonObject>(PathIdentity.Comparer);
        var pins = new List<SafeFileHandle>();
        var locks = new Dictionary<string, FileObjectIdentity>(PathIdentity.Comparer);
        var written = new List<FileWriteObservation>();
        var pending = new Dictionary<string, FileWriteObservation>(PathIdentity.Comparer);
        var targetWork = new Dictionary<string, OutputDirectory>(PathIdentity.Comparer);
        var partProofs = new Dictionary<string, FirstSavePartProof>(StringComparer.Ordinal);
        // SPEC/11 §6.5 (#22): members the preflight found unverifiable save from an unverified copy, compared by body count and solid.
        var unverifiedParts = new Dictionary<string, UnverifiedMember>(StringComparer.Ordinal);
        var timingJournal = captureJournal is null ? new StageTiming() : new StageTiming(
            entry => captureJournal.Record(entry.CallSite, entry.Milliseconds, entry.Sequence), captureJournal.RecordStart);
        var timings = order.ToDictionary(target => target.Document.DocumentRef,
            target => timingJournal.At(target.Document.DocumentRef), StringComparer.Ordinal);
        JsonObject? stoppedAt = null;
        string? difference = null;
        string? stopReason = null;
        string? publishingLeaf = null;
        FileObjectIdentity? publishingIdentity = null;
        var states = new Dictionary<string, AgentDocumentState>(StringComparer.Ordinal);
        var expectedTree = scope.OutputTree;
        var privateRoot = WritePreflight.Resolve(data.Root);
        var runtime = new Runtime(_app, caller, cancel);
        var next = 0;

        foreach (var target in scope.Targets)
            files[target.Destination] = new JsonObject
            {
                ["destination"] = target.Destination,
                ["previousDocumentRef"] = target.Document.DocumentRef,
                ["status"] = "not-saved",
                ["rebasedCurves"] = 0,
            };

        try
        {
            ownedStages?.Start("recheck");
            Stage(null, "recheck");
            using var rechecking = timingJournal.Measure("recheck");
            RequireHolding();
            captureJournal?.RefreshOwnershipInventory(AgentDocuments.OwnershipInventory(_app));
            Recheck(scope, target => SetStage(target, "recheck"));
            RequireHolding();
            if (ownedStages is not null)
            {
                Stage(null, "workspaceSetup");
                ownedStages.Start("workspaceSetup");
            }
        }
        catch (Exception failure)
        {
            if (RecordGateFailure(failure))
                throw new SaveSetRefusedException(GateMessage(failure), failure);
            throw;
        }

        using var ui = new UiDocumentScope();
        var setup = timingJournal.At("setup");
        var session = setup.Time("captureSession", () => ClosedStepAct.CaptureSession(_app, ui, cancel,
            timing: setup.At("captureSession"), journal: journal));
        var active = session.Active;
        var allDocuments = setup.Time("inventory", () => AgentDocuments.Inventory(_app));
        var bystanders = allDocuments.Where(item => !targetRefs.Contains(item.DocumentRef)).ToArray();
        var protectedPaths = bystanders.Where(item => item.Path.Length != 0).Select(item => item.Path)
            .Concat(components.Where(item => item.Disk is not null).Select(item => item.SourcePath))
            .Distinct(PathIdentity.Comparer).ToArray();
        using var protectedFiles = protectedPaths.Length == 0 ? null : FileWriteObservation.Arm(protectedPaths, cancel);
        protectedFiles?.CaptureBaseline(cancel);
        using var output = OutputDirectory.Pin(scope.OutputFolder, ClosedStepAct.Identity(scope.OutputIdentity));
        bool IsSelected(string path) => files.ContainsKey(path);
        var untouched = scope.OutputTree.Where(item => !IsSelected(Path.Combine(output.Path, item.RelativePath))).ToArray();
        using var siblings = StepOutputBackup.Capture(output, work, null, new HashSet<FileObjectIdentity>(), untouched,
            cancel, includeFile: path => !IsSelected(path), allowObservedBackup: true);
        var childFiles = components.Where(item => item.Disk is not null).DistinctBy(item => item.SourcePath, PathIdentity.Comparer).ToArray();
        var outputFolders = expectedTree.Where(item => item.IsDirectory)
            .Select(item => Path.Combine(output.Path, item.RelativePath)).ToArray();
        using var descendants = outputFolders.Length == 0 ? null : FileWriteObservation.ArmDirectories(outputFolders, cancel);
        descendants?.CaptureBaseline(cancel);
        FileWriteObservation? namespaceWatch = null;
        try
        {
            ArmRootWatch();
            for (var index = 0; index < order.Length; index++)
                targetWork.Add(order[index].Destination, work.CreateChild((index + 1).ToString(CultureInfo.InvariantCulture)));

            ownedStages?.Start("prepass");
            timingJournal.Time("prepass", Prepass);
            ownedStages?.Start("workspaceBeforeAct");
            foreach (var target in order)
            {
                var path = target.Destination;
                var memberWork = targetWork[path];
                if (scope.Existing(target) is not { } original)
                    continue;
                var observed = FileWriteObservation.Arm([path], cancel);
                pending.Add(path, observed);
                observed.CaptureBaseline(cancel);
                var leaf = Path.GetFileName(path);
                using var prior = output.OpenForBackup(leaf);
                RequirePriorState(prior.State, prior.LastWriteUtc, original);
                var archive = Path.Combine(memberWork.Path, "prior" + Path.GetExtension(leaf));
                prior.CopyBackup(archive);
                RequirePriorBackup(archive, original);
                files[path]["previousDestinationBackup"] = archive;
                report(new("backupRetained", archive, "The approved original destination was archived and verified."));
            }
            timingJournal.Time("treeBeforeStart", RequireTree);
            Stage(order[0], "beforeSaveAs");
            ownedStages?.Start("actingBoundary");
            Start();
            runtime.SaveOwned = (reference, path) =>
            {
                try { SaveNext(reference, path); }
                catch
                {
                    _ = runtime.Reject("A guarded native save failed. The set cannot continue.");
                    throw;
                }
            };
            ownedStages?.Start("snippet");
            _result["result"] = RunSnippet(runtime, null, Parameters(_plan));
            ownedStages?.Start("verifyingBoundary");
            Verify();
            if (runtime.Denied || next != order.Length)
                throw new IOException("The snippet did not complete every guarded native first save in the approved set.");
            ownedStages?.Start("workspaceBeforeRestore");
            var final = timingJournal.At("finalVerification");
            final.Time("treeBeforeRestore", RequireTree);
            RequireIntegrity(final.At("integrityBeforeRestore"));
            ownedStages?.Start("restoreAndVerifyArchive");
            final.Time("restoreActive", RestoreActive);
            final.Time("verifyArchive", () => siblings.VerifyArchive(cancel));
            ownedStages?.Start("workspaceAfterRestore");
            RequireIntegrity(final.At("integrityAfterRestore"));
            final.Time("treeAfterRestore", RequireTree);
            RequireHolding();
            ownedStages?.Start("writeManifest");
            stoppedAt = null;
            SaveProgress();
            return new JsonObject
            {
                ["summary"] = "Saved the owned document set and verified each native path and live identity.",
                ["files"] = FileResults(),
                ["verification"] = new JsonObject
                {
                    ["bystandersPreserved"] = true,
                    ["savedPathsAndLiveRemapsVerified"] = true,
                    ["outputObservation"] = AgentFirstSaveSetScope.OutputObservation,
                },
            };
        }
        catch (Exception failure)
        {
            stopReason ??= StopReason(failure is SaveSetRefusedException);
            ClosedStepAct.InspectFailedWrite(work.Path, SaveProgress, report);
            if (ownedStages is null)
                AuditFailure();
            else if (ownedStages.CanAuditFailure)
                ClosedStepAct.InspectFailedWrite(output.Path, () =>
                {
                    ownedStages.Start("failureAudit");
                    AuditFailure();
                }, report);
            throw;
        }
        finally
        {
            namespaceWatch?.Dispose();
            foreach (var observation in pending.Values)
                observation.Dispose();
            foreach (var proof in partProofs.Values)
                proof.Dispose();
            foreach (var member in unverifiedParts.Values)
                member.Geometry?.Dispose();
            foreach (var directory in targetWork.Values)
                directory.Dispose();
            foreach (var observation in written)
                observation.Dispose();
            foreach (var pin in pins)
                pin.Dispose();
        }

        void AuditFailure()
        {
            ClosedStepAct.InspectFailedWrite(output.Path, AuditFailedTree, report);
            ClosedStepAct.InspectFailedWrite(output.Path, () => RequireIntegrity(timingJournal.At("failedIntegrity")), report);
            if (hold.IsHolding)
                ClosedStepAct.InspectFailedWrite("(active document)", RestoreActive, report);
        }

        void Prepass()
        {
            if (order.All(target => target.Document.Type != 1))
                return;

            try
            {
                Stage(order.First(target => target.Document.Type == 1), "prepass");
                RequireHolding();
                var content = order.Any(target => target.Document.Type == 1 && target.RecoveryLevel is null) ? ReadPreflightContent() : [];
#if DEBUG
                AgentSaveSetAcceptance.BeforePrepass(data, request, _app, order, () => hold.IsHolding, cancel);
#endif
                foreach (var target in order.Where(target => target.Document.Type == 1))
                {
                    if (target.RecoveryLevel is null)
                        VerifyPart(target, content);
                    else
                        CopyUnverifiedPart(target);
                }
            }
            catch (Exception failure)
            {
                if (RecordGateFailure(failure))
                    throw new SaveSetRefusedException(GateMessage(failure), failure);
                throw;
            }
        }

        Dictionary<string, string> ReadPreflightContent()
        {
            var directory = AgentFirstSaveSetScope.PreflightDirectory(privateRoot, request.ChangeId);
            using var root = OutputDirectory.Pin(directory, FileObjectIdentity.ReadDirectory(directory));
            using var record = root.OpenForBackup(AgentFirstSaveSetScope.PreflightContentName,
                AgentFirstSaveSet.MaxPreflightContentBytes);
            return record.Read(stream => JsonSerializer.Deserialize<Dictionary<string, string>>(stream, Wire))
                ?? throw new IOException("The private preflight evidence is missing.");
        }

        // SPEC/11 §6.5: an unverified member's copy, its body count and its solid, taken in the pre-pass before the first save.
        void CopyUnverifiedPart(AgentFirstSaveSetTarget target)
        {
            var docRef = target.Document.DocumentRef;
            ownedStages?.Start("capture", docRef);
            Stage(target, "prepass");
            RequireHolding();
            using var live = AgentDocuments.Resolve(_app, docRef);
            if (live.State != target.Document || live.Model is not PartDoc part)
                throw new IOException(SaveSetMemberFailureMessage(target, "The member changed after preflight."));
            var copy = AgentDocuments.FirstSaveCheckpointWitness(target, request.OwnerSessionId);
            var saved = UnverifiedLiveCopy.Save(_app, live.State, targetWork[target.Destination].Path, RequireHolding, copy);
            var bodies = AgentDocuments.BodyCount(part);
            unverifiedParts.Add(docRef, new(saved, bodies, bodies == 0 ? null : LiveStepGeometry.Capture(part)));
            files[target.Destination]["unverifiedCopy"] = saved.CopyPath;
            files[target.Destination]["recoveryLevel"] = target.RecoveryLevel;
            files[target.Destination]["verificationLevel"] = RecoveryLevels.VerificationReduced;
            report(new("backupRetained", saved.CopyPath,
                "An unverified native copy of the save-set member was saved for manual recovery. It was not compared to the live model."));
            SaveProgress();
        }

        void VerifyPart(AgentFirstSaveSetTarget target, Dictionary<string, string> content)
        {
            var docRef = target.Document.DocumentRef;
            ownedStages?.Start("capture", docRef);
            Stage(target, "prepass");
            RequireHolding();
            var timing = timings[docRef];
            if (!content.TryGetValue(docRef, out var approved) || approved is null ||
                AgentDocuments.ContentHash(approved) != target.PartEvidence!.ContentSha256)
                throw new IOException("The private preflight content does not match the approved hash.");
            using var live = AgentDocuments.Resolve(_app, docRef);
            var copy = AgentDocuments.FirstSaveCheckpointWitness(target, request.OwnerSessionId);
            var proof = new FirstSavePartProof(target, approved);
            partProofs.Add(docRef, proof);
            var checkpoint = AgentDocuments.CaptureCheckpoint(_app, live.State, targetWork[target.Destination].Path,
                hidden, _ => RequireHolding(), copy, cancel, ownedArtifact: true, timing: timing, saveSetProof: proof);
            files[target.Destination]["checkpointCopy"] = checkpoint.CopyPath;
            files[target.Destination]["checkpointRebasedCurves"] = proof.CheckpointRebasedCurves;
            report(new("checkpointRetained", checkpoint.CopyPath, "The native copy was reopened and compared to the approved live source."));
            ownedStages?.Start("validate", docRef);
            AgentDocuments.ValidateCheckpoint(_app, checkpoint, ownedArtifact: true, cancel, timing, saveSetProof: proof);
            SaveProgress();
        }

        void SaveNext(string documentRef, SwPath destination)
        {
            RequireHolding();
            if (runtime.Denied || next >= order.Length || order[next] is not { } target || target.Document.DocumentRef != documentRef ||
                !PathIdentity.Comparer.Equals(target.Destination, destination.WindowsPath))
                throw runtime.Reject("FirstSaveOwned requires the next approved document reference and its exact native path. Save parts in target order before the assembly.");
            ownedStages?.Start("workspaceBeforeResolve");
            Stage(target, "beforeSaveAs");
#if DEBUG
            AgentSaveSetAcceptance.BeforeMember(data, request, _app, order, next, () => hold.IsHolding, RequireHolding, cancel);
#endif
            var timing = timings[documentRef];
            using var member = timing.Measure("saveMember");
            timing.Time("treeBeforeResolve", RequireTree);
            RequireIntegrity(timing.At("integrityBeforeResolve"));
            ownedStages?.Start("prepareMember", documentRef);
            using var live = AgentDocuments.Resolve(_app, documentRef);
            var owned = AgentDocuments.RequireFirstSaveOwner(_app, documentRef, request.OwnerSessionId);
            if (owned.ArtifactRef != target.ArtifactRef || owned.ChangeId != target.OriginatingChangeId ||
                live.State.DocumentRef != target.Document.DocumentRef || live.State.Path.Length != 0 ||
                !live.State.Visible || live.State.Configuration != target.Document.Configuration ||
                target.Document.Type == 2 && components.All(item => item.SetDocumentRef is null) && live.State != target.Document)
                throw new IOException($"Save-set member {documentRef} changed from the approved live state.");
            Activate(live.State);
            if (AgentDocuments.Observe(_app, live.Model) != live.State)
                throw new IOException("The approved source changed during activation.");

            var path = target.Destination;
            var memberWork = targetWork[path];
            var leaf = Path.GetFileName(path);
            var lockLeaf = "~$" + leaf;
            var lockPath = Path.Combine(output.Path, lockLeaf);
            var file = files[path];
            var old = scope.Existing(target);
            var extension = Path.GetExtension(leaf);
            var priorBackup = Path.Combine(memberWork.Path, "prior" + extension);
            var configuration = live.State.Configuration!;
            var proof = partProofs.GetValueOrDefault(documentRef);
            var unverifiedPart = unverifiedParts.GetValueOrDefault(documentRef);
            var isAssembly = proof is null && unverifiedPart is null;
            var projectedAssembly = isAssembly ? ExpectedAssembly(live.Model) : null;
            var assemblyFeatures = isAssembly ? AgentAssemblyCheckpoint.Features(live.Model, cancel) : null;
            var checkpoint = proof?.Checkpoint ?? (unverifiedPart is not null ? null : timing.Time("captureCheckpoint", () =>
                AgentAssemblyCheckpoint.Capture(_app, live, projectedAssembly!, _plan.Request.Instance, memberWork.Path, hidden,
                    RequireHolding, AgentAssemblySnapshot.DefaultTolerance, cancel)));
            if (isAssembly)
            {
                file["checkpointCopy"] = checkpoint!.CopyPath;
                report(new("checkpointRetained", checkpoint.CopyPath, "The native copy was reopened and compared to the current live source."));
            }
            var (sourceCopy, sourceSha256) = checkpoint is not null ? (checkpoint.CopyPath, checkpoint.Sha256)
                : (unverifiedPart!.Copy.CopyPath, unverifiedPart.Copy.Sha256);

            var reservationLeaf = "reservation" + extension;
            ClosedPartSnapshot.Copy(sourceCopy, Path.Combine(memberWork.Path, reservationLeaf));
            using var reservation = memberWork.Open(reservationLeaf);
            var reservationIdentity = reservation.State.Identity;
            if (!string.Equals(reservation.State.Sha256, sourceSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The reservation bytes do not match the native recovery copy.");
            using (var parent = assemblyTarget is null ? null : AgentDocuments.Resolve(_app, assemblyTarget.Document.DocumentRef))
            {
                if (parent is not null)
                    _ = AgentFirstSaveSet.ReadComponents(_app, (AssemblyDoc)parent.Model, scope, privateRoot, cancel);
                var checkedDestination = AgentFirstSaveSet.RequireDestinationClosed(path, instance, new(live.Model, parent?.Model),
                    parent?.State, cancel);
                file["destinationWasVacant"] = checkedDestination.Vacant;
                file["unreadDocuments"] = new JsonArray([.. checkedDestination.Unread.Select(name => (JsonNode?)JsonValue.Create(name))]);
                if (checkedDestination.Unread.Length != 0)
                    file["unreadRisk"] = WritePreflight.UnreadRisk;
                file["destinationNotes"] = new JsonArray([.. checkedDestination.Notes.Select(note => (JsonNode?)JsonValue.Create(note))]);
            }
            ownedStages?.Start("workspaceBeforeSave");
            timing.Time("treeBeforeSave", RequireTree);
            RequireIntegrity(timing.At("integrityBeforeSave"));
            ownedStages?.Start("checkBeforeSave", documentRef);
            if (proof is not null)
                RequirePartMatches(live, "beforeSaveAs", live.State != target.Document);
            else if (unverifiedPart is not null)
                RequireUnverifiedMatches(live, "beforeSaveAs", live.State != target.Document);
            else if (!AssemblyMatches(live.Model))
                throw new IOException("The checked native assembly changed before SaveAs.");
            if (AgentDocuments.Observe(_app, live.Model) != live.State)
                throw new IOException($"Save-set member {documentRef} changed during the check before SaveAs.");
            ownedStages?.Start("save", documentRef);
            Stage(target, "saveAs");
            RequireHolding();
            captureJournal?.RecordOwnershipMutation(documentRef);
            RequireHolding();
            file["status"] = "unverified";
            SaveProgress();
            publishingLeaf = leaf;
            publishingIdentity = reservationIdentity;
            namespaceWatch!.Dispose();
            namespaceWatch = null;
            if (pending.Remove(path, out var beforePublication))
                beforePublication.Dispose();
            if (old is not null)
            {
                // The move handle requests DELETE access. Acquire it after all tree reads and
                // the selected file's observation have released their incompatible handles.
                using var prior = output.Open(leaf);
                RequirePriorState(prior.State, prior.LastWriteUtc, old);
                RequirePriorBackup(priorBackup, old);
                RequirePriorState(prior.ReadCurrentState(), prior.LastWriteUtc, old);
                RequireHolding();
                prior.MoveNoReplace(memberWork, "escrow" + extension);
            }
            reservation.MoveNoReplace(output, leaf);
            reservation.Dispose();
            pins.Add(output.PinForInPlaceEdit(leaf, reservationIdentity));
            report(new("artifactRetained", path, "The owned first-save reservation was published."));
            Action? publishSaveTiming = null;
            try
            {
                try
                {
                    using var elapsed = timing.Measure("saveAs", publish => publishSaveTiming = publish);
                    RequireHolding();
                    // The journal and COM extension lookup precede the final destination, model and hold checks.
                    SaveAs(live.Model, path, copy: false, beforeSave: () =>
                    {
                        if (output.Find(leaf) != reservationIdentity || Path.Exists(lockPath))
                            throw new IOException("The exact destination or lock path changed before the approved SaveAs.");
                        if (AgentDocuments.Observe(_app, live.Model) != live.State)
                            throw new IOException("The approved source changed before the native save.");
                        RequireHolding();
                    });
                }
                catch
                {
                    ClosedStepAct.InspectFailedWrite(path, RecordSaved, report);
                    throw;
                }
                RecordSaved();
                ArmRootWatch();
            }
            finally { publishSaveTiming?.Invoke(); }

            ownedStages?.Start("verify", documentRef);
            Stage(target, "reopenedCopy");
            using var observed = AgentDocuments.Resolve(_app, documentRef);
            var verifyingCopy = Path.Combine(memberWork.Path, "reopened" + extension);
            ClosedPartSnapshot.Copy(path, verifyingCopy);
            var verified = LivePartWritePreflight.ReadFile(verifyingCopy);
            var saved = LivePartWritePreflight.ReadFile(path);
            var references = projectedAssembly?.Components.Select(item => item.Path).ToHashSet(PathIdentity.Comparer);
            var retained = references is null ? null : AgentDocuments.Inventory(_app)
                .Select(item => item.Path).Where(references.Contains).ToHashSet(PathIdentity.Comparer);
            if (verified.Identity == saved.Identity || verified.Length != saved.Length || verified.Sha256 != saved.Sha256)
                throw new IOException("The private verification copy did not match the saved native bytes.");
            var reopenedMatches = timing.Time("verifyReopenedCopy", () =>
                hidden.With(verifyingCopy, VerifyReopened, cancel, allowedOpenWarnings: 0,
                    retainedDependencies: retained, allowVisibleRetainedDependencies: isAssembly,
                    timing: timing.At("reopen"), beforeOpen: RequireHolding));
            Stage(target, "afterSaveAs");
            if (proof is not null)
                RequirePartMatches(observed, "afterSaveAs");
            else if (unverifiedPart is not null)
                RequireUnverifiedMatches(observed, "afterSaveAs");
            if (!reopenedMatches || isAssembly && !AssemblyMatches(live.Model) ||
                LivePartWritePreflight.ReadFile(verifyingCopy) != verified || LivePartWritePreflight.ReadFile(path) != saved ||
                observed.State != states[documentRef])
                throw new IOException("The reopened native save did not match the approved model or live identity remap.");
            if (old is not null)
                RequirePriorBackup(priorBackup, old);
            file["savedVerificationCopy"] = verifyingCopy;
            file["verification"] = isAssembly ? "Assembly features, occurrences, mates, transforms, equations and saved part paths matched the reopened native file. The source-session check uses the already loaded parts."
                : unverifiedPart is not null ? "Reduced: the body count and the solid matched the reopened native file. Sketches and features were not compared (SPEC/11 §6.5)."
                : "Part features, sketches and body evidence matched the reopened native file.";

            ownedStages?.Start("workspaceAfterSave");
            var newTree = ReadCheckedTree();
            if (!OutsideSelected(expectedTree).SequenceEqual(OutsideSelected(newTree)) ||
                newTree.SingleOrDefault(item => PathIdentity.Comparer.Equals(item.RelativePath, leaf))?.Sha256 != saved.Sha256)
                throw new IOException("An unrelated output entry changed during first save.");
            expectedTree = newTree;
            publishingLeaf = null;
            publishingIdentity = null;
            timing.Time("treeAfterSave", RequireTree);
            RequireIntegrity(timing.At("integrityAfterSave"));
            file["verified"] = true;
            if (next + 1 < order.Length)
                Stage(order[next + 1], "beforeSaveAs");
            else
                SaveProgress();
            next++;
            ownedStages?.Start("snippetAfterMember");
#if DEBUG
            if (next < order.Length)
                OwnedStopAcceptance.Reach(data, new(instance.Pid, instance.Started), request.ChangeId, "betweenSaveSetMembers", cancel);
#endif

            void RecordSaved()
            {
                // Arm post-SaveAs observation before reading model or namespace evidence.
                var observation = FileWriteObservation.Arm([path], CancellationToken.None);
                written.Add(observation);
                observation.CaptureBaseline(CancellationToken.None);
                var native = LivePartWritePreflight.ReadFile(path);
                var state = AgentDocuments.Observe(_app, live.Model);
                if (state.DocumentRef != documentRef || state.Dirty || !state.Visible || state.Configuration != configuration ||
                    !PathIdentity.Comparer.Equals(state.Path, path) || native.Length <= 0 ||
                    StepOutputInventory.Wire(reservationIdentity) != native.Identity)
                    throw new IOException("The first save has no confirmed live native path and file identity remap.");
                ClosedStepAct.RequireCompleteScriptObservation(observation.Verify(CancellationToken.None), report);
                if (LivePartWritePreflight.ReadFile(path) != native)
                    throw new IOException("The native file changed as the save was being recorded.");
                states[documentRef] = state;
                file["status"] = "saved";
                file["verified"] = false;
                file["document"] = JsonSerializer.SerializeToNode(state, Wire);
                file["nativeSha256"] = native.Sha256;
                file["nativeFile"] = JsonSerializer.SerializeToNode(native, Wire);
                SaveProgress();
                captureJournal?.RecordOwnedSave(documentRef);
                report(new("nativeSaveSurvived", path, $"{documentRef} remapped to the native path with SHA-256 {native.Sha256}."));
                if (Path.Exists(lockPath))
                {
                    if ((File.GetAttributes(lockPath) & (FileAttributes.Hidden | FileAttributes.Directory | FileAttributes.ReparsePoint))
                        != FileAttributes.Hidden || output.Find(lockLeaf) is not { } nativeLock)
                        throw new IOException("The SolidWorks native lock entry is not an ordinary hidden file.");
                    pins.Add(output.PinForInPlaceEdit(lockLeaf, nativeLock));
                    locks.Add(lockPath, nativeLock);
                    report(new("nativeLockObserved", lockPath,
                        "An ordinary, singly linked hidden lock appeared during the native save. Identity was checked. Creator and contents are undetermined."));
                }
            }

            IEnumerable<WriteOutputEntry> OutsideSelected(IEnumerable<WriteOutputEntry> tree) => tree.Where(item =>
                !PathIdentity.Comparer.Equals(item.RelativePath, leaf));

            bool AssemblyMatches(ModelDoc2 model) => model is AssemblyDoc &&
                projectedAssembly!.EquivalentCopy(AgentAssemblySnapshot.Read(model, cancel), AgentAssemblySnapshot.DefaultTolerance) &&
                assemblyFeatures!.SequenceEqual(AgentAssemblyCheckpoint.Features(model, cancel));

            bool VerifyReopened(ModelDoc2 copy)
            {
                if (unverifiedPart is not null)
                    return copy is PartDoc reopened && AgentDocuments.BodyCount(reopened) == unverifiedPart.BodyCount &&
                        unverifiedPart.Geometry?.Matches(reopened) != false;
                if (proof is null)
                    return AssemblyMatches(copy);
#if DEBUG
                Action<LiveStepGeometry.CoincidenceObservation>? observeCoincidence =
                    AgentSaveSetAcceptance.MeasureReopenedSymmetry(data, _app, order)
                        ? sample => file["reopenedCoincidence"] = JsonSerializer.SerializeToNode(sample, Wire)
                        : null;
                var comparison = proof.CompareReopened(live.Model, copy, timing.At("reopenedPart"), cancel, observeCoincidence);
#else
                var comparison = proof.CompareReopened(live.Model, copy, timing.At("reopenedPart"), cancel);
#endif
                RequireMatch(comparison.Mismatches);
                file["rebasedCurves"] = comparison.Rebased;
                return true;
            }

            // SPEC/11 §6.5 reduced verification of an unverified member: its state as approved and its body count and solid.
            void RequireUnverifiedMatches(AgentDocument document, string site, bool stateChanged = false)
            {
                var differences = new List<string>();
                if (stateChanged)
                    differences.Add("the live document state changed after the pre-pass");
                if (document.Model is not PartDoc part || AgentDocuments.BodyCount(part) != unverifiedPart!.BodyCount)
                    differences.Add("the body count changed");
                else if (unverifiedPart.Geometry?.Matches(part) == false)
                    differences.Add("the solid no longer occupies the region the pre-pass recorded");
                if (differences.Count == 0)
                    return;
                difference = AgentDocuments.LiveMismatchMessage(document.State.Title, [.. differences]);
                throw new IOException(SaveSetMemberFailureMessage(target, $"{difference} ({site})"));
            }

            void RequirePartMatches(AgentDocument document, string site, bool stateChanged = false)
            {
                var differences = timing.Time(site, () => proof!.LiveMismatches(document.Model, timing.At(site), cancel));
                var mismatches = stateChanged ? ["the live document state changed after the pre-pass", .. differences] : differences;
                if (mismatches.Length == 0)
                    return;
                difference = AgentDocuments.LiveMismatchMessage(document.State.Title, mismatches);
                throw new IOException(SaveSetMemberFailureMessage(target, difference));
            }

            void RequireMatch(string[] differences)
            {
                if (differences.Length == 0)
                    return;
                difference = AgentDocuments.CopyMismatchMessage(differences);
                throw new IOException(SaveSetMemberFailureMessage(target, difference));
            }

        }

        static void RequirePriorState(OutputFileState state, DateTime lastWriteUtc, WriteOutputEntry original)
        {
            if (StepOutputInventory.Wire(state.Identity) != original.Identity || state.Length != original.Length ||
                state.Sha256 != original.Sha256 || lastWriteUtc != original.LastWriteUtc)
                throw new IOException("The approved prior native destination changed.");
        }

        static void RequirePriorBackup(string archive, WriteOutputEntry original)
        {
            var copy = LivePartWritePreflight.ReadFile(archive);
            if (copy.Identity == original.Identity || copy.Length != original.Length || copy.Sha256 != original.Sha256)
                throw new IOException("The original native destination archive does not match the approved bytes.");
        }

        AgentAssemblySnapshot ExpectedAssembly(ModelDoc2 model)
        {
            var references = components.ToDictionary(item => item.Name, StringComparer.Ordinal);
            var projected = assembly! with
            {
                Components = [.. assembly!.Components.Select(item => references.TryGetValue(item.Name, out var reference) &&
                    reference.SetDocumentRef is not null ? item with { Path = reference.Destination, DocumentDirty = false } : item)],
            };
            var actual = AgentFirstSaveSet.ReadComponents(_app, (AssemblyDoc)model, scope, privateRoot, cancel);
            if (actual.Length != components.Length || actual.Any(item =>
                    !references.TryGetValue(item.Name, out var reference) ||
                    !PathIdentity.Comparer.Equals(item.SourcePath, reference.Destination) ||
                    item.SetDocumentRef != reference.SetDocumentRef ||
                    item.Disk != reference.Disk) ||
                !projected.EquivalentCopy(AgentAssemblySnapshot.Read(model, cancel), AgentAssemblySnapshot.DefaultTolerance))
                throw new IOException("The assembly occurrences did not preserve their approved saved and remapped native part paths.");
            return projected;
        }

        void ArmRootWatch()
        {
            namespaceWatch = FileWriteObservation.ArmDirectories([output.Path], cancel);
            namespaceWatch.CaptureBaseline(cancel);
        }

        void RequireTree()
        {
            if (!ReadCheckedTree().SequenceEqual(expectedTree))
                throw new IOException("The approved output inventory changed between native saves.");
        }

        WriteOutputEntry[] ReadCheckedTree()
        {
            RequireOutputObservations();
            var tree = ReadTree();
            RequireOutputObservations();
            return tree;
        }

        void RequireOutputObservations()
        {
            if (namespaceWatch is not null)
                ClosedStepAct.RequireCompleteScriptObservation(namespaceWatch.Verify(CancellationToken.None), report);
            if (descendants is not null)
                ClosedStepAct.RequireCompleteScriptObservation(descendants.Verify(CancellationToken.None), report);
            foreach (var observation in pending.Values.Concat(written))
                ClosedStepAct.RequireCompleteScriptObservation(observation.Verify(CancellationToken.None), report);
            siblings.RequireCoverage(report, CancellationToken.None);
        }

        void AuditFailedTree()
        {
            ClosedStepAct.InspectFailedWrite(output.Path, RequireOutputObservations, report);
            ClosedStepAct.InspectFailedWrite(output.Path, RequireKnownLocks, report);
            var actual = ReadTree(CancellationToken.None, verifyLocks: false).ToDictionary(item => item.RelativePath, PathIdentity.Comparer);
            foreach (var original in expectedTree)
            {
                if (PathIdentity.Comparer.Equals(original.RelativePath, publishingLeaf))
                    continue;
                if (!actual.Remove(original.RelativePath, out var current) || original != current)
                    ReportChanged(original.RelativePath);
            }
            if (publishingLeaf is { } selected &&
                actual.TryGetValue(selected, out var published) && !published.IsDirectory &&
                (publishingIdentity is { } reservation && published.Identity == StepOutputInventory.Wire(reservation) ||
                 expectedTree.Any(item => PathIdentity.Comparer.Equals(item.RelativePath, selected) && item == published)))
                actual.Remove(selected);
            foreach (var leaf in actual.Keys)
                ReportChanged(leaf);

            void ReportChanged(string leaf) => report(new("changedDuringJob", Path.Combine(output.Path, leaf),
                "This output entry differs from the last checked inventory outside the known native first-save publication."));
        }

        WriteOutputEntry[] ReadTree(CancellationToken? token = null, bool verifyLocks = true)
        {
            if (verifyLocks)
                RequireKnownLocks();
            return StepOutputInventory.Read(output, new HashSet<FileObjectIdentity>(), token ?? cancel,
                includeFile: path => !locks.ContainsKey(path), allowObservedBackup: true);
        }

        void RequireKnownLocks()
        {
            foreach (var (path, identity) in locks)
            {
                if (output.Find(Path.GetFileName(path)) != identity ||
                    (File.GetAttributes(path) & (FileAttributes.Hidden | FileAttributes.Directory | FileAttributes.ReparsePoint))
                    != FileAttributes.Hidden)
                    throw new IOException($"The native lock entry '{path}' changed after the authorized save.");
            }
        }

        void RequireIntegrity(StageTiming timing)
        {
            using var phase = JobMeasurements.Phase("verify");
            using var elapsed = timing.Measure("total");
            using (timing.Measure("protectedFiles"))
            {
                if (protectedFiles is not null)
                    LiveEditDiskVerification.RequireUnchanged([], protectedFiles.Verify(CancellationToken.None), report);
            }
            using (timing.Measure("writtenFiles"))
            {
                foreach (var observation in written)
                    ClosedStepAct.RequireCompleteScriptObservation(observation.Verify(CancellationToken.None), report);
            }
            if (timing.Time("childFiles", () => childFiles.Any(item => LivePartWritePreflight.ReadFile(item.SourcePath) != item.Disk)))
                throw new IOException("A saved assembly component changed on disk during first save.");
            var current = timing.Time("inventory", () => AgentDocuments.Inventory(_app));
            if (current.Length != allDocuments.Length ||
                !bystanders.ToHashSet().SetEquals(current.Where(item => !targetRefs.Contains(item.DocumentRef))) ||
                states.Values.Any(item => !current.Contains(item)))
                throw new IOException("An open bystander or a saved first-save document changed.");
            var currentSession = timing.Time("captureSession", () => ClosedStepAct.CaptureSession(_app, ui,
                CancellationToken.None, timing: timing.At("captureSession"), journal: journal));
            using var compareBystanders = timing.Measure("compareBystanders");
            foreach (var bystander in bystanders)
            {
                using var live = AgentDocuments.Resolve(_app, bystander.DocumentRef);
                var id = ui.Identify(live.Model).Identity;
                var before = session.Models[id];
                var after = currentSession.Models[id];
                RequireSaveSetBystander(bystander.Title, before, after, () => before.Selection.Matches(ui, after.Selection, live.Model));
            }
        }

        void Activate(AgentDocumentState state)
        {
            if (ui.Active(_app) is { } current)
            {
                using var live = AgentDocuments.Resolve(_app, state.DocumentRef);
                if (ui.Identify(live.Model) == current)
                    return;
            }
            AgentDocuments.RequireUniqueCloseAlias(AgentDocuments.Inventory(_app), state);
            RequireHolding();
            var errors = 0;
            var activated = _app.ActivateDoc3(state.Title, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors);
            try
            {
                if (errors != 0 || activated is not ModelDoc2 model || AgentDocuments.Observe(_app, model).DocumentRef != state.DocumentRef)
                    throw new IOException($"The exact SolidWorks document '{state.Title}' could not be activated ({errors}).");
            }
            finally { ComObjects.Release(activated); }
        }

        void RestoreActive()
        {
            if (active is not { } initial)
                return;
            var window = ui.Inventory(_app).Single(item => item.Identity == initial.Identity);
            using var live = AgentDocuments.Resolve(_app, window.Path.Length == 0 ? "doc:" + window.Title : window.Path);
            Activate(live.State);
        }

        JsonArray FileResults() => new([.. scope.Targets.Select(target =>
        {
            var row = (JsonObject)files[target.Destination].DeepClone();
            row["timings"] = JsonSerializer.SerializeToNode(timings[target.Document.DocumentRef].Snapshot(), Wire);
            return row;
        })]);

        void Stage(AgentFirstSaveSetTarget? target, string stage)
        {
            SetStage(target, stage);
            SaveProgress();
        }

        void SetStage(AgentFirstSaveSetTarget? target, string stage)
        {
            stoppedAt = new JsonObject { ["stage"] = stage };
            if (target is not null)
                stoppedAt["documentRef"] = target.Document.DocumentRef;
        }

        bool RecordGateFailure(Exception failure)
        {
            var lost = Connection.ComErrors.IsDisconnect(failure) && (Lost?.Invoke(failure) ?? true);
            var known = JobErrors.ClassifyKnown(failure, cancel.IsCancellationRequested, lost);
            var refused = IsSaveSetGateRefusal(failure, known, cancel.IsCancellationRequested, hold.IsHolding);
            difference = known?.Message ?? failure.Message;
            stopReason = StopReason(refused);
            ClosedStepAct.InspectFailedWrite(work.Path, SaveProgress, report);
            return refused;
        }

        string GateMessage(Exception failure)
        {
            var reference = stoppedAt?["documentRef"]?.GetValue<string>();
            var target = order.SingleOrDefault(member => member.Document.DocumentRef == reference);
            return target is null ? failure.Message : SaveSetMemberFailureMessage(target, failure.Message);
        }

        string StopReason(bool refused) => cancel.IsCancellationRequested ? "cancelled" :
            hold.WasReleasedByUser ? "input-released" : refused ? "set-refused" : "failed";

        void SaveProgress() => AtomicFile.Write(Path.Combine(work.Path, "agent-first-save-set.json"),
            JsonSerializer.SerializeToUtf8Bytes(new JsonObject
            {
                ["changeId"] = request.ChangeId,
                ["planHash"] = request.PlanHash,
                ["outputObservation"] = AgentFirstSaveSetScope.OutputObservation,
                ["files"] = FileResults(),
                ["stoppedAt"] = stoppedAt?.DeepClone(),
                ["difference"] = difference,
                ["stopReason"] = stopReason,
            }, Wire), flushToDisk: true);
    }
}
