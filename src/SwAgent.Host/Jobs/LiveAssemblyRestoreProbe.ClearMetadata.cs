#if HOLD_OFF_PROBE
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;

namespace SwAgent.Host.Jobs;

internal sealed partial class LiveAssemblyRestoreProbe
{
    internal static JsonObject MeasureClearChildProperty(AttachedInstance instance, DataRoot data, string action,
        HiddenDoc<ModelDoc2> hidden, Func<bool> holding, CancellationToken cancel)
    {
        const string property = "SwAgentDisposableClearMetadata";
        const string value = "controlled native preflight witness";
        var fixture = _preparedPublicBatch;
        if (fixture is null || fixture.Generation != new FixtureGeneration(instance.Pid, instance.Started))
            throw new IOException("Open the exact disposable batch fixture before measuring child metadata.");
        var scope = new LiveAssemblyWriteScope(fixture.Parent, fixture.First, fixture.Second, instance);
        return scope.WithOwnedAssembly((parent, child, sibling) =>
        {
            var app = (ISldWorks)instance.App;
            using var identities = new UiDocumentScope();
            var parentIdentity = identities.Identify(parent);
            var originalInventory = identities.Inventory(app).ToHashSet();
            var parentState = LoadedAssemblyRestoreEvidence.ReadParent(parent, fixture.Parent, cancel);
            var childFile = LivePartWritePreflight.ReadFile(fixture.First);
            var siblingFile = LivePartWritePreflight.ReadFile(fixture.Second);
            var current = ReadModelState.Capture(child, full: true, cancel);
            const string dimension = LoadedAssemblyRestoreEvidence.Dimension;
            Require(!current.Dirty && parentState.Dirty && !sibling.GetSaveFlag() &&
                Near(LivePartDimension.Read(child, dimension), .030) &&
                Near(LivePartDimension.Read(sibling, dimension), .030), "The pinned 30 mm component pair is unavailable.");
            var mate = LoadedAssemblyRestoreEvidence.ReadMate(parent, fixture.First, .030, fixture.Second, .030);
            using var group = ClosedStepAct.NewBackupDirectory(data, $"clear-child-property-{Guid.NewGuid():N}");
            var archive = Path.Combine(group.Path, "independent-disk" + Path.GetExtension(fixture.First));
            ClosedPartSnapshot.Copy(fixture.First, archive);
            using var diskPin = group.OpenForBackup(Path.GetFileName(archive));
            Require(diskPin.State.Sha256 == childFile.Sha256 && StepOutputInventory.Wire(diskPin.State.Identity) != childFile.Identity,
                "The independent native disk child could not be established.");
            var diskSample = hidden.With(archive, saved =>
            {
                Require(!saved.GetSaveFlag() && saved.IsOpenedReadOnly() && !saved.Visible &&
                    ReadProperty(saved) is null && Near(LivePartDimension.Read(saved, dimension), .030),
                    "The independently reopened saved child did not establish absent metadata and the exact driving length.");
                using var measured = LivePartState.Capture(saved, dimension, cancel, compareStrict: true);
                return (Geometry: LiveStepGeometry.Capture((PartDoc)saved), Stamp: saved.GetUpdateStamp(),
                    StrictContent: measured.NativeContentSha256());
            }, cancel, allowedOpenWarnings: 0);
            using var diskGeometry = diskSample.Geometry;
            Require(diskGeometry.Matches((PartDoc)child), "The disk and live solids differ before the metadata control.");
            var propertyBefore = ReadProperty(child);
            var expected = action == "removeClearPublicBatchChildProperty" ? null : value;
            int? nativeResult = null;
            if (action != "observeClearPublicBatchChildProperty")
            {
                Require(holding() && identities.Active(app) == parentIdentity &&
                    originalInventory.SetEquals(identities.Inventory(app)) &&
                    LoadedAssemblyRestoreEvidence.ReadParent(parent, fixture.Parent, cancel) == parentState &&
                    LivePartWritePreflight.ReadFile(fixture.First) == childFile &&
                    LivePartWritePreflight.ReadFile(fixture.Second) == siblingFile &&
                    !child.GetSaveFlag() && child.GetUpdateStamp() == current.Stamp &&
                    propertyBefore == (expected is null ? value : null),
                    "The exact disposable property or held assembly changed before mutation.");
                using var reads = new ComReads();
                var extension = reads.Add(child.Extension)!;
                var manager = reads.Add(extension.get_CustomPropertyManager(string.Empty))!;
                nativeResult = expected is null ? manager.Delete2(property) :
                    manager.Add3(property, (int)swCustomInfoType_e.swCustomInfoText, value,
                        (int)swCustomPropertyAddOption_e.swCustomPropertyOnlyIfNew);
                Require(nativeResult == 0, $"SolidWorks returned {nativeResult} for the exact disposable property operation.");
            }
            var propertyAfter = ReadProperty(child);
            var after = ReadModelState.Capture(child, full: true, cancel);
            Require(holding() && identities.Active(app) == parentIdentity && originalInventory.SetEquals(identities.Inventory(app)) &&
                !after.Dirty && after.Stamp == current.Stamp && propertyAfter == expected &&
                diskGeometry.Matches((PartDoc)child) && LivePartWritePreflight.ReadFile(fixture.First) == childFile &&
                LivePartWritePreflight.ReadFile(fixture.Second) == siblingFile &&
                LoadedAssemblyRestoreEvidence.ReadParent(parent, fixture.Parent, cancel) == parentState &&
                LoadedAssemblyRestoreEvidence.ReadMate(parent, fixture.First, .030, fixture.Second, .030) == mate,
                "The native metadata control did not preserve clear save flag, stamp, geometry, mate and saved files.");
            using var strict = LivePartState.Capture(child, dimension, cancel, compareStrict: true);
            return new JsonObject
            {
                ["path"] = fixture.First, ["liveProperty"] = propertyAfter, ["diskProperty"] = null,
                ["beforeSaveFlag"] = current.Dirty, ["beforeStamp"] = current.Stamp,
                ["saveFlag"] = after.Dirty, ["stamp"] = after.Stamp, ["solidMatchesDisk"] = true,
                ["diskSaveFlag"] = false, ["diskStamp"] = diskSample.Stamp, ["diskStrictContent"] = diskSample.StrictContent,
                ["nativeResult"] = nativeResult,
                ["liveStrictContent"] = strict.NativeContentSha256(), ["childDiskSha256"] = childFile.Sha256,
                ["parentDiskSha256"] = parentState.Disk.Sha256, ["siblingDiskSha256"] = siblingFile.Sha256,
                ["mate"] = mate, ["independentSavedCopy"] = archive,
            };
        }, cancel);

        static string? ReadProperty(ModelDoc2 model)
        {
            using var reads = new ComReads();
            var extension = reads.Add(model.Extension)!;
            var manager = reads.Add(extension.get_CustomPropertyManager(string.Empty))!;
            var status = (swCustomInfoGetResult_e)manager.Get6(property, true, out var raw, out var evaluated, out _, out var linked);
            if (status == swCustomInfoGetResult_e.swCustomInfoGetResult_NotPresent)
                return null;
            Require(raw == evaluated && !linked, "The exact native property did not resolve as plain text.");
            return raw;
        }
    }
}
#endif
