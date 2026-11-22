using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Backs up the exact current path set before reversing a previously verified split operation.</summary>
internal static class ClosedSplitRestore
{
    internal static JsonObject Inspect(ConfigurationSplitRestoreScope scope, AttachedInstance instance, DataRoot data, CancellationToken cancel)
    {
        using var parent = OutputDirectory.Pin(Path.GetDirectoryName(scope.OutputFolder)!, ClosedStepAct.Identity(scope.OutputParent));
        using var output = OutputDirectory.Pin(scope.OutputFolder, ClosedStepAct.Identity(scope.OutputIdentity));
        using var previous = ClosedFileSetRecovery.OpenGroup(data, scope.PriorChangeId);
        RequirePrior(scope, output, previous, instance, cancel);
        return new JsonObject
        {
            ["summary"] = "Inspected all closed configuration outputs and their inverse states.",
            ["planHash"] = scope.ComputeHash(),
        };
    }

    internal static JsonObject Run(ConfigurationSplitRestoreRequest request, AttachedInstance instance, DataRoot data,
        Action<ChangeBoundary> acknowledge, CancellationToken cancel)
    {
        var scope = request.Plan;
        using var parent = OutputDirectory.Pin(Path.GetDirectoryName(scope.OutputFolder)!, ClosedStepAct.Identity(scope.OutputParent));
        using var output = OutputDirectory.Pin(scope.OutputFolder, ClosedStepAct.Identity(scope.OutputIdentity));
        using var previous = ClosedFileSetRecovery.OpenGroup(data, scope.PriorChangeId);
        var items = RequirePrior(scope, output, previous, instance, cancel);
        using var group = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
        ClosedSplitAct.RecordDirectory(group, request.ChangeId, request.PlanHash, scope.OutputIdentity);
        acknowledge(ChangeBoundary.Acting);
        var reports = ClosedSplitFileSet.Restore(request.ChangeId, request.PlanHash, group, previous,
            scope.PriorChangeId, scope.PriorPlanHash, output, items,
            path => WritePreflight.RequireSplitOutputClosed(path, instance, cancel), cancel);
        acknowledge(ChangeBoundary.Verifying);
        if (InstanceOf(instance) != scope.Instance)
            throw new IOException("The approved SolidWorks generation changed.");
        ClosedSplitFileSet.Verify(request.ChangeId, request.PlanHash, group, output, items.Select(item => item.Target).ToArray(),
            path => WritePreflight.RequireSplitOutputClosed(path, instance, cancel));
        return new JsonObject
        {
            ["summary"] = scope.Items[0].Current is null ? "Restored the archived configuration files." : "Withdrew the configuration files into verified backup.",
            ["stage"] = "verified",
            ["changeId"] = request.ChangeId,
            ["planHash"] = request.PlanHash,
            ["backupDir"] = group.Path,
            ["outputFolder"] = output.Path,
            ["outputIdentity"] = JsonSerializer.SerializeToNode(scope.OutputIdentity, JsonSerializerOptions.Web),
            ["items"] = reports,
        };
    }

    internal static JsonObject Recover(ConfigurationSplitRecovery request, AttachedInstance instance, DataRoot data,
        CancellationToken cancel)
    {
        if (request.Instance != InstanceOf(instance))
            throw new IOException("The selected SolidWorks generation changed before checking recovery ownership.");
        using var group = ClosedFileSetRecovery.OpenGroup(data, request.ChangeId);
        if (group.Find(ClosedFileSetRecovery.ManifestLeaf) is null)
            return new JsonObject
            {
                ["stage"] = "no_recorded_publication",
                ["changeId"] = request.ChangeId,
                ["planHash"] = request.PlanHash,
                ["backupDir"] = group.Path,
                ["items"] = new JsonArray([.. request.Leaves.Select(leaf => new JsonObject
                {
                    ["destination"] = Path.Combine(request.OutputFolder, leaf),
                    ["stage"] = "unobserved",
                })]),
            };
        var evidence = ClosedSplitAct.ReadDirectory(group, request.ChangeId, request.PlanHash);
        if (request.KnownOutput is { } expected && evidence.Output != expected)
            throw new IOException("The retained split cannot re-establish its exact output directory.");
        using var parent = OutputDirectory.Pin(Path.GetDirectoryName(request.OutputFolder)!, ClosedStepAct.Identity(request.OutputParent));
        using var output = OutputDirectory.Pin(request.OutputFolder, ClosedStepAct.Identity(evidence.Output));
        var targets = request.Leaves.Select(leaf => new ClosedFileSetRecovery.Target(output.Path, output.Identity, leaf)).ToArray();
        return ClosedFileSetRecovery.Recover(group, request.ChangeId, request.PlanHash, targets,
            target => WritePreflight.RequireSplitOutputClosed(target.Path, instance, cancel), (index, manifest) =>
            {
                var approved = request.OriginalRestore?[index];
                if (Wire(manifest.Original) != approved?.Current || manifest.RemovesDestination != (approved?.Current is not null) ||
                    approved is not null && manifest.Staged is { } staged &&
                    (staged.Sha256 != approved.Archive?.Sha256 || staged.Length != approved.Archive?.Length))
                    throw new IOException("The recovery journal differs from the originally approved file states.");
            }, cancel);
    }

