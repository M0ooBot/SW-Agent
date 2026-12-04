using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal sealed partial class AgentWriteAct
{
    private JsonObject FirstSaveSet(OutputDirectory work)
    {
        var scope = AgentFirstSaveSetScope.Read(_plan);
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
            };

        using var ui = new UiDocumentScope();
        var session = ClosedStepAct.CaptureSession(_app, ui, cancel);
        var active = session.Active;
        var allDocuments = AgentDocuments.Inventory(_app);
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
            {
                var target = order[index];
                var path = target.Destination;
                var memberWork = work.CreateChild((index + 1).ToString(CultureInfo.InvariantCulture));
                targetWork.Add(path, memberWork);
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
            RequireTree();
            SaveProgress();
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
            _result["result"] = execute(runtime, null, Parameters(_plan));
            Verify();
            if (runtime.Denied || next != order.Length)
                throw new IOException("The snippet did not complete every guarded native first save in the approved set.");
            RequireTree();
            RequireIntegrity();
            RestoreActive();
            siblings.VerifyArchive(cancel);
            RequireIntegrity();
            RequireTree();
            RequireHolding();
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
        catch
        {
            ClosedStepAct.InspectFailedWrite(output.Path, AuditFailedTree, report);
            ClosedStepAct.InspectFailedWrite(output.Path, RequireIntegrity, report);
            if (hold.IsHolding)
                ClosedStepAct.InspectFailedWrite("(active document)", RestoreActive, report);
            throw;
        }
        finally
        {
            namespaceWatch?.Dispose();
            foreach (var observation in pending.Values)
                observation.Dispose();
            foreach (var directory in targetWork.Values)
                directory.Dispose();
            foreach (var observation in written)
                observation.Dispose();
            foreach (var pin in pins)
                pin.Dispose();
        }

        void SaveNext(string documentRef, SwPath destination)
        {
            RequireHolding();
            if (runtime.Denied || next >= order.Length || order[next] is not { } target || target.Document.DocumentRef != documentRef ||
                !PathIdentity.Comparer.Equals(target.Destination, destination.WindowsPath))
                throw runtime.Reject("FirstSaveOwned requires the next approved document reference and its exact native path. Save parts in target order before the assembly.");
            RequireTree();
            RequireIntegrity();
            using var live = AgentDocuments.Resolve(_app, documentRef);
            var owned = AgentDocuments.RequireFirstSaveOwner(_app, documentRef, request.OwnerSessionId);
            if (owned.ArtifactRef != target.ArtifactRef || owned.ChangeId != target.OriginatingChangeId ||
                live.State.DocumentRef != target.Document.DocumentRef || live.State.Path.Length != 0 ||
                !live.State.Visible || live.State.Configuration != target.Document.Configuration ||
                (components.All(item => item.SetDocumentRef is null) || target.Document.Type == 1) && live.State != target.Document)
                throw new IOException("The owned first-save source changed from the approved live state.");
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
            var part = live.Model as PartDoc;
            var bodyCount = part is null ? 0 : AgentDocuments.BodyCount(part);
            using var geometry = bodyCount == 0 ? null : LiveStepGeometry.Capture(part!);
            var partContent = part is null ? null : AgentDocuments.ReadCheckpointContent(live.Model, configuration, cancel);
            var projectedAssembly = part is null ? ExpectedAssembly(live.Model) : null;
            var assemblyFeatures = part is null ? AgentAssemblyCheckpoint.Features(live.Model, cancel) : null;
            var checkpoint = part is null
                ? AgentAssemblyCheckpoint.Capture(_app, live, projectedAssembly!, _plan.Request.Instance, memberWork.Path, hidden,
                    RequireHolding, AgentAssemblySnapshot.DefaultTolerance, cancel)
                : AgentDocuments.CaptureCheckpoint(_app, live.State, memberWork.Path, hidden, () => hold.IsHolding,
                    saveCopy: null, cancel);
            if (part is not null)
                AgentDocuments.ValidateCheckpoint(_app, checkpoint, cancel);
            file["checkpointCopy"] = checkpoint.CopyPath;
            report(new("checkpointRetained", checkpoint.CopyPath, "The native copy was reopened and compared to the current live source."));

            var reservationLeaf = "reservation" + extension;
            ClosedPartSnapshot.Copy(checkpoint.CopyPath, Path.Combine(memberWork.Path, reservationLeaf));
            using var reservation = memberWork.Open(reservationLeaf);
            var reservationIdentity = reservation.State.Identity;
            if (reservation.State.Sha256 != checkpoint.Sha256)
                throw new IOException("The reservation bytes do not match the checked native copy.");
            using (var parent = assemblyTarget is null ? null : AgentDocuments.Resolve(_app, assemblyTarget.Document.DocumentRef))
            {
                if (parent is not null)
                    _ = AgentFirstSaveSet.ReadComponents(_app, (AssemblyDoc)parent.Model, scope, privateRoot, cancel);
                AgentFirstSaveSet.RequireDestinationClosed(path, instance, parent?.State, cancel);
            }
            RequireTree();
            RequireIntegrity();
            if (AgentDocuments.Observe(_app, live.Model) != live.State || !NativeMatches(live.Model))
                throw new IOException("The checked native source changed before SaveAs.");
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
            captureJournal?.RecordOwnershipMutation(documentRef);
            if (Path.Exists(lockPath) || output.Find(leaf) != reservationIdentity)
                throw new IOException("The exact destination or lock path changed before the approved SaveAs.");
            if (AgentDocuments.Observe(_app, live.Model) != live.State)
                throw new IOException("The approved source changed before the native save.");

            try
            {
                RequireHolding();
                SaveAs(live.Model, path, copy: false);
            }
            catch
            {
                ClosedStepAct.InspectFailedWrite(path, RecordSaved, report);
                throw;
            }
            RecordSaved();
            ArmRootWatch();

            using var observed = AgentDocuments.Resolve(_app, documentRef);
            var verifyingCopy = Path.Combine(memberWork.Path, "reopened" + extension);
            ClosedPartSnapshot.Copy(path, verifyingCopy);
            var verified = LivePartWritePreflight.ReadFile(verifyingCopy);
            var saved = LivePartWritePreflight.ReadFile(path);
            var references = projectedAssembly?.Components.Select(item => item.Path).ToHashSet(PathIdentity.Comparer);
            var retained = references is null ? null : AgentDocuments.Inventory(_app)
                .Select(item => item.Path).Where(references.Contains).ToHashSet(PathIdentity.Comparer);
            if (verified.Identity == saved.Identity || verified.Length != saved.Length || verified.Sha256 != saved.Sha256 ||
                !hidden.With(verifyingCopy, NativeMatches, cancel, allowedOpenWarnings: 0,
                    retainedDependencies: retained, allowVisibleRetainedDependencies: part is null) || !NativeMatches(live.Model) ||
                LivePartWritePreflight.ReadFile(verifyingCopy) != verified || LivePartWritePreflight.ReadFile(path) != saved ||
                observed.State != states[documentRef])
                throw new IOException("The reopened native save did not match the approved model or live identity remap.");
            if (old is not null)
                RequirePriorBackup(priorBackup, old);
            file["savedVerificationCopy"] = verifyingCopy;
            file["verified"] = true;
            file["verification"] = part is null ? "Assembly features, occurrences, mates, transforms, equations and saved part paths matched the reopened native file. The source-session check uses the already loaded parts."
                : "Part features, sketches and body evidence matched the reopened native file.";

            var newTree = ReadCheckedTree();
            if (!OutsideSelected(expectedTree).SequenceEqual(OutsideSelected(newTree)) ||
                newTree.SingleOrDefault(item => PathIdentity.Comparer.Equals(item.RelativePath, leaf))?.Sha256 != saved.Sha256)
                throw new IOException("An unrelated output entry changed during first save.");
            expectedTree = newTree;
            publishingLeaf = null;
            publishingIdentity = null;
            RequireTree();
            RequireIntegrity();
            SaveProgress();
            next++;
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

            bool NativeMatches(ModelDoc2 model) => part is null
                ? model is AssemblyDoc &&
                    projectedAssembly!.EquivalentCopy(AgentAssemblySnapshot.Read(model, cancel), AgentAssemblySnapshot.DefaultTolerance) &&
                    assemblyFeatures!.SequenceEqual(AgentAssemblyCheckpoint.Features(model, cancel))
                : model is PartDoc compared && KitReader.ActiveConfigurationOf(model, DocType.Part) == configuration &&
                    AgentDocuments.BodyCount(compared) == bodyCount && geometry?.Matches(compared) != false &&
                    AgentDocuments.ReadCheckpointContent(model, configuration, cancel) == partContent;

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

        void RequireIntegrity()
        {
            if (protectedFiles is not null)
                LiveEditDiskVerification.RequireUnchanged([], protectedFiles.Verify(CancellationToken.None), report);
            foreach (var observation in written)
                ClosedStepAct.RequireCompleteScriptObservation(observation.Verify(CancellationToken.None), report);
            if (childFiles.Any(item => LivePartWritePreflight.ReadFile(item.SourcePath) != item.Disk))
                throw new IOException("A saved assembly component changed on disk during first save.");
            var current = AgentDocuments.Inventory(_app);
            if (current.Length != allDocuments.Length ||
                !bystanders.ToHashSet().SetEquals(current.Where(item => !targetRefs.Contains(item.DocumentRef))) ||
                states.Values.Any(item => !current.Contains(item)))
                throw new IOException("An open bystander or a saved first-save document changed.");
            var currentSession = ClosedStepAct.CaptureSession(_app, ui, CancellationToken.None);
            foreach (var bystander in bystanders)
            {
                using var live = AgentDocuments.Resolve(_app, bystander.DocumentRef);
                var id = ui.Identify(live.Model).Identity;
                var before = session.Models[id];
                var after = currentSession.Models[id];
                if (!before.State.SameAs(after.State) || before.Visible != after.Visible ||
                    !before.Selection.Matches(ui, after.Selection, live.Model))
                    throw new IOException($"The open bystander '{bystander.Title}' changed during first save.");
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

        JsonArray FileResults() => new([.. scope.Targets.Select(target => files[target.Destination].DeepClone())]);

        void SaveProgress() => AtomicFile.Write(Path.Combine(work.Path, "agent-first-save-set.json"),
            JsonSerializer.SerializeToUtf8Bytes(new JsonObject
            {
                ["changeId"] = request.ChangeId,
                ["planHash"] = request.PlanHash,
                ["outputObservation"] = AgentFirstSaveSetScope.OutputObservation,
                ["files"] = FileResults(),
            }, Wire), flushToDisk: true);
    }
}
