using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static partial class CreatedPartWrite
{
    private const string FirstSaveNative = "original-untitled.SLDPRT";
    private const string FirstSaveTemplate = "original-untitled.PRTDOT";
    private const string FirstSaveSaved = "saved-escrow.SLDPRT";
    private const string FirstSaveLater = "later-live.SLDPRT";
    private const string FirstSaveManifest = "first-save-manifest.json";
    private const string FirstSavePriorCopy = "prior-destination-backup.SLDPRT";
    private const string FirstSavePriorEscrow = "prior-destination-escrow.SLDPRT";
    private const string FirstSaveIntent = "first-save-intent.json";
    private const string FirstSaveParkedReservation = "uncommitted-first-save-reservation.SLDPRT";
    [ThreadStatic] private static FirstSavePending? _firstSavePending;
    [ThreadStatic] private static Dictionary<Guid, FirstSaveLease>? _firstSaveLeases;

    internal static JsonObject InspectFirstSave(FirstSaveWriteScope scope, AttachedInstance instance, DataRoot data,
        CancellationToken cancel)
    {
        var app = CheckFirstSaveInstance(scope, instance);
        if (InteractivePrecheck.FindBusy(app, instance.Pid) is { } busy)
            throw new WritePreflight.BusyException($"SolidWorks cannot be inspected right now: {busy}");
        if (WritePreflight.Contains(data.Root, scope.Edit.OutputFolder) || WritePreflight.Contains(scope.Edit.OutputFolder, data.Root))
            throw new IOException("The first-save output must be separate from private SW-Agent data.");
        using var directory = OutputDirectory.Pin(scope.Edit.OutputFolder, FileObjectIdentity.ReadDirectory(scope.Edit.OutputFolder));
        WritePreflight.RequireBackupCapability(data, directory.Identity, 0);
        using var ui = new UiDocumentScope();
        var before = ObserveFirstSaveWindows(app, ui);
        if (scope.Direction == FirstSaveDirection.ResumeUntitled)
            return InspectFirstSaveResume(scope, instance, data, directory, before, cancel);
        RetireClosedFirstSaveLeases(app, scope.Instance);
        var prior = scope.Direction == FirstSaveDirection.Save ? null : FirstSavePrior(scope, data);
        var observedDisk = RequireFirstSaveDestination(scope, directory, prior);
        if (scope.Edit.Overwrite)
            WritePreflight.RequireOtherSessionsClear(instance, [scope.Edit.Destination], scope.Edit.OutputFolder, cancel, inspectOutputFiles: false);
        if (scope.Edit.Overwrite && scope.Direction != FirstSaveDirection.RestoreUntitled)
            RequireNoPriorReferences(app, scope.Edit.Destination);
        return VisitFirstSaveTarget(app, scope, ui, binding: null, model =>
        {
            var window = ui.Identify(model);
            var sample = ReadFirstSaveSample(model, cancel);
            if (scope.Direction == FirstSaveDirection.RestoreSaved && prior is not null &&
                (sample.Content != prior.OriginalContent || sample.Dirty != prior.OriginalDirty))
                throw new IOException("The recovered untitled part changed after restore. Keep its current window.");
            RequireFirstSaveName(scope, before, window);
            var retained = scope.Edit.Overwrite && prior is not null
                ? scope.Direction == FirstSaveDirection.RestoreUntitled ? prior.PreviousDestination?.Original : prior.SavedDisk
                : null;
            var plan = new FirstSaveWritePlan(scope, Guid.NewGuid(), window.Title, sample.Stamp, sample.Dirty,
                sample.Content, StepOutputInventory.Wire(directory.Identity), observedDisk, retained);
            _firstSavePending?.Dispose();
            _firstSavePending = new(plan, Marshal.GetIUnknownForObject(model), System.Diagnostics.Stopwatch.GetTimestamp());
            return new JsonObject
            {
                ["summary"] = "Observed exact first-save source, destination and session ownership.",
                [FirstSaveWriteRequest.ApprovalField] = plan.ToJson(),
            };
        });
    }

    internal static JsonObject RunFirstSave(FirstSaveWriteRequest request, AttachedInstance instance, DataRoot data,
        Action<ChangeBoundary> acknowledge, Action<Action> execute, Action<JobFinding> report,
        bool allowResume, Func<bool> holding, CancellationToken cancel)
    {
        var plan = request.Plan;
        var scope = plan.Scope;
        var app = CheckFirstSaveInstance(scope, instance);
        if (_firstSavePending is not { } pending || pending.Plan != plan)
            throw new IOException("The same-worker first-save approval evidence was lost.");
        _firstSavePending = null;
        using var approved = pending;
        if (System.Diagnostics.Stopwatch.GetElapsedTime(approved.At) >= TimeSpan.FromMinutes(11))
            throw new IOException("The first-save approval evidence expired. Submit a fresh request.");
        using var ui = new UiDocumentScope();
        using var output = OutputDirectory.Pin(scope.Edit.OutputFolder, ClosedStepAct.Identity(plan.OutputDirectory));
        using var backup = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
        var initial = ObserveFirstSaveWindows(app, ui);
        var stage = "binding the exact live source";
        cancel.ThrowIfCancellationRequested();
        try
        {
            return scope.Direction == FirstSaveDirection.ResumeUntitled
                ? RunFirstSaveResume(request, instance, data, output, backup, ui, acknowledge, point => stage = point, cancel)
                : VisitFirstSaveTarget(app, scope, ui, approved.Pointer, Act);
        }
        catch (Exception failure) when (FirstSaveInspectionFailure(failure))
        {
            report(new("firstSaveInterrupted", scope.Edit.Destination, $"Last attempted stage: {stage}. {failure.Message}"));
            ReportOptional(() =>
            {
                var current = output.Find(scope.Edit.FileName) is null ? "vacant" :
                    "occupied with " + DescribeFirstSaveFile(FingerprintFirstSaveOutput(output, scope.Edit.FileName));
                report(new("firstSaveDestination", scope.Edit.Destination, "Observed destination " + current + "."));
            });
            if (scope.Edit.Overwrite)
                ReportOptional(() =>
                {
                    using var history = scope.Direction is FirstSaveDirection.RestoreUntitled or FirstSaveDirection.ResumeUntitled
                        ? ClosedFileSetRecovery.OpenGroup(data, scope.PriorChangeId!) : null;
                    var priorStorage = history ?? backup;
                    if (priorStorage.Find(FirstSavePriorEscrow) is not null)
                        report(new("firstSavePriorEscrow", Path.Combine(priorStorage.Path, FirstSavePriorEscrow),
                            DescribeFirstSaveFile(ReadFile(priorStorage, FirstSavePriorEscrow))));
                });
            if (scope.Direction != FirstSaveDirection.Save)
                ReportOptional(() =>
                {
                    using var history = scope.Direction == FirstSaveDirection.RestoreSaved
                        ? ClosedFileSetRecovery.OpenGroup(data, scope.PriorChangeId!) : null;
                    var savedStorage = history ?? backup;
                    if (savedStorage.Find(FirstSaveSaved) is not null)
                        report(new("firstSaveSavedEscrow", Path.Combine(savedStorage.Path, FirstSaveSaved),
                            DescribeFirstSaveFile(ReadFile(savedStorage, FirstSaveSaved))));
                });
            ReportOptional(() =>
            {
                var windows = Inventory(app, ui);
                report(new("firstSaveWindows", plan.Title,
                    windows.Length == 0 ? "No open documents were observed after the interruption." :
                    $"Open documents after interruption: {string.Join(", ", windows.Select(window => $"{window.Title} ({(window.Path.Length == 0 ? "untitled" : window.Path)})"))}."));
            });
            if (allowResume && scope.Direction == FirstSaveDirection.RestoreUntitled)
                ReportOptional(() => OfferFirstSaveResume(request, instance, data, output, backup, ui, report));
            throw;
        }

        JsonObject Act(ModelDoc2 model)
        {
            var source = ui.Identify(model);
            var baseline = ReadFirstSaveSample(model, cancel);
            var bystanders = initial.Where(item => item.Document.Identity != source.Identity).ToArray();
            var others = bystanders.Select(item => item.Document).ToArray();
            if (source.Title != plan.Title || baseline.Stamp != plan.Stamp || baseline.Dirty != plan.Dirty || baseline.Content != plan.Content)
                throw new IOException("The exact approved part changed before first save or restore.");
            RequireFirstSaveName(scope, initial, source);
            return scope.Direction switch
            {
                FirstSaveDirection.Save => Save(),
                FirstSaveDirection.RestoreUntitled => RestoreUntitled(),
                FirstSaveDirection.RestoreSaved => RestoreSaved(),
                _ => throw new IOException("Unrecognized first-save direction."),
            };

            JsonObject Save()
            {
                stage = "capturing and rehearsing the original untitled backup";
                RequireDestination();
                var original = CaptureOriginal(model, baseline, initial);
                using var prior = scope.Edit.Overwrite ? output.Open(scope.Edit.FileName) : null;
                var previous = prior is null ? null : CapturePriorDestination(prior);
                using var previousCopyPin = PinPriorBackup(previous);
                using var originalNative = previous is null ? null : backup.OpenForBackup(FirstSaveNative);
                using var originalTemplate = previous is null ? null : backup.OpenForBackup(FirstSaveTemplate);
                if (previous is not null && (State(originalNative!) != original.Native || State(originalTemplate!) != original.Template))
                    throw new IOException("The original live archives changed before destination displacement.");
                var native = Path.Combine(backup.Path, FirstSaveNative);
                const string stagedLeaf = "first-save-reservation.SLDPRT";
                ClosedPartSnapshot.Copy(native, Path.Combine(backup.Path, stagedLeaf));
                RequireSource();
                using var staged = backup.Open(stagedLeaf);
                if (staged.State.Sha256 != original.Native.Sha256 || staged.State.Length != original.Native.Length)
                    throw new IOException("The private first-save seed differs from the verified native capture.");
                var reservation = State(staged);
                var intent = previous is null ? null : RecordIntent(previous, original, reservation: reservation);
                stage = "reserving the approved first-save destination";
                acknowledge(ChangeBoundary.Acting);
                SafeFileHandle? targetPin = null;
                bool nativeSaveEntered = false;
                bool nativeSaveCompleted = false;
                try
                {
                    RequireSource();
                    if (prior is null)
                        RequireDestination();
                    else
                    {
                        stage = "escrowing the exact existing closed destination";
                        RequireOtherOwnersClear();
                        RequireSource();
                        if (State(prior) != plan.CurrentDisk || prior.ReadCurrentState() != prior.State)
                            throw new IOException("The pinned closed destination differs from the approved file.");
                        prior.MoveNoReplace(backup, FirstSavePriorEscrow);
#if HOLD_OFF_PROBE && FIRST_SAVE_OVERWRITE_CANDIDATE
                        HitFirstSaveFault("displaced", scope, plan, backup, output);
#endif
                    }
                    stage = "publishing the owned first-save reservation";
                    staged.MoveNoReplace(output, scope.Edit.FileName);
                    staged.Dispose();
#if HOLD_OFF_PROBE && FIRST_SAVE_OVERWRITE_CANDIDATE
                    HitFirstSaveFault("reserved", scope, plan, backup, output);
#endif
                    targetPin = output.PinForInPlaceEdit(scope.Edit.FileName, ClosedStepAct.Identity(reservation.Identity));
                    if (FingerprintFirstSaveOutput(output, scope.Edit.FileName) != reservation)
                        throw new IOException("The exact create-new first-save reservation changed before SaveAs.");
                    stage = "saving the exact existing untitled window";
                    execute(() =>
                    {
                        RequireSource();
                        if (FingerprintFirstSaveOutput(output, scope.Edit.FileName) != reservation)
                            throw new IOException("The exact first-save reservation changed before the native write.");
                        nativeSaveEntered = true;
                        SaveFirstTime(model, scope.Edit.Destination);
                    });
                    nativeSaveCompleted = true;
#if HOLD_OFF_PROBE && FIRST_SAVE_OVERWRITE_CANDIDATE
                    HitFirstSaveFault("saved", scope, plan, backup, output);
#endif
                }
                catch (Exception failure)
                {
                    staged.Dispose();
                    try
                    {
                        if (prior is not null && intent is not null && FirstSaveInspectionFailure(failure))
                        {
                            if (!nativeSaveEntered)
                            {
                                targetPin?.Dispose();
                                CompensateUncommittedSave(prior, reservation, intent);
                            }
                            else if (nativeSaveCompleted && allowResume && !cancel.IsCancellationRequested)
                            {
                                ReportOptional(() =>
                                {
                                    using var intentPin = backup.OpenForBackup(FirstSaveIntent);
                                    if (intentPin.State.Sha256 != intent || prior.ReadCurrentState() != prior.State)
                                        throw new IOException("The exact save intent or prior destination changed.");
                                    var verified = VerifySaved();
                                    report(new("firstSaveResumeSaved", Path.Combine(backup.Path, FirstSaveManifest),
                                        $"{verified["lease"]!.GetValue<Guid>():D} {verified["manifestSha256"]!.GetValue<string>()}"));
                                });
                            }
                        }
                    }
                    finally { targetPin?.Dispose(); }
                    throw;
                }
                using var pin = targetPin;
                acknowledge(ChangeBoundary.Verifying);
                return VerifySaved();

                JsonObject VerifySaved()
                {
                    stage = "independently verifying the live remap and published file";
                    var observed = ui.Identify(model);
                    var disk = FingerprintFirstSaveOutput(output, scope.Edit.FileName);
                    if (observed.Identity != source.Identity || !PathIdentity.Comparer.Equals(observed.Path, scope.Edit.Destination) ||
                        ui.Active(app) != observed || ReadFirstSaveSample(model, cancel) is not { Dirty: false } actual ||
                        actual.Content != baseline.Content || disk.Identity != reservation.Identity)
                        throw new IOException("The approved first save did not preserve the exact visible model and owned file identity.");
                    using var observer = FirstSaveObserver(scope.Edit.Destination);
                    var verification = StagePrivate(scope.Edit.Destination, disk, "verify-first-save");
                    UsePrivate(verification, ObserveFirstSaveWindows(app, ui), copy =>
                    {
                        if (ReadFirstSaveSample(copy, cancel) is not { Dirty: false } persisted || persisted.Content != baseline.Content)
                            throw new IOException("The independently reopened published native file differs from the original live part.");
                        return persisted;
                    });
                    VerifyPublication(disk, observer);
                    RequireBystanders(observed);
                    var manifest = new FirstSaveArchive(request.ChangeId, scope.Edit.Destination, baseline.Content, baseline.Dirty,
                        original.Native, original.Template, disk, null, null, previous);
                    return RecordFirstSave(request, backup, output, model, observed, manifest, sameWindow: true, prior);
                }
            }

            JsonObject RestoreUntitled()
            {
                stage = "capturing and rehearsing later saved-window edits";
                var ancestor = FirstSavePrior(scope, data);
                RequireDestination(ancestor);
                var original = CopyOriginal(scope, ancestor);
                using var history = ancestor.PreviousDestination is null ? null : ClosedFileSetRecovery.OpenGroup(data, scope.PriorChangeId!);
                var previous = history is null ? null : CopyPriorDestination(history, ancestor.PreviousDestination!);
                using var previousCopyPin = PinPriorBackup(previous);
                using var priorObject = history?.Open(FirstSavePriorEscrow);
                if (priorObject is not null && State(priorObject) != plan.RetainedDestination)
                    throw new IOException("The original closed file to restore differs from its approved escrow.");
                var laterArchive = Path.Combine(backup.Path, FirstSaveLater);
                SaveCopy(model, laterArchive);
                var later = ReadFile(backup, FirstSaveLater);
                UsePrivate(laterArchive, initial, copy =>
                {
                    var persisted = ReadFirstSaveSample(copy, cancel);
                    if (persisted.Content != baseline.Content)
                        throw new IOException("The private capture did not preserve the saved part's later live state.");
                    return persisted;
                });
                var replay = RehearseSavedReplay(model, ancestor.SavedDisk, initial, baseline);
                using var templatePin = backup.OpenForBackup(FirstSaveTemplate);
                using var nativePin = backup.OpenForBackup(FirstSaveNative);
                using var laterPin = backup.OpenForBackup(FirstSaveLater);
                if (State(templatePin) != original.Template || State(nativePin) != original.Native || State(laterPin) != later ||
                    FirstSavePrior(scope, data, requirePriorEscrowRead: false) != ancestor)
                    throw new IOException("A verified recovery artifact changed before the saved window could close.");
                // Prove the same pinned template can instantiate before displacing the saved window.
                RehearseUntitled(Path.Combine(backup.Path, FirstSaveTemplate), initial, ancestor.OriginalContent);
                RequireSource();
                if (previous is not null)
                    RecordIntent(previous, original, displacedLive: later);
                stage = "closing the exact archived saved window";
                acknowledge(ChangeBoundary.Acting);
                RequireSource();
                RequireDestination(ancestor);
                CloseExact(app, ui, source, others, () =>
                {
                    if (priorObject is not null)
                        RequireOtherOwnersClear(Path.Combine(history!.Path, FirstSavePriorEscrow));
                    RequireSource();
                    RequireDestination(ancestor);
                });
                stage = "moving the exact saved disk file into private escrow";
                using (var saved = output.Open(scope.Edit.FileName))
                {
                    if (State(saved) != ancestor.SavedDisk)
                        throw new IOException("The saved file changed after the released window closed. Keep the retained backups.");
                    if (previous is not null)
                        RequireOtherOwnersClear();
                    RequireUnchangedBystanders();
                    saved.MoveNoReplace(backup, FirstSaveSaved);
                }
                if (allowResume && previous is not null && others.Length == 0)
                    RecordFirstSaveRelease(request, output, backup, original, previous, ancestor, later, replay);
#if HOLD_OFF_PROBE && FIRST_SAVE_OVERWRITE_CANDIDATE
                HitFirstSaveFault("released", scope, plan, backup, output);
#endif
                if (priorObject is not null)
                {
                    stage = "returning the original closed destination from escrow";
                    RequireOtherOwnersClear(Path.Combine(history!.Path, FirstSavePriorEscrow));
                    RequireUnchangedBystanders();
                    if (State(priorObject) != plan.RetainedDestination || priorObject.ReadCurrentState() != priorObject.State)
                        throw new IOException("The pinned original destination differs from its approved escrow.");
                    priorObject.MoveNoReplace(output, scope.Edit.FileName);
                }
                RequireRestoredDestination(previous, priorObject);
                RequireUnchangedBystanders();
                stage = "opening the original live content as a new untitled part";
                var untitled = OpenNew(app, ui, Path.Combine(backup.Path, FirstSaveTemplate), others);
                try
                {
                    var recovered = ui.Identify(untitled);
                    RequireBystanders(recovered);
                    if (ReadFirstSaveSample(untitled, cancel) is not { Dirty: false } rehearsal || rehearsal.Content != ancestor.OriginalContent)
                        throw new IOException("The replacement untitled part does not match its clean rehearsed content.");
                    if (ancestor.OriginalDirty && !untitled.GetSaveFlag())
                        untitled.SetSaveFlag();
                    var result = ReadFirstSaveSample(untitled, cancel);
                    if (result.Dirty != ancestor.OriginalDirty || result.Content != ancestor.OriginalContent ||
                        ReadFile(backup, FirstSaveSaved) != ancestor.SavedDisk)
                        throw new IOException("The original untitled state and displaced disk file could not both be verified.");
                    RequireBystanders(recovered);
                    RequireRestoredDestination(previous, priorObject);
                    acknowledge(ChangeBoundary.Verifying);
                    var manifest = new FirstSaveArchive(request.ChangeId, scope.Edit.Destination,
                        ancestor.OriginalContent, ancestor.OriginalDirty, original.Native,
                        original.Template, ancestor.SavedDisk, later, replay, previous);
                    var receipt = RecordFirstSave(request, backup, output, untitled, recovered, manifest, sameWindow: false, priorObject);
                    RetireFirstSaveRelease(request.ChangeId);
                    return receipt;
                }
                finally { ComObjects.Release(untitled); }
            }

            JsonObject RestoreSaved()
            {
                stage = "binding the archived saved and later live states";
                var ancestor = FirstSavePrior(scope, data);
                RequireDestination(ancestor);
                if (baseline.Content != ancestor.OriginalContent || baseline.Dirty != ancestor.OriginalDirty ||
                    ancestor.DisplacedLive is null)
                    throw new IOException("The recovered untitled part or its displaced state changed.");
                var original = CopyOriginal(scope, ancestor);
                using var history = ClosedFileSetRecovery.OpenGroup(data, scope.PriorChangeId!);
                var previous = ancestor.PreviousDestination is null ? null : CopyPriorDestination(history, ancestor.PreviousDestination);
                using var previousCopyPin = PinPriorBackup(previous);
                using var priorObject = previous is null ? null : output.Open(scope.Edit.FileName);
                if (priorObject is not null && State(priorObject) != plan.CurrentDisk)
                    throw new IOException("The restored closed destination changed after approval.");
                var postLive = Path.Combine(backup.Path, FirstSaveLater);
                ClosedPartSnapshot.Copy(Path.Combine(history.Path, FirstSaveLater), postLive);
                var postLiveState = ReadFile(backup, FirstSaveLater);
                if (!FirstSaveSameBytes(postLiveState, ancestor.DisplacedLive))
                    throw new IOException("The independent displaced-live archive changed before recovery.");
                string? expectedLive = null;
                UsePrivate(postLive, initial, copy =>
                {
                    var persisted = ReadFirstSaveSample(copy, cancel);
                    expectedLive = persisted.Content;
                    return persisted;
                });
                using var originalTemplate = backup.OpenForBackup(FirstSaveTemplate);
                using var originalNative = backup.OpenForBackup(FirstSaveNative);
                using var displacedLive = backup.OpenForBackup(FirstSaveLater);
                using var savedArchive = history.Open(FirstSaveSaved);
                if (State(originalTemplate) != original.Template || State(originalNative) != original.Native ||
                    State(displacedLive) != postLiveState || State(savedArchive) != (plan.RetainedDestination ?? ancestor.SavedDisk) ||
                    FirstSavePrior(scope, data, requireEscrowRead: false) != ancestor)
                    throw new IOException("A verified displaced-state archive changed before the untitled window could close.");
                RequireRestoredDestination(previous, priorObject);
                RequireSource();
                if (previous is not null)
                    RecordIntent(previous, original, displacedLive: postLiveState);
                stage = "closing the exact recovered untitled window";
                acknowledge(ChangeBoundary.Acting);
                RequireSource();
                RequireRestoredDestination(previous, priorObject);
                CloseExact(app, ui, source, others, () =>
                {
                    if (priorObject is not null)
                        RequireOtherOwnersClear(Path.Combine(history.Path, FirstSaveSaved));
                    RequireSource();
                    RequireRestoredDestination(previous, priorObject);
                });
                RequireUnchangedBystanders();
                if (priorObject is not null)
                {
                    stage = "escrowing the exact restorable closed destination";
                    RequireOtherOwnersClear(Path.Combine(history.Path, FirstSaveSaved));
                    RequireUnchangedBystanders();
                    RequireRestoredDestination(previous, priorObject);
                    priorObject.MoveNoReplace(backup, FirstSavePriorEscrow);
                }
                stage = "republishing the exact escrowed file at the vacant saved path";
                savedArchive.MoveNoReplace(output, scope.Edit.FileName);
                savedArchive.Dispose();
                using var outputPin = output.PinForInPlaceEdit(scope.Edit.FileName, ClosedStepAct.Identity(ancestor.SavedDisk.Identity));
                var published = FingerprintFirstSaveOutput(output, scope.Edit.FileName);
                if (published != ancestor.SavedDisk)
                    throw new IOException("The published saved file differs from the displaced file.");
                RequireUnchangedBystanders();
                stage = "opening the saved successor and replaying verified later content";
                var opened = OpenSaved(app, scope.Edit.Destination, out var errors, out var warnings);
                try
                {
                    if (opened is not ModelDoc2 saved || saved.IsOpenedReadOnly() || errors != 0 || warnings != 0 ||
                        !PathIdentity.Comparer.Equals(saved.GetPathName(), scope.Edit.Destination) || ui.Active(app) != ui.Identify(saved))
                        throw new IOException($"The displaced saved file could not reopen visibly ({errors}/{warnings}).");
                    var reloaded = ui.Identify(saved);
                    using var observer = FirstSaveObserver(scope.Edit.Destination);
                    RequireBystanders(reloaded);
                    if (others.Any(window => window.Identity == reloaded.Identity) ||
                        ReadFirstSaveSample(saved, cancel) is not { Dirty: false } baselineSaved || baselineSaved.Content != ancestor.OriginalContent)
                        throw new IOException("The saved successor is not a distinct, unmodified visible part.");
                    if (ancestor.Replay is { } line)
                        AddFirstSaveLine(saved, line);
                    var sample = ReadFirstSaveSample(saved, cancel);
                    if (sample.Content != expectedLive || sample.Dirty != (ancestor.Replay is not null))
                        throw new IOException("The retained saved-path live state could not be reproduced.");
                    VerifyPublication(published, observer);
                    RequireBystanders(reloaded);
                    acknowledge(ChangeBoundary.Verifying);
                    var manifest = new FirstSaveArchive(request.ChangeId, scope.Edit.Destination,
                        ancestor.OriginalContent, ancestor.OriginalDirty, original.Native,
                        original.Template, published, postLiveState, ancestor.Replay, previous);
                    return RecordFirstSave(request, backup, output, saved, reloaded, manifest, sameWindow: false, priorObject);
                }
                finally { ComObjects.Release(opened); }
            }

            void RequireSource(CancellationToken? work = null)
            {
                var token = work ?? cancel;
                token.ThrowIfCancellationRequested();
                if (ui.Identify(model) != source || ui.Active(app) != source || ReadFirstSaveSample(model, token) != baseline ||
                    !SameWindowState(initial, ObserveFirstSaveWindows(app, ui)))
                    throw new IOException("The exact source or a bystander changed before mutation.");
            }

            void CompensateUncommittedSave(OutputDirectory.OutputFile prior, WriteFileState reservation, string intent)
            {
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    var original = State(prior);
                    if (backup.Find(FirstSavePriorEscrow) != ClosedStepAct.Identity(original.Identity))
                        return;
                    using var retainedIntent = backup.OpenForBackup(FirstSaveIntent);
                    if (retainedIntent.State.Sha256 != intent || original != plan.CurrentDisk || prior.ReadCurrentState() != prior.State)
                        throw new IOException("The durable intent or exact escrowed original changed.");
                    RequireOtherOwnersClear(Path.Combine(backup.Path, FirstSavePriorEscrow), budget.Token);
                    RequireSource(budget.Token);
                    if (output.Find(scope.Edit.FileName) == ClosedStepAct.Identity(reservation.Identity))
                    {
                        using var parked = output.Open(scope.Edit.FileName);
                        if (State(parked) != reservation)
                            throw new IOException("The reservation bytes changed and will be preserved.");
                        parked.MoveNoReplace(backup, FirstSaveParkedReservation);
                    }
                    _ = RequireVacant(output, scope.Edit.FileName);
                    RequireSource(budget.Token);
                    if (prior.ReadCurrentState() != prior.State)
                        throw new IOException("The escrowed original changed before compensation.");
                    prior.MoveNoReplace(output, scope.Edit.FileName);
                    if (output.Find(scope.Edit.FileName) != ClosedStepAct.Identity(original.Identity) ||
                        prior.ReadCurrentState() != prior.State)
                        throw new IOException("The exact original file could not be observed back at its prior path.");
                    RequireSource(budget.Token);
                    report(new("firstSaveCompensated", scope.Edit.Destination,
                        "Returned the exact prior file without replacing a competing object. The original untitled window still matches."));
                }
                catch (Exception error) when (FirstSaveInspectionFailure(error))
                {
                    report(new("firstSaveCompensationBlocked", scope.Edit.Destination,
                        $"The prior file is retained at its observed escrow unless reported otherwise. {error.Message}"));
                }
            }

            void RequireBystanders(UiDocument changed)
            {
                var current = ObserveFirstSaveWindows(app, ui);
                if (ui.Active(app) != changed || !current.Any(item => item.Document == changed) ||
                    !SameWindowState(bystanders, current.Where(item => item.Document.Identity != changed.Identity)))
                    throw new IOException("A bystander or the exact first-save window changed during the operation.");
            }

            void RequireUnchangedBystanders()
            {
                cancel.ThrowIfCancellationRequested();
                if (!SameWindowState(bystanders, ObserveFirstSaveWindows(app, ui)))
                    throw new IOException("A bystander changed after the exact source closed. Keep the retained archives.");
            }

            void RequireDestination(FirstSaveArchive? ancestor = null)
            {
                if (RequireFirstSaveDestination(scope, output, ancestor) != plan.CurrentDisk)
                    throw new IOException("The exact first-save destination changed after approval.");
            }

            void RequireOtherOwnersClear(string? escrow = null, CancellationToken? work = null) =>
                WritePreflight.RequireOtherSessionsClear(instance, escrow is null ? [scope.Edit.Destination] : [scope.Edit.Destination, escrow],
                    scope.Edit.OutputFolder, work ?? cancel, inspectOutputFiles: false);

            void RequireRestoredDestination(FirstSavePreviousDestination? previous, OutputDirectory.OutputFile? file)
            {
                if (previous is null)
                    _ = RequireVacant(output, scope.Edit.FileName);
                else if (file is null || State(file) != previous.Original ||
                    file.ReadCurrentState() != file.State ||
                    output.Find(scope.Edit.FileName) != ClosedStepAct.Identity(previous.Original.Identity))
                    throw new IOException("The original closed file is no longer at its approved path.");
            }

            FirstSavePreviousDestination CapturePriorDestination(OutputDirectory.OutputFile prior)
            {
                RequireSource();
                var existing = State(prior);
                if (existing != plan.CurrentDisk)
                    throw new IOException("The existing closed first-save destination changed after approval.");
                RequireNoPriorReferences(app, scope.Edit.Destination);
                var retained = Path.Combine(backup.Path, FirstSavePriorCopy);
                prior.CopyBackup(retained);
                var copy = ReadFile(backup, FirstSavePriorCopy);
                if (copy.Identity == existing.Identity || !FirstSaveSameBytes(existing, copy))
                    throw new IOException("The independent backup of the original file could not be verified.");
                UsePrivate(retained, initial, model =>
                {
                    var sample = ReadFirstSaveSample(model, cancel);
                    if (sample.Dirty)
                        throw new IOException("The closed destination backup was not clean when independently opened.");
                    return sample;
                });
                return new(existing, copy);
            }

            FirstSavePreviousDestination CopyPriorDestination(OutputDirectory history, FirstSavePreviousDestination previous)
            {
                using var retained = history.OpenForBackup(FirstSavePriorCopy);
                if (State(retained) != previous.Copy)
                    throw new IOException("The independent prior-destination archive changed.");
                retained.CopyBackup(Path.Combine(backup.Path, FirstSavePriorCopy));
                var copy = ReadFile(backup, FirstSavePriorCopy);
                if (copy.Identity == previous.Copy.Identity || !FirstSaveSameBytes(copy, previous.Original))
                    throw new IOException("The staged prior-destination archive differs from its validated original.");
                return previous with { Copy = copy };
            }

            OutputDirectory.OutputFile? PinPriorBackup(FirstSavePreviousDestination? previous)
            {
                if (previous is null)
                    return null;
                var file = backup.OpenForBackup(FirstSavePriorCopy);
                if (State(file) != previous.Copy)
                {
                    file.Dispose();
                    throw new IOException("The separately retained original destination changed before displacement.");
                }
                return file;
            }

            string RecordIntent(FirstSavePreviousDestination previous, FirstSaveOriginal original,
                WriteFileState? reservation = null, WriteFileState? displacedLive = null)
            {
                backup.RequireCurrent();
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    request.ChangeId, request.PlanHash, Plan = plan, PriorDestination = previous,
                    OriginalLive = original, Reservation = reservation, DisplacedLive = displacedLive,
                }, JsonSerializerOptions.Web);
                AtomicFile.Write(Path.Combine(backup.Path, FirstSaveIntent), bytes, flushToDisk: true);
                var digest = Convert.ToHexString(SHA256.HashData(bytes));
                if (ReadFile(backup, FirstSaveIntent).Sha256 != digest)
                    throw new IOException("The flushed first-save intent could not be verified.");
                return digest;
            }

            void VerifyPublication(WriteFileState expected, FileWriteObservation observer)
            {
                if (observer.Verify(cancel).Count != 0 || FingerprintFirstSaveOutput(output, scope.Edit.FileName) != expected)
                    throw new IOException("The published native file changed during verification.");
            }

            FirstSaveOriginal CaptureOriginal(ModelDoc2 part, Sampled expected, WindowState[] windows)
            {
                var native = Path.Combine(backup.Path, FirstSaveNative);
                var template = Path.Combine(backup.Path, FirstSaveTemplate);
                RequireSource();
                SaveCopy(part, native);
                var nativeState = ReadFile(backup, FirstSaveNative);
                UsePrivate(native, windows, copy =>
                {
                    var persisted = ReadFirstSaveSample(copy, cancel);
                    if (persisted.Content != expected.Content)
                        throw new IOException("The native backup does not preserve the approved untitled content.");
                    cancel.ThrowIfCancellationRequested();
                    SaveCopy(copy, template);
                    return persisted;
                });
                var templateState = ReadFile(backup, FirstSaveTemplate);
                RehearseUntitled(template, windows, expected.Content);
                if (ReadFile(backup, FirstSaveNative) != nativeState || ReadFile(backup, FirstSaveTemplate) != templateState)
                    throw new IOException("The original native or template backup changed.");
                return new(nativeState, templateState);
            }

            void RehearseUntitled(string template, WindowState[] windows, string expected)
            {
                RequireWindows(windows);
                var previous = windows.Select(item => item.Document).ToArray();
                var active = ui.Active(app);
                var rehearsal = OpenNew(app, ui, template, previous);
                try
                {
                    InspectPrivate(rehearsal, previous, active, template, model =>
                    {
                        var persisted = ReadFirstSaveSample(model, cancel);
                        if (persisted.Content != expected)
                            throw new IOException("The original untitled content did not rehearse from its recovery template.");
                        return persisted;
                    });
                }
                finally { ComObjects.Release(rehearsal); }
            }

            FirstSaveLine? RehearseSavedReplay(ModelDoc2 part, WriteFileState expectedDisk, WindowState[] windows, Sampled expected)
            {
                var sourceSketches = LivePartStructure.Capture(part, cancel, requireUnconstrained: true).Features;
                var copyPath = StagePrivate(scope.Edit.Destination, expectedDisk, "verify-later-live");
                FirstSaveLine? replay = null;
                UsePrivate(copyPath, windows, copy =>
                {
                    if (expected.Dirty)
                    {
                        var savedSketches = LivePartStructure.Capture(copy, cancel, requireUnconstrained: true).Features;
                        replay = ReadFirstSaveLine(part, sourceSketches, savedSketches);
                        int error = 0;
                        if (copy.IsOpenedReadOnly())
                            throw new IOException("The private replay rehearsal is read-only.");
                        ResolveCloseTitle(Inventory(app, ui), ui.Identify(copy));
                        var activated = app.ActivateDoc3(copy.GetTitle(), false,
                            (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref error);
                        try
                        {
                            if (activated is not ModelDoc2 active || ui.Identify(active) != ui.Identify(copy) || error != 0)
                                throw new IOException("The private replay copy could not become the exact active rehearsal part.");
                            AddFirstSaveLine(copy, replay);
                        }
                        finally { ComObjects.Release(activated); }
                    }
                    var replayed = ReadFirstSaveSample(copy, cancel);
                    if (replayed.Content != expected.Content || replayed.Dirty != expected.Dirty)
                        throw new IOException("The later edit cannot be exactly reproduced by the permitted single-line sketch replay.");
                    return replayed;
                }, writable: expected.Dirty);
                return replay;
            }

            void UsePrivate(string path, WindowState[] before, Func<ModelDoc2, Sampled> evaluate, bool writable = false)
            {
                RequireWindows(before);
                int errors = 0, warnings = 0;
                var options = swOpenDocOptions_e.swOpenDocOptions_Silent |
                    (writable ? 0 : swOpenDocOptions_e.swOpenDocOptions_ReadOnly);
                var active = ui.Active(app);
                var opened = app.OpenDoc6(path, Part, (int)options,
                    "Default", ref errors, ref warnings);
                try
                {
                    if (opened is not ModelDoc2 copy || !PathIdentity.Comparer.Equals(copy.GetPathName(), path) ||
                        copy.IsOpenedReadOnly() == writable || errors != 0 || warnings != 0)
                        throw new IOException($"Independent native reopen failed ({errors}/{warnings}).");
                    var identity = ui.Identify(copy);
                    var previous = before.Select(item => item.Document).ToArray();
                    if (previous.Any(item => item.Identity == identity.Identity) ||
                        !SameInventory(previous.Append(identity), Inventory(app, ui)))
                        throw new IOException("The private native open did not return a distinct verified part.");
                    InspectPrivate(copy, previous, active, path, evaluate);
                }
                finally { ComObjects.Release(opened); }
            }

            void InspectPrivate(ModelDoc2 modelToInspect, UiDocument[] previous, UiDocument? active, string path,
                Func<ModelDoc2, Sampled> evaluate)
            {
                var identity = ui.Identify(modelToInspect).Identity;
                Sampled observed;
                try { observed = evaluate(modelToInspect); }
                catch (Exception error) when (FirstSaveInspectionFailure(error))
                {
                    try
                    {
                        RequireHold();
                        ReleasePrivate(ReadFirstSaveSample(modelToInspect, cancel));
                    }
                    catch (Exception cleanup) when (FirstSaveInspectionFailure(cleanup))
                    {
                        throw new IOException($"Private first-save window for '{path}' could not be safely cleaned up. " +
                            $"Keep its current window. {error.Message} {cleanup.Message}", error);
                    }
                    throw;
                }
                ReleasePrivate(observed);

                void ReleasePrivate(Sampled state)
                {
                    var current = ui.Identify(modelToInspect);
                    if (current.Identity != identity)
                        throw new IOException("The private model identity changed.");
                    CloseExact(app, ui, current, previous, () =>
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (ui.Identify(modelToInspect) != current || ReadFirstSaveSample(modelToInspect, cancel) != state)
                            throw new IOException("The private model changed before cleanup. Keep its current window.");
                    });
                    if (active is null || ui.Active(app) == active)
                        return;
                    ResolveCloseTitle(Inventory(app, ui), active);
                    var errors = 0;
                    var reactivated = app.ActivateDoc3(active.Title, false,
                        (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors);
                    try
                    {
                        if (reactivated is not ModelDoc2 reloaded || ui.Identify(reloaded) != active || errors != 0)
                            throw new IOException("The previous active part could not be safely restored.");
                    }
                    finally { ComObjects.Release(reactivated); }
                }
            }

            void RequireWindows(WindowState[] expected)
            {
                cancel.ThrowIfCancellationRequested();
                if (!SameWindowState(expected, ObserveFirstSaveWindows(app, ui)))
                    throw new IOException("The exact open windows changed before private first-save verification.");
            }

            string StagePrivate(string path, WriteFileState expected, string prefix)
            {
                var leaf = $"{prefix}-{Guid.NewGuid():N}.SLDPRT";
                var copy = Path.Combine(backup.Path, leaf);
                backup.RequireCurrent();
                ClosedPartSnapshot.Copy(path, copy);
                if (!FirstSaveSameBytes(ReadFile(backup, leaf), expected))
                    throw new IOException("The private native verification copy differs from the approved file.");
                return copy;
            }

            FirstSaveOriginal CopyOriginal(FirstSaveWriteScope bound, FirstSaveArchive ancestor)
            {
                using var history = ClosedFileSetRecovery.OpenGroup(data, bound.PriorChangeId!);
                ClosedPartSnapshot.Copy(Path.Combine(history.Path, FirstSaveNative), Path.Combine(backup.Path, FirstSaveNative));
                ClosedPartSnapshot.Copy(Path.Combine(history.Path, FirstSaveTemplate), Path.Combine(backup.Path, FirstSaveTemplate));
                var native = ReadFile(backup, FirstSaveNative);
                var template = ReadFile(backup, FirstSaveTemplate);
                if (!FirstSaveSameBytes(native, ancestor.OriginalNative) || !FirstSaveSameBytes(template, ancestor.OriginalTemplate))
                    throw new IOException("The original recovery artifacts changed while staging.");
                return new(native, template);
            }


        }

        void RequireHold()
        {
            cancel.ThrowIfCancellationRequested();
            if (!holding())
                throw new IOException("First-save window and file transitions require the active SolidWorks input hold.");
        }

        FileWriteObservation FirstSaveObserver(string path)
        {
            var observation = FileWriteObservation.Arm([path], cancel);
            try { observation.CaptureBaseline(cancel); }
            catch { observation.Dispose(); throw; }
            return observation;
        }

        static void ReportOptional(Action inspect)
        {
            try { inspect(); }
            catch (Exception error) when (FirstSaveInspectionFailure(error)) { }
        }
    }

    private static JsonObject RecordFirstSave(FirstSaveWriteRequest request, OutputDirectory backup, OutputDirectory output,
        ModelDoc2 result, UiDocument document, FirstSaveArchive manifest, bool sameWindow,
        OutputDirectory.OutputFile? previousFile)
    {
        var scope = request.Plan.Scope;
        var untitled = scope.Direction is FirstSaveDirection.RestoreUntitled or FirstSaveDirection.ResumeUntitled;
        using var previousCopy = manifest.PreviousDestination is null ? null : backup.OpenForBackup(FirstSavePriorCopy);
        if (manifest.PreviousDestination is { } prior)
        {
            if (previousFile is null || previousCopy is null || State(previousFile) != prior.Original ||
                State(previousCopy) != prior.Copy ||
                (untitled ? output.Find(scope.Edit.FileName) :
                    backup.Find(FirstSavePriorEscrow)) != ClosedStepAct.Identity(prior.Original.Identity))
                throw new IOException("The verified original file or its independent prior-destination archive changed.");
        }
        var body = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonSerializerOptions.Web);
        var digest = Convert.ToHexString(SHA256.HashData(body));
        AtomicFile.Write(Path.Combine(backup.Path, FirstSaveManifest), body, flushToDisk: true);
        if (ReadFile(backup, FirstSaveManifest).Sha256 != digest ||
            ReadFile(backup, FirstSaveNative) != manifest.OriginalNative || ReadFile(backup, FirstSaveTemplate) != manifest.OriginalTemplate ||
            (manifest.DisplacedLive is not null && ReadFile(backup, FirstSaveLater) != manifest.DisplacedLive))
            throw new IOException("The sealed first-save backup differs from the retained artifacts.");
        if (scope.PriorLease is { } old && _firstSaveLeases?.Remove(old, out var retired) == true)
            Marshal.Release(retired.Pointer);
        var token = Guid.NewGuid();
        (_firstSaveLeases ??= []).Add(token, new(request.ChangeId, scope.Instance, scope.Direction, digest,
            Marshal.GetIUnknownForObject(result)));
        var receipt = new JsonObject
        {
            ["summary"] = sameWindow ? "Saved the exact untitled part in its existing window." :
                "Verified the destination and the new visible successor window.",
            ["stage"] = "verified", ["changeId"] = request.ChangeId, ["planHash"] = request.PlanHash,
            ["title"] = document.Title, ["path"] = document.Path, ["destination"] = scope.Edit.Destination,
            ["sameWindow"] = sameWindow, ["lease"] = token, ["manifestSha256"] = digest,
        };
        if (manifest.PreviousDestination is { } previous)
        {
            receipt["priorDestinationSha256"] = previous.Original.Sha256;
            receipt["priorDestinationArchive"] = Path.Combine(backup.Path, FirstSavePriorCopy);
            receipt["priorDestinationLocation"] = untitled
                ? scope.Edit.Destination : Path.Combine(backup.Path, FirstSavePriorEscrow);
        }
        return receipt;
    }

    private static bool FirstSaveSameBytes(WriteFileState state, WriteFileState other) =>
        state.Length == other.Length && state.Sha256 == other.Sha256;

    private static bool FirstSaveInspectionFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidOperationException or
            COMException or System.ComponentModel.Win32Exception or OperationCanceledException;

    private static string DescribeFirstSaveFile(WriteFileState state) =>
        $"SHA-256 {state.Sha256}, native ID {state.Identity.Volume}:{state.Identity.Low}:{state.Identity.High}";

