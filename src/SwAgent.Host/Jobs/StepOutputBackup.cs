using System.Globalization;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal sealed record StepOutputBackupEntry(WriteOutputEntry Original, string? ArchiveLeaf, OutputFileState? ArchiveState);

/// <summary>Copies the unchanged sibling output tree and keeps independent observation through publication.</summary>
internal sealed class StepOutputBackup : IDisposable
{
    private readonly OutputDirectory _output;
    private readonly string? _selected;
    private readonly bool _recursive;
    private readonly Predicate<string>? _includeFile;
    private readonly IReadOnlySet<FileObjectIdentity> _protectedFiles;
    private readonly WriteOutputEntry[] _siblings;
    private readonly bool _allowObservedBackup;
    private readonly FileWriteObservation? _observation;
    private readonly OutputDirectory _archive;

    private StepOutputBackup(OutputDirectory output, string? selected, IReadOnlySet<FileObjectIdentity> protectedFiles,
        WriteOutputEntry[] siblings, FileWriteObservation? observation, OutputDirectory archive, StepOutputBackupEntry[] entries, DateTime? selectedWriteUtc, bool recursive, Predicate<string>? includeFile, bool allowObservedBackup)
    {
        (_output, _selected, _protectedFiles, _siblings, _recursive, _includeFile) =
            (output, selected, protectedFiles, siblings, recursive, includeFile);
        (_observation, _archive, Entries) = (observation, archive, entries);
        SelectedWriteUtc = selectedWriteUtc;
        _allowObservedBackup = allowObservedBackup;
    }

    internal const string ArchiveFolder = "output-tree";
    internal IReadOnlyList<StepOutputBackupEntry> Entries { get; }
    internal DateTime? SelectedWriteUtc { get; }

    internal static StepOutputBackup Capture(OutputDirectory output, OutputDirectory work, string? selected,
        IReadOnlySet<FileObjectIdentity> protectedFiles, IReadOnlyList<WriteOutputEntry> approved, CancellationToken cancel,
        string archiveFolder = ArchiveFolder, bool recursive = true, Predicate<string>? includeFile = null, bool observeFiles = true, bool allowObservedBackup = false)
    {
        if (allowObservedBackup && !observeFiles)
            throw new ArgumentException("Shared backup reads require an active sibling file observer.", nameof(observeFiles));
        WriteOutputTree.Validate(approved, StepOutputInventory.Wire(output.Identity));
        var selectedWriteUtc = approved.SingleOrDefault(entry => PathIdentity.Comparer.Equals(entry.RelativePath, selected))?.LastWriteUtc;
        var siblings = approved.Where(entry => !PathIdentity.Comparer.Equals(entry.RelativePath, selected)).ToArray();
        var paths = siblings.Where(entry => !entry.IsDirectory).Select(entry => Path.Combine(output.Path, entry.RelativePath)).ToArray();
        var archive = work.CreateChild(archiveFolder);
        FileWriteObservation? observation = null;
        try
        {
            observation = !observeFiles || paths.Length == 0 ? null : FileWriteObservation.Arm(paths, cancel);
            observation?.CaptureBaseline(cancel);
            if (!StepOutputInventory.Read(output, protectedFiles, cancel, recursive: recursive, includeFile: includeFile, allowObservedBackup: allowObservedBackup).SequenceEqual(approved))
                throw new IOException("The output tree no longer matches the approved inventory.");
            var entries = new StepOutputBackupEntry[siblings.Length];
            for (var index = 0; index < siblings.Length; index++)
            {
                cancel.ThrowIfCancellationRequested();
                var entry = siblings[index];
                if (entry.IsDirectory)
                {
                    entries[index] = new(entry, null, null);
                    continue;
                }
                var original = Path.Combine(output.Path, entry.RelativePath);
                using var parent = StepOutputInventory.PinParent(output, original);
                var directory = parent ?? output;
                using var file = allowObservedBackup ? directory.OpenForObservedBackup(Path.GetFileName(original))
                    : directory.OpenForBackup(Path.GetFileName(original));
                if (StepOutputInventory.Wire(file.State.Identity) != entry.Identity || file.State.Length != entry.Length ||
                    file.State.Sha256 != entry.Sha256 || file.LastWriteUtc != entry.LastWriteUtc)
                    throw new IOException($"Output file '{original}' changed before its backup.");
                var leaf = index.ToString(CultureInfo.InvariantCulture) + ".bin";
                file.CopyBackup(Path.Combine(archive.Path, leaf));
                using var copy = archive.OpenForBackup(leaf);
                if (copy.State.Identity == file.State.Identity || copy.State.Length != entry.Length || copy.State.Sha256 != entry.Sha256)
                    throw new IOException($"The independent backup of '{original}' failed verification.");
                entries[index] = new(entry, leaf, copy.State);
            }
            var captured = new StepOutputBackup(output, selected, protectedFiles, siblings, observation, archive, entries, selectedWriteUtc, recursive, includeFile, allowObservedBackup);
            if (captured.FindChanges(cancel).Count != 0)
                throw new IOException("The output tree changed while its backups were made.");
            return captured;
        }
        catch
        {
            observation?.Dispose();
            archive.Dispose();
            throw;
        }
    }

