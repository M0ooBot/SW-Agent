using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Stores the approved order and pinned directories for a group of independent file transactions.</summary>
internal static class ClosedFileSetRecovery
{
    internal const string ManifestLeaf = "files.json";
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    internal sealed record Target(string Parent, FileObjectIdentity Identity, string Leaf)
    {
        internal string Path => System.IO.Path.Combine(Parent, Leaf);
    }

    internal sealed record Entry(Target Target, FileObjectIdentity BackupIdentity);

    private sealed record Manifest(string ChangeId, string PlanHash, FileObjectIdentity BackupDirectory, Entry[] Items);

    internal static string BackupLeaf(int index) => index.ToString("D8", CultureInfo.InvariantCulture);

    /// <summary>Commits the complete set after all child backups are independently readable and before the first publication.</summary>
    internal static void Commit(OutputDirectory group, string changeId, string planHash, IReadOnlyList<Entry> entries)
    {
        RequireTargets(entries.Select(entry => entry.Target).ToArray());
        if (!string.Equals(Path.GetFileName(group.Path), changeId, StringComparison.Ordinal) ||
            planHash.Length != 64 || !planHash.All(char.IsAsciiHexDigit) ||
            entries.Select(entry => entry.BackupIdentity).Distinct().Count() != entries.Count ||
            group.Find(ManifestLeaf) is not null)
            throw new IOException("The closed file set has an invalid or previously committed recovery scope.");

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            using var output = OutputDirectory.Pin(entry.Target.Parent, entry.Target.Identity);
            using var work = PinItem(group, i, entry.BackupIdentity);
            var manifest = new StepOutputChange(output, work, entry.Target.Leaf).Read();
            if (manifest.ChangeId != changeId || manifest.Stage != OutputChangeStage.BackedUp)
                throw new IOException($"The complete backup of '{entry.Target.Path}' is not ready.");
        }
        var scope = new Manifest(changeId, planHash, group.Identity, [.. entries]);
        group.RequireCurrent();
        AtomicFile.Write(Path.Combine(group.Path, ManifestLeaf), JsonSerializer.SerializeToUtf8Bytes(scope, Json), flushToDisk: true);
    }

    /// <summary>Resumes independent item manifests without undoing a later edit on any path.</summary>
    internal static JsonObject Recover(OutputDirectory group, string changeId, string planHash, IReadOnlyList<Target> expected,
        Action<Target> requireOwnership, CancellationToken cancel)
        => Recover(group, changeId, planHash, expected, requireOwnership, static (_, _) => { }, cancel);

    internal static JsonObject Recover(OutputDirectory group, string changeId, string planHash, IReadOnlyList<Target> expected,
        Action<Target> requireOwnership, Action<int, StepOutputManifest> requireProfile, CancellationToken cancel)
    {
        var scope = Read(group, changeId, planHash, expected);
        var items = new JsonArray();
        var restored = new List<(Target Target, OutputFileState? State)>();
        var reports = new Dictionary<Target, JsonObject>();
        for (var i = 0; i < scope.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var entry = scope[i];
            JsonObject result;
            try
            {
                result = RecoverItem(group, changeId, i, entry, requireOwnership, requireProfile, out var original);
                if (result["stage"]!.GetValue<string>() == "restored")
                    restored.Add((entry.Target, original));
            }
            catch (Exception error) when (CanReport(error))
            {
                result = new JsonObject
                {
                    ["destination"] = entry.Target.Path,
                    ["backupDir"] = Path.Combine(group.Path, BackupLeaf(i)),
                };
                AddFailure(result, error);
            }
            reports.Add(entry.Target, result);
            items.Add(result);
        }
        cancel.ThrowIfCancellationRequested();
        VerifyPublishedSet(restored, (target, error) => AddFailure(reports[target], error));
        var stages = reports.Values.Select(report => report["stage"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        return new JsonObject
        {
            ["changeId"] = changeId,
            ["planHash"] = planHash,
            ["backupDir"] = group.Path,
            ["stage"] = stages.Contains("retryable") ? "retryable" : stages.Contains("conflict") ? "conflict" : "restored",
            ["items"] = items,
        };

        static void AddFailure(JsonObject report, Exception error)
        {
            if (report["priorStage"] is null && report["stage"] is { } previous)
                report["priorStage"] = previous.GetValue<string>();
            var retryable = error is WritePreflight.BusyException ||
                (error is Win32Exception windows ? windows.NativeErrorCode : error.HResult & 0xffff) is 32 or 33;
            report["stage"] = retryable ? "retryable" : "conflict";
            report["detail"] = error.Message;
        }
    }

    internal static IReadOnlyList<Entry> Read(OutputDirectory group, string changeId, string planHash, IReadOnlyList<Target> expected)
    {
        RequireTargets(expected);
        using var retained = group.OpenForBackup(ManifestLeaf);
        var scope = JsonSerializer.Deserialize<Manifest>(File.ReadAllBytes(Path.Combine(group.Path, ManifestLeaf)), Json);
        if (scope is null || scope.ChangeId != changeId || scope.PlanHash != planHash ||
            scope.BackupDirectory != group.Identity || scope.Items is null || scope.Items.Any(entry => entry is null) ||
            !scope.Items.Select(entry => entry.Target).SequenceEqual(expected) ||
            scope.Items.Select(entry => entry.BackupIdentity).Distinct().Count() != scope.Items.Length)
            throw new IOException("The retained file set does not match the approved recovery scope.");
        return scope.Items;
    }

    internal static Target FromWire(WriteNativeFile file) => new(file.OutputFolder, ClosedStepAct.Identity(file.OutputIdentity), file.FileName);

    internal static OutputDirectory OpenGroup(DataRoot data, string changeId)
    {
        var directory = Path.Combine(data.BackupsDir, changeId);
        return OutputDirectory.Pin(directory, FileObjectIdentity.ReadDirectory(directory));
    }

    internal static void VerifyPublishedSet(IReadOnlyList<(Target Target, OutputFileState? State)> items,
        Action<Target, Exception>? onFailure = null)
    {
        var missingParents = items.Where(item => item.State is null).Select(item => item.Target.Parent)
            .Distinct(PathIdentity.Comparer).ToArray();
        FileWriteObservation? observations = null;
        var directories = new List<OutputDirectory>();
        var files = new List<OutputDirectory.OutputFile>();
        try
        {
            CheckAbsenceCoverage(() =>
            {
                if (missingParents.Length > 0)
                {
                    var coverage = FileWriteObservation.ArmDirectories(missingParents);
                    try
                    {
                        coverage.CaptureBaseline(CancellationToken.None);
                        observations = coverage;
                    }
                    catch
                    {
                        coverage.Dispose();
                        throw;
                    }
                }
            });
            foreach (var (target, state) in items)
            {
                try
                {
                    var directory = OutputDirectory.Pin(target.Parent, target.Identity);
                    directories.Add(directory);
                    if (state is null)
                    {
                        if (directory.Find(target.Leaf) is not null)
                            throw new IOException($"Protected absence of '{target.Path}' did not survive final verification.");
                        continue;
                    }
                    var file = directory.OpenForBackup(target.Leaf);
                    files.Add(file);
                    if (file.State != state)
                        throw new IOException($"The final file '{target.Path}' no longer matches its recorded bytes.");
                }
                catch (Exception error) when (onFailure is not null && CanReport(error))
                {
                    onFailure(target, error);
                }
            }
            CheckAbsenceCoverage(() =>
            {
                if (observations?.Verify(CancellationToken.None) is { Count: > 0 })
                    throw new IOException("A watched directory changed while checking the native restore's required absences.");
            });
        }
        finally
        {
            observations?.Dispose();
            foreach (var file in files)
                file.Dispose();
            foreach (var directory in directories)
                directory.Dispose();
        }

        void CheckAbsenceCoverage(Action check)
        {
            try { check(); }
            catch (Exception error) when (onFailure is not null && CanReport(error))
            {
                foreach (var (target, _) in items.Where(item => item.State is null))
                    onFailure(target, error);
            }
        }
    }

    private static JsonObject RecoverItem(OutputDirectory group, string changeId, int index, Entry entry, Action<Target> requireOwnership,
        Action<int, StepOutputManifest> requireProfile, out OutputFileState? original)
    {
        var target = entry.Target;
        using var output = OutputDirectory.Pin(target.Parent, target.Identity);
        using var work = PinItem(group, index, entry.BackupIdentity);
        var transaction = new StepOutputChange(output, work, target.Leaf);
        var prior = transaction.Read();
        requireProfile(index, prior);
        original = prior.Original;
        if (prior.ChangeId != changeId || prior.Stage == OutputChangeStage.Verified)
            throw new IOException("The item does not belong to the interrupted acting file set.");
        if (prior.Stage == OutputChangeStage.Restored)
        {
            var restored = transaction.Report(prior);
            var exists = output.Find(target.Leaf) is not null;
            using var current = exists ? output.OpenForBackup(target.Leaf) : null;
            if (current?.State != prior.Original)
            {
                restored["priorStage"] = restored["stage"]!.GetValue<string>();
                restored["stage"] = "conflict";
                restored["detail"] = "A later writer changed the previously restored path.";
                restored["current"] = JsonSerializer.SerializeToNode(current?.State, Json);
            }
            return restored;
        }
        if (prior.Stage != OutputChangeStage.Conflict)
            requireOwnership(target);
        var recovered = transaction.Recover(prior, () => requireOwnership(target));
        var report = transaction.Report(recovered);
        if (recovered.Stage == OutputChangeStage.Conflict)
        {
            report["detail"] = "The current path or original backup did not match the recorded file states.";
            using var current = output.Find(target.Leaf) is null ? null : output.OpenForBackup(target.Leaf);
            report["current"] = JsonSerializer.SerializeToNode(current?.State, Json);
        }
        return report;
    }

    private static bool CanReport(Exception error) => error is IOException or UnauthorizedAccessException or Win32Exception or JsonException;

    internal static OutputDirectory PinItem(OutputDirectory group, int index, FileObjectIdentity identity)
    {
        group.RequireCurrent();
        return OutputDirectory.Pin(Path.Combine(group.Path, BackupLeaf(index)), identity);
    }

    private static void RequireTargets(IReadOnlyList<Target> targets)
    {
        if (targets.Count < 2 || targets.Any(target => !ClosedStepPlan.IsPartLeaf(target.Leaf) && !ClosedStepPlan.IsStepLeaf(target.Leaf)) ||
            targets.Select(target => target.Path).Distinct(PathIdentity.Comparer).Count() != targets.Count)
            throw new IOException("The closed file set must contain multiple distinct supported file paths.");
    }
}
