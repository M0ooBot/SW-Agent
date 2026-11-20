#if HOLD_OFF_PROBE
using System.Text.Json;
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
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Exercises the batch actors against two private, independently identified copies.</summary>
internal static class ClosedPartGateBatchProbe
{
    internal const string Code = ClosedPartEdit.BatchCode;
    private const string DimensionName = "D1@Boss-Extrude1";
    private const string RecoveryPrefix = "native-batch-recovery-";
    private static readonly string[] FileNames = ["first.SLDPRT", "second.SLDPRT"];
    private sealed class ProbeInterruption : Exception;

    internal static JsonObject Run(AttachedInstance instance, SldWorksHiddenDocHost host, HiddenDoc<ModelDoc2> hidden,
        WorkerJournal journal, CallerContext caller, Action<IKitRuntime, ScriptParams> execute,
        Action<JobFinding> findings, CancellationToken cancel, DataRoot? recoveryHome = null)
    {
        var app = (ISldWorks)instance.App;
        var fixture = UndoProbeJob.PreparedPath(app, "dimension.SLDPRT");
        var source = FileFingerprint.Read(fixture);
        if (host.OpenDocuments().Count != 0 || host.Dependencies(fixture).Count != 0)
            throw new IOException("The private native batch requires an empty session and an independent fixture.");
        var ticket = Guid.NewGuid().ToString("N");
        var root = recoveryHome is null
            ? Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(fixture)!, "native-batch-" + ticket))
            : Directory.CreateDirectory(Path.Combine(recoveryHome.Root, RecoveryPrefix + ticket));
        var parent = root.CreateSubdirectory("parts").FullName;
        var data = new DataRoot(root.CreateSubdirectory("data").FullName);
        var targets = FileNames.Select(leaf => Path.Combine(parent, leaf)).ToArray();
        foreach (var target in targets)
            ClosedPartSnapshot.Copy(fixture, target);
        var before = targets.Select(Sample).ToArray();
        if (before.Any(item => item.File.Sha256 != source.Sha256 || item.File.Identity == source.Identity) ||
            before[0].File.Identity == before[1].File.Identity)
            throw new IOException("The private native batch did not establish independent input files.");
        var generation = new InstanceRef(instance.Pid, instance.Started);
        var edit = new ClosedPartEdit(DimensionName, 0.025);
        var scope = new WritePreflightRequest(generation, targets, parent, Path.GetFileName(targets[0]), edit, NativeBatch: true);
        var observed = (JsonArray)WritePreflight.Inspect(scope, instance, data.Root, cancel)["nativeBatchInputs"]!;
        var inputs = observed.Select(node => ClosedStepInputs.Read(node!)!).ToArray();
        var first = inputs[0];
        var plan = new ClosedStepPlan(generation, Code, first.Source, first.SourceState, first.OutputFolder, first.OutputIdentity,
            first.FileName, first.ExistingOutput, "Default", NativeEdit: edit, NativeBatch: inputs);
        var write = new WriteActRequest(NextId(), "test-private-batch", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        var stages = new List<ChangeBoundary>();
        JsonObject? receipt = null;
        try
        {
            receipt = ClosedPartEditAct.Run(WriteActRequest.Parse(write.ToPayload()), instance, data, caller, hidden, journal,
                boundary =>
                {
                    if (recoveryHome is not null && boundary == ChangeBoundary.Verifying)
                        throw new ProbeInterruption();
                    stages.Add(boundary);
                }, execute, findings, cancel);
        }
        catch (ProbeInterruption) when (recoveryHome is not null) { }
        if (recoveryHome is null)
            RequireBoundaries();
        var changed = targets.Select(Sample).ToArray();
        for (var i = 0; i < changed.Length; i++)
        {
            if (changed[i].File.Sha256 == before[i].File.Sha256 || changed[i].File.Identity == before[i].File.Identity ||
                Math.Abs(changed[i].Depth - 0.025) > 1e-10 || Math.Abs(changed[i].Volume - before[i].Volume) < 1e-10)
                throw new IOException("A private batch target did not persist the intended dimension and geometry.");
        }
        var files = inputs.Select(input => new WriteNativeFile(input.OutputFolder, input.OutputIdentity, input.FileName)).ToArray();
        if (recoveryHome is not null)
        {
            if (receipt is not null || !stages.SequenceEqual([ChangeBoundary.Acting]) || host.OpenDocuments().Count != 0 ||
                FileFingerprint.Read(fixture) != source)
                throw new IOException("The disposable batch did not stop after independent publication and before verification.");
            var request = new WriteRecoveryRequest(write.ChangeId, generation, parent, first.OutputIdentity, first.FileName,
                NativePart: true, NativeBatch: new(write.PlanHash, files));
            AtomicFile.Write(Path.Combine(root.FullName, "ticket.json"), JsonSerializer.SerializeToUtf8Bytes(
                new RecoveryTicket(request.ToPayload(), before, changed)), flushToDisk: true);
            return new JsonObject
            {
                ["summary"] = "Prepared two private publications for a recovery interruption.",
                ["ticket"] = ticket,
                ["root"] = root.FullName,
                ["changeId"] = write.ChangeId,
                ["targets"] = JsonSerializer.SerializeToNode(targets),
            };
        }
        var undo = Restore(write.ChangeId, write.PlanHash);
        var originals = targets.Select(Sample).ToArray();
        Compare(originals, before, "undo");
        var redo = Restore(undo["changeId"]!.GetValue<string>(), undo["planHash"]!.GetValue<string>());
        var edited = targets.Select(Sample).ToArray();
        Compare(edited, changed, "undo of undo");
        if (FileFingerprint.Read(fixture) != source || host.OpenDocuments().Count != 0)
            throw new IOException("The private batch did not preserve its fixture and empty session.");
        return new JsonObject
        {
            ["summary"] = "Verified native batch write, backup undo, and undo of undo on two private files.",
            ["targets"] = JsonSerializer.SerializeToNode(targets),
            ["before"] = JsonSerializer.SerializeToNode(before),
            ["changed"] = JsonSerializer.SerializeToNode(changed),
            ["restored"] = JsonSerializer.SerializeToNode(originals),
            ["restoredEdited"] = JsonSerializer.SerializeToNode(edited),
            ["write"] = receipt,
            ["undo"] = undo,
            ["undoOfUndo"] = redo,
        };

        JsonObject Restore(string previous, string digest)
        {
            var locator = new WriteRecoveryRequest(previous, generation, parent, first.OutputIdentity, first.FileName, NativePart: true,
                NativeBatch: new(digest, files));
            locator = WriteRecoveryRequest.Parse(locator.ToPayload());
            var undoPlan = StepRestoreInputs.Read(ClosedFileSetRestore.Inspect(locator, instance, data, cancel)["stepRestoreInputs"]!).Plan;
            var request = new WriteRestoreRequest(NextId(), "test-private-batch", Guid.NewGuid().ToString("N"), undoPlan.ComputeHash(), undoPlan);
            stages.Clear();
            var report = ClosedFileSetRestore.Run(WriteRestoreRequest.Parse(request.ToPayload()), instance, data, stages.Add, cancel);
            RequireBoundaries();
            return report;
        }

        void RequireBoundaries()
        {
            if (!stages.SequenceEqual([ChangeBoundary.Acting, ChangeBoundary.Verifying]))
                throw new IOException("The native batch did not cross its two group boundaries exactly once.");
        }

        PartState Sample(string target)
        {
            var state = FileFingerprint.Read(target);
            var measured = hidden.With(target, model =>
            {
                ClosedPartStepExport.RequireOwnedPart(model, target);
                var dimension = model.Parameter(DimensionName) as Dimension ??
                    throw new IOException("The expected fixture dimension is absent.");
                var extension = model.Extension;
                try
                {
                    if (dimension.GetSystemValue3((int)swInConfigurationOpts_e.swThisConfiguration, null) is not double[] { Length: 1 } depth ||
                        extension.GetMassProperties2(1, out var status, false) is not double[] { Length: > 3 } mass ||
                        status != (int)swMassPropertiesStatus_e.swMassPropertiesStatus_OK || !double.IsFinite(depth[0]) ||
                        !double.IsFinite(mass[3]) || mass[3] <= 0)
                        throw new IOException("The fixture geometry could not be independently measured.");
                    return new PartState(state, depth[0], mass[3]);
                }
                finally
                {
                    ComObjects.Release(extension);
                    ComObjects.Release(dimension);
                }
            }, cancel);
            if (FileFingerprint.Read(target) != state)
                throw new IOException("The private target changed during independent measurement.");
            return measured;
        }
    }

    internal static JsonObject Resume(AttachedInstance instance, DataRoot home, JsonElement arguments, CancellationToken cancel)
    {
        var args = new Payload(arguments, "nativeBatchRecovery");
        _ = args.OptionalBool("nativeBatchRecovery", false);
        var action = args.OptionalChoice("action", "", "hold", "resume", "later-writer", "fresh-restore");
        var token = args.RequiredString("ticket");
        args.RejectUnknown();
        if (!Guid.TryParseExact(token, "N", out var guid) || guid.ToString("N") != token)
            throw new IOException("The private batch recovery ticket is invalid.");
        var root = WritePreflight.ResolveDeclaredPath(Path.Combine(home.Root, RecoveryPrefix + token), "Private recovery");
        using var owned = OutputDirectory.Pin(root, FileObjectIdentity.ReadDirectory(root));
        using var ticketFile = owned.OpenForBackup("ticket.json");
        var ticket = JsonSerializer.Deserialize<RecoveryTicket>(File.ReadAllBytes(Path.Combine(root, "ticket.json"))) ??
            throw new IOException("The private batch recovery ticket does not exist.");
        var request = WriteRecoveryRequest.Parse(ticket.Request);
        var parent = Path.Combine(root, "parts");
        if (request.Instance != new InstanceRef(instance.Pid, instance.Started) || request.NativeBatch is not { } batch ||
            !batch.Files.Select(file => file.OutputFolder).All(folder => folder == parent) ||
            !batch.Files.Select(file => file.FileName).SequenceEqual(FileNames) ||
            ticket.Before.Length != FileNames.Length || ticket.Changed.Length != FileNames.Length)
            throw new IOException("The recovery ticket escapes the exact disposable fixture scope.");
        var scopes = batch.Files.Select(ClosedFileSetRecovery.FromWire).ToArray();
        var data = new DataRoot(Path.Combine(root, "data"));
        using var group = ClosedFileSetRecovery.OpenGroup(data, request.ChangeId);
        var entries = ClosedFileSetRecovery.Read(group, request.ChangeId, batch.PlanHash, scopes);
        var marker = Path.Combine(root, "first-restored.json");
        if (action == "later-writer")
        {
            if (!File.Exists(marker))
                throw new IOException("Recovery has not durably completed its first disposable path.");
            using var output = OutputDirectory.Pin(parent, scopes[0].Identity);
            using var firstBackup = ClosedFileSetRecovery.PinItem(group, 0, entries[0].BackupIdentity);
            using var secondBackup = ClosedFileSetRecovery.PinItem(group, 1, entries[1].BackupIdentity);
            if (new StepOutputChange(output, firstBackup, scopes[0].Leaf).Read().Stage != OutputChangeStage.Restored ||
                new StepOutputChange(output, secondBackup, scopes[1].Leaf).Read().Stage != OutputChangeStage.Published ||
                FileFingerprint.Read(scopes[0].Path) != ticket.Before[0].File || FileFingerprint.Read(scopes[1].Path) != ticket.Changed[1].File)
                throw new IOException("The disposable later writer did not find the proven split recovery state.");
            var temp = Path.Combine(root, "later-writer.SLDPRT");
            var displaced = Path.Combine(root, "first-restored-before-later-writer.SLDPRT");
            ClosedStepAct.RecheckOwnership(request.Instance, [], parent, instance, data, verifyClosedDependencies: false, cancel);
            ClosedPartSnapshot.Copy(scopes[1].Path, temp);
            if (File.Exists(displaced) || FileFingerprint.Read(temp).Sha256 != ticket.Changed[1].File.Sha256)
                throw new IOException("The test later writer could not verify its independent replacement.");
            File.Replace(temp, scopes[0].Path, displaced);
            return new JsonObject
            {
                ["summary"] = "Published an independently measured disposable replacement after the first recovery path.",
                ["state"] = JsonSerializer.SerializeToNode(FileFingerprint.Read(scopes[0].Path)),
            };
        }
        if (action == "fresh-restore")
        {
            var preview = ClosedFileSetRestore.Inspect(request, instance, data, cancel);
            var plan = StepRestoreInputs.Read(preview["stepRestoreInputs"]!).Plan;
            if (plan.NativeBatch?.Files[0].Current?.Sha256 != ticket.Changed[1].File.Sha256 ||
                preview["nativeRestoreItems"]?[0]?["hasLaterWrite"]?.GetValue<bool>() != true)
                throw new IOException("The fresh restore did not identify the separate later writer's bytes.");
            var undo = new WriteRestoreRequest(NextId(), "test-private-batch", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
            var stages = new List<ChangeBoundary>();
            var report = ClosedFileSetRestore.Run(WriteRestoreRequest.Parse(undo.ToPayload()), instance, data, stages.Add, cancel);
            if (!stages.SequenceEqual([ChangeBoundary.Acting, ChangeBoundary.Verifying]) ||
                !scopes.Select(target => FileFingerprint.Read(target.Path).Sha256).SequenceEqual(ticket.Before.Select(item => item.File.Sha256)))
                throw new IOException("The fresh private restore did not verify both original copies.");
            return report;
        }
        if (action is not ("hold" or "resume"))
            throw new ArgumentException("The private recovery action is required.");
        var result = ClosedFileSetRestore.Recover(request, instance, data, cancel, target =>
        {
            if (action != "hold" || target != scopes[1] || File.Exists(marker))
                return;
            if (FileFingerprint.Read(scopes[0].Path) != ticket.Before[0].File)
                throw new IOException("The first disposable path was not restored before the second.");
            AtomicFile.Write(marker, JsonSerializer.SerializeToUtf8Bytes(new { process = System.Environment.ProcessId, restored = scopes[0].Path, pending = target.Path }),
                flushToDisk: true);
            cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(55));
            cancel.ThrowIfCancellationRequested();
        });
        result["observed"] = JsonSerializer.SerializeToNode(scopes.Select(target => FileFingerprint.Read(target.Path)).ToArray());
        return result;
    }

    private sealed record RecoveryTicket(JsonElement Request, PartState[] Before, PartState[] Changed);

    private static void Compare(PartState[] actual, PartState[] expected, string stage)
    {
        for (var i = 0; i < actual.Length; i++)
        {
            if (actual[i].File.Sha256 != expected[i].File.Sha256 || Math.Abs(actual[i].Depth - expected[i].Depth) > 1e-10 ||
                Math.Abs(actual[i].Volume - expected[i].Volume) > 1e-10)
                throw new IOException($"The private batch {stage} did not restore exact bytes and geometry for item {i + 1}.");
        }
    }

    private sealed record PartState(FileFingerprint File, double Depth, double Volume);

    private static string NextId() => "c_" + JobId.New().Value[2..];
}
#endif
