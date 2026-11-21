using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Executes the approved recipe against a private snapshot, then publishes only its exact verified outputs.</summary>
internal static class ClosedSplitAct
{
    internal const string DirectoryManifest = "split-output-directory.json";

    internal static JsonObject Run(ConfigurationSplitWriteRequest request, AttachedInstance instance, DataRoot data,
        CallerContext caller, HiddenDoc<ModelDoc2> hidden, HiddenDoc<ModelDoc2> writableHidden,
        Action<ChangeBoundary> acknowledge, Action<IKitRuntime, ScriptParams> execute, CancellationToken cancel)
    {
        var plan = request.Plan;
        var scope = plan.Scope;
        var observed = ClosedPartConfigurationSplit.Observe(scope, instance, data.Root, cancel);
        if (plan.Instance != new InstanceRef(instance.Pid, instance.Started) || observed.Master != plan.Master ||
            observed.OutputParent != plan.OutputParent || !observed.Outputs.SequenceEqual(plan.Outputs))
            throw new IOException("The master, configuration list or output scope changed after approval.");

        using var group = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
        using var parent = OutputDirectory.Pin(scope.OutputFolder, ClosedStepAct.Identity(plan.OutputParent));
        if (group.Identity.Volume != parent.Identity.Volume ||
            plan.Master.Length > new DriveInfo(Path.GetPathRoot(group.Path)!).AvailableFreeSpace / (plan.Outputs.Count + 2L))
            throw new IOException("The split requires local, same-volume backup space for every configuration.");
        using var snapshot = ClosedPartSnapshot.Capture(scope.Master, ClosedStepAct.Identity(plan.Master.Identity), group.Path, cancel);
        if (snapshot.Baseline.Length != plan.Master.Length || snapshot.Baseline.Sha256 != plan.Master.Sha256)
            throw new IOException("The private baseline differs from the approved master.");
        using var stage = group.CreateChild("stage");
        var runtime = new Runtime((ISldWorks)instance.App, caller, plan, snapshot.Snapshot, stage, hidden, writableHidden,
            CheckMaster, cancel);
        acknowledge(ChangeBoundary.Acting);
        execute(runtime, new ScriptParams(new Dictionary<string, object?>
        {
            ["masters"] = new[] { scope.Master },
            ["outputFolder"] = scope.OutputFolder,
            ["nameFormat"] = scope.NameFormat,
        }));
        if (runtime.Outputs is not { } outputs)
            throw new IOException("The approved package did not produce its exact configuration set.");
        CheckMaster();
        using var output = parent.CreateChild(Path.GetFileNameWithoutExtension(scope.Master));
        var identity = StepOutputInventory.Wire(output.Identity);
        RecordDirectory(group, request.ChangeId, request.PlanHash, identity);
        Action<int>? afterPublished = null;
#if HOLD_OFF_PROBE && CLOSED_RECIPE_PORT_CANDIDATE
        afterPublished = index => ClosedRecipePortProbe.SplitPublished((ISldWorks)instance.App, request, output, index);
#endif
        var published = ClosedSplitFileSet.Publish(request.ChangeId, request.PlanHash, group, output, stage, outputs,
            scope.Master, snapshot.Baseline, snapshot.BackupState, snapshot.ModifiedUtc, CheckOutput, afterPublished, cancel);
        acknowledge(ChangeBoundary.Verifying);
        ClosedSplitFileSet.Verify(request.ChangeId, request.PlanHash, group, output,
            outputs.Select(item => new ClosedFileSetRecovery.Target(output.Path, output.Identity, item.Leaf)).ToArray(), CheckOutput);
        return new JsonObject
        {
            ["summary"] = "Verified each independent configuration file.",
            ["stage"] = "verified",
            ["changeId"] = request.ChangeId,
            ["planHash"] = request.PlanHash,
            ["backupDir"] = group.Path,
            ["outputFolder"] = output.Path,
            ["outputIdentity"] = JsonSerializer.SerializeToNode(identity, JsonSerializerOptions.Web),
            ["packageVersion"] = plan.Package.PackageVersion,
            ["packageManifestSha256"] = plan.Package.ManifestSha256,
            ["scriptSha256"] = plan.Package.ScriptSha256,
            ["items"] = published,
        };

        void CheckMaster()
        {
            cancel.ThrowIfCancellationRequested();
            parent.RequireCurrent();
            ClosedStepAct.RecheckOwnership(plan.Instance, [scope.Master], scope.OutputFolder, instance, data,
                verifyClosedDependencies: true, cancel);
            if (!snapshot.VerifySource(cancel).IsUnchanged(snapshot.Baseline))
                throw new IOException("The original master changed during the split.");
            snapshot.VerifyCopies();
        }

        void CheckOutput(string path)
        {
            CheckMaster();
            WritePreflight.RequireSplitOutputClosed(path, instance, cancel);
        }
    }

    internal sealed record DirectoryEvidence(string ChangeId, string PlanHash, FileObjectIdentity Group, WriteFileIdentity Output);

    internal static void RecordDirectory(OutputDirectory group, string changeId, string planHash, WriteFileIdentity identity)
    {
        group.RequireCurrent();
        AtomicFile.Write(Path.Combine(group.Path, DirectoryManifest),
            JsonSerializer.SerializeToUtf8Bytes(new DirectoryEvidence(changeId, planHash, group.Identity, identity),
                JsonSerializerOptions.Web), flushToDisk: true);
    }

    internal static DirectoryEvidence ReadDirectory(OutputDirectory group, string changeId, string planHash)
    {
        using var pin = group.OpenForBackup(DirectoryManifest);
        var evidence = JsonSerializer.Deserialize<DirectoryEvidence>(File.ReadAllBytes(Path.Combine(group.Path, DirectoryManifest)),
            JsonSerializerOptions.Web);
        if (evidence is null || evidence.ChangeId != changeId || evidence.PlanHash != planHash ||
            evidence.Group != group.Identity || evidence.Output is null)
            throw new IOException("The retained split directory does not match the original backup scope.");
        return evidence;
    }

    private sealed class Runtime(ISldWorks app, CallerContext caller, ConfigurationSplitPlan plan, string snapshot,
        OutputDirectory stage, HiddenDoc<ModelDoc2> hidden, HiddenDoc<ModelDoc2> writableHidden,
        Action requireMaster, CancellationToken cancel) : IClosedPartSplitRuntime
    {
        public ISldWorks App => app;
        public CallerContext Caller => caller;
        public CancellationToken Cancel => cancel;
        internal IReadOnlyList<ClosedPartConfigurationSplit.Staged>? Outputs { get; private set; }

        public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read) =>
            throw new InvalidOperationException("The package is authorized only for the exact configuration split.");

        public void SplitClosedPartConfigurations(SwPath master, SwPath folder, string format)
        {
            if (Outputs is not null || master.WindowsPath != plan.Scope.Master ||
                folder.WindowsPath != plan.Scope.OutputFolder || format != plan.Scope.NameFormat)
                throw new IOException("The package requested a different configuration split.");
            Outputs = ClosedPartConfigurationSplit.Stage(snapshot, stage, plan.Outputs, hidden, writableHidden, requireMaster, cancel);
        }
    }
}