#if HOLD_OFF_PROBE && FIRST_SAVE_OVERWRITE_CANDIDATE
    [ThreadStatic] private static FirstSaveFault? _firstSaveFault;

    internal static JsonObject ArmFirstSaveFault(AttachedInstance instance, JsonElement payload, CancellationToken cancel)
    {
        var args = new Payload(payload, "armFirstSaveFault");
        var mode = args.OptionalChoice("armFirstSaveFault", "reserved", "reserved", "takeover", "after-save", "after-release");
        var title = args.RequiredString("targetTitle");
        var directory = args.RequiredString("outputFolder");
        var digest = args.RequiredString("priorSha256");
        var sourceTitle = args.OptionalString("sourceTitle");
        var prior = args.OptionalString("priorChangeId");
        var priorLease = args.OptionalString("priorLease");
        var priorSeal = args.OptionalString("priorManifestHash");
        args.RejectUnknown();
        var name = Path.GetFileName(directory);
        const string prefix = "disposable-output-";
        if (!PathIdentity.Comparer.Equals(Path.GetDirectoryName(directory), @"C:\SwAgentBuild\e2-first-save-overwrite") ||
            !name.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(name[prefix.Length..], "N", out _) ||
            digest.Length != 64 || !digest.All(char.IsAsciiHexDigit))
            throw new IOException("The exact disposable overwrite output folder and prior fingerprint are required.");
        const string leaf = "first-saved.SLDPRT";
        var release = mode == "after-release";
        var lease = Guid.Empty;
        if (release ? sourceTitle is null || prior is null || priorSeal is null ||
            !Guid.TryParseExact(priorLease, "D", out lease) || lease == Guid.Empty :
            sourceTitle is not null || prior is not null || priorSeal is not null || priorLease is not null)
            throw new IOException("The selected interruption does not match its exact first-save predecessor.");
        var edit = new UntitledPartFirstSave(sourceTitle ?? title, directory, leaf, Overwrite: true);
        var scope = new FirstSaveWriteScope(new(instance.Pid, instance.Started), edit,
            release ? FirstSaveDirection.RestoreUntitled : FirstSaveDirection.Save, prior, release ? lease : null, priorSeal);
        var app = CheckFirstSaveInstance(scope, instance);
        using var output = OutputDirectory.Pin(directory, FileObjectIdentity.ReadDirectory(directory));
        using var original = release ? null : output.OpenForBackup(leaf);
        var captured = original is null ? FingerprintFirstSaveOutput(output, leaf) : State(original);
        using var ui = new UiDocumentScope();
        if (captured.Sha256 != digest || ObserveFirstSaveWindows(app, ui) is not [var sole] ||
            sole.Document.Title != title || sole.Dirty == release)
            throw new IOException("The exact output or sole disposable fixture changed.");
        return VisitFirstSaveTarget(app, scope, ui, binding: null, model =>
        {
            _ = ReadFirstSaveSample(model, cancel);
            _firstSaveFault = new(scope, captured, mode, System.Diagnostics.Stopwatch.GetTimestamp());
            return new JsonObject { ["armed"] = mode, ["originalSha256"] = digest };
        });
    }

    private static void HitFirstSaveFault(string checkpoint, FirstSaveWriteScope scope, FirstSaveWritePlan plan,
        OutputDirectory backup, OutputDirectory output)
    {
        if (_firstSaveFault is not { } fault || fault.Scope != scope || fault.Original != plan.CurrentDisk ||
            System.Diagnostics.Stopwatch.GetElapsedTime(fault.Armed) > TimeSpan.FromMinutes(3) ||
            checkpoint != (fault.Mode switch
            {
                "takeover" => "displaced",
                "after-save" => "saved",
                "after-release" => "released",
                _ => "reserved",
            }))
            return;
        _firstSaveFault = null;
        if (fault.Mode == "takeover")
        {
            const string testLeaf = "simulated-competing-destination.SLDPRT";
            using var known = backup.OpenForBackup(FirstSavePriorCopy);
            known.CopyBackup(Path.Combine(backup.Path, testLeaf));
            using var contender = backup.Open(testLeaf);
            if (!FirstSaveSameBytes(State(contender), fault.Original) || State(contender).Identity == fault.Original.Identity)
                throw new IOException("The controlled competing file could not be independently established.");
            contender.MoveNoReplace(output, scope.Edit.FileName);
        }
        throw new IOException($"Injected overwrite fixture interruption after {checkpoint} ({fault.Mode}).");
    }

    private sealed record FirstSaveFault(FirstSaveWriteScope Scope, WriteFileState Original, string Mode, long Armed);
