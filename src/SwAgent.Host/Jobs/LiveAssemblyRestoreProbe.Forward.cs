#if HOLD_OFF_PROBE
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Host.Verification;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal sealed partial class LiveAssemblyRestoreProbe
{
    internal static string LoadedForwardParent(AttachedInstance instance) =>
        _preparedPublicBatch is { MatedNativeParent: true } fixture &&
        fixture.Generation == new FixtureGeneration(instance.Pid, instance.Started)
            ? fixture.Parent : throw new IOException("The exact disposable saved mated parent is unavailable.");

    internal static JsonObject SamplePublicLoadedChild(AttachedInstance instance, DataRoot data, HiddenDoc<ModelDoc2> hidden,
        string action, Func<bool> holding, CancellationToken cancel)
    {
        var app = (ISldWorks)instance.App;
        _ = LoadedForwardParent(instance);
        var fixture = _preparedPublicBatch!;
        var lease = _nativeParentLease ?? throw new IOException("The clean original parent has no independently verified backup.");
        Require(lease.Saved is null, "The public loaded-child fixture must start from the known equal-offset parent.");
        var scope = new LiveAssemblyWriteScope(fixture.Parent, fixture.First, fixture.Second, instance);
        return scope.WithOwnedAssembly((parent, child, sibling) =>
        {
            const string cleanPlaneName = "Right Plane";
            using var reads = new ComReads();
            var parentState = ReadModelState.Capture(parent, full: true, cancel);
            var childState = ReadPart(child);
            Require(lease.Scope.Active(app) == lease.Identity && lease.Scope.Inventory(app).ToHashSet().SetEquals(lease.Documents) &&
                FileFingerprint.Read(fixture.Parent) == fixture.ParentDisk && FileFingerprint.Read(fixture.First) == lease.First &&
                FileFingerprint.Read(fixture.Second) == lease.Second && FileFingerprint.Read(lease.Original.Path) == lease.Original.Disk &&
                SameParentOffsetContent(parentState, lease.ForwardParent ?? lease.Original.Observed) &&
                ReadPart(sibling) == lease.SecondLive,
                "A public loaded-child fixture or its original archives moved outside the expected scope.");
            if (action == "markPublicLoadedChildParentDirty")
            {
                Require(holding() && !parentState.Dirty && lease.ForwardParent is null && childState == lease.FirstLive,
                    "The exact publicly tested parent is not ready for its unsaved plane rename.");
                var plane = reads.Add(((AssemblyDoc)parent).FeatureByName(cleanPlaneName) as Feature)
                    ?? throw new IOException("The exact disposable parent plane is unavailable.");
                plane.Name = ParentEdit;
                if (!parent.GetSaveFlag())
                    parent.SetSaveFlag();
                var renamed = ReadModelState.Capture(parent, full: true, cancel);
                Require(renamed.Dirty && plane.Name == ParentEdit && renamed.Content!.Features.Contains(ParentEdit) &&
                    !SameParentOffsetContent(renamed, lease.Original.Observed),
                    "The actual unsaved parent plane rename did not verify.");
                lease.ForwardParent = renamed;
            }
            using var root = ClosedStepAct.NewBackupDirectory(data, $"loaded-public-inspection-{Guid.NewGuid():N}");
            var saved = Path.Combine(root.Path, $"saved{Path.GetExtension(fixture.First)}");
            ClosedPartSnapshot.Copy(fixture.First, saved);
            Require(SameBytes(FileFingerprint.Read(saved), lease.First), "The independent disk sample changed.");
            var disk = hidden.With(saved, model => ReadPart(model), cancel, allowedOpenWarnings: 0);
            Require(Near(disk.Depth, .030) && !disk.Dirty && ReadPart(child) == childState &&
                FileFingerprint.Read(fixture.First) == lease.First && FileFingerprint.Read(fixture.Parent) == fixture.ParentDisk &&
                FileFingerprint.Read(fixture.Second) == lease.Second, "The saved child or exact loaded baseline changed during independent sampling.");
            var probe = new LiveAssemblyRestoreProbe(app, fixture.Generation, cancel);
            var assembly = probe.Read(parent, fixture.FirstName, fixture.First, fixture.SecondName, fixture.Second);
            _ = LoadedAssemblyRestoreEvidence.ReadMate(parent, fixture.First, childState.Depth, fixture.Second, .030);
            if (action == "sealPublicLoadedChildCleanup")
            {
                Require(holding() && !childState.Dirty && Near(childState.Depth, disk.Depth) && assembly.ParentDirty,
                    "Public cleanup requires the original clean, writable child and the exact already-dirty parent.");
                var plane = reads.Add(((AssemblyDoc)parent).FeatureByName(ParentEdit) as Feature)
                    ?? throw new IOException("The exact unsaved fixture plane is unavailable for cleanup.");
                plane.Name = cleanPlaneName;
                Require(plane.Name == cleanPlaneName &&
                    SameParentOffsetContent(ReadModelState.Capture(parent, full: true, cancel), lease.Original.Observed),
                    "The fixture rename did not reverse to the independently archived parent.");
                lease.ForwardParent = null;
                _nativeParentLease = lease with { FirstLive = childState };
            }
            return JsonSerializer.SerializeToNode(new
            {
                Child = childState,
                DiskChild = disk,
                Sibling = ReadPart(sibling),
                Assembly = assembly,
                ParentOffset = Offset(parent),
                ParentHasUnsavedPlaneRename = assembly.UnrelatedParentEdit,
                ParentDisk = fixture.ParentDisk.Sha256,
                ChildDisk = lease.First.Sha256,
                SiblingDisk = lease.Second.Sha256,
                IndependentDiskCopy = saved,
            })!.AsObject();
        }, cancel);
    }

    internal static JsonObject RehearseLoadedForward(AttachedInstance instance, DataRoot data, HiddenDoc<ModelDoc2> hidden,
        WorkerJournal journal, Func<bool> holding, bool replayInverse, CancellationToken cancel)
    {
        var app = (ISldWorks)instance.App;
        _ = LoadedForwardParent(instance);
        var fixture = _preparedPublicBatch!;
        var lease = _nativeParentLease ?? throw new IOException("The clean original parent has no independently verified backup.");
        Require(lease.Saved is null, "This forward test starts with a clean equal-offset parent.");
        using var folder = OutputDirectory.Pin(Path.GetDirectoryName(fixture.Parent)!, fixture.Directory);
        using var parentArchive = folder.OpenForBackup(Path.GetFileName(lease.Original.Path));
        using var group = ClosedStepAct.NewBackupDirectory(data, $"loaded-forward-rehearsal-{Guid.NewGuid():N}");
        var scope = new LiveAssemblyWriteScope(fixture.Parent, fixture.First, fixture.Second, instance);
        var probe = new LiveAssemblyRestoreProbe(app, fixture.Generation, cancel);
        var edit = new LivePartDimensionEdit(fixture.First, DimensionName, UnsavedDepth);
        var evidence = new JsonObject { ["backupDirectory"] = group.Path, ["parentArchive"] = lease.Original.Path };
        return scope.WithOwnedAssembly((parent, child, sibling) =>
        {
            if (replayInverse)
            {
                Require(holding() && lease.Scope.Active(app) == lease.Identity &&
                    lease.Scope.Inventory(app).ToHashSet().SetEquals(lease.Documents) &&
                    FileFingerprint.Read(fixture.Parent) == fixture.ParentDisk &&
                    MatchesPin(parentArchive.State, lease.Original.Disk) &&
                    FileFingerprint.Read(lease.Original.Path) == lease.Original.Disk &&
                    SameParentOffsetContent(ReadModelState.Capture(parent, full: true, cancel), lease.Original.Observed),
                    "The exact archived fixture parent changed before marking the dirty control.");
                parent.SetSaveFlag();
            }
            var initialParent = ReadModelState.Capture(parent, full: true, cancel);
            var parentContent = LoadedAssemblyRestoreEvidence.ReadParent(parent, fixture.Parent, cancel).ContentSha256;
            var baselineSibling = ReadPart(sibling);
            using var initial = LivePartState.Capture(child, DimensionName, cancel);
            Require(initialParent.Dirty == replayInverse && !initial.Dirty && Near(initial.Metres, .030) &&
                SameParentOffsetContent(initialParent, lease.Original.Observed) && baselineSibling == lease.SecondLive,
                "The measured parent or clean loaded child changed before the forward test.");
            var original = CopyChild("original");
            InspectChild(original, model =>
            {
                using var state = LivePartState.Capture(model, DimensionName, cancel);
                Require(!state.Dirty && state.SameModel(initial, (PartDoc)child),
                    "The saved archive did not independently reproduce the clean loaded target.");
                return true;
            });
            using var expected = InspectChild(original, model =>
            {
                LivePartDimension.Set(model, DimensionName, edit.Metres);
                LivePartDimension.Rebuild(model);
                return LivePartState.Capture(model, DimensionName, cancel);
            });
            var originalFile = FileFingerprint.Read(original);
            evidence["childOriginalArchive"] = original;
            evidence["before"] = Observe();
            using var noSave = FileWriteObservation.Arm([fixture.First, fixture.Second, fixture.Parent], cancel);
            noSave.CaptureBaseline(cancel);
            var stage = "child-batch";
            try
            {
                RequireCurrent();
                Require(initialParent.SameAs(ReadModelState.Capture(parent, full: true, cancel)),
                    "The exact clean parent changed during the forward rehearsal.");
                var runtime = new LivePartKitRuntime(app, child, edit, CallerContext.Windows, journal,
                    () => Require(ReadPart(child) == lease.FirstLive, "The original loaded target changed before its edit."),
                    RequireCurrent, _ => { }, cancel);
                runtime.EditOpenPart(SwPath.From(fixture.First, CallerContext.Windows), editor =>
                {
                    using var batch = runtime.BeginBatch(editor);
                    runtime.SetDrivingDimension(editor, edit.Dimension, edit.Metres);
                });
                runtime.RequireComplete();
                evidence["afterChildOnly"] = Observe();
                using (var actual = LivePartState.Capture(child, DimensionName, cancel))
                    Require(actual.Dirty && expected.SameModel(actual, (PartDoc)child),
                        "The opaque loaded child Batch did not produce the privately rehearsed solid.");

                stage = "parent-rebuild";
                RequireCurrent();
                Require(parent.EditRebuild3() && parent.ForceRebuild3(true), "The owning assembly did not solve its existing mate.");
                RequireCurrent();
                evidence["afterParent"] = Observe();
                _ = LoadedAssemblyRestoreEvidence.ReadMate(parent, fixture.First, edit.Metres, fixture.Second, .030);
                using var edited = LivePartState.Capture(child, DimensionName, cancel);
                Require(edited.Dirty && expected.SameModel(edited, (PartDoc)child), "The parent solve changed the intended child.");
                var writes = noSave.Verify(cancel);
                Require(writes.Count == 0, "Continuous file observation of the child Batch and assembly solve reported a change.");
                noSave.Dispose();
                evidence["noSaveObserved"] = true;
                evidence["dirtiedReferencing"] = parent.GetSaveFlag();
                evidence["forwardVerified"] = true;

                stage = "backing-up-displaced-dirty-child";
                var displaced = Path.Combine(group.Path, $"dirty-loaded{Path.GetExtension(fixture.First)}");
                LiveStepSource.SaveNativeCopy(child, displaced);
                var displacedFile = FileFingerprint.Read(displaced);
                InspectChild(displaced, model =>
                {
                    using var state = LivePartState.Capture(model, DimensionName, cancel);
                    Require(!state.Dirty && state.SameModel(edited, (PartDoc)child),
                        "The dirty loaded target did not have an independently verified recovery archive.");
                    return true;
                });
                evidence["dirtyChildArchive"] = displaced;

                using var originalPin = group.OpenForBackup(Path.GetFileName(original));
                using var dirtyPin = group.OpenForBackup(Path.GetFileName(displaced));
                Require(MatchesPin(originalPin.State, originalFile) && MatchesPin(dirtyPin.State, displacedFile),
                    "The exact original or dirty descendant archive changed before disposable reload.");
                stage = "reloading-the-original-child";
                ReloadOriginal(edited);
                evidence["afterUndo"] = Observe();
                if (replayInverse)
                {
                    stage = "replaying-the-independently-archived-dirty-child";
                    using var noReplaySave = FileWriteObservation.Arm([fixture.First, fixture.Second, fixture.Parent], cancel);
                    noReplaySave.CaptureBaseline(cancel);
                    using var clean = LivePartState.Capture(child, DimensionName, cancel);
                    Require(!clean.Dirty && initial.SameModel(clean, (PartDoc)child),
                        "The clean child baseline was lost before replay.");
                    var replay = new LivePartKitRuntime(app, child, edit, CallerContext.Windows, journal,
                        () =>
                        {
                            using var current = LivePartState.Capture(child, DimensionName, cancel);
                            Require(clean.SameLiveState(current, (PartDoc)child), "The child changed before dirty replay.");
                        }, RequireCurrent, _ => { }, cancel);
                    replay.EditOpenPart(SwPath.From(fixture.First, CallerContext.Windows), editor =>
                    {
                        using var batch = replay.BeginBatch(editor);
                        replay.SetDrivingDimension(editor, edit.Dimension, edit.Metres);
                    });
                    replay.RequireComplete();
                    RequireCurrent();
                    Require(parent.EditRebuild3() && parent.ForceRebuild3(true), "The assembly did not solve the replayed mate.");
                    RequireCurrent();
                    using var replayed = LivePartState.Capture(child, DimensionName, cancel);
                    Require(replayed.Dirty && edited.SameModel(replayed, (PartDoc)child) && parent.GetSaveFlag(),
                        "Replay did not exactly recover the archived dirty child under the still-dirty parent.");
                    _ = LoadedAssemblyRestoreEvidence.ReadMate(parent, fixture.First, edit.Metres, fixture.Second, .030);
                    Require(noReplaySave.Verify(cancel).Count == 0,
                        "Continuous file observation reported a change while replaying the dirty child.");
                    noReplaySave.Dispose();
                    evidence["afterInverse"] = Observe();
                    evidence["inverseVerified"] = true;
                    stage = "returning-original-for-teardown";
                    ReloadOriginal(replayed);
                }
                evidence["returnedForTeardown"] = Observe();
                _nativeParentLease = lease with { FirstLive = ReadPart(child), SecondLive = ReadPart(sibling) };
                evidence["cleanupEligible"] = true;
            }
            catch (Exception error) when (IsProbeFailure(error) || error is AggregateException)
            {
                evidence["failureStage"] = stage;
                evidence["failure"] = error.Message;
            }
            return evidence;

            void ReloadOriginal(LivePartState dirty)
            {
                RequireCurrent();
                using var targetPin = folder.PinForInPlaceEdit(Path.GetFileName(fixture.First), lease.First.Identity);
                using var reads = new ComReads();
                var extension = reads.Add(child.Extension)!;
                using (var current = LivePartState.Capture(child, DimensionName, cancel))
                    Require(dirty.SameLiveState(current, (PartDoc)child),
                        "The dirty loaded target changed after independent archive verification.");
                RequireCurrent();
                Require(extension.ReloadOrReplace(true, fixture.First, true, true) == 0 && child.IsOpenedReadOnly(),
                    "The exact backed-up dirty child could not release read-only.");
                RequireCurrent();
                LoadedAssemblyFileExchange.Reload(child, fixture.First);
                RequireCurrent();
                Require(parent.EditRebuild3() && parent.ForceRebuild3(true), "The parent did not re-solve after fixture reload.");
                RequireCurrent();
                using var returned = LivePartState.Capture(child, DimensionName, cancel);
                Require(!returned.Dirty && initial.SameModel(returned, (PartDoc)child) && (!replayInverse || parent.GetSaveFlag()),
                    "The original clean child or the initially dirty parent flag did not return.");
                _ = LoadedAssemblyRestoreEvidence.ReadMate(parent, fixture.First, .030, fixture.Second, .030);
            }

            string CopyChild(string name)
            {
                RequireCurrent();
                var destination = Path.Combine(group.Path, name + Path.GetExtension(fixture.First));
                ClosedPartSnapshot.Copy(fixture.First, destination);
                var copy = FileFingerprint.Read(destination);
                Require(copy.Identity != lease.First.Identity && SameBytes(copy, lease.First),
                    "The exact saved target bytes were not independently archived.");
                return destination;
            }

            T InspectChild<T>(string archive, Func<ModelDoc2, T> measure)
            {
                var file = FileFingerprint.Read(archive);
                var copy = Path.Combine(group.Path, $"inspect-{Guid.NewGuid():N}{Path.GetExtension(fixture.First)}");
                ClosedPartSnapshot.Copy(archive, copy);
                Require(SameBytes(file, FileFingerprint.Read(copy)), "The private inspection copy changed.");
                return hidden.With(copy, measure, cancel, allowedOpenWarnings: 0);
            }

            void RequireCurrent()
            {
                cancel.ThrowIfCancellationRequested();
                folder.RequireCurrent();
                if (!holding() || lease.Scope.Active(app) != lease.Identity ||
                    !lease.Scope.Inventory(app).ToHashSet().SetEquals(lease.Documents) ||
                    FileFingerprint.Read(fixture.Parent) != fixture.ParentDisk ||
                    FileFingerprint.Read(fixture.First) != lease.First || FileFingerprint.Read(fixture.Second) != lease.Second ||
                    ReadPart(sibling) != baselineSibling || !MatchesPin(parentArchive.State, lease.Original.Disk) ||
                    FileFingerprint.Read(lease.Original.Path) != lease.Original.Disk ||
                    LoadedAssemblyRestoreEvidence.ReadParent(parent, fixture.Parent, cancel).ContentSha256 != parentContent)
                    throw new IOException("The original parent, untouched child, archives or input hold changed.");
            }

            JsonObject Observe() => JsonSerializer.SerializeToNode(new
            {
                Child = ReadPart(child),
                Sibling = ReadPart(sibling),
                Assembly = probe.Read(parent, fixture.FirstName, fixture.First, fixture.SecondName, fixture.Second),
                ParentDisk = FileFingerprint.Read(fixture.Parent).Sha256,
                ChildDisk = FileFingerprint.Read(fixture.First).Sha256,
                SiblingDisk = FileFingerprint.Read(fixture.Second).Sha256,
            })!.AsObject();
        }, cancel);
    }
}
#endif
