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
        if (!observation.Read(cancel).SequenceEqual(plan.Current))
            throw new IOException("The exact two live models or their saved baselines changed after paired preflight.");

        using var directory = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
        using var first = LivePartState.Capture(observation.Model(0), edits[0].Dimension, cancel, compareStrict: true, compareBodyName: true);
        using var second = LivePartState.Capture(observation.Model(1), edits[1].Dimension, cancel, compareStrict: true, compareBodyName: true);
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
        LivePartState[] originalShapes = [first, second];
        using var firstSavedShape = CaptureSavedShape(0);
        using var secondSavedShape = CaptureSavedShape(1);
        LiveStepGeometry[] savedShapes = [firstSavedShape, secondSavedShape];
        if (prior is not null)
        {
            var retained = prior.Parts.Select(part => new PairedStandaloneDesired(part.Saved, part.Live,
                part.LiveModel.Metres, part.LiveModel.Dirty, part.LiveModel.ContentSha256));
            if (plan.Desired is null || !retained.SequenceEqual(plan.Desired) ||
                !prior.Parts.Select((_, index) => prior.PredecessorEndpoint(scope, index)).SequenceEqual(original))
                throw new IOException("The desired archive does not match this approved inverse and current pair.");
        }
        using var firstWitness = PrepareWitness(0);
        using var secondWitness = PrepareWitness(1);
        PairedStandaloneBodyWitness[] witnesses = [firstWitness, secondWitness];
        current = current.WithExpectedResults(expected, witnesses.Select(witness => witness.File).ToArray());
        var seal = current.Commit(directory);
        var desired = original.Select((part, index) => part with { Model = expected[index] }).ToArray();
        var savedCoverageLost = false;
        var verifyingAcknowledged = false;
        var compensating = false;
        var progress = new PairedStandaloneProgress(directory, request, seal);
        observation.RequireCurrentOwnership(scope, cancel);
        RequirePrepared();
        RequirePair(original, cancel);
        RequireArchives();
        progress.Prepare();

        if (prior is not null)
        {
            acknowledge(ChangeBoundary.Acting);
            var result = PairedStandaloneRestore.Run(scope, current, prior, Observe, ReloadAndReplay,
                BeginCompensation, cancel, compensation);
            if (!result.Restored)
                return Partial(result);
            try { return Verify(); }
            catch (Exception error) when (PairedStandaloneRestore.IsObservedFailure(error))
            {
                return Partial(PairedStandaloneRestore.Compensate(current, edits.Length, error, Observe, ReloadAndReplay,
                    BeginCompensation, compensation));
            }
        }
        return Edit();

        LiveStepGeometry CaptureSavedShape(int index)
        {
            LiveStepGeometry? shape = null;
            try
            {
                var part = current.Parts[index];
                PairedStandaloneBodyWitness.RequireArchive(directory, PairedStandaloneBackup.SavedLeaf(index),
                    part.Saved, part.Dimension, part.SavedModel, archiveReads, Capture, cancel);
                return shape ?? throw new IOException("The independent saved part has no oriented body witness.");
            }
            catch
            {
                shape?.Dispose();
                throw;
            }

            bool Capture(PartDoc partDoc)
            {
                shape = LiveStepGeometry.Capture(partDoc, compareName: true);
                return shape.Matches(partDoc);
            }
        }

        PairedStandaloneBodyWitness PrepareWitness(int index)
        {
            var part = current.Parts[index];
            PairedStandaloneBodyWitness? witness = null;
            try
            {
                if (prior is null)
                {
                    expected[index] = PairedStandaloneRestore.RehearseEdit(directory, part, index,
                        edits[index].Metres, privateRehearsal, RequirePrepared, Retain, cancel);
                }
                else
                {
                    var predecessor = prior.Parts[index];
                    var usesExpected = PairedStandaloneBackup.UsesExpectedEndpoint(scope, index);
                    var currentLeaf = usesExpected ? PairedStandaloneBackup.ExpectedLeaf(index) : PairedStandaloneBackup.LiveLeaf(index);
                    var expectedPriorBody = usesExpected ? predecessor.ExpectedNative! : predecessor.Live;
                    PairedStandaloneBodyWitness.RequireArchive(priorDirectory!, currentLeaf,
                        expectedPriorBody, part.Dimension, prior.PredecessorEndpoint(scope, index).Model, archiveReads,
                        MatchesOriginal, cancel);
                    expected[index] = PairedStandaloneRestore.Rehearse(priorDirectory!, predecessor, index,
                        predecessor.LiveModel, directory, privateRehearsal, RequirePrepared, Retain, cancel);
                    PairedStandaloneBodyWitness.RequireArchive(priorDirectory!, PairedStandaloneBackup.LiveLeaf(index),
                        predecessor.Live, part.Dimension, predecessor.LiveModel, archiveReads, witness!.Matches, cancel);
                    if (part.LiveModel.Dirty)
                        _ = PairedStandaloneRestore.Rehearse(directory, part, index, part.LiveModel,
                            directory, privateRehearsal, RequirePrepared, model =>
                            {
                                if (!MatchesOriginal((PartDoc)model))
                                    throw new IOException("The current dirty part could not be independently replayed with its original oriented body.");
                            }, cancel);
                }
                PairedStandaloneBodyWitness.RequireArchive(directory, PairedStandaloneBackup.ExpectedLeaf(index),
                    witness!.File, part.Dimension, expected[index], archiveReads,
                    partDoc => witness.Matches(partDoc) && (expected[index] != part.LiveModel || MatchesOriginal(partDoc)), cancel);
                return witness;
            }
            catch
            {
                witness?.Dispose();
                throw;
            }

            void Retain(ModelDoc2 model) => witness = PairedStandaloneBodyWitness.Capture(directory, index, model, cancel);
            bool MatchesOriginal(PartDoc partDoc) => !originalShapes[index].GeometryChanged(partDoc);
        }

        JsonObject Verify(Action? verifySaved = null)
        {
            AcknowledgeVerifying();
            var after = observation.Read(cancel);
            if (!ObserveShapes(after, cancel).SequenceEqual(desired))
                throw new IOException("The final standalone pair no longer matches the independently verified result.");
            RequireArchives();
            verifySaved?.Invoke();
            progress.VerifyPair(desired);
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
                RequirePair(original, cancel);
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
                        progress.Attempt(index, compensating: false);
                        attempted = index + 1;
                        observation.RunNative(index, action, token);
                        var witnessed = RequirePair(expectedPositions, token);
                        progress.Witness(index, witnessed[index], compensating: false);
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
                return Verify(() => VerifyProtectedFiles(cancel));
            }
            catch (Exception error) when (enteredAct && PairedStandaloneRestore.IsObservedFailure(error))
            {
                if (error is LiveEditDiskVerification.ChangedException)
                    throw;
                var journaledAttempt = attempted;
                try
                {
                    using var fence = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    VerifyProtectedFiles(fence.Token);
                }
                catch (Exception observationError) when (PairedStandaloneRestore.IsObservedFailure(observationError) &&
                    observationError is not LiveEditDiskVerification.ChangedException)
                {
                    journaledAttempt = 0;
                    savedCoverageLost = true;
                    report(new("pairedSavedFilesUnobserved", directory.Path, observationError.Message));
                }
                observationOnDisk.Dispose();
                observationOnDisk = null;
                return Partial(PairedStandaloneRestore.Compensate(current, journaledAttempt, error, Observe, ReloadAndReplay,
                    BeginCompensation, compensation));
            }
            finally { observationOnDisk?.Dispose(); }

            void VerifyProtectedFiles(CancellationToken token)
            {
                var files = observationOnDisk!.Verify(token);
                var changed = paths.Where((path, index) =>
                {
                    try { return LivePartWritePreflight.ReadFile(path) != original[index].Disk; }
                    catch (Exception error) when (LiveEditDiskVerification.IsMissing(error)) { return true; }
                });
                LiveEditDiskVerification.RequireUnchanged(changed, files, report);
            }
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
                        progress.Attempt(index, compensating);
                    }, token);
                    var reloaded = observation.Read(token)[index];
                    if (AsObserved(reloaded) != new PairedStandaloneRestore.Observed(part.Disk, part.SavedModel) ||
                        !savedShapes[index].Matches((PartDoc)model) ||
                        model.GetUpdateStamp() != reloaded.Stamp || model.GetSaveFlag() != reloaded.Dirty)
                        throw new IOException("The exact native reload did not reproduce the independent saved part in the same window.");
                    observation.RequireBound(token);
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
            var witnessed = Observe(token)[index];
            if (witnessed != new PairedStandaloneRestore.Observed(part.Disk, target))
                throw new IOException("The paired native replay endpoint could not be recorded.");
            progress.Witness(index, witnessed, compensating);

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
            for (var index = 0; index < edits.Length; index++)
            {
                var model = observation.Model(index);
                var approved = plan.Current[index];
                if (model.GetUpdateStamp() != approved.Stamp || model.GetSaveFlag() != approved.Dirty)
                    throw new IOException("An exact live model changed during paired preparation.");
            }
            observation.RequireBound(cancel);
        }

        void RequireArchives()
        {
            current.RequireReceipt(directory, seal);
            if (prior is not null)
                prior.RequireReceipt(priorDirectory!, scope.PriorManifestHash!);
        }

        IReadOnlyList<PairedStandaloneRestore.Observed> Observe(CancellationToken token) =>
            ObserveShapes(observation.Read(token), token);

        PairedStandaloneRestore.Observed[] ObserveShapes(IReadOnlyList<PairedStandaloneCurrent> measured,
            CancellationToken token)
        {
            var observed = measured.Select((part, index) =>
            {
                token.ThrowIfCancellationRequested();
                var state = AsObserved(part);
                var model = observation.Model(index);
                var matches = state == original[index] ? !originalShapes[index].GeometryChanged((PartDoc)model) :
                    state == desired[index] && witnesses[index].Matches((PartDoc)model);
                if (model.GetUpdateStamp() != part.Stamp || model.GetSaveFlag() != part.Dirty)
                    throw new IOException("A standalone part changed while its oriented body was compared.");
                return state with { BodyVerified = matches };
            }).ToArray();
            observation.RequireBound(token);
            return observed;
        }

        IReadOnlyList<PairedStandaloneRestore.Observed> RequirePair(
            IReadOnlyList<PairedStandaloneRestore.Observed> state, CancellationToken token)
        {
            var observed = Observe(token);
            if (!observed.SequenceEqual(state))
                throw new IOException("An exact standalone pair changed outside the verified boundary.");
            return observed;
        }

        void BeginCompensation(string detail)
        {
            compensating = true;
            startCompensating(detail);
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
                    OrientedBodyVerified = after is not null || partial?[index].After?.BodyVerified == true,
                    Stamp = after?[index].Stamp,
                    SavedBackup = Path.Combine(directory.Path, PairedStandaloneBackup.SavedLeaf(index)),
                    LiveBackup = Path.Combine(directory.Path, PairedStandaloneBackup.LiveLeaf(index)),
                    ExpectedBackup = Path.Combine(directory.Path, PairedStandaloneBackup.ExpectedLeaf(index)),
                }), JsonSerializerOptions.Web),
            };
    }

    private static PairedStandaloneRestore.Observed AsObserved(PairedStandaloneCurrent part) =>
        new(part.Disk, new(part.ContentSha256, part.Metres, part.Dirty));
}