#endif

#if HOLD_OFF_PROBE && CREATED_PART_WRITE_CANDIDATE && FIRST_SAVE_WRITE_CANDIDATE
    [ThreadStatic] private static (Guid Token, WriteFileState File)? _firstSaveTakeover;

    internal static JsonObject FirstSavePublicFixture(AttachedInstance instance, DataRoot data,
        JsonElement payload, CancellationToken cancel)
    {
        var args = new Payload(payload, "firstSavePublicFixture");
        var action = args.OptionalChoice("firstSavePublicFixture", "sample", "sample", "edit", "occupy", "release");
        var token = Guid.ParseExact(args.RequiredString("lease"), "D");
        var changeId = args.RequiredString("changeId");
        args.RejectUnknown();
        if (_firstSaveLeases is null || !_firstSaveLeases.TryGetValue(token, out var lease) ||
            lease.ChangeId != changeId || lease.Instance != new InstanceRef(instance.Pid, instance.Started))
            throw new IOException("The exact receipt-owned first-save fixture is unavailable.");
        var app = (ISldWorks)instance.App;
        var docs = ComObjects.AsArray(app.GetDocuments());
        try
        {
            var model = docs.OfType<ModelDoc2>().SingleOrDefault(item => MatchesFirstSavePointer(item, lease.Pointer));
            if (model is null || model is not PartDoc part || !model.Visible)
                throw new IOException("The exact receipt-owned first-save fixture is closed.");
            using var ui = new UiDocumentScope();
            var identity = ui.Identify(model);
            if (action is "occupy" or "release")
                return TakeoverFixture(action, identity, lease, token, data);
            if (action == "edit")
            {
                if (lease.Direction != FirstSaveDirection.Save || identity.Path.Length == 0 || ui.Active(app) != identity ||
                    model.GetSaveFlag() || InteractivePrecheck.FindBusy(app, instance.Pid) is not null)
                    throw new IOException("Only the active, clean first-saved fixture may receive the controlled later edit.");
                CreatedPartProbe.AddSketch(model, "AfterFirstSaveSketch", 0.041);
            }
            var state = ReadFirstSaveSample(model, cancel);
            var later = part.FeatureByName("AfterFirstSaveSketch");
            try
            {
                return JsonSerializer.SerializeToNode(new
                {
                    identity.Path, identity.Title, state,
                    disk = identity.Path.Length == 0 ? null : LivePartWritePreflight.ReadFile(identity.Path),
                    firstSketchMetres = CreatedPartProbe.SketchLength(model, "FirstSketch"),
                    laterSketchMetres = CreatedPartProbe.SketchLength(model, "LaterSketch"),
                    afterFirstSaveMetres = later is null ? (double?)null : CreatedPartProbe.SketchLength(model, "AfterFirstSaveSketch"),
                }, JsonSerializerOptions.Web)!.AsObject();
            }
            finally { ComObjects.Release(later); }
        }
        finally
        {
            foreach (var item in docs)
                ComObjects.Release(item);
        }
    }

    private static JsonObject TakeoverFixture(string action, UiDocument model, FirstSaveLease lease, Guid token, DataRoot data)
    {
        if (lease.Direction != FirstSaveDirection.RestoreUntitled || model.Path.Length != 0)
            throw new IOException("The takeover fixture requires the exact recovered untitled model.");
        using var history = ClosedFileSetRecovery.OpenGroup(data, lease.ChangeId);
        using var manifestPin = history.OpenForBackup(FirstSaveManifest);
        if (manifestPin.State.Sha256 != lease.Seal || manifestPin.State.Length > 16_384)
            throw new IOException("The exact fixture archive could not be verified.");
        var archive = JsonSerializer.Deserialize<FirstSaveArchive>(
            File.ReadAllBytes(Path.Combine(history.Path, FirstSaveManifest)), JsonSerializerOptions.Web);
        var folder = archive is null ? null : Path.GetDirectoryName(archive.Destination);
        var name = folder is null ? "" : Path.GetFileName(folder);
        const string prefix = "attended-";
        if (archive is null || archive.ChangeId != lease.ChangeId || folder is null ||
            !PathIdentity.Comparer.Equals(Path.GetDirectoryName(folder), @"C:\SwAgentBuild\e2-public-first-save-candidate") ||
            !name.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(name[prefix.Length..], "N", out _))
            throw new IOException("The takeover fixture may only use the approved disposable test output folder.");
        var fileName = Path.GetFileName(archive.Destination);
        using var output = OutputDirectory.Pin(folder, FileObjectIdentity.ReadDirectory(folder));
        const string witness = "destination-takeover-test.SLDPRT";
        if (action == "occupy")
        {
            if (_firstSaveTakeover is not null)
                throw new IOException("A previous takeover test artifact still needs inspection.");
            _ = RequireVacant(output, fileName);
            if (ReadFile(history, FirstSaveNative) != archive.OriginalNative)
                throw new IOException("The test's source archive differs from its seal.");
            ClosedPartSnapshot.Copy(Path.Combine(history.Path, FirstSaveNative), Path.Combine(history.Path, witness));
            using var source = history.Open(witness);
            var expected = State(source);
            if (!FirstSaveSameBytes(expected, archive.OriginalNative))
                throw new IOException("The test's takeover artifact could not be verified.");
            source.MoveNoReplace(output, fileName);
            _firstSaveTakeover = (token, expected);
            return new JsonObject { ["occupied"] = true, ["sha256"] = expected.Sha256 };
        }
        if (_firstSaveTakeover is not { } known || known.Token != token)
            throw new IOException("No exact same-worker takeover artifact is available to release.");
        using (var source = output.Open(fileName))
        {
            if (State(source) != known.File)
                throw new IOException("The occupied destination changed. Keep its current content.");
            source.MoveNoReplace(history, witness);
        }
        _ = RequireVacant(output, fileName);
        _firstSaveTakeover = null;
        return new JsonObject { ["released"] = true, ["sha256"] = known.File.Sha256 };
    }
