using System.Security.Cryptography;
using SwAgent.Win32.Files;
using SwAgent.Core.Timing;

namespace SwAgent.Host.Documents;

internal sealed record FileFingerprint(FileObjectIdentity Identity, long Length, string Sha256)
{
    internal static FileFingerprint Read(string path)
    {
        var identity = FileObjectIdentity.Read(path);
        using var input = ClosedPartSnapshot.OpenForBackup(path);
        if (FileObjectIdentity.ReadSingleStream(input.SafeFileHandle) != identity)
            throw new IOException("The file identity changed during fingerprinting.");
        return new(identity, input.Length, Convert.ToHexString(SHA256.HashData(input)));
    }
}

internal sealed record SourceObservation(FileFingerprint Current, IReadOnlyList<FileObservationFinding> Findings)
{
    internal bool IsUnchanged(FileFingerprint baseline) => Findings.Count == 0 && Current == baseline;
}

/// <summary>Retains the original's one-shot NTFS observation while SolidWorks opens only a private same-name copy.</summary>
internal sealed class ClosedPartSnapshot : IDisposable
{
    internal sealed class SourceReplacedException() : IOException("The approved source identity changed before snapshot capture.");

    private readonly FileWriteObservation _observation;

    private ClosedPartSnapshot(string source, string backup, string snapshot, FileFingerprint baseline,
        FileFingerprint backupState, FileFingerprint snapshotState, DateTime modifiedUtc, FileWriteObservation observation)
    {
        (Source, Backup, Snapshot) = (source, backup, snapshot);
        (Baseline, BackupState, SnapshotState) = (baseline, backupState, snapshotState);
        (ModifiedUtc, _observation) = (modifiedUtc, observation);
    }

    internal string Source { get; }
    internal string Backup { get; }
    internal string Snapshot { get; }
    internal FileFingerprint Baseline { get; }
    internal FileFingerprint BackupState { get; }
    internal FileFingerprint SnapshotState { get; }
    internal DateTime ModifiedUtc { get; }

    /// <param name="source">Canonical, eligible closed part path admitted by the file gate.</param>
    /// <param name="expected">File identity approved by preflight.</param>
    /// <param name="privateDirectory">A fresh worker-owned directory outside the approved output tree.</param>
    /// <param name="cancel">Stops capture before or between synchronous copies and observation fences.</param>
    /// <param name="neutral">Whether the source is a neutral STEP input.</param>
    internal static ClosedPartSnapshot Capture(string source, FileObjectIdentity expected, string privateDirectory,
        CancellationToken cancel, bool neutral = false)
    {
        using var phase = JobMeasurements.Phase("backup");
        if (neutral ? !SwAgent.Core.Ipc.ClosedStepPlan.IsStepLeaf(Path.GetFileName(source)) :
            !string.Equals(Path.GetExtension(source), ".SLDPRT", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The snapshot source has the wrong file type for this write.", nameof(source));
        var root = Path.GetPathRoot(privateDirectory) ??
            throw new IOException("The private work directory is not local.");
        var size = new FileInfo(source).Length;
        if (size > new DriveInfo(root).AvailableFreeSpace / 2)
            throw new IOException("The snapshot and source backup do not fit the private volume.");
        var backup = Path.Combine(privateDirectory, neutral ? "backup.step" : "backup.SLDPRT");
        var snapshot = Path.Combine(privateDirectory, "snapshot", Path.GetFileName(source));
        Directory.CreateDirectory(Path.GetDirectoryName(snapshot)!);

        var observation = FileWriteObservation.Arm([source], cancel);
        try
        {
            if (FileObjectIdentity.Read(source) != expected)
                throw new SourceReplacedException();
            observation.CaptureBaseline(cancel);
            Copy(source, backup);
            cancel.ThrowIfCancellationRequested();
            Copy(backup, snapshot);
            var baseline = FileFingerprint.Read(source);
            var backupState = FileFingerprint.Read(backup);
            var snapshotState = FileFingerprint.Read(snapshot);
            var modifiedUtc = File.GetLastWriteTimeUtc(source);
            if (baseline.Identity != expected || baseline.Sha256 != backupState.Sha256 ||
                baseline.Sha256 != snapshotState.Sha256 || baseline.Identity == backupState.Identity ||
                baseline.Identity == snapshotState.Identity || backupState.Identity == snapshotState.Identity ||
                observation.Verify(cancel).Count != 0)
                throw new IOException("The opaque copies could not be verified under continuous source observation.");
            return new(source, backup, snapshot, baseline, backupState, snapshotState, modifiedUtc, observation);
        }
        catch
        {
            observation.Dispose();
            throw;
        }
    }

    /// <summary>Reads source evidence and fences all earlier breaks. Call again after cleanup and publication.</summary>
    internal SourceObservation VerifySource(CancellationToken cancel)
    {
        var current = FileFingerprint.Read(Source);
        return new(current, _observation.Verify(cancel));
    }

    internal void VerifyCopies()
    {
        if (FileFingerprint.Read(Snapshot) != SnapshotState || FileFingerprint.Read(Backup) != BackupState)
            throw new IOException("The private snapshot or backup changed on disk.");
    }

    public void Dispose() => _observation.Dispose();

    internal static FileStream OpenForBackup(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete);

    internal static void Copy(string source, string destination)
    {
        using var input = OpenForBackup(source);
        _ = FileObjectIdentity.ReadSingleStream(input.SafeFileHandle);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
        output.Flush(flushToDisk: true);
    }
}