    internal IReadOnlyList<JobFinding> FindChanges(CancellationToken cancel, string? verifiedNativeLock = null)
    {
        var include = verifiedNativeLock is null ? _includeFile :
            path => !PathIdentity.Comparer.Equals(Path.GetRelativePath(_output.Path, path), verifiedNativeLock) && _includeFile?.Invoke(path) != false;
        var actual = StepOutputInventory.Read(_output, _protectedFiles, cancel, _selected, _recursive, include, _allowObservedBackup)
            .ToDictionary(entry => entry.RelativePath, PathIdentity.Comparer);
        var findings = new List<JobFinding>();
        foreach (var expected in _siblings)
        {
            if (!actual.Remove(expected.RelativePath, out var entry) || entry != expected)
                findings.Add(new("changedDuringJob", Path.Combine(_output.Path, expected.RelativePath),
                    "The output entry changed from the approved fingerprint."));
        }
        foreach (var (name, _) in actual)
            findings.Add(new("changedDuringJob", Path.Combine(_output.Path, name), "A new unrelated output entry appeared."));
        findings.AddRange(ObservationFindings(cancel));
        return findings;
    }

    internal void RequireCoverage(Action<JobFinding> report, CancellationToken cancel) =>
        ReportChanges(ObservationFindings(cancel), requireApproved: true, report);

    private IEnumerable<JobFinding> ObservationFindings(CancellationToken cancel) => _observation is null ? [] :
        _observation.Verify(cancel).Select(finding => new JobFinding(finding.Kind == FileObservationFindingKind.CoverageLost
            ? "outputCoverageLost" : "changedDuringJob", finding.Path, finding.Evidence));

    internal void VerifyArchive(CancellationToken cancel)
    {
        _archive.RequireCurrent();
        foreach (var entry in Entries)
        {
            cancel.ThrowIfCancellationRequested();
            if (entry.ArchiveLeaf is not { } leaf)
                continue;
            using var copy = _archive.OpenForBackup(leaf);
            if (copy.State != entry.ArchiveState)
                throw new IOException($"The independent backup of '{entry.Original.RelativePath}' changed on disk.");
        }
    }

    internal static void Check(StepOutputBackup? tree, string root, string selected, bool present, bool requireApproved,
        Action<JobFinding> report, CancellationToken cancel, string? verifiedNativeLock = null)
    {
        if (tree is null)
        {
            ClosedStepAct.RequireOutputTree(root, selected, present);
            return;
        }
        ReportChanges(tree.FindChanges(cancel, verifiedNativeLock), requireApproved, report);
    }

    private static void ReportChanges(IEnumerable<JobFinding> findings, bool requireApproved, Action<JobFinding> report)
    {
        var unsafeToProceed = false;
        foreach (var finding in findings)
        {
            report(finding);
            unsafeToProceed |= requireApproved || finding.Kind == "outputCoverageLost";
        }
        if (unsafeToProceed)
            throw new IOException("The output sibling tree lost required coverage or changed before publication.");
    }

    public void Dispose()
    {
        _observation?.Dispose();
        _archive.Dispose();
    }
}
