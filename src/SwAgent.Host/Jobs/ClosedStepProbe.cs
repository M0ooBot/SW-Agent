#if HOLD_OFF_PROBE
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Single-part closed-source observation experiment on Host-prepared fixtures.</summary>
internal static class ClosedStepProbe
{
    private sealed record DecoyState(string Path, int Stamp, bool Dirty, bool Visible, int Selections);

    internal static JsonObject Run(ISldWorks app, SldWorksHiddenDocHost host, HiddenDoc<ModelDoc2> hidden,
        JsonElement payload, LiveStepGateProbe liveGate, CancellationToken cancel)
    {
        var args = new Payload(payload, "closedStepProbe");
        var replace = args.OptionalBool("replaceDuringExport", false);
        var withDecoy = args.OptionalBool("withDecoy", false);
        var native = args.OptionalBool("nativePartEdit", false);
        var live = args.OptionalBool("liveStandalone", false);
        args.RejectUnknown();
        var source = UndoProbeJob.PreparedPath(app, "dimension.SLDPRT");
        if (live)
        {
            Require(!replace && !withDecoy && !native, "The live STEP experiment takes no other mode.");
            return LivePartRestoreProbe.Run(app, source, cancel, liveGate);
        }
        var sourceIdentity = FileObjectIdentity.Read(source);
        if (native)
        {
            Require(!replace && !withDecoy, "Native private edit requires the plain disposable fixture.");
            return NativePartEditProbe.Run(host, hidden, source, sourceIdentity, cancel);
        }
        var decoyVolume = withDecoy ? MeasurementFixtureJob.WithProbeDecoy(app, Volume) : (double?)null;
        var decoy = withDecoy ? ReadDecoy(app) : null;
        var decoyHash = decoy is null ? null : FileFingerprint.Read(decoy.Path).Sha256;
        if (decoy is not null)
            Require(decoy.Visible && !decoy.Dirty && Math.Abs(decoyVolume!.Value - 0.000009) < 1e-10,
                "The active decoy must be the clean independently measured visible two-body fixture.");
        RequireInventory(host, decoy, snapshot: null);
        Require(host.Dependencies(source).Count == 0, "The authoritative source is not independent.");

        var folder = Path.Combine(Path.GetDirectoryName(source)!, "closed-step-" + Guid.NewGuid().ToString("N"));
        Require(!Path.Exists(folder), "The private probe directory already exists.");
        var output = Path.Combine(folder, "export.step");
        using var captured = ClosedPartSnapshot.Capture(source, sourceIdentity, folder, cancel);
        var snapshot = captured.Snapshot;
        var backup = captured.Backup;
        var hash = captured.Baseline.Sha256;
        Require(host.Dependencies(snapshot).Count == 0,
            "The private snapshot has external file dependencies.");

        var displaced = Path.Combine(folder, "displaced.SLDPRT");
        var replacement = Path.Combine(folder, "replacement.SLDPRT");
        if (replace)
        {
            ClosedPartSnapshot.Copy(backup, replacement);
            var replacementState = FileFingerprint.Read(replacement);
            Require(replacementState.Sha256 == hash && replacementState.Identity != sourceIdentity,
                "The synthetic replacement must be an independently identified byte-identical fixture.");
        }

        var snapshotVolume = hidden.With(snapshot, model =>
        {
            ClosedPartStepExport.RequireOwnedPart(model, snapshot);
            RequireInventory(host, decoy, snapshot);
            Require(decoy is null || ReadDecoy(app) == decoy, "Opening the snapshot changed the active decoy.");
            var volume = Volume(model);
            Require(Math.Abs(volume - 0.00011483517687777564) < 1e-10, "Snapshot geometry differs from the fixture.");
            Require(captured.VerifySource(cancel).IsUnchanged(captured.Baseline),
                "Continuous source coverage was lost during the hidden open.");
            Require(decoy is null || ReadDecoy(app) == decoy, "Measuring the snapshot changed the active decoy.");
            ClosedPartStepExport.Write(model, snapshot, output, "Default");
            Require(decoy is null || ReadDecoy(app) == decoy, "Export changed the active decoy.");

            if (replace)
            {
                // Inject an authorized change to the test file while the detached snapshot is still loaded.
                cancel.ThrowIfCancellationRequested();
                UndoProbeJob.RequirePreparedPath(app, source);
                Require(captured.VerifySource(cancel).IsUnchanged(captured.Baseline) && !Path.Exists(displaced),
                    "The disposable source changed before the synthetic replacement.");
                File.Replace(replacement, source, displaced);
                Require(FileFingerprint.Read(displaced) == captured.Baseline,
                    "The displaced original was not preserved.");
            }
            return volume;
        }, cancel);

        RequireInventory(host, decoy, snapshot: null);
        Require(decoy is null || (ReadDecoy(app) == decoy && FileFingerprint.Read(decoy.Path).Sha256 == decoyHash),
            "Cleanup changed the active decoy.");
        captured.VerifyCopies();
        var outputState = FileFingerprint.Read(output);
        var final = captured.VerifySource(cancel);
        var covered = final.IsUnchanged(captured.Baseline);
        Require(covered != replace, "Continuous observation did not produce the expected verdict.");
        if (replace)
            Require(final.Current.Identity != sourceIdentity && final.Current.Sha256 == hash &&
                final.Findings.Any(finding => finding.Kind == FileObservationFindingKind.OplockBroken),
                "The replacement did not demonstrate a detected oplock break with unchanged bytes.");
        return JsonSerializer.SerializeToNode(new
        {
            Source = source,
            Snapshot = snapshot,
            Backup = backup,
            Output = output,
            OutputHash = outputState.Sha256,
            OutputIdentity = outputState.Identity,
            Displaced = replace ? displaced : null,
            SourceHash = hash,
            FinalHash = final.Current.Sha256,
            SourceIdentity = sourceIdentity,
            SnapshotIdentity = captured.SnapshotState.Identity,
            BackupIdentity = captured.BackupState.Identity,
            FinalIdentity = final.Current.Identity,
            Replaced = replace,
            ObservationPassed = covered,
            Findings = final.Findings,
            SnapshotVolume = snapshotVolume,
            Decoy = decoy,
            DecoyHash = decoyHash,
            DecoyVolume = decoyVolume,
        })!.AsObject();
    }