    internal static JsonObject InspectCompleted(ConfigurationSplitRecovery request, AttachedInstance instance, DataRoot data,
        CancellationToken cancel)
    {
        using var group = ClosedFileSetRecovery.OpenGroup(data, request.ChangeId);
        var evidence = ClosedSplitAct.ReadDirectory(group, request.ChangeId, request.PlanHash);
        if (request.Instance != InstanceOf(instance) || request.KnownOutput is { } expected && evidence.Output != expected)
            throw new IOException("The exact previously approved configuration output could not be re-established.");
        using var parent = OutputDirectory.Pin(Path.GetDirectoryName(request.OutputFolder)!, ClosedStepAct.Identity(request.OutputParent));
        using var output = OutputDirectory.Pin(request.OutputFolder, ClosedStepAct.Identity(evidence.Output));
        var targets = request.Leaves.Select(leaf => new ClosedFileSetRecovery.Target(output.Path, output.Identity, leaf)).ToArray();
        var entries = ClosedFileSetRecovery.Read(group, request.ChangeId, request.PlanHash, targets);
        var items = new List<ConfigurationSplitRestoreItem>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            using var work = ClosedFileSetRecovery.PinItem(group, i, entries[i].BackupIdentity);
            var transaction = new StepOutputChange(output, work, targets[i].Leaf);
            var manifest = transaction.Read();
            if (manifest.ChangeId != request.ChangeId || manifest.Stage != OutputChangeStage.Published)
                throw new IOException($"'{targets[i].Path}' has no complete prior publication.");
            var approved = request.OriginalRestore?[i];
            if (Wire(manifest.Original) != approved?.Current ||
                (approved is null ? manifest.Staged is null :
                    manifest.Staged?.Sha256 != approved.Archive?.Sha256 || manifest.Staged?.Length != approved.Archive?.Length))
                throw new IOException($"'{targets[i].Path}' does not match the originally approved file states.");
            items.Add(new(targets[i].Leaf, Wire(manifest.Staged), Wire(manifest.Original)));
        }
        var scope = new ConfigurationSplitRestoreScope(request.Instance, request.ChangeId, request.PlanHash, output.Path,
            evidence.Output, request.OutputParent, items);
        _ = ConfigurationSplitRestoreScope.Parse(scope.ToPayload());
        RequirePrior(scope, output, group, instance, cancel);
        return new JsonObject
        {
            ["summary"] = "Re-established each exact published path and backup from its durable journal.",
            ["planHash"] = scope.ComputeHash(),
            ["restoreScope"] = JsonSerializer.SerializeToNode(scope.ToPayload()),
        };
    }

    private static (ClosedFileSetRecovery.Target Target, OutputFileState? Current, OutputFileState? Next)[] RequirePrior(
        ConfigurationSplitRestoreScope scope, OutputDirectory output, OutputDirectory previous, AttachedInstance instance,
        CancellationToken cancel)
    {
        if (InstanceOf(instance) != scope.Instance ||
            ClosedSplitAct.ReadDirectory(previous, scope.PriorChangeId, scope.PriorPlanHash).Output != scope.OutputIdentity)
            throw new IOException("The prior split does not bind the exact selected output directory and session.");
        var approved = scope.Items.Select(item => (Target: new ClosedFileSetRecovery.Target(output.Path, output.Identity, item.Leaf),
            Current: ClosedStepAct.ExistingState(item.Current), Next: ClosedStepAct.ExistingState(item.Archive))).ToArray();
        var entries = ClosedFileSetRecovery.Read(previous, scope.PriorChangeId, scope.PriorPlanHash, approved.Select(item => item.Target).ToArray());
        foreach (var (item, index) in approved.Select((item, index) => (item, index)))
        {
            cancel.ThrowIfCancellationRequested();
            WritePreflight.RequireSplitOutputClosed(item.Target.Path, instance, cancel);
            using var current = output.Find(item.Target.Leaf) is null ? null : output.OpenForBackup(item.Target.Leaf);
            using var retained = ClosedFileSetRecovery.PinItem(previous, index, entries[index].BackupIdentity);
            var prior = new StepOutputChange(output, retained, item.Target.Leaf).Read();
            if (prior.ChangeId != scope.PriorChangeId || prior.Stage != OutputChangeStage.Published ||
                prior.Staged != item.Current || prior.Original != item.Next || current?.State != item.Current)
                throw new IOException($"'{item.Target.Path}' or its prior evidence changed.");
            using var archive = StepOutputChange.OpenArchive(prior, retained);
            if (archive?.State.Sha256 != item.Next?.Sha256 || archive?.State.Length != item.Next?.Length)
                throw new IOException($"The inverse bytes for '{item.Target.Path}' could not be verified.");
        }
        ClosedFileSetRecovery.VerifyPublishedSet(approved.Select(item => (item.Target, item.Current)).ToArray());
        return approved;
    }

    private static InstanceRef InstanceOf(AttachedInstance instance) => new(instance.Pid, instance.Started);

    private static WriteFileState? Wire(OutputFileState? value) => value is null ? null :
        new(StepOutputInventory.Wire(value.Identity), value.Length, value.Sha256);
}
