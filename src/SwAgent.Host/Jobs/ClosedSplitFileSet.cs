using System.Text.Json.Nodes;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Publishes the native copies through the existing independent file transactions.</summary>
internal static class ClosedSplitFileSet
{
    internal static JsonArray Publish(string changeId, string planHash, OutputDirectory group,
        OutputDirectory output, OutputDirectory staged, IReadOnlyList<ClosedPartConfigurationSplit.Staged> outputs,
        string source, FileFingerprint sourceState, FileFingerprint sourceBackup, DateTime sourceLastWriteUtc,
        Action<string> requireOwnership, Action<int>? afterPublished, CancellationToken cancel)
    {
        var prepared = new List<(ClosedFileSetRecovery.Entry Entry, OutputFileState State)>();
        foreach (var item in outputs)
        {
            cancel.ThrowIfCancellationRequested();
            requireOwnership(Path.Combine(output.Path, item.Leaf));
            using var transactionDir = group.CreateChild(ClosedFileSetRecovery.BackupLeaf(prepared.Count));
            using var native = staged.Open(item.Leaf);
            if (StepOutputInventory.Wire(native.State.Identity) != item.Disk.Identity ||
                native.State.Sha256 != item.Disk.Sha256)
                throw new IOException($"The verified configuration '{item.Configuration}' changed.");
            native.MoveNoReplace(transactionDir, StepOutputChange.StorageLeaf(StepOutputChange.StagedLeaf, item.Leaf));
            var transaction = new StepOutputChange(output, transactionDir, item.Leaf);
            transaction.BackUp(changeId, source, sourceState, sourceBackup, sourceLastWriteUtc, original: null);
            prepared.Add((new(new(output.Path, output.Identity, item.Leaf), transactionDir.Identity), native.State));
        }

        ClosedFileSetRecovery.Commit(group, changeId, planHash, prepared.Select(item => item.Entry).ToArray());
        var report = new JsonArray();
        for (var i = 0; i < prepared.Count; i++)
        {
            var (entry, exactState) = prepared[i];
            using var transactionDir = ClosedFileSetRecovery.PinItem(group, i, entry.BackupIdentity);
            var transaction = new StepOutputChange(output, transactionDir, entry.Target.Leaf);
            var published = transaction.Publish(transaction.Read(), () =>
            {
                cancel.ThrowIfCancellationRequested();
                requireOwnership(entry.Target.Path);
            }, expectedStage: exactState);
            // Keep the item recoverable until the enclosing durable change has succeeded.
            var measured = transaction.Report(published);
            measured["configuration"] = outputs[i].Configuration;
            measured["contentSha256"] = outputs[i].Content;
            report.Add(measured);
            afterPublished?.Invoke(i);
        }

        return report;
    }

    internal static JsonArray Restore(string changeId, string planHash, OutputDirectory group,
        OutputDirectory previous, string previousChange, string previousPlanHash, OutputDirectory output,
        IReadOnlyList<(ClosedFileSetRecovery.Target Target, OutputFileState? Current, OutputFileState? Next)> approved,
        Action<string> requireOwnership,
        CancellationToken cancel)
    {
        var previousEntries = ClosedFileSetRecovery.Read(previous, previousChange, previousPlanHash,
            approved.Select(item => item.Target).ToArray());
        var prepared = new List<(ClosedFileSetRecovery.Entry Entry, OutputFileState? Stage)>(approved.Count);
        for (var i = 0; i < approved.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var (target, current, next) = approved[i];
            requireOwnership(target.Path);
            using var priorDir = ClosedFileSetRecovery.PinItem(previous, i, previousEntries[i].BackupIdentity);
            using var transactionDir = group.CreateChild(ClosedFileSetRecovery.BackupLeaf(i));
            var prior = new StepOutputChange(output, priorDir, target.Leaf).Read();
            if (prior.ChangeId != previousChange || prior.Stage != OutputChangeStage.Published ||
                prior.Staged != current || prior.Original != next)
                throw new IOException($"The retained split certificate for '{target.Path}' does not match its approval.");
            var transaction = new StepOutputChange(output, transactionDir, target.Leaf);
            transaction.StageRestore(changeId, prior, priorDir, current);
            OutputFileState? stage = null;
            if (next is not null)
            {
                using var archived = transactionDir.OpenForBackup(StepOutputChange.StorageLeaf(StepOutputChange.StagedLeaf, target.Leaf));
                stage = archived.State;
                if (stage.Length != next.Length || stage.Sha256 != next.Sha256 || stage.Identity == next.Identity)
                    throw new IOException($"The independent restore backup for '{target.Path}' could not be verified.");
            }
            prepared.Add((new(target, transactionDir.Identity), stage));
        }
        ClosedFileSetRecovery.Commit(group, changeId, planHash, prepared.Select(item => item.Entry).ToArray());

        var report = new JsonArray();
        for (var i = 0; i < prepared.Count; i++)
        {
            var (entry, stage) = prepared[i];
            using var transactionDir = ClosedFileSetRecovery.PinItem(group, i, entry.BackupIdentity);
            var transaction = new StepOutputChange(output, transactionDir, entry.Target.Leaf);
            var withdrawn = transaction.Publish(transaction.Read(), () =>
            {
                cancel.ThrowIfCancellationRequested();
                requireOwnership(entry.Target.Path);
            }, expectedStage: stage);
            report.Add(transaction.Report(withdrawn));
        }
        return report;
    }

    internal static void Verify(string changeId, string planHash, OutputDirectory group, OutputDirectory output,
        IReadOnlyList<ClosedFileSetRecovery.Target> targets, Action<string> requireOwnership)
    {
        var entries = ClosedFileSetRecovery.Read(group, changeId, planHash, targets);
        var pins = new List<IDisposable>();
        var states = new List<(ClosedFileSetRecovery.Target Target, OutputFileState? State)>();
        try
        {
            for (var i = 0; i < entries.Count; i++)
            {
                var target = entries[i].Target;
                var work = ClosedFileSetRecovery.PinItem(group, i, entries[i].BackupIdentity);
                pins.Add(work);
                var transaction = new StepOutputChange(output, work, target.Leaf);
                var manifest = transaction.Read();
                if (manifest.ChangeId != changeId)
                    throw new IOException("A configuration belongs to a different publication.");
                pins.Add(transaction.PinPublication(manifest));
                states.Add((target, manifest.Staged));
                requireOwnership(target.Path);
            }
            ClosedFileSetRecovery.VerifyPublishedSet(states);
        }
        finally
        {
            for (var i = pins.Count - 1; i >= 0; i--)
                pins[i].Dispose();
        }
    }
}
