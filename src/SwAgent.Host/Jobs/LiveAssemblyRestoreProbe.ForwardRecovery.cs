#if HOLD_OFF_PROBE && LOADED_CHILD_WRITE_CANDIDATE
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

internal sealed partial class LiveAssemblyRestoreProbe
{
    internal static JsonObject MeasureInterruptedForward(AttachedInstance instance, DataRoot data,
        JsonElement payload, HiddenDoc<ModelDoc2> hidden, WorkerJournal journal, Func<bool> holding, CancellationToken cancel)
    {
        var args = new Payload(payload, "measureInterruptedForward");
        _ = args.RequiredString("action");
        var closed = args.RequiredString("closedChange");
        var interrupted = args.RequiredString("interruptedChange");
        var archiveAndClose = args.OptionalBool("archiveAndClose", false);
        var recoveryChange = args.OptionalString("recoveryChange");
        args.RejectUnknown();
        if (interrupted.Length != 28 || !interrupted.StartsWith("c_", StringComparison.Ordinal) ||
            !interrupted.AsSpan(2).ToArray().All(char.IsAsciiLetterOrDigit))
            throw new IOException("An exact interrupted disposable change ID is required.");
        using var change = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(data.ChangesDir, interrupted + ".json")));
        var request = LivePartWriteRequest.Parse(change.RootElement.GetProperty("approval"));
        var guard = request.Plan.LoadedParent ?? throw new IOException("The interrupted change has no loaded parent guard.");
        if (request.ChangeId != interrupted || change.RootElement.GetProperty("outcome").GetString() == "ok")
            throw new IOException("The supplied trial did not retain an interrupted change.");
        using var retained = ClosedFileSetRecovery.OpenGroup(data, interrupted);
        var app = (ISldWorks)instance.App;
        var fixture = RebindPublicBatch(app, data, closed, new(instance.Pid, instance.Started));
        if (!Paths.Equals(guard.Path, fixture.Parent) || !Paths.Equals(guard.SiblingPath, fixture.Second) ||
            !Paths.Equals(fixture.First, request.Plan.Scope.Edit.Target))
            throw new IOException("The retained interrupted change does not bind the exact disposable fixture.");
        var scope = new LiveAssemblyWriteScope(fixture.Parent, fixture.First, fixture.Second, instance);
        return scope.WithOwnedAssembly((parent, child, sibling) =>
        {
            using var identities = new UiDocumentScope();
            using var reads = new ComReads();
            var inventory = identities.Inventory(app);
            var childState = ReadPart(child);
            var siblingState = ReadPart(sibling);
            var parentState = LoadedAssemblyRestoreEvidence.ReadParent(parent, fixture.Parent, cancel);
            var protectedDisk = LivePartWritePreflight.ReadFile(fixture.First) == request.Plan.Disk &&
                LivePartWritePreflight.ReadFile(fixture.Second) == guard.SiblingDisk &&
                LivePartWritePreflight.ReadFile(fixture.Parent) == guard.Disk;
            Require(inventory.Length == 3 && identities.Active(app) == identities.Identify(parent) && protectedDisk &&
                parentState.Dirty && parentState.ContentSha256 == guard.ContentSha256 && !siblingState.Dirty &&
                Near(siblingState.Depth, guard.SiblingMetres), "The exact interrupted fixture did not preserve the parent and sibling.");
            using var saved = retained.OpenForBackup(LivePartBackup.DiskLeaf);
            var nativeDisk = hidden.With(Path.Combine(retained.Path, LivePartBackup.DiskLeaf), model => ReadPart(model),
                cancel, allowedOpenWarnings: 0);
            var probe = new LiveAssemblyRestoreProbe(app, fixture.Generation, cancel);
            var assembly = probe.Read(parent, fixture.FirstName, fixture.First, fixture.SecondName, fixture.Second);
            var evidence = JsonSerializer.SerializeToNode(new
            {
                Child = childState,
                ChildReadOnly = child.IsOpenedReadOnly(),
                SavedChild = nativeDisk,
                Sibling = siblingState,
                Assembly = assembly,
                Parent = parentState,
                OriginalFilesUnchanged = protectedDisk,
                AttachedGeneration = new InstanceRef(instance.Pid, instance.Started),
            })!.AsObject();
            try { evidence["solvedMate"] = LoadedAssemblyRestoreEvidence.ReadMate(parent, fixture.First, childState.Depth,
                fixture.Second, siblingState.Depth); }
            catch (IOException error) { evidence["mateProblem"] = error.Message; }
            var evidencePath = Path.Combine(retained.Path,
                recoveryChange is null ? "fresh-native-observation.json" : "fresh-confirmed-recovery-observation.json");
            evidence["evidencePath"] = evidencePath;
            Flush();
            try
            {
                if (archiveAndClose)
                    CloseReleasedFixture();
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or
                System.Runtime.InteropServices.COMException or OperationCanceledException)
            {
                evidence["cleanupProblem"] = error.Message;
                throw;
            }
            finally { Flush(); }
            return evidence;

            void Flush()
            {
                retained.RequireCurrent();
                AtomicFile.Write(evidencePath, JsonSerializer.SerializeToUtf8Bytes(evidence), flushToDisk: true);
            }

            void CloseReleasedFixture()
            {
                var recovered = recoveryChange is not null;
                if (!holding() || request.Plan.Scope.PriorChangeId is null || !request.Plan.Dirty ||
                    request.Plan.RestoreDirty || child.IsOpenedReadOnly() == recovered ||
                    !Healthy(childState, recovered ? .022 : .030, recovered) || !Healthy(nativeDisk, .030, false) ||
                    !Near(request.Plan.LiveMetres, .022) ||
                    sibling.IsOpenedReadOnly() || parentState.ContentSha256 != guard.ContentSha256)
                    throw new IOException("The stopped fixture is not at the exact measured clean read-only release.");
                if (recoveryChange is not null)
                {
                    if (recoveryChange.Length != 28 || !recoveryChange.StartsWith("c_", StringComparison.Ordinal) ||
                        !recoveryChange.AsSpan(2).ToArray().All(char.IsAsciiLetterOrDigit))
                        throw new IOException("An exact confirmed disposable recovery ID is required.");
                    using var record = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(data.ChangesDir, recoveryChange + ".json")));
                    var confirmed = LivePartWriteRequest.Parse(record.RootElement.GetProperty("approval"));
                    if (record.RootElement.GetProperty("outcome").GetString() != "recovered" ||
                        record.RootElement.GetProperty("undoAvailable").GetBoolean() ||
                        confirmed.ChangeId != recoveryChange || confirmed.Plan.Scope.PriorChangeId != interrupted ||
                        confirmed.Plan.Scope.LoadedReleaseHash is null || confirmed.Plan.Scope.Edit != request.Plan.Scope.Edit ||
                        confirmed.Plan.LoadedParent?.ContentSha256 != guard.ContentSha256 ||
                        confirmed.Plan.Disk != request.Plan.Disk || !confirmed.Plan.RestoreDirty ||
                        confirmed.Plan.RestoreMetres is not { } restored || !Near(restored, .022))
                        throw new IOException("The current fixture is not bound to the exact confirmed split release.");
                }
                using var intent = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(retained.Path, "loaded-child-intent.json")));
                if (intent.RootElement.GetProperty("ChangeId").GetString() != interrupted ||
                    intent.RootElement.GetProperty("PlanHash").GetString() != request.PlanHash)
                    throw new IOException("The retained exact interrupted release intent changed.");
                RequireNativePair("Target", fixture.First);
                RequireNativePair("Parent", fixture.Parent);
                RequireNativePair("Sibling", fixture.Second);
                using var safe = ClosedStepAct.NewBackupDirectory(data, "stopped-loaded-child-fixture-" + Guid.NewGuid().ToString("N"));
                var retainedRelease = Path.Combine(safe.Path, "exact-released-child" + Path.GetExtension(fixture.First));
                LiveStepSource.SaveNativeCopy(child, retainedRelease);
                using var releasePin = safe.OpenForBackup(Path.GetFileName(retainedRelease));
                using var exactChild = LivePartState.Capture(child, DimensionName, cancel, compareStrict: true);
                hidden.With(Path.Combine(retained.Path, LivePartBackup.DiskLeaf), native =>
                {
                    using var measured = LivePartState.Capture(native, DimensionName, cancel, compareStrict: true);
                    Require(!measured.Dirty && Near(measured.Metres, .030) && (recovered || exactChild.SameModel(measured, (PartDoc)native)),
                        "The exact released child did not match the independently verified saved archive.");
                    return 0;
                }, cancel, allowedOpenWarnings: 0);
                hidden.With(retainedRelease, copy =>
                {
                    using var state = LivePartState.Capture(copy, DimensionName, cancel, compareStrict: true);
                    Require(!state.Dirty && exactChild.SameModel(state, (PartDoc)copy), "The released child copy did not verify.");
                    return 0;
                }, cancel, allowedOpenWarnings: 0);
                var siblingArchive = Path.Combine(safe.Path, "split-sibling" + Path.GetExtension(fixture.Second));
                var splitParent = Path.Combine(safe.Path, "exact-split-parent" + Path.GetExtension(fixture.Parent));
                LiveStepSource.SaveNativeCopy(sibling, siblingArchive);
                LiveStepSource.SaveNativeCopy(parent, splitParent, recovered ? 0 :
                    (int)SolidWorks.Interop.swconst.swFileSaveWarning_e.swFileSaveWarning_NeedsRebuild);
                evidence["splitParentArchive"] = splitParent;
                var splitMate = LoadedAssemblyMateEvidence.Read(parent, fixture.First, childState.Depth, fixture.Second, .030,
                    splitFollowerDepth: recovered ? null : request.Plan.LiveMetres);
                var splitHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(splitMate)));
                Require(splitHash == guard.MateSha256 && LoadedAssemblyRestoreEvidence.ReadParent(parent, fixture.Parent, cancel) == parentState,
                    "The exact split mate or its original parent changed during native archive capture.");
                try
                {
                    var splitProof = LoadedAssemblyPrivateRestoreProof.VerifyPrivateRestore(instance, parent, safe, guard, fixture.First,
                        splitParent, retainedRelease, siblingArchive, childState.Depth, exactChild, rehearseSolve: false, journal,
                        finding => evidence["splitArchiveFinding"] = finding.Detail, _ => { }, cancel,
                        splitFollowerDepth: recovered ? null : request.Plan.LiveMetres);
                    evidence[recovered ? "recoveredClosure" : "splitArchiveProof"] = splitProof.Path;
                }
                catch (IOException error) when (!recovered)
                {
                    evidence["splitArchiveProblem"] = error.Message;
                }
                var releaseGuard = new LiveAssemblyWriteScope(fixture.Parent, fixture.First, fixture.Second, instance);
                var beforeIdentity = identities.Identify(parent);
                Require(holding() && identities.Active(app) == beforeIdentity &&
                    identities.Inventory(app).ToHashSet().SetEquals(inventory) &&
                    LoadedAssemblyRestoreEvidence.ReadParent(parent, fixture.Parent, cancel) == parentState &&
                    ReadPart(child) == childState && child.IsOpenedReadOnly() != recovered && ReadPart(sibling) == siblingState &&
                    LivePartWritePreflight.ReadFile(fixture.First) == request.Plan.Disk &&
                    LivePartWritePreflight.ReadFile(fixture.Second) == guard.SiblingDisk,
                    "The exact archived fixture changed before its guarded cleanup.");
                Flush();
                if (recovered)
                {
                    var extension = child.Extension;
                    try
                    {
                        if (extension.ReloadOrReplace(true, fixture.First, true, true) != 0)
                            throw new IOException("The independently archived disposable recovery could not release.");
                    }
                    finally { ComObjects.Release(extension); }
                }
                LoadedAssemblyFileExchange.Reload(child, fixture.First);
                Require(parent.EditRebuild3() && parent.ForceRebuild3(true) && !child.IsOpenedReadOnly() &&
                    Healthy(ReadPart(child), .030, dirty: false) &&
                    LoadedAssemblyRestoreEvidence.ReadMate(parent, fixture.First, .030, fixture.Second, .030) == guard.MateSha256,
                    "The exact fixture could not return to a solved, clean writable saved child.");
                var archivedParent = LoadedAssemblyNativeBackup.Capture(app, parent,
                    Path.Combine(safe.Path, "exact-dirty-parent" + Path.GetExtension(fixture.Parent)), releaseGuard,
                    guard.ContentSha256, fixture.First, fixture.Second, .030, .030, hidden, safe, cancel);
                Require(holding() && identities.Active(app) == beforeIdentity &&
                    identities.Inventory(app).ToHashSet().SetEquals(inventory) && ReadPart(sibling) == siblingState &&
                    LivePartWritePreflight.ReadFile(fixture.First) == request.Plan.Disk &&
                    LivePartWritePreflight.ReadFile(fixture.Second) == guard.SiblingDisk &&
                    LivePartWritePreflight.ReadFile(fixture.Parent) == guard.Disk,
                    "The exact disposable cleanup identity changed.");
                app.QuitDoc(fixture.Parent);
                foreach (var path in new[] { fixture.First, fixture.Second })
                {
                    var remaining = reads.Add(app.GetOpenDocumentByName(path) as ModelDoc2);
                    if (remaining is null)
                        continue;
                    Require(holding() && inventory.Contains(identities.Identify(remaining)) &&
                        !remaining.Visible && !remaining.GetSaveFlag() &&
                        LivePartWritePreflight.ReadFile(path) == (Paths.Equals(path, fixture.First) ? request.Plan.Disk : guard.SiblingDisk),
                        "The remaining exact disposable child could not be safely identified.");
                    app.QuitDoc(path);
                }
                Require(identities.Inventory(app).Length == 0, "The exact disposable documents did not close.");
                evidence["cleanup"] = JsonSerializer.SerializeToNode(new { RetainedRelease = retainedRelease, ParentArchive = archivedParent.Path, Remaining = 0 });

                void RequireNativePair(string role, string path)
                {
                    var item = intent.RootElement.GetProperty(role);
                    var savedPath = item.GetProperty("SavedCopy").GetString()!;
                    var livePath = item.GetProperty("LiveCopy").GetString()!;
                    if (item.GetProperty("Path").GetString() != path ||
                        !Paths.Equals(Path.GetDirectoryName(savedPath), retained.Path) ||
                        !Paths.Equals(Path.GetDirectoryName(livePath), retained.Path) ||
                        LivePartWritePreflight.ReadFile(savedPath) != item.GetProperty("SavedFile").Deserialize<WriteFileState>() ||
                        LivePartWritePreflight.ReadFile(livePath) != item.GetProperty("LiveFile").Deserialize<WriteFileState>())
                        throw new IOException("An exact stopped native archive pair changed.");
                }
            }
        }, cancel, allowReleased: true);
    }

}
#endif
