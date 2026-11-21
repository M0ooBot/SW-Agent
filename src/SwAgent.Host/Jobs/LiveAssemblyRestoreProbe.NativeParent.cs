#if HOLD_OFF_PROBE
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal sealed partial class LiveAssemblyRestoreProbe
{
    private const string NativeOffsetPlane = "ProbeIndependentOffset";
    private const string NativeOffsetDimension = "D1@" + NativeOffsetPlane;
    [ThreadStatic] private static NativeParentLease? _nativeParentLease;

    private static void AddNativeParentOffset(ModelDoc2 parent, ComReads reads)
    {
        parent.ClearSelection2(true);
        var before = Planes().Select(feature => feature.Name).ToHashSet(StringComparer.Ordinal);
        var reference = reads.Add(((AssemblyDoc)parent).FeatureByName("Front Plane") as Feature);
        var manager = reads.Add(parent.FeatureManager);
        Require(reference?.Select2(false, 0) == true && manager is not null &&
            reads.Add(manager.InsertRefPlane((int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Distance,
                .020, 0, 0, 0, 0)) is not null, "The test parent could not create its independent 20 mm reference plane.");
        parent.ClearSelection2(true);
        var candidates = Planes().Where(feature => !before.Contains(feature.Name)).ToArray();
        Require(candidates.Length == 1, "The new fixture plane could not be identified uniquely.");
        candidates[0].Name = NativeOffsetPlane;
        Require(parent.EditRebuild3() && Near(Offset(parent), .020), "The test parent offset did not rebuild at 20 mm.");

        IEnumerable<Feature> Planes()
        {
            for (var feature = reads.Add(parent.FirstFeature() as Feature); feature is not null;
                 feature = reads.Add(feature.GetNextFeature() as Feature))
                if (feature.GetTypeName2() == "RefPlane")
                    yield return feature;
        }
    }

    internal static JsonObject NativeParentUndoControl(ISldWorks app, DataRoot data, string action, string change,
        CancellationToken cancel)
    {
        var generation = FixtureGeneration.Read(app);
        var opening = action is "openNativeParentUndo" or "openPublicLoadedChild";
        if (action == "openNativeParentUndo" && _preparedPublicBatch is null && app.GetDocumentCount() == 4)
            _preparedPublicBatch = RebindPublicBatch(app, data, change, generation) with { NativeParent = true };
        if (_preparedPublicBatch is not { NativeParent: true } fixture || fixture.Generation != generation)
            throw new IOException("Prepare the exact native Undo parent fixture in this worker first.");
        using var folder = OutputDirectory.Pin(Path.GetDirectoryName(fixture.Parent)!, fixture.Directory);
        using var reads = new ComReads();
        if (opening)
        {
            var rebound = RebindPublicBatch(app, data, change, generation);
            var count = app.GetDocumentCount();
            Require(rebound == fixture with { NativeParent = false, MatedNativeParent = false } && _nativeParentLease is null &&
                count is 0 or 4 && (!fixture.MatedNativeParent || count == 0),
                "The durable closed batch and known disposable fixture must match.");
            using var staging = new UiDocumentScope();
            int errors = 0, warnings = 0;
            const swOpenDocOptions_e mode = swOpenDocOptions_e.swOpenDocOptions_Silent |
                swOpenDocOptions_e.swOpenDocOptions_OverrideDefaultLoadLightweight;
            var opened = count == 0
                ? reads.Add(app.OpenDoc6(fixture.Parent, (int)swDocumentTypes_e.swDocASSEMBLY, (int)mode,
                    "Default", ref errors, ref warnings))
                : reads.Add(app.GetOpenDocumentByName(fixture.Parent) as ModelDoc2);
            const int pending = (int)swFileLoadWarning_e.swFileLoadWarning_NeedsRegen;
            Require(opened is AssemblyDoc && opened.Visible && !opened.GetSaveFlag() && errors == 0 &&
                (warnings & ~pending) == 0 && staging.Active(app) == staging.Identify(opened) &&
                Near(Offset(opened), .020) && FileFingerprint.Read(fixture.Parent) == fixture.ParentDisk,
                "The saved 20 mm parent did not open as the exact clean active fixture.");
            var scope = new UiDocumentScope();
            try
            {
                var inventory = scope.Inventory(app);
                var docs = inventory.Where(doc => Paths.Equals(doc.Path, fixture.Parent) || Paths.Equals(doc.Path, fixture.First) ||
                    Paths.Equals(doc.Path, fixture.Second)).ToArray();
                var identity = scope.Identify(opened!);
                Require(docs.Length == 3 && docs.Select(doc => doc.Path).ToHashSet(Paths)
                    .SetEquals([fixture.Parent, fixture.First, fixture.Second]), "The test fixture inventory did not resolve exactly.");
                _nativeParentLease = new(scope, identity, docs, FileFingerprint.Read(fixture.First),
                    FileFingerprint.Read(fixture.Second), ReadChild(fixture.First), ReadChild(fixture.Second));
                var live = ReadModelState.Capture(opened!, full: true, cancel);
                if (fixture.MatedNativeParent)
                {
                    var baseline = Archive(opened!, .020, fixture.ParentDisk, live);
                    using var baselinePin = folder.OpenForBackup(Path.GetFileName(baseline.Path));
                    Require(MatchesPin(baselinePin.State, baseline.Disk), "The initial parent fixture archive changed.");
                    var nativeAssembly = (AssemblyDoc)opened!;
                    var target = Component(nativeAssembly, fixture.FirstName, fixture.First, reads);
                    var follower = Component(nativeAssembly, fixture.SecondName, fixture.Second, reads);
                    using var sourcePin = folder.PinForInPlaceEdit(Path.GetFileName(fixture.Parent), fixture.ParentDisk.Identity);
                    AddMate(opened!, target, follower, reads, .030);
                    errors = warnings = 0;
                    Require(opened!.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings) &&
                        errors == 0 && warnings == 0 && !opened.GetSaveFlag() && Near(Offset(opened), .020),
                        "The disposable native 20 mm parent did not save its known mate.");
                    var withMate = FileFingerprint.Read(fixture.Parent);
                    Require(withMate.Identity == fixture.ParentDisk.Identity && !SameBytes(withMate, fixture.ParentDisk),
                        "The disposable parent mate setup did not retain the original file identity.");
                    fixture = fixture with { ParentDisk = withMate };
                    _preparedPublicBatch = fixture;
                    live = ReadModelState.Capture(opened, full: true, cancel);
                    _ = LoadedAssemblyRestoreEvidence.ReadMate(opened, fixture.First, .030, fixture.Second, .030);
                }
                _nativeParentLease.Original = count == 0
                    ? Archive(opened!, .020, fixture.ParentDisk, live)
                    : AdoptOpenArchive(opened!, live, inventory.Except(docs).Single());
            }
            catch
            {
                _nativeParentLease = null;
                scope.Dispose();
                throw;
            }
        }
        var lease = _nativeParentLease ?? throw new IOException("Open the exact scoped native Undo parent first.");
        var parent = reads.Add(app.GetOpenDocumentByName(fixture.Parent) as ModelDoc2);
        Require(parent is AssemblyDoc && parent.Visible, "The active test parent is unavailable.");
        var liveOffset = Offset(parent!);
        var liveState = ReadModelState.Capture(parent!, full: true, cancel);
        var disk = FileFingerprint.Read(fixture.Parent);
        RequireCurrent(parent!, disk, liveState);
        var receipt = new JsonObject
        {
            ["parentPath"] = fixture.Parent, ["feature"] = NativeOffsetPlane, ["dimension"] = NativeOffsetDimension,
            ["liveMetres"] = liveOffset, ["saveFlag"] = liveState.Dirty, ["stamp"] = liveState.Stamp,
            ["diskSha256"] = disk.Sha256, ["baselineArchive"] = lease.Original.Path,
            ["firstDiskSha256"] = lease.First.Sha256, ["secondDiskSha256"] = lease.Second.Sha256,
            ["firstLiveMetres"] = lease.FirstLive.Depth, ["secondLiveMetres"] = lease.SecondLive.Depth,
        };
        if (action == "openNativeParentUndo")
        {
            var plane = reads.Add(((AssemblyDoc)parent!).FeatureByName(NativeOffsetPlane) as Feature);
            Require(plane is not null && plane.GetTypeName2() == "RefPlane", "The exact offset plane is unavailable for selection.");
            receipt["featureSelected"] = plane!.Select2(false, 0);
            RequireCurrent(parent!, disk, liveState);
        }
        if (action == "observeNativeParentSaved")
        {
            Require(lease.Saved is null && !liveState.Dirty && Near(liveOffset, .025) &&
                disk.Identity == fixture.ParentDisk.Identity && !SameBytes(disk, fixture.ParentDisk),
                "The native UI has not saved 25 mm on the original parent file.");
            lease.Saved = Archive(parent!, liveOffset, disk, liveState);
            lease.SavedSource = disk;
        }
        if (lease.Saved is { } saved)
        {
            Require(lease.SavedSource == disk && SameBytes(saved.Disk, disk),
                "The 25 mm native disk object or bytes changed after independent observation.");
            receipt["diskMetres"] = saved.Metres;
            receipt["savedArchive"] = saved.Path;
            receipt["divergentClean"] = !liveState.Dirty && Near(liveOffset, .020);
        }
        if (action == "closeNativeParentUndo")
        {
            var recoverable = Near(liveOffset, .020) ? lease.Original : lease.Saved;
            Require(recoverable is not null && Near(recoverable.Metres, liveOffset) &&
                SameParentOffsetContent(liveState, recoverable.Observed),
                "The current parent does not match either independently recovered native pair.");
            using var originalPin = folder.OpenForBackup(Path.GetFileName(lease.Original.Path));
            using var savedPin = lease.Saved is { } second ? folder.OpenForBackup(Path.GetFileName(second.Path)) : null;
            Require(MatchesPin(originalPin.State, lease.Original.Disk) &&
                (lease.Saved is not { } expected || savedPin is not null && MatchesPin(savedPin.State, expected.Disk)),
                "The verified native parent archive changed before cleanup.");
            RequireCurrent(parent!, disk, liveState);
            app.QuitDoc(fixture.Parent);
            foreach (var childPath in new[] { fixture.First, fixture.Second })
            {
                var remaining = reads.Add(app.GetOpenDocumentByName(childPath) as ModelDoc2);
                if (remaining is null)
                    continue;
                Require(lease.Documents.Contains(lease.Scope.Identify(remaining)) && !remaining.Visible && !remaining.GetSaveFlag() &&
                    ReadChild(childPath, Paths.Equals(childPath, fixture.First) ? lease.FirstReadOnly : lease.SecondReadOnly) ==
                        (Paths.Equals(childPath, fixture.First) ? lease.FirstLive : lease.SecondLive) &&
                    FileFingerprint.Read(childPath) == (Paths.Equals(childPath, fixture.First) ? lease.First : lease.Second),
                    "An open child changed before cleanup and was kept.");
                app.QuitDoc(childPath);
            }
            Require(app.GetDocumentCount() == 0 && FileFingerprint.Read(fixture.Parent) == disk &&
                FileFingerprint.Read(fixture.First) == lease.First && FileFingerprint.Read(fixture.Second) == lease.Second,
                "Empty fixture inventory and retained disk state did not verify.");
            receipt["closedOwnedFixtures"] = true;
            _nativeParentLease = null;
            lease.Scope.Dispose();
        }
        return receipt;

        PartState ReadChild(string path, bool readOnly = false)
        {
            using var children = new ComReads();
            var child = children.Add(app.GetOpenDocumentByName(path) as ModelDoc2);
            Require(child is PartDoc && Paths.Equals(child.GetPathName(), path) &&
                !child.Visible && !child.GetSaveFlag() && child.IsOpenedReadOnly() == readOnly,
                "An exact clean linked child with the measured read-only state is missing.");
            var state = ReadPart(child!);
            Require(Near(state.Depth, .030) && !state.Dirty && state.Diagnostics == 0,
                "A linked child differs from the verified test batch result.");
            return state;
        }

        NativeParentArchive Archive(ModelDoc2 source, double metres, FileFingerprint sourceDisk, ReadModelState sourceState)
        {
            var lease = _nativeParentLease!;
            RequireCurrent(source, sourceDisk, sourceState);
            var path = Path.Combine(folder.Path, $"native-parent-{Guid.NewGuid():N}{Path.GetExtension(fixture.Parent)}");
            ClosedPartSnapshot.Copy(fixture.Parent, path);
            var artifact = FileFingerprint.Read(path);
            Require(artifact.Identity != sourceDisk.Identity && SameBytes(artifact, sourceDisk),
                "The independent test parent archive differs from the exact saved bytes.");
            using var pinnedArchive = folder.OpenForBackup(Path.GetFileName(path));
            Require(MatchesPin(pinnedArchive.State, artifact), "The private test archive changed before the native open.");
            var host = new SldWorksHiddenDocHost(app, generation.Pid, generation.Started);
            const int type = (int)swDocumentTypes_e.swDocASSEMBLY;
            var wasVisible = host.GetDocumentVisible(type);
            ModelDoc2? copy;
            int errors = 0, warnings = 0;
            try
            {
                host.SetDocumentVisible(false, type);
                copy = reads.Add(app.OpenDoc6(path, type, (int)(swOpenDocOptions_e.swOpenDocOptions_Silent |
                    swOpenDocOptions_e.swOpenDocOptions_ReadOnly), "Default", ref errors, ref warnings));
            }
            finally { host.SetDocumentVisible(wasVisible, type); }
            const int expectedWarning = (int)swFileLoadWarning_e.swFileLoadWarning_NeedsRegen;
            Require(copy is AssemblyDoc && !copy.Visible && copy.IsOpenedReadOnly() && !copy.GetSaveFlag() && errors == 0 &&
                (warnings & ~expectedWarning) == 0 && Paths.Equals(copy.GetPathName(), path),
                $"The exact archive did not reopen cleanly in SolidWorks ({errors}/{warnings}).");
            var copyId = lease.Scope.Identify(copy!);
            var inventory = lease.Scope.Inventory(app);
            Require(inventory.Length == 4 && lease.Documents.All(inventory.Contains) && inventory.Contains(copyId) &&
                !lease.Documents.Contains(copyId), "The archive did not create an independent native identity.");
            var observed = ReadModelState.Capture(copy!, full: true, cancel);
            Require(Near(Offset(copy!), metres) && SameParentOffsetContent(sourceState, observed) &&
                ClosedPartReferenceGraph.ReadDirect(app, path).ToHashSet(Paths).SetEquals([fixture.First, fixture.Second]),
                "The archive did not reproduce the offset, native content and saved component references.");
            var exactCopy = reads.Add(app.GetOpenDocumentByName(path) as ModelDoc2);
            Require(exactCopy is not null && lease.Scope.Identify(exactCopy) == copyId && !exactCopy.GetSaveFlag() &&
                FileFingerprint.Read(path) == artifact, "The independent test archive changed on open.");
            app.QuitDoc(path);
            RequireCurrent(source, sourceDisk, sourceState);
            return new(path, artifact, observed, metres);
        }

        NativeParentArchive AdoptOpenArchive(ModelDoc2 source, ReadModelState sourceState, UiDocument leftover)
        {
            const string prefix = "native-parent-";
            var leaf = Path.GetFileNameWithoutExtension(leftover.Path);
            Require(Paths.Equals(Path.GetDirectoryName(leftover.Path), folder.Path) && leaf.StartsWith(prefix, StringComparison.Ordinal) &&
                Guid.TryParseExact(leaf[prefix.Length..], "N", out _), "A different hidden window was left open and preserved.");
            var lease = _nativeParentLease!;
            var copy = reads.Add(app.GetOpenDocumentByName(leftover.Path) as ModelDoc2);
            var archive = FileFingerprint.Read(leftover.Path);
            using var pin = folder.OpenForBackup(Path.GetFileName(leftover.Path));
            Require(copy is AssemblyDoc && lease.Scope.Identify(copy) == leftover && !copy.Visible &&
                copy.IsOpenedReadOnly() && !copy.GetSaveFlag() && Near(Offset(copy), .020) &&
                archive.Identity != fixture.ParentDisk.Identity && SameBytes(archive, fixture.ParentDisk) && MatchesPin(pin.State, archive) &&
                ClosedPartReferenceGraph.ReadDirect(app, leftover.Path).ToHashSet(Paths).SetEquals([fixture.First, fixture.Second]),
                "The exact previously opened private archive did not independently verify.");
            var observed = ReadModelState.Capture(copy!, full: true, cancel);
            Require(SameParentOffsetContent(sourceState, observed) && lease.Scope.Active(app) == lease.Identity &&
                lease.Scope.Inventory(app).ToHashSet().SetEquals(lease.Documents.Append(leftover)),
                "The previously opened private archive or source inventory changed and was preserved.");
            app.QuitDoc(leftover.Path);
            RequireCurrent(source, fixture.ParentDisk, sourceState);
            return new(leftover.Path, archive, observed, .020);
        }

        void RequireCurrent(ModelDoc2 source, FileFingerprint observed, ReadModelState state)
        {
            cancel.ThrowIfCancellationRequested();
            var lease = _nativeParentLease!;
            folder.RequireCurrent();
            Require(lease.Identity == lease.Scope.Identify(source) && lease.Scope.Active(app) == lease.Identity &&
                lease.Scope.Inventory(app).ToHashSet().SetEquals(lease.Documents) && Paths.Equals(source.GetPathName(), fixture.Parent) &&
                state.SameAs(ReadModelState.Capture(source, full: true, cancel)) && FileFingerprint.Read(fixture.Parent) == observed &&
                FileFingerprint.Read(fixture.First) == lease.First && FileFingerprint.Read(fixture.Second) == lease.Second &&
                ReadChild(fixture.First, lease.FirstReadOnly) == lease.FirstLive &&
                ReadChild(fixture.Second, lease.SecondReadOnly) == lease.SecondLive,
                "The exact disposable assembly or native child state changed during observation.");
        }
    }

    private static double Offset(ModelDoc2 model)
    {
        using var reads = new ComReads();
        var dimension = reads.Add(model.Parameter(NativeOffsetDimension) as Dimension);
        return dimension?.GetSystemValue3((int)swInConfigurationOpts_e.swThisConfiguration, null) is double[] { Length: 1 } values
            ? values[0] : throw new IOException("The independent parent offset dimension is missing.");
    }

    private static bool SameParentOffsetContent(ReadModelState left, ReadModelState right)
    {
        var a = left.Content!;
        var b = right.Content!;
        return left.Configuration == right.Configuration && a.Features.SequenceEqual(b.Features, StringComparer.Ordinal) &&
            a.Properties.SequenceEqual(b.Properties) && a.Dimensions.Select(Local).SequenceEqual(b.Dimensions.Select(Local));

        static ReadModelContent.ReadDimension Local(ReadModelContent.ReadDimension value)
        {
            var last = value.Name.LastIndexOf('@');
            return last > value.Name.IndexOf('@') ? value with { Name = value.Name[..last] } : value;
        }
    }

    private sealed record NativeParentArchive(string Path, FileFingerprint Disk, ReadModelState Observed, double Metres);

    private static bool MatchesPin(OutputFileState pinned, FileFingerprint expected) =>
        pinned.Identity == expected.Identity && pinned.Length == expected.Length && pinned.Sha256 == expected.Sha256;

    private sealed record NativeParentLease(UiDocumentScope Scope, UiDocument Identity, UiDocument[] Documents,
        FileFingerprint First, FileFingerprint Second, PartState FirstLive, PartState SecondLive,
        bool FirstReadOnly = false, bool SecondReadOnly = false)
    {
        internal NativeParentArchive Original { get; set; } = null!;
        internal NativeParentArchive? Saved { get; set; }
        internal FileFingerprint? SavedSource { get; set; }
        internal ReadModelState? ForwardParent { get; set; }
    }
}
#endif
