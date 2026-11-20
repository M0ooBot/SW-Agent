#if HOLD_OFF_PROBE
using System.Security.Cryptography;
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
        JsonElement payload, CancellationToken cancel)
    {
        var args = new Payload(payload, "closedStepProbe");
        var replace = args.OptionalBool("replaceDuringExport", false);
        var withDecoy = args.OptionalBool("withDecoy", false);
        args.RejectUnknown();
        var source = UndoProbeJob.PreparedPath(app, "dimension.SLDPRT");
        var sourceIdentity = FileObjectIdentity.Read(source);
        var decoyVolume = withDecoy ? MeasurementFixtureJob.WithProbeDecoy(app, Volume) : (double?)null;
        var decoy = withDecoy ? ReadDecoy(app) : null;
        var decoyHash = decoy is null ? null : Fingerprint(decoy.Path);
        if (decoy is not null)
            Require(decoy.Visible && !decoy.Dirty && Math.Abs(decoyVolume!.Value - 0.000009) < 1e-10,
                "The active decoy must be the clean independently measured visible two-body fixture.");
        RequireInventory(host, decoy, snapshot: null);
        Require(host.Dependencies(source).Count == 0, "The authoritative source is not independent.");

        var folder = Path.Combine(Path.GetDirectoryName(source)!, "closed-step-" + Guid.NewGuid().ToString("N"));
        Require(!Path.Exists(folder), "The private probe directory already exists.");
        Directory.CreateDirectory(folder);
        var snapshotFolder = Path.Combine(folder, "snapshot");
        Directory.CreateDirectory(snapshotFolder);
        var snapshot = Path.Combine(snapshotFolder, Path.GetFileName(source));
        var backup = Path.Combine(folder, "backup.SLDPRT");
        var output = Path.Combine(folder, "export.step");

        using var observation = FileWriteObservation.Arm([source], cancel);
        UndoProbeJob.RequirePreparedPath(app, source);
        observation.CaptureBaseline(cancel);
        Copy(source, backup);
        Copy(backup, snapshot);
        var hash = Fingerprint(source);
        var snapshotIdentity = FileObjectIdentity.Read(snapshot);
        var backupIdentity = FileObjectIdentity.Read(backup);
        Require(hash == Fingerprint(backup) && hash == Fingerprint(snapshot) &&
            snapshotIdentity != sourceIdentity && backupIdentity != sourceIdentity && snapshotIdentity != backupIdentity &&
            observation.Verify(cancel).Count == 0, "The opaque copies could not be verified under continuous source observation.");
        Require(host.Dependencies(snapshot).Count == 0,
            "The private snapshot has external file dependencies.");

        var displaced = Path.Combine(folder, "displaced.SLDPRT");
        var replacement = Path.Combine(folder, "replacement.SLDPRT");
        if (replace)
        {
            Copy(backup, replacement);
            Require(Fingerprint(replacement) == hash && FileObjectIdentity.Read(replacement) != sourceIdentity,
                "The synthetic replacement must be an independently identified byte-identical fixture.");
        }

        var snapshotVolume = hidden.With(snapshot, model =>
        {
            CheckHiddenModel(model, snapshot);
            RequireInventory(host, decoy, snapshot);
            Require(decoy is null || ReadDecoy(app) == decoy, "Opening the snapshot changed the active decoy.");
            var volume = Volume(model);
            Require(Math.Abs(volume - 0.00011483517687777564) < 1e-10, "Snapshot geometry differs from the fixture.");
            Require(observation.Verify(cancel).Count == 0, "Continuous source coverage was lost during the hidden open.");
            Require(decoy is null || ReadDecoy(app) == decoy, "Measuring the snapshot changed the active decoy.");
            Export(model, snapshot, output);
            Require(decoy is null || ReadDecoy(app) == decoy, "Export changed the active decoy.");

            if (replace)
            {
                // Inject an authorized change to the test file while the detached snapshot is still loaded.
                cancel.ThrowIfCancellationRequested();
                UndoProbeJob.RequirePreparedPath(app, source);
                Require(Fingerprint(source) == hash && observation.Verify(cancel).Count == 0 && !Path.Exists(displaced),
                    "The disposable source changed before the synthetic replacement.");
                File.Replace(replacement, source, displaced);
                Require(FileObjectIdentity.Read(displaced) == sourceIdentity && Fingerprint(displaced) == hash,
                    "The displaced original was not preserved.");
            }
            return volume;
        }, cancel);

        RequireInventory(host, decoy, snapshot: null);
        Require(decoy is null || (ReadDecoy(app) == decoy && Fingerprint(decoy.Path) == decoyHash),
            "Cleanup changed the active decoy.");
        Require(Fingerprint(snapshot) == hash && Fingerprint(backup) == hash &&
            FileObjectIdentity.Read(snapshot) == snapshotIdentity && FileObjectIdentity.Read(backup) == backupIdentity,
            "Export changed the private snapshot or backup on disk.");
        var outputHash = Fingerprint(output);
        var outputIdentity = FileObjectIdentity.Read(output);
        var finalHash = Fingerprint(source);
        var finalIdentity = FileObjectIdentity.Read(source);
        var findings = observation.Verify(cancel);
        var covered = findings.Count == 0 && finalHash == hash && finalIdentity == sourceIdentity;
        Require(covered != replace, "Continuous observation did not produce the expected verdict.");
        if (replace)
            Require(finalIdentity != sourceIdentity && finalHash == hash &&
                findings.Any(finding => finding.Kind == FileObservationFindingKind.OplockBroken),
                "The replacement did not demonstrate a detected oplock break with unchanged bytes.");
        return JsonSerializer.SerializeToNode(new
        {
            Source = source,
            Snapshot = snapshot,
            Backup = backup,
            Output = output,
            OutputHash = outputHash,
            OutputIdentity = outputIdentity,
            Displaced = replace ? displaced : null,
            SourceHash = hash,
            FinalHash = finalHash,
            SourceIdentity = sourceIdentity,
            SnapshotIdentity = snapshotIdentity,
            BackupIdentity = backupIdentity,
            FinalIdentity = finalIdentity,
            Replaced = replace,
            ObservationPassed = covered,
            Findings = findings,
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

    private static void Export(ModelDoc2 model, string snapshot, string output)
    {
        CheckHiddenModel(model, snapshot);
        Require(!Path.Exists(output), "The STEP output must be new.");
        model.ClearSelection2(true);
        var extension = model.Extension;
        try
        {
            int errors = 0, warnings = 0;
            var saved = extension.SaveAs3(output, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref errors, ref warnings);
            Require(saved && errors == 0 && warnings == 0 && new FileInfo(output).Length > 0,
                $"STEP export failed (errors {errors}, warnings {warnings}).");
        }
        finally { ComObjects.Release(extension); }
        CheckHiddenModel(model, snapshot);
    }

    private static void CheckHiddenModel(ModelDoc2 model, string snapshot)
    {
        Require(string.Equals(model.GetPathName(), snapshot, StringComparison.OrdinalIgnoreCase) &&
            model.IsOpenedReadOnly() && !model.Visible, "The owned snapshot was remapped, writable, or made visible.");
        var extension = model.Extension;
        try { Require(extension.ListExternalFileReferencesCount() == 0, "The snapshot contains external references."); }
        finally { ComObjects.Release(extension); }
    }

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

    // The only native-file operations here keep opaque, independently identified backup bytes.
    private static FileStream OpenForBackup(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete);

    private static void Copy(string source, string destination)
    {
        using var input = OpenForBackup(source);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
        output.Flush(flushToDisk: true);
    }

    private static string Fingerprint(string path)
    {
        using var input = OpenForBackup(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static void Require(bool condition, string why)
    {
        if (!condition)
            throw new InvalidOperationException(why);
    }
}
#endif
