#if HOLD_OFF_PROBE
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Exercises the real native actor and undo on a fresh clone created exclusively for this probe.</summary>
internal static class NativePartGateProbe
{
    internal static JsonObject Run(AttachedInstance instance, SldWorksHiddenDocHost host, HiddenDoc<ModelDoc2> hidden,
        WorkerJournal journal, CallerContext caller, Action<IKitRuntime, ScriptParams> execute,
        Action<JobFinding> findings, CancellationToken cancel, PackagedFileProvenance? package = null, ClosedPartEdit? recipeEdit = null)
    {
        var app = (ISldWorks)instance.App;
        var fixture = UndoProbeJob.PreparedPath(app, "dimension.SLDPRT");
        var fixtureState = FileFingerprint.Read(fixture);
        if (host.OpenDocuments().Count != 0 || host.Dependencies(fixture).Count != 0)
            throw new IOException("The private gate probe requires an empty instance and an independent prepared fixture.");
        var root = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(fixture)!, "native-gate-" + Guid.NewGuid().ToString("N")));
        var parent = root.CreateSubdirectory("target").FullName;
        var data = new DataRoot(root.CreateSubdirectory("data").FullName);
        var target = Path.Combine(parent, Path.GetFileName(fixture));
        ClosedPartSnapshot.Copy(fixture, target);
        var original = FileFingerprint.Read(target);
        if (original.Identity == fixtureState.Identity || original.Sha256 != fixtureState.Sha256)
            throw new IOException("The private clone did not establish independent identity and matching original bytes.");

        var generation = new InstanceRef(instance.Pid, instance.Started);
        var edit = recipeEdit ?? (package?.Id switch
        {
            PackagedFileProvenance.RenameScriptId =>
                new(Feature: new(ClosedPartFeatureEdit.Rename, "Boss-Extrude1", "E1 renamed extrusion")),
            PackagedFileProvenance.GroupScriptId =>
                new(Feature: new(ClosedPartFeatureEdit.Group, "Boss-Extrude1", "E1 extrusion folder")),
            _ => new ClosedPartEdit("D1@Boss-Extrude1", 0.025),
        });
        var leaf = Path.GetFileName(target);
        var scoped = new WritePreflightRequest(generation, [target], parent, leaf, edit);
        var observed = ClosedStepInputs.Read(WritePreflight.Inspect(scoped, instance, data.Root, cancel)["closedStepInputs"]!)!;
        var code = package is null ? edit.SupportedCode : edit.SupportedCode + "\n";
        var plan = new ClosedStepPlan(generation, code, observed.Source, observed.SourceState,
            parent, observed.OutputIdentity, leaf, observed.ExistingOutput, "Default", Package: package, NativeEdit: edit);
        var act = new WriteActRequest(NewChangeId(), "test-private-native", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        var before = Sample(target, edited: false);
        var stages = new List<ChangeBoundary>();
        var report = ClosedPartEditAct.Run(WriteActRequest.Parse(act.ToPayload()), instance, data, caller, hidden, journal,
            stages.Add, execute, findings, cancel);
        var changed = FileFingerprint.Read(target);
        var after = Sample(target, edited: true);
        var volumeChanged = Math.Abs(before.Volume - after.Volume) >= 1e-10;
        if (!stages.SequenceEqual([ChangeBoundary.Acting, ChangeBoundary.Verifying]) ||
            changed.Identity == original.Identity || changed.Sha256 == original.Sha256 ||
            volumeChanged != (edit.Feature is null) ||
            Math.Abs(after.Depth - (edit.Metres ?? before.Depth)) > 1e-10)
            throw new IOException("The private native transaction did not persist the intended edit and expected geometry.");

        var locator = new WriteRecoveryRequest(act.ChangeId, generation, parent, observed.OutputIdentity, leaf, NativePart: true);
        var previous = StepRestoreInputs.Read(StepRestorePreflight.Inspect(locator, instance, data, cancel)["stepRestoreInputs"]!).Plan
            with { Package = package };
        var restore = new WriteRestoreRequest(NewChangeId(), "test-private-native", Guid.NewGuid().ToString("N"),
            previous.ComputeHash(), previous);
        stages.Clear();
        var undone = StepRestoreAct.Run(WriteRestoreRequest.Parse(restore.ToPayload()), instance, data, stages.Add, findings, cancel);
        var restored = FileFingerprint.Read(target);
        var reopened = Sample(target, edited: false);
        if (!stages.SequenceEqual([ChangeBoundary.Acting, ChangeBoundary.Verifying]) ||
            restored.Sha256 != original.Sha256 || Math.Abs(reopened.Volume - before.Volume) > 1e-10 ||
            Math.Abs(reopened.Depth - before.Depth) > 1e-10 || FileFingerprint.Read(fixture) != fixtureState ||
            host.OpenDocuments().Count != 0)
            throw new IOException("The native restore did not return the private clone's exact bytes, dimension and geometry.");
        return new()
        {
            ["summary"] = "Published and restored the private closed native part through the real worker actors.",
            ["fixture"] = fixture,
            ["target"] = target,
            ["originalSha256"] = original.Sha256,
            ["changedSha256"] = changed.Sha256,
            ["restoredSha256"] = restored.Sha256,
            ["originalVolumeM3"] = before.Volume,
            ["changedVolumeM3"] = after.Volume,
            ["restoredVolumeM3"] = reopened.Volume,
            ["originalDepthMetres"] = before.Depth,
            ["changedDepthMetres"] = after.Depth,
            ["restoredDepthMetres"] = reopened.Depth,
            ["write"] = report,
            ["undo"] = undone,
        };

        (double Depth, double Volume) Sample(string path, bool edited) => hidden.With(path, model =>
        {
            ClosedPartStepExport.RequireOwnedPart(model, path);
            var feature = edit.Feature;
            var featureName = feature is { Operation: ClosedPartFeatureEdit.Rename } && edited
                ? feature.Destination : "Boss-Extrude1";
            var dimension = model.Parameter($"D1@{featureName}") as Dimension ??
                throw new IOException("The private part no longer contains the expected depth.");
            var extension = model.Extension;
            try
            {
                if (edited && feature is { Operation: ClosedPartFeatureEdit.Rename })
                    ClosedPartFeatureEdits.RequireRenamed(model, feature.Name, feature.Destination, cancel);
                else if (edited && feature is { Operation: ClosedPartFeatureEdit.Group })
                    ClosedPartFeatureEdits.RequireFolder(model, feature.Name, feature.Destination, cancel);
                if (dimension.GetSystemValue3((int)swInConfigurationOpts_e.swThisConfiguration, null) is not double[] { Length: 1 } depth ||
                    extension.GetMassProperties2(1, out var status, false) is not double[] { Length: > 3 } properties ||
                    status != (int)swMassPropertiesStatus_e.swMassPropertiesStatus_OK || !double.IsFinite(depth[0]) ||
                    !double.IsFinite(properties[3]) || properties[3] <= 0)
                    throw new IOException("The private part geometry could not be independently measured.");
                return (depth[0], properties[3]);
            }
            finally
            {
                ComObjects.Release(extension);
                ComObjects.Release(dimension);
            }
        }, cancel);
    }

    private static string NewChangeId() => "c_" + JobId.New().Value[2..];
}
#endif
