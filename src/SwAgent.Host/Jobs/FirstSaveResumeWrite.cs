using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static partial class CreatedPartWrite
{
    private const string FirstSaveRelease = "first-save-released.json";
    [ThreadStatic] private static ReleasedFirstSave? _firstSaveReleased;

    private static void RecordFirstSaveRelease(FirstSaveWriteRequest request, OutputDirectory destination,
        OutputDirectory backup, FirstSaveOriginal original, FirstSavePreviousDestination previous,
        FirstSaveArchive ancestor, WriteFileState later, FirstSaveLine? replay)
    {
        var scope = request.Plan.Scope;
        _ = RequireVacant(destination, scope.Edit.FileName);
        if (ReadFile(backup, FirstSaveSaved) != ancestor.SavedDisk)
            throw new IOException("The exact replaced file is not at its expected release checkpoint.");
        var state = new FirstSaveArchive(request.ChangeId, scope.Edit.Destination, ancestor.OriginalContent,
            ancestor.OriginalDirty, original.Native, original.Template, ancestor.SavedDisk, later, replay, previous);
        var release = new FirstSaveReleaseState(request.ChangeId, request.PlanHash, scope.PriorChangeId!,
            scope.PriorManifestHash!, StepOutputInventory.Wire(backup.Identity), state);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(release, JsonSerializerOptions.Web);
        var seal = Convert.ToHexString(SHA256.HashData(bytes));
        backup.RequireCurrent();
        AtomicFile.Write(Path.Combine(backup.Path, FirstSaveRelease), bytes, flushToDisk: true);
        if (ReadFile(backup, FirstSaveRelease).Sha256 != seal)
            throw new IOException("The release checkpoint could not be verified.");
        _firstSaveReleased = new(request, release, seal);
    }

    private static void RetireFirstSaveRelease(string interruptedId)
    {
        if (_firstSaveReleased?.Released.ChangeId == interruptedId)
            _firstSaveReleased = null;
    }

    private static void OfferFirstSaveResume(FirstSaveWriteRequest request, AttachedInstance instance,
        DataRoot data, OutputDirectory output, OutputDirectory backup, UiDocumentScope ui, Action<JobFinding> report)
    {
        if (_firstSaveReleased is not { } offer || offer.Request != request)
            return;
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var history = ClosedFileSetRecovery.OpenGroup(data, offer.Released.PriorChangeId);
        RequireReleasedEndpoint(offer, instance, data, output, backup, history, ui, budget.Token);
        report(new("firstSaveResumeRelease", Path.Combine(backup.Path, FirstSaveRelease), offer.Seal));
    }

    private static JsonObject InspectFirstSaveResume(FirstSaveWriteScope scope, AttachedInstance instance,
        DataRoot data, OutputDirectory output, WindowState[] before, CancellationToken cancel)
    {
        var offer = RequireFirstSaveResumeOffer(scope);
        if (before.Length != 0)
            throw new IOException("The interrupted release can resume only with no other model open.");
        using var ui = new UiDocumentScope();
        using var interrupted = ClosedFileSetRecovery.OpenGroup(data, offer.Released.ChangeId);
        using var history = ClosedFileSetRecovery.OpenGroup(data, offer.Released.PriorChangeId);
        RequireReleasedEndpoint(offer, instance, data, output, interrupted, history, ui, cancel);
        var interruptedPlan = offer.Request.Plan;
        var plan = new FirstSaveWritePlan(scope, Guid.NewGuid(), interruptedPlan.Title, interruptedPlan.Stamp,
            offer.Released.Archive.OriginalDirty, offer.Released.Archive.OriginalContent,
            StepOutputInventory.Wire(output.Identity), RetainedDestination: offer.Released.Archive.PreviousDestination!.Original);
        _firstSavePending?.Dispose();
        _firstSavePending = new(plan, 0, System.Diagnostics.Stopwatch.GetTimestamp());
        return new JsonObject
        {
            ["summary"] = "Verified the vacant destination and both exact retained native files.",
            [FirstSaveWriteRequest.ApprovalField] = plan.ToJson(),
        };
    }

    private static JsonObject RunFirstSaveResume(FirstSaveWriteRequest request, AttachedInstance instance, DataRoot data,
        OutputDirectory output, OutputDirectory backup, UiDocumentScope ui, Action<ChangeBoundary> acknowledge,
        Action<string> setStage, CancellationToken cancel)
    {
        var plan = request.Plan;
        var scope = plan.Scope;
        var app = CheckFirstSaveInstance(scope, instance);
        var offer = RequireFirstSaveResumeOffer(scope);
        var released = offer.Released.Archive;
        using var interrupted = ClosedFileSetRecovery.OpenGroup(data, offer.Released.ChangeId);
        using var history = ClosedFileSetRecovery.OpenGroup(data, offer.Released.PriorChangeId);
        RequireReleasedEndpoint(offer, instance, data, output, interrupted, history, ui, cancel);
        if (plan.RetainedDestination != released.PreviousDestination!.Original ||
            plan.Content != released.OriginalContent || plan.Dirty != released.OriginalDirty)
            throw new IOException("The confirmed recovery does not match its sealed endpoint.");
        using var checkpoint = interrupted.OpenForBackup(FirstSaveRelease);
        using var native = CopyArchive(FirstSaveNative, released.OriginalNative);
        using var template = CopyArchive(FirstSaveTemplate, released.OriginalTemplate);
        using var later = CopyArchive(FirstSaveLater, released.DisplacedLive!);
        using var previousCopy = CopyArchive(FirstSavePriorCopy, released.PreviousDestination.Copy);
        using var prior = history.Open(FirstSavePriorEscrow);
        using var saved = interrupted.Open(FirstSaveSaved);
        var templatePath = Path.Combine(backup.Path, FirstSaveTemplate);
        RequireReady();
        acknowledge(ChangeBoundary.Acting);
        RequireReady();

        setStage("returning the exact original closed destination");
        prior.MoveNoReplace(output, scope.Edit.FileName);
        setStage("carrying the exact displaced saved file into the recovery archive");
        RequireResumeOwnership(scope, instance, interrupted, history, cancel);
        if (ui.Inventory(app).Length != 0 || prior.ReadCurrentState() != prior.State || saved.ReadCurrentState() != saved.State)
            throw new IOException("Ownership changed while preserving the previously saved file.");
        saved.MoveNoReplace(backup, FirstSaveSaved);
        saved.Dispose();
        using var savedEscrow = backup.OpenForBackup(FirstSaveSaved);
        VerifyDestination();
        setStage("opening the exact rehearsed untitled recovery template");
        RequireResumeOwnership(scope, instance, backup, history, cancel);
        if (ui.Inventory(app).Length != 0 || InteractivePrecheck.FindBusy(app, instance.Pid) is not null)
            throw new IOException("The vacant SOLIDWORKS session changed before opening the recovery.");
        VerifyDestination();
        var reopened = OpenNew(app, ui, templatePath, []);
        try
        {
            var active = ui.Identify(reopened);
            var clean = ReadFirstSaveSample(reopened, cancel);
            if (clean.Dirty || clean.Content != released.OriginalContent)
                throw new IOException("The resumed untitled part does not match its verified template.");
            if (released.OriginalDirty)
                reopened.SetSaveFlag();
            var current = ReadFirstSaveSample(reopened, cancel);
            if (current.Content != plan.Content || current.Dirty != plan.Dirty || ui.Active(app) != active ||
                ui.Inventory(app) is not [var only] || only != active)
                throw new IOException("The new visible untitled successor could not be verified.");
            VerifyDestination();
            acknowledge(ChangeBoundary.Verifying);
            var archive = released with
            {
                ChangeId = request.ChangeId,
                OriginalNative = State(native),
                OriginalTemplate = State(template),
                DisplacedLive = State(later),
                PreviousDestination = released.PreviousDestination with { Copy = State(previousCopy) },
            };
            var receipt = RecordFirstSave(request, backup, output, reopened, active, archive, sameWindow: false, prior);
            RetireFirstSaveRelease(offer.Released.ChangeId);
            return receipt;
        }
        finally { ComObjects.Release(reopened); }

        void RequireReady()
        {
            cancel.ThrowIfCancellationRequested();
            if (checkpoint.State.Sha256 != offer.Seal || State(prior) != released.PreviousDestination.Original ||
                State(saved) != released.SavedDisk || prior.ReadCurrentState() != prior.State ||
                saved.ReadCurrentState() != saved.State || ui.Inventory(app).Length != 0 ||
                InteractivePrecheck.FindBusy(app, instance.Pid) is not null)
                throw new IOException("The exact released endpoint changed before resumed recovery.");
            RequireResumeOwnership(scope, instance, interrupted, history, cancel);
            if (ui.Inventory(app).Length != 0)
                throw new IOException("A document opened before resumed recovery.");
            _ = RequireVacant(output, scope.Edit.FileName);
        }

        void VerifyDestination()
        {
            cancel.ThrowIfCancellationRequested();
            if (output.Find(scope.Edit.FileName) != ClosedStepAct.Identity(State(prior).Identity) ||
                prior.ReadCurrentState() != prior.State || State(savedEscrow) != released.SavedDisk)
                throw new IOException("The resumed destination or displaced saved artifact changed.");
        }

        OutputDirectory.OutputFile CopyArchive(string leaf, WriteFileState expected)
        {
            using var source = interrupted.OpenForBackup(leaf);
            if (State(source) != expected)
                throw new IOException("An exact released recovery archive changed before copying.");
            source.CopyBackup(Path.Combine(backup.Path, leaf));
            var copy = backup.OpenForBackup(leaf);
            if (State(copy).Identity != expected.Identity && FirstSaveSameBytes(State(copy), expected))
                return copy;
            copy.Dispose();
            throw new IOException("An independent recovery archive could not be verified.");
        }
    }

    private static ReleasedFirstSave RequireFirstSaveResumeOffer(FirstSaveWriteScope scope)
    {
        if (_firstSaveReleased is not { } offer || scope.Resume is not { } bound ||
            offer.Released.ChangeId != bound.InterruptedChangeId || offer.Released.PlanHash != bound.InterruptedPlanHash ||
            offer.Seal != bound.ReleaseSha256 ||
            (scope with { Direction = FirstSaveDirection.RestoreUntitled, Resume = null }) != offer.Request.Plan.Scope)
            throw new IOException("The interrupted release no longer has exact same-worker recovery authority. Its archives are retained.");
        return offer;
    }

    private static void RequireReleasedEndpoint(ReleasedFirstSave offer, AttachedInstance instance, DataRoot data,
        OutputDirectory output, OutputDirectory interrupted, OutputDirectory history, UiDocumentScope ui, CancellationToken cancel)
    {
        var scope = offer.Request.Plan.Scope;
        var app = CheckFirstSaveInstance(scope, instance);
        var state = offer.Released.Archive;
        RequireResumeOwnership(scope, instance, interrupted, history, cancel);
        _ = RequireVacant(output, scope.Edit.FileName);
        if (ui.Inventory(app).Length != 0 || StepOutputInventory.Wire(interrupted.Identity) != offer.Released.Storage ||
            StepOutputInventory.Wire(output.Identity) != offer.Request.Plan.OutputDirectory ||
            ReadFile(interrupted, FirstSaveRelease).Sha256 != offer.Seal ||
            ReadFile(interrupted, FirstSaveNative) != state.OriginalNative ||
            ReadFile(interrupted, FirstSaveTemplate) != state.OriginalTemplate ||
            ReadFile(interrupted, FirstSaveLater) != state.DisplacedLive ||
            ReadFile(interrupted, FirstSaveSaved) != state.SavedDisk ||
            ReadFile(interrupted, FirstSavePriorCopy) != state.PreviousDestination?.Copy ||
            ReadFile(history, FirstSavePriorEscrow) != state.PreviousDestination?.Original)
            throw new IOException("The interrupted inverse no longer has the exact vacant and fully archived endpoint.");
        var ancestor = FirstSavePrior(scope, data);
        if (ancestor.SavedDisk != state.SavedDisk || ancestor.PreviousDestination?.Original != state.PreviousDestination?.Original ||
            ancestor.OriginalContent != state.OriginalContent || ancestor.OriginalDirty != state.OriginalDirty)
            throw new IOException("The release checkpoint does not match the original durable first-save receipt.");
    }

    private static void RequireResumeOwnership(FirstSaveWriteScope scope, AttachedInstance instance,
        OutputDirectory interrupted, OutputDirectory history, CancellationToken cancel) =>
        WritePreflight.RequireOtherSessionsClear(instance,
            [scope.Edit.Destination, Path.Combine(history.Path, FirstSavePriorEscrow), Path.Combine(interrupted.Path, FirstSaveSaved)],
            scope.Edit.OutputFolder, cancel, inspectOutputFiles: false);

    private sealed record FirstSaveReleaseState(string ChangeId, string PlanHash, string PriorChangeId,
        string PriorManifestHash, WriteFileIdentity Storage, FirstSaveArchive Archive);

    private sealed record ReleasedFirstSave(FirstSaveWriteRequest Request, FirstSaveReleaseState Released, string Seal);
}