#endif

    private static Sampled ReadFirstSaveSample(ModelDoc2 model, CancellationToken cancel)
    {
        var extension = model.Extension;
        try
        {
            if (extension.GetAnnotationCount() != 0 || extension.GetAttachmentCount() != 0 ||
                extension.GetOLEObjectCount((int)swOleObjectOptions_e.swOleObjectOptions_GetAll) != 0 ||
                extension.HasDesignTable())
                throw new IOException("First save cannot verify annotations, attachments, embedded objects or a design table.");
        }
        finally { ComObjects.Release(extension); }
        return Sample(model, cancel);
    }

    private static ISldWorks CheckFirstSaveInstance(FirstSaveWriteScope scope, AttachedInstance instance)
    {
        var app = (ISldWorks)instance.App;
        if (scope.Instance != new InstanceRef(instance.Pid, instance.Started) || !StepRevisionQualification.AllowsCapability(app.RevisionNumber(), scope.RequiredCapability))
            throw new IOException("First save requires the bound SolidWorks 2026 SP0 generation.");
        return app;
    }

    private static WindowState[] ObserveFirstSaveWindows(ISldWorks app, UiDocumentScope ui)
    {
        var models = ComObjects.AsArray(app.GetDocuments());
        try
        {
            foreach (var item in models)
            {
                if (item is not ModelDoc2 model || model is not PartDoc || !model.Visible)
                    throw new IOException("First save requires visible standalone parts and no loaded parent or drawing.");
                var extension = model.Extension;
                try
                {
                    if (extension.ListExternalFileReferencesCount() != 0 ||
                        ComObjects.AsStrings(extension.GetDependencies(false, false, false, true, false)).Length != 0)
                        throw new IOException("A visible model has dependencies outside the first-save candidate.");
                }
                finally { ComObjects.Release(extension); }
            }
            return ReadWindowState(app, ui);
        }
        finally
        {
            foreach (var item in models)
                ComObjects.Release(item);
        }
    }

    private static T VisitFirstSaveTarget<T>(ISldWorks app, FirstSaveWriteScope scope, UiDocumentScope ui, nint? binding,
        Func<ModelDoc2, T> use)
    {
        if (scope.Direction != FirstSaveDirection.Save)
        {
            var expectedDirection = scope.Direction == FirstSaveDirection.RestoreUntitled
                ? FirstSaveDirection.Save : FirstSaveDirection.RestoreUntitled;
            if (_firstSaveLeases is null || !_firstSaveLeases.TryGetValue(scope.PriorLease!.Value, out var lease) ||
                lease.ChangeId != scope.PriorChangeId || lease.Instance != scope.Instance ||
                (lease.Direction != expectedDirection &&
                 !(scope.Direction == FirstSaveDirection.RestoreSaved && lease.Direction == FirstSaveDirection.ResumeUntitled)) ||
                lease.Seal != scope.PriorManifestHash)
                throw new IOException("The exact first-save lease was lost or consumed. Keep the current windows and retained archives.");
            if (binding is { } approved && approved != lease.Pointer)
                throw new IOException("The live first-save identity changed after approval.");
            binding = lease.Pointer;
        }
        var models = ComObjects.AsArray(app.GetDocuments());
        try
        {
            var matches = models.OfType<ModelDoc2>().Where(model => model is PartDoc && model.Visible &&
                !model.IsOpenedReadOnly() && (binding is { } token ? MatchesFirstSavePointer(model, token) :
                    string.Equals(model.GetTitle(), scope.Edit.Title, StringComparison.OrdinalIgnoreCase))).ToArray();
            if (matches is not [var document] || ui.Active(app) != ui.Identify(document) ||
                (scope.Direction == FirstSaveDirection.RestoreUntitled
                    ? !PathIdentity.Comparer.Equals(document.GetPathName(), scope.Edit.Destination)
                    : document.GetPathName().Length != 0))
                throw new IOException("The exact first-save part must still be visible, writable, active and correctly identified.");
            return use(document);
        }
        finally
        {
            foreach (var item in models)
                ComObjects.Release(item);
        }
    }

    private static bool MatchesFirstSavePointer(ModelDoc2 model, nint expected)
    {
        var pointer = Marshal.GetIUnknownForObject(model);
        try { return pointer == expected; }
        finally { Marshal.Release(pointer); }
    }

    private static void RetireClosedFirstSaveLeases(ISldWorks app, InstanceRef instance)
    {
        if (_firstSaveLeases is not { Count: > 0 } leases)
            return;
        var documents = ComObjects.AsArray(app.GetDocuments());
        try
        {
            var open = documents.OfType<ModelDoc2>().ToArray();
            foreach (var (id, lease) in leases.ToArray())
            {
                if (lease.Instance == instance && open.Any(model => MatchesFirstSavePointer(model, lease.Pointer)))
                    continue;
                leases.Remove(id);
                Marshal.Release(lease.Pointer);
            }
        }
        finally
        {
            foreach (var document in documents)
                ComObjects.Release(document);
        }
    }

    private static void RequireFirstSaveName(FirstSaveWriteScope scope, WindowState[] windows, UiDocument source)
    {
        ResolveCloseTitle(windows.Select(item => item.Document).ToArray(), source);
        var alias = Path.GetFileNameWithoutExtension(scope.Edit.FileName);
        if (windows.Any(item => item.Document.Identity != source.Identity &&
            (PathIdentity.Comparer.Equals(Path.GetFileNameWithoutExtension(item.Document.Title), alias) ||
             PathIdentity.Comparer.Equals(Path.GetFileNameWithoutExtension(item.Document.Path), alias))))
            throw new IOException("An open bystander already uses the approved saved title.");
    }

    private static WriteFileState? RequireFirstSaveDestination(FirstSaveWriteScope scope, OutputDirectory folder, FirstSaveArchive? ancestor)
    {
        if (scope.Direction == FirstSaveDirection.RestoreUntitled)
        {
            var saved = FingerprintFirstSaveOutput(folder, scope.Edit.FileName);
            if (saved != ancestor?.SavedDisk)
                throw new IOException("The saved destination changed since first save. User changes are preserved.");
            return saved;
        }
        if (!scope.Edit.Overwrite)
            return RequireVacant(folder, scope.Edit.FileName);
        using var closed = folder.OpenForBackup(scope.Edit.FileName);
        var observed = State(closed);
        if (ancestor is not null && observed != ancestor.PreviousDestination?.Original)
            throw new IOException("The previously restored closed destination changed. User changes are preserved.");
        return observed;
    }

    private static void RequireNoPriorReferences(ISldWorks app, string path)
    {
        if (app.GetDocumentDependencies2(path, true, false, false) is not (null or object[] { Length: 0 }) ||
            app.GetDocumentDependencies2(path, true, true, false) is not (null or object[] { Length: 0 }))
            throw new IOException("The existing closed destination has references outside the first-save profile.");
    }

    private static WriteFileState? RequireVacant(OutputDirectory folder, string leaf)
    {
        if (folder.Find(leaf) is not null || Path.Exists(Path.Combine(folder.Path, leaf)))
            throw new IOException("The approved first-save destination has been occupied. Its current content is preserved.");
        return null;
    }

    private static WriteFileState FingerprintFirstSaveOutput(OutputDirectory folder, string leaf)
    {
        folder.RequireCurrent();
        var actual = LivePartWritePreflight.ReadFile(Path.Combine(folder.Path, leaf));
        if (folder.Find(leaf) != ClosedStepAct.Identity(actual.Identity))
            throw new IOException("The saved file no longer occupies its approved name.");
        return actual;
    }

    private static FirstSaveArchive FirstSavePrior(FirstSaveWriteScope scope, DataRoot data, bool requireEscrowRead = true,
        bool requirePriorEscrowRead = true)
    {
        using var directory = ClosedFileSetRecovery.OpenGroup(data, scope.PriorChangeId!);
        using var pin = directory.OpenForBackup(FirstSaveManifest);
        if (pin.State.Length > 16_384 || pin.State.Sha256 != scope.PriorManifestHash)
            throw new IOException("The first-save archive differs from its durable receipt.");
        var manifest = JsonSerializer.Deserialize<FirstSaveArchive>(File.ReadAllBytes(Path.Combine(directory.Path, FirstSaveManifest)),
            JsonSerializerOptions.Web);
        if (manifest is null || manifest.ChangeId != scope.PriorChangeId ||
            !PathIdentity.Comparer.Equals(manifest.Destination, scope.Edit.Destination) ||
            ReadFile(directory, FirstSaveNative) != manifest.OriginalNative ||
            ReadFile(directory, FirstSaveTemplate) != manifest.OriginalTemplate ||
            scope.Edit.Overwrite != (manifest.PreviousDestination is not null) ||
            (manifest.PreviousDestination is { } previous &&
                (ReadFile(directory, FirstSavePriorCopy) != previous.Copy ||
                 previous.Copy.Identity == previous.Original.Identity || !FirstSaveSameBytes(previous.Copy, previous.Original) ||
                 scope.Direction == FirstSaveDirection.RestoreUntitled && requirePriorEscrowRead &&
                 ReadFile(directory, FirstSavePriorEscrow) != previous.Original)) ||
            (scope.Direction == FirstSaveDirection.RestoreSaved &&
                (manifest.DisplacedLive is null || ReadFile(directory, FirstSaveLater) != manifest.DisplacedLive ||
                 requireEscrowRead && ReadFile(directory, FirstSaveSaved) != manifest.SavedDisk)))
            throw new IOException("The sealed first-save archive no longer matches its original files.");
        return manifest;
    }

    private static void SaveFirstTime(ModelDoc2 model, string path)
    {
        var extension = model.Extension;
        try
        {
            int errors = 0, warnings = 0;
            bool saved = extension.SaveAs3(path, 0, (int)swSaveAsOptions_e.swSaveAsOptions_Silent,
                null, null, ref errors, ref warnings);
            if (!saved || errors != 0 || warnings != 0)
                throw new IOException($"SOLIDWORKS reported first-save failure (errors {errors}, warnings {warnings}).");
        }
        finally { ComObjects.Release(extension); }
    }

    private static ModelDoc2? OpenSaved(ISldWorks app, string path, out int errors, out int warnings)
    {
        errors = 0;
        warnings = 0;
        return app.OpenDoc6(path, Part, (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "Default", ref errors, ref warnings);
    }

    private static FirstSaveLine ReadFirstSaveLine(ModelDoc2 model, string[] liveFeatures, string[] savedFeatures)
    {
        const string prefix = "0|";
        const string suffix = "|3DProfileFeature";
        var added = liveFeatures.Except(savedFeatures, StringComparer.Ordinal).ToArray();
        if (added is not [var row] || !row.StartsWith(prefix, StringComparison.Ordinal) ||
            !row.EndsWith(suffix, StringComparison.Ordinal) || row.Length <= prefix.Length + suffix.Length)
            throw new IOException("Only one later unconstrained 3D line sketch can be replayed by first-save restore.");
        var name = row[prefix.Length..^suffix.Length];
        var obj = ((PartDoc)model).FeatureByName(name);
        try
        {
            if (obj is not Feature feature)
                throw new IOException("The later 3D sketch could not be resolved.");
            var detail = feature.GetSpecificFeature2();
            try
            {
                var segments = detail is Sketch sketch ? ComObjects.AsArray(sketch.GetSketchSegments()) : [];
                try
                {
                    if (segments is not [SketchLine line] || line is not SketchSegment { ConstructionGeometry: false })
                        throw new IOException("Only one ordinary 3D sketch segment can be replayed.");
                    return new(name, ReadFirstSaveCoordinate(line.GetStartPoint2()), ReadFirstSaveCoordinate(line.GetEndPoint2()));
                }
                finally
                {
                    foreach (var segment in segments)
                        ComObjects.Release(segment);
                }
            }
            finally { ComObjects.Release(detail); }
        }
        finally { ComObjects.Release(obj); }
    }

    private static FirstSaveCoordinate ReadFirstSaveCoordinate(object? point)
    {
        try
        {
            if (point is not SketchPoint coordinate)
                throw new IOException("The later 3D sketch endpoint could not be read.");
            return new(coordinate.X, coordinate.Y, coordinate.Z);
        }
        finally { ComObjects.Release(point); }
    }

    private static void AddFirstSaveLine(ModelDoc2 model, FirstSaveLine replay)
    {
        model.ClearSelection2(true);
        var manager = model.SketchManager;
        try
        {
            manager.Insert3DSketch(true);
            try
            {
                manager.AddToDB = true;
                try
                {
                    var line = manager.CreateLine(replay.Start.X, replay.Start.Y, replay.Start.Z, replay.End.X, replay.End.Y, replay.End.Z);
                    if (line is null)
                        throw new IOException("Could not replay the exact 3D sketch line.");
                    ComObjects.Release(line);
                }
                finally { manager.AddToDB = false; }
            }
            finally { manager.Insert3DSketch(true); }
        }
        finally { ComObjects.Release(manager); }
        var feature = model.FeatureByPositionReverse(0);
        try
        {
            if (feature is not Feature sketch || sketch.GetTypeName2() != "3DProfileFeature")
                throw new IOException("The replayed 3D sketch was not observed.");
            sketch.Name = replay.Name;
        }
        finally { ComObjects.Release(feature); }
    }

    private static WriteFileState State(OutputDirectory.OutputFile file) =>
        new(StepOutputInventory.Wire(file.State.Identity), file.State.Length, file.State.Sha256);

    private sealed record FirstSaveOriginal(WriteFileState Native, WriteFileState Template);
    private sealed record FirstSaveCoordinate(double X, double Y, double Z);
    private sealed record FirstSaveLine(string Name, FirstSaveCoordinate Start, FirstSaveCoordinate End);
    private sealed record FirstSavePreviousDestination(WriteFileState Original, WriteFileState Copy);
    private sealed record FirstSaveArchive(string ChangeId, string Destination, string OriginalContent, bool OriginalDirty,
        WriteFileState OriginalNative, WriteFileState OriginalTemplate, WriteFileState SavedDisk, WriteFileState? DisplacedLive,
        FirstSaveLine? Replay, FirstSavePreviousDestination? PreviousDestination = null);
    private sealed record FirstSaveLease(string ChangeId, InstanceRef Instance, FirstSaveDirection Direction, string Seal, nint Pointer);
    private sealed record FirstSavePending(FirstSaveWritePlan Plan, nint Pointer, long At) : IDisposable
    {
        public void Dispose()
        {
            if (Pointer != 0)
                Marshal.Release(Pointer);
        }
    }
}
