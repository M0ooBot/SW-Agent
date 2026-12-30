using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal enum OutputChangeStage { BackedUp, Staged, Displaced, Published, Verified, RestorePending, Restored, Conflict }

internal sealed record StepOutputManifest(
    string ChangeId, string Destination, FileObjectIdentity OutputDirectoryIdentity,
    FileObjectIdentity BackupDirectoryIdentity, string? Source, FileFingerprint? SourceState,
    DateTime? SourceLastWriteUtc, FileFingerprint? SourceBackup, OutputFileState? Original,
    DateTime? OriginalLastWriteUtc, FileFingerprint? OriginalBackup,
    OutputFileState? Staged, bool RemovesDestination, OutputChangeStage Stage,
    IReadOnlyList<StepOutputBackupEntry>? OutputTreeBackup = null);

/// <summary>Records one STEP destination's durable intent and moves pinned files on the same volume.</summary>
internal sealed class StepOutputChange
{
    internal const string StagedLeaf = "prepared.step";
    internal const string DisplacedLeaf = "original-displaced.step";
    internal const string RecoveredLeaf = "recovered-published.step";
    internal const string BackupLeaf = "original-backup.step";
    private const string ManifestLeaf = "manifest.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter<OutputChangeStage>(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) },
    };

    internal static string StorageLeaf(string stepLeaf, string destination) =>
        ClosedStepPlan.IsPartLeaf(Path.GetFileName(destination)) ? Path.ChangeExtension(stepLeaf, Path.GetExtension(destination)) : stepLeaf;

    private string StorageLeaf(string stepLeaf) => StorageLeaf(stepLeaf, _name);

    private readonly OutputDirectory _output;
    private readonly OutputDirectory _work;
    private readonly string _name;
    private readonly string _manifestPath;

    internal StepOutputChange(OutputDirectory output, OutputDirectory work, string name)
    {
        if (output.Identity.Volume != work.Identity.Volume || output.Identity == work.Identity)
            throw new IOException("STEP publication requires distinct pinned directories on the same NTFS volume.");
        _output = output;
        _work = work;
        _name = name;
        _manifestPath = Path.Combine(work.Path, ManifestLeaf);
    }

    internal StepOutputManifest BackUp(string changeId, string source, FileFingerprint sourceState,
        FileFingerprint sourceBackup, DateTime sourceLastWriteUtc, OutputFileState? original, StepOutputBackup? tree = null) =>
        BackUp(changeId, original, removesDestination: false, source, sourceState, sourceBackup, sourceLastWriteUtc, tree);

    private StepOutputManifest BackUp(string changeId, OutputFileState? original, bool removesDestination,
        string? source = null, FileFingerprint? sourceState = null, FileFingerprint? sourceBackup = null,
        DateTime? sourceLastWriteUtc = null, StepOutputBackup? tree = null)
    {
        var (backup, originalLastWriteUtc) = BackUpDestination(original);
        if (original is not null && tree is not null && originalLastWriteUtc != tree.SelectedWriteUtc)
            throw new IOException("The selected output timestamp changed after approval.");
        var manifest = new StepOutputManifest(changeId, Path.Combine(_output.Path, _name), _output.Identity,
            _work.Identity, source, sourceState, sourceLastWriteUtc, sourceBackup, original, originalLastWriteUtc,
            backup, null, removesDestination, OutputChangeStage.BackedUp, tree?.Entries);
        Save(manifest);
        return manifest;
    }

    private (FileFingerprint? Backup, DateTime? OriginalLastWriteUtc) BackUpDestination(OutputFileState? expected)
    {
        if (expected is null)
        {
            if (_output.Find(_name) is not null)
                throw new IOException("The approved new STEP destination is already occupied.");
            return (null, null);
        }
        using var existing = _output.Open(_name);
        if (existing.State != expected)
            throw new IOException("The existing STEP destination changed after approval.");
        var path = Path.Combine(_work.Path, StorageLeaf(BackupLeaf));
        existing.CopyBackup(path);
        var backup = FileFingerprint.Read(path);
        if (backup.Identity == expected.Identity || backup.Length != expected.Length || backup.Sha256 != expected.Sha256)
            throw new IOException("The independent backup of the existing STEP failed verification.");
        return (backup, existing.LastWriteUtc);
    }

    /// <summary>Takes a new backup and stages the original bytes of a prior verified change.</summary>
    internal StepOutputManifest StageRestore(string changeId, StepOutputManifest prior, OutputDirectory priorWork,
        OutputFileState? approvedCurrent, StepOutputBackup? tree = null, bool allowInterrupted = false)
    {
        if ((!allowInterrupted && prior.Stage is not (OutputChangeStage.Published or OutputChangeStage.Verified)) ||
            prior.OutputDirectoryIdentity != _output.Identity ||
            priorWork.Identity != prior.BackupDirectoryIdentity || priorWork.Identity == _work.Identity ||
            !string.Equals(prior.Destination, Path.Combine(_output.Path, _name), StringComparison.OrdinalIgnoreCase))
            throw new IOException("The restore does not match a recorded publication and its backup.");
        using var archived = OpenArchive(prior, priorWork, allowInterrupted);
        var manifest = BackUp(changeId, approvedCurrent, removesDestination: archived is null, tree: tree);
        archived?.CopyBackup(Path.Combine(_work.Path, StorageLeaf(StagedLeaf)));
        return manifest;
    }

    internal static OutputDirectory.OutputFile? OpenArchive(StepOutputManifest prior, OutputDirectory priorWork, bool allowInterrupted = false)
    {
        if ((!allowInterrupted && prior.Stage is not (OutputChangeStage.Published or OutputChangeStage.Verified)) ||
            priorWork.Identity != prior.BackupDirectoryIdentity)
            throw new IOException("The previous STEP publication could not be established.");
        if (prior.Original is not { } expected)
        {
            if (prior.OriginalBackup is not null || priorWork.Find(StorageLeaf(BackupLeaf, prior.Destination)) is not null || priorWork.Find(StorageLeaf(DisplacedLeaf, prior.Destination)) is not null)
                throw new IOException("Backup files conflict with the previous recorded absence.");
            return null;
        }

        var displacedLeaf = StorageLeaf(DisplacedLeaf, prior.Destination);
        // A recovery may have moved the original object back before the user asks for a fresh restore.
        // Its separately pinned and content-checked archive remains the source of the explicit restore.
        var requireDisplaced = !allowInterrupted || prior.Stage is OutputChangeStage.Published or OutputChangeStage.Verified;
        if (requireDisplaced || priorWork.Find(displacedLeaf) is not null)
        {
            using var displaced = priorWork.Open(displacedLeaf);
            if (displaced.State != expected)
                throw new IOException("The displaced original failed its identity or content check.");
        }
        var archived = priorWork.Open(StorageLeaf(BackupLeaf, prior.Destination));
        if (prior.OriginalBackup == new FileFingerprint(archived.State.Identity, archived.State.Length, archived.State.Sha256) &&
            archived.State.Length == expected.Length && archived.State.Sha256 == expected.Sha256)
            return archived;
        archived.Dispose();
        throw new IOException("The selected previous backup failed its identity or content check.");
    }

    internal StepOutputManifest Publish(StepOutputManifest manifest, Action beforePublish, Action? afterDisplacement = null,
        OutputFileState? expectedStage = null)
    {
        RequireScope(manifest);
        if (manifest.Stage != OutputChangeStage.BackedUp)
            throw new InvalidOperationException("Publication requires a fresh verified backup.");
        using var staged = manifest.RemovesDestination ? null : _work.Open(StorageLeaf(StagedLeaf));
        if (staged is { State.Length: <= 0 })
            throw new IOException("The staged STEP is empty.");
        if (expectedStage is not null && staged?.State != expectedStage)
            throw new IOException($"The independently verified file for '{manifest.Destination}' changed before publication.");
        manifest = manifest with { Staged = staged?.State, Stage = OutputChangeStage.Staged };
        Save(manifest); // The file's exact identity and bytes are durable before any rename.
        if (manifest.Original is not null)
        {
            using var original = _output.Open(_name);
            if (original.State != manifest.Original || original.LastWriteUtc != manifest.OriginalLastWriteUtc)
                throw new IOException("The existing STEP changed before publication.");
            beforePublish();
            original.MoveNoReplace(_work, StorageLeaf(DisplacedLeaf));
            manifest = manifest with { Stage = OutputChangeStage.Displaced };
            Save(manifest);
            if (staged is not null)
                afterDisplacement?.Invoke();
        }
        else
            beforePublish();
        staged?.MoveNoReplace(_output, _name);
        manifest = manifest with { Stage = OutputChangeStage.Published };
        Save(manifest);
        return manifest;
    }

    internal StepOutputManifest Verify(StepOutputManifest manifest, Action finalCheck)
    {
        using var evidence = PinPublication(manifest);
        finalCheck();
        RequireAbsentIfRemoved(manifest);
        var verified = manifest with { Stage = OutputChangeStage.Verified };
        Save(verified);
        return verified;
    }

    internal IDisposable PinPublication(StepOutputManifest manifest)
    {
        RequireScope(manifest);
        if (manifest.Stage != OutputChangeStage.Published)
            throw new InvalidOperationException("Verification requires a completed publication.");
        var evidence = new PublicationEvidence();
        try
        {
            if (!manifest.RemovesDestination)
            {
                evidence.Current = _output.OpenForBackup(_name);
                if (evidence.Current.State != manifest.Staged)
                    throw new IOException("The published STEP no longer matches the staged artifact.");
            }
            if (manifest.Original is { } original)
            {
                evidence.Displaced = _work.OpenForBackup(StorageLeaf(DisplacedLeaf));
                evidence.Backup = _work.OpenForBackup(StorageLeaf(BackupLeaf));
                var copy = evidence.Backup.State;
                if (evidence.Displaced.State != original || new FileFingerprint(copy.Identity, copy.Length, copy.Sha256) != manifest.OriginalBackup)
                    throw new IOException("The original STEP and its backup could not be verified.");
            }
            RequireAbsentIfRemoved(manifest);
            return evidence;
        }
        catch
        {
            evidence.Dispose();
            throw;
        }
    }

    private void RequireAbsentIfRemoved(StepOutputManifest manifest)
    {
        if (manifest.RemovesDestination && _output.Find(_name) is not null)
            throw new IOException("The restored absence was replaced by another file.");
    }

    private sealed class PublicationEvidence : IDisposable
    {
        internal OutputDirectory.OutputFile? Current { get; set; }
        internal OutputDirectory.OutputFile? Displaced { get; set; }
        internal OutputDirectory.OutputFile? Backup { get; set; }

        public void Dispose()
        {
            Current?.Dispose();
            Displaced?.Dispose();
            Backup?.Dispose();
        }
    }

    /// <summary>Replays an interrupted publication only where exact file identity still proves ownership.</summary>
    internal StepOutputManifest Recover(StepOutputManifest manifest, Action? beforeMove = null)
    {
        RequireScope(manifest);
        if (manifest.Stage == OutputChangeStage.Verified)
            throw new InvalidOperationException("A verified publication needs an explicit confirmed restore.");
        if (manifest.Stage == OutputChangeStage.Conflict)
            return manifest;
        // An earlier recovery restored it, but the path may have been written since: report that, and leave the file alone.
        if (manifest.Stage == OutputChangeStage.Restored)
            return HoldsOriginal() ? manifest : manifest with { Stage = OutputChangeStage.Conflict };
        Save(manifest with { Stage = OutputChangeStage.RestorePending });

        var occupant = _output.Find(_name);
        if (occupant == manifest.Original?.Identity)
        {
            if (manifest.Original is not null)
            {
                using var existing = _output.Open(_name);
                if (existing.State != manifest.Original)
                    return Finish(OutputChangeStage.Conflict);
            }
            return Finish(OutputChangeStage.Restored);
        }
        if (occupant is not null && occupant != manifest.Staged?.Identity)
            return Finish(OutputChangeStage.Conflict);

        if (manifest.Original is not null && _work.Find(StorageLeaf(DisplacedLeaf)) != manifest.Original.Identity)
            return Finish(OutputChangeStage.Conflict);
        using var original = manifest.Original is null ? null : _work.Open(StorageLeaf(DisplacedLeaf));
        if (original is not null && original.State != manifest.Original)
            return Finish(OutputChangeStage.Conflict);
        if (occupant is not null)
        {
            using var published = _output.Open(_name);
            if (published.State != manifest.Staged)
                return Finish(OutputChangeStage.Conflict);
            beforeMove?.Invoke();
            published.MoveNoReplace(_work, StorageLeaf(RecoveredLeaf));
        }
        if (original is not null)
        {
            beforeMove?.Invoke();
            try { original.MoveNoReplace(_output, _name); }
            catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode is 80 or 183)
            {
                if (_output.Find(_name) is { } claimed && claimed != original.State.Identity)
                    return Finish(OutputChangeStage.Conflict);
                throw;
            }
        }
        return Finish(_output.Find(_name) == manifest.Original?.Identity
            ? OutputChangeStage.Restored : OutputChangeStage.Conflict);

        bool HoldsOriginal()
        {
            using var current = _output.Find(_name) is null ? null : _output.OpenForBackup(_name);
            return current?.State == manifest.Original;
        }

        StepOutputManifest Finish(OutputChangeStage stage)
        {
            var outcome = manifest with { Stage = stage };
            Save(outcome);
            return outcome;
        }
    }

    internal StepOutputManifest Read()
    {
        using var pinned = _work.OpenForBackup(ManifestLeaf);
        var manifest = JsonSerializer.Deserialize<StepOutputManifest>(File.ReadAllBytes(_manifestPath), Json) ??
            throw new IOException("The STEP publication manifest is unavailable.");
        RequireScope(manifest);
        return manifest;
    }

    internal JsonObject Report(StepOutputManifest manifest)
    {
        var report = JsonSerializer.SerializeToNode(manifest with { OutputTreeBackup = null }, Json)!.AsObject();
        report.Remove("outputTreeBackup");
        report["backupDir"] = _work.Path;
        if (manifest.OutputTreeBackup is { } entries)
        {
            report["backupManifest"] = _manifestPath;
            report["siblingFilesBackedUp"] = entries.Count(entry => !entry.Original.IsDirectory);
            report["siblingDirectoriesRecorded"] = entries.Count(entry => entry.Original.IsDirectory);
        }
        return report;
    }

    private void RequireScope(StepOutputManifest manifest)
    {
        if (manifest.OutputDirectoryIdentity != _output.Identity || manifest.BackupDirectoryIdentity != _work.Identity ||
            !Enum.IsDefined(manifest.Stage) ||
            !string.Equals(manifest.Destination, Path.Combine(_output.Path, _name), StringComparison.OrdinalIgnoreCase))
            throw new IOException("The STEP manifest does not identify the pinned output and private backup directories.");
    }

    private void Save(StepOutputManifest manifest)
    {
        _work.RequireCurrent();
        AtomicFile.Write(_manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, Json), flushToDisk: true);
    }
}
