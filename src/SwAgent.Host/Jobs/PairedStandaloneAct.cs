using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Runs the already approved two-model edit or confirmed inverse on the owning STA.</summary>
internal static class PairedStandaloneAct
{
    internal static JsonObject Run(PairedStandaloneWriteRequest request, PairedStandaloneObservation observation,
        DataRoot data, CallerContext caller, HiddenDoc<ModelDoc2> archiveReads, HiddenDoc<ModelDoc2> privateRehearsal,
        WorkerJournal journal, Action<ChangeBoundary> acknowledge, Action<IKitRuntime, ScriptParams>? execute,
        Action<JobFinding> report, Action<int> afterMember, Action<string> startCompensating,
        CancellationToken cancel, CancellationToken compensation)
    {
        var plan = request.Plan;
        var scope = plan.Scope;
        LivePartDimensionEdit[] edits = [scope.Edit.First, scope.Edit.Second];
        var inverse = scope.PriorChangeId is not null;
        if (inverse != (execute is null))
            throw new IOException("The paired actor does not have the exact approved operation.");
        RequirePrepared();

        using var directory = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
        using var first = LivePartState.Capture(observation.Model(0), edits[0].Dimension, cancel, compareStrict: true);
        using var second = LivePartState.Capture(observation.Model(1), edits[1].Dimension, cancel, compareStrict: true);
        var sources = new PairedStandaloneBackup.Source[]
        {
            new(edits[0], observation.Model(0), first, plan.Current[0].Disk),
            new(edits[1], observation.Model(1), second, plan.Current[1].Disk),
        };
        var current = PairedStandaloneBackup.Capture(request.ChangeId, request.PlanHash, scope.Instance, directory,
            archiveReads, sources, RequirePrepared, (model, path) => observation.SavePrivateCopy(model, path, cancel), cancel);
        var original = plan.Current.Select(AsObserved).ToArray();
        if (!current.Parts.Select(part => new PairedStandaloneRestore.Observed(part.Disk, part.LiveModel)).SequenceEqual(original))
            throw new IOException("The current paired backup does not match the approved original models.");

        using var priorDirectory = scope.PriorChangeId is { } id ? ClosedFileSetRecovery.OpenGroup(data, id) : null;
        var prior = priorDirectory is null ? null : PairedStandaloneBackup.Read(priorDirectory, scope.PriorChangeId!,
            scope.PriorPlanHash!, scope.PriorManifestHash!, scope.Instance, edits);
        var expected = new PairedStandaloneModelState[edits.Length];
        if (prior is null)
        {
            for (var index = 0; index < edits.Length; index++)
                expected[index] = PairedStandaloneRestore.RehearseEdit(directory, current.Parts[index], index,
                    edits[index].Metres, privateRehearsal, RequirePrepared, cancel);
        }
        else
        {
            var retained = prior.Parts.Select(part => new PairedStandaloneDesired(part.Saved, part.Live,
                part.LiveModel.Metres, part.LiveModel.Dirty, part.LiveModel.ContentSha256));
            if (plan.Desired is null || !retained.SequenceEqual(plan.Desired) ||
                !prior.Parts.Select(part => new PairedStandaloneRestore.Observed(part.Disk, part.ExpectedResult!)).SequenceEqual(original))
                throw new IOException("The desired archive does not match this approved inverse and current pair.");
            for (var index = 0; index < edits.Length; index++)
            {
                expected[index] = PairedStandaloneRestore.Rehearse(priorDirectory!, prior.Parts[index], index,
                    prior.Parts[index].LiveModel, directory, privateRehearsal, RequirePrepared, cancel);
                if (current.Parts[index].LiveModel.Dirty)
                    _ = PairedStandaloneRestore.Rehearse(directory, current.Parts[index], index, current.Parts[index].LiveModel,
                        directory, privateRehearsal, RequirePrepared, cancel);
            }
        }
        current = current.WithExpectedResults(expected);
        var seal = current.Commit(directory);
        var desired = original.Select((part, index) => part with { Model = expected[index] }).ToArray();
        var savedCoverageLost = false;
        var verifyingAcknowledged = false;
        observation.RequireCurrentOwnership(scope, cancel);
        RequirePrepared();
        RequireArchives();

        if (prior is not null)
        {
            acknowledge(ChangeBoundary.Acting);
            var result = PairedStandaloneRestore.Run(current, prior, Observe, ReloadAndReplay,
                startCompensating, cancel, compensation);
            if (!result.Restored)
                return Partial(result);
            try { return Verify(); }
            catch (Exception error) when (PairedStandaloneRestore.IsObservedFailure(error))
            {
                return Partial(PairedStandaloneRestore.Compensate(current, edits.Length, error, Observe, ReloadAndReplay,
                    startCompensating, compensation));
            }
        }
        return Edit();

        JsonObject Verify(Action? verifySaved = null)
        {
            AcknowledgeVerifying();
            var after = observation.Read(cancel);
            if (!after.Select(AsObserved).SequenceEqual(desired))
                throw new IOException("The final standalone pair no longer matches the independently verified result.");
            RequireArchives();
            verifySaved?.Invoke();
            return Receipt("verified", after, null, compensated: false);
        }

        JsonObject Edit()
        {
            var expectedPositions = original.ToArray();
            var attempted = 0;
            var enteredAct = false;
            var paths = edits.Select(edit => edit.Target).ToArray();
            FileWriteObservation? observationOnDisk = FileWriteObservation.Arm(paths, cancel);
            try
            {
                observationOnDisk.CaptureBaseline(cancel);
                RequirePrepared();
                RequireArchives();
                acknowledge(ChangeBoundary.Acting);
                enteredAct = true;
                var runtime = new PairedStandaloneRuntime(observation.App, caller, scope.Edit, journal,
                    (_, _) => RequirePair(expectedPositions, cancel),
                    (index, _) =>
                    {
                        expectedPositions[index] = desired[index];
                        RequirePair(expectedPositions, cancel);
                    },
                    (index, action, token) =>
                    {
                        observation.RequireCurrentOwnership(scope, token);
                        RequirePair(expectedPositions, token);
                        RequireArchives();
                        attempted = index + 1;
                        observation.RunNative(index, action, token);
                        RequirePair(expectedPositions, token);
                        afterMember(index);
                    }, () => observation.RequireBound(cancel), report, cancel);
                execute!(runtime, new ScriptParams(new Dictionary<string, object?>
                {
                    ["targets"] = Array.AsReadOnly(paths),
                    ["dimension"] = edits[0].Dimension,
                    ["firstMetres"] = edits[0].Metres,
                    ["secondMetres"] = edits[1].Metres,
                }));
                runtime.RequireComplete();
                RequirePair(desired, cancel);
                return Verify(() =>
                {
                    if (observationOnDisk.Verify(cancel).Count != 0)
                        throw new IOException("The protected saved pair changed during the in-memory edit.");
                });
            }
            catch (Exception error) when (enteredAct && PairedStandaloneRestore.IsObservedFailure(error))
            {
                var journaledAttempt = attempted;
                try
                {
                    using var fence = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    if (observationOnDisk.Verify(fence.Token).Count != 0)
                    {
                        journaledAttempt = 0;
                        savedCoverageLost = true;
                        report(new("pairedSavedFilesChanged", directory.Path,
                            "The saved pair changed or could not be continuously observed. No automatic reload was attempted."));
                    }
                }
                catch (Exception observationError) when (PairedStandaloneRestore.IsObservedFailure(observationError))
                {
                    journaledAttempt = 0;
                    savedCoverageLost = true;
                    report(new("pairedSavedFilesUnobserved", directory.Path, observationError.Message));
                }
                observationOnDisk.Dispose();
                observationOnDisk = null;
                return Partial(PairedStandaloneRestore.Compensate(current, journaledAttempt, error, Observe, ReloadAndReplay,
                    startCompensating, compensation));
            }
            finally { observationOnDisk?.Dispose(); }
        }

        void ReloadAndReplay(int index, PairedStandaloneRestore.Observed source, PairedStandaloneModelState target, CancellationToken token)
        {
            if (savedCoverageLost)
                throw new IOException("The exact saved pair lost file observation. The retained states were preserved.");
            var part = current.Parts[index];
            RequireArchives();
            var folder = Path.GetDirectoryName(part.Path)!;
            using var namespacePin = OutputDirectory.Pin(folder, FileObjectIdentity.ReadDirectory(folder));
            using var savedFile = namespacePin.PinForInPlaceEdit(Path.GetFileName(part.Path), ClosedStepAct.Identity(part.Disk.Identity));
            using var otherSavedFile = FileWriteObservation.Arm([current.Parts[1 - index].Path], token);
            otherSavedFile.CaptureBaseline(token);
            var modified = File.GetLastWriteTimeUtc(part.Path);
            try
            {
                observation.RunNative(index, model =>
                {
                    PairedStandaloneRestore.Reload(model, part.Path, () =>
                    {
                        observation.RequireCurrentOwnership(scope, token);
                        if (Observe(token)[index] != source)
                            throw new IOException("The exact standalone part changed immediately before native reload.");
                    }, token);
                    var reloaded = Observe(token)[index];
                    if (reloaded != new PairedStandaloneRestore.Observed(part.Disk, part.SavedModel))
                        throw new IOException("The exact native reload did not reproduce the independent saved part in the same window.");
                    PairedStandaloneRestore.ReplayDimension(model, part.Dimension, part.SavedModel, target, token);
                }, token);
            }
            catch (Exception error) when (PairedStandaloneRestore.IsObservedFailure(error))
            {
                try { FenceSavedFiles(); }
                catch (Exception fenceError) when (PairedStandaloneRestore.IsObservedFailure(fenceError))
                {
                    report(new("pairedSavedFilesUnobserved", part.Path, fenceError.Message));
                }
                throw;
            }
            FenceSavedFiles();

            void FenceSavedFiles()
            {
                using var shortFence = token.IsCancellationRequested ? new CancellationTokenSource(TimeSpan.FromSeconds(5)) : null;
                try
                {
                    if (namespacePin.Find(Path.GetFileName(part.Path)) != ClosedStepAct.Identity(part.Disk.Identity) ||
                        LivePartWritePreflight.ReadFile(part.Path) != part.Disk || File.GetLastWriteTimeUtc(part.Path) != modified ||
                        otherSavedFile.Verify(shortFence?.Token ?? token).Count != 0)
                        throw new IOException("A saved standalone part changed while the approved live part was reloaded.");
                }
                catch (Exception fenceError) when (PairedStandaloneRestore.IsObservedFailure(fenceError))
                {
                    savedCoverageLost = true;
                    throw;
                }
            }
        }

        void RequirePrepared()
        {
            observation.RequireBound(cancel);
            if (!observation.Read(cancel).SequenceEqual(plan.Current))
                throw new IOException("The exact two live models or their saved baselines changed after paired preflight.");
        }

        void RequireArchives()
        {
            current.RequireReceipt(directory, seal);
            if (prior is not null)
                prior.RequireReceipt(priorDirectory!, scope.PriorManifestHash!);
        }

        IReadOnlyList<PairedStandaloneRestore.Observed> Observe(CancellationToken token) =>
            observation.Read(token).Select(AsObserved).ToArray();

        void RequirePair(IReadOnlyList<PairedStandaloneRestore.Observed> state, CancellationToken token)
        {
            if (!Observe(token).SequenceEqual(state))
                throw new IOException("An exact standalone pair changed outside the verified boundary.");
        }

        JsonObject Partial(PairedStandaloneRestore.Result result)
        {
            foreach (var item in result.Items.Where(item => item.Problem is not null))
                report(new("pairedCompensationIncomplete", item.Path, item.Problem!));
            report(new("pairedVerificationIncomplete", directory.Path, result.Problem!));
            var compensated = result.Compensated && !savedCoverageLost;
            if (compensated)
            {
                try { AcknowledgeVerifying(); }
                catch (Exception error) when (PairedStandaloneRestore.IsObservedFailure(error))
                {
                    report(new("pairedCompensationReceiptMissing", directory.Path, error.Message));
                }
            }
            var body = Receipt(compensated && verifyingAcknowledged ? "compensated" : "partial",
                null, result.Items, compensated);
            body["problem"] = result.Problem;
            return body;
        }

        void AcknowledgeVerifying()
        {
            if (verifyingAcknowledged)
                return;
            acknowledge(ChangeBoundary.Verifying);
            verifyingAcknowledged = true;
        }

        JsonObject Receipt(string stage, PairedStandaloneCurrent[]? after, IReadOnlyList<PairedStandaloneRestore.Item>? partial,
            bool compensated) =>
            new()
            {
                ["summary"] = stage == "verified" ? "Verified both standalone live parts and their unchanged saved files." :
                    "Retained both independent paired archives after an incomplete change.",
                ["stage"] = stage,
                ["changeId"] = request.ChangeId,
                ["planHash"] = request.PlanHash,
                ["backupDir"] = directory.Path,
                [stage == "verified" ? "manifestSha256" : "retainedManifestSha256"] = seal,
                ["automaticUndo"] = stage == "verified",
                ["compensated"] = compensated,
                ["items"] = JsonSerializer.SerializeToNode(edits.Select((edit, index) => new
                {
                    Path = edit.Target,
                    Disk = after?[index].Disk ?? partial?[index].After?.Disk,
                    Model = after is null ? partial?[index].After?.Model : AsObserved(after[index]).Model,
                    Stamp = after?[index].Stamp,
                    SavedBackup = Path.Combine(directory.Path, PairedStandaloneBackup.SavedLeaf(index)),
                    LiveBackup = Path.Combine(directory.Path, PairedStandaloneBackup.LiveLeaf(index)),
                }), JsonSerializerOptions.Web),
            };
    }

    private static PairedStandaloneRestore.Observed AsObserved(PairedStandaloneCurrent part) =>
        new(part.Disk, new(part.ContentSha256, part.Metres, part.Dirty));
}