    private static DecoyState ReadDecoy(ISldWorks app) => MeasurementFixtureJob.WithProbeDecoy(app, model =>
    {
        var selection = model.SelectionManager as SelectionMgr;
        try
        {
            return new DecoyState(model.GetPathName(), model.GetUpdateStamp(), model.GetSaveFlag(), model.Visible,
                selection?.GetSelectedObjectCount2(-1) ?? throw new InvalidOperationException("The decoy selection could not be read."));
        }
        finally { ComObjects.Release(selection); }
    });

    private static void RequireInventory(SldWorksHiddenDocHost host, DecoyState? decoy, string? snapshot)
    {
        var inventory = host.OpenDocuments();
        var expected = (decoy is null ? 0 : 1) + (snapshot is null ? 0 : 1);
        Require(inventory.Count == expected &&
            (decoy is null || inventory.Any(item => item.Visible && SamePath(item.Path, decoy.Path))) &&
            (snapshot is null || inventory.Any(item => !item.Visible && SamePath(item.Path, snapshot))),
            "SolidWorks inventory includes an unexpected document, a changed decoy, or a visible snapshot.");
    }

    private static bool SamePath(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static double Volume(ModelDoc2 model)
    {
        var extension = model.Extension;
        try
        {
            var values = extension.GetMassProperties2(1, out var status, false) as double[];
            Require(status == (int)swMassPropertiesStatus_e.swMassPropertiesStatus_OK && values is { Length: > 3 } &&
                double.IsFinite(values[3]) && values[3] > 0, "SolidWorks did not return valid whole-part volume.");
            return values![3];
        }
        finally { ComObjects.Release(extension); }
    }

    private static void Require(bool condition, string why)
    {
        if (!condition)
            throw new InvalidOperationException(why);
    }
}
#endif
