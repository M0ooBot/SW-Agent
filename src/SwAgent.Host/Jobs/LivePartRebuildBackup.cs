using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Rebuilds a preserving native copy of a clean pending source on the Host STA.</summary>
internal sealed record LivePartRebuildBackup(LivePartState State, WriteFileState Archive) : IDisposable
{
    public void Dispose() => State.Dispose();

    internal static LivePartRebuildBackup Capture(LivePartWritePreflight before, ISldWorks app, string source, string dimension,
        string archive, OutputDirectory directory, HiddenDoc<ModelDoc2> hidden, HiddenDoc<ModelDoc2> writableHidden,
        CancellationToken cancel)
    {
        var raw = Path.Combine(directory.Path, $"pending-{Guid.NewGuid():N}{Path.GetExtension(source)}");
        var working = Path.Combine(directory.Path, $"rebuild-{Guid.NewGuid():N}{Path.GetExtension(source)}");
        LivePartState.WithLive(app, source, model =>
        {
            before.RequireUnchanged(app, model, cancel);
            directory.RequireCurrent();
            LiveStepSource.SaveNativeCopy(model, raw, (int)swFileSaveWarning_e.swFileSaveWarning_NeedsRebuild);
            before.RequireUnchanged(app, model, cancel);
            return 0;
        });

        var preserved = LivePartWritePreflight.ReadFile(raw);
        if (preserved.Identity == LivePartWritePreflight.ReadFile(source).Identity)
            throw new IOException("The raw native copy aliases the approved original.");
        directory.RequireCurrent();
        ClosedPartSnapshot.Copy(raw, working);
        var staged = LivePartWritePreflight.ReadFile(working);
        if (staged.Identity == preserved.Identity || staged.Length != preserved.Length || staged.Sha256 != preserved.Sha256)
            throw new IOException("The private working part is not an independent copy of the source capture.");

        LivePartState? rebuilt = null;
        try
        {
            using (directory.PinForInPlaceEdit(Path.GetFileName(working), ClosedStepAct.Identity(staged.Identity)))
            {
                writableHidden.With(working, model =>
                {
                    RequirePrivate(model, working);
                    using var pending = LivePartState.Capture(model, dimension, cancel, allowCleanPendingRebuild: true,
                        compareStrict: LivePartWritePreflight.StableRelease);
                    if (pending.Dirty || !before.Baseline.SameNativeContent(pending))
                        throw new IOException("The pending native copy differs from the approved live content.");
                    if (LivePartWritePreflight.ReadFile(working) != staged)
                        throw new IOException("The private working part changed during open.");
                    if (!KitMeasurements.Measure(nameof(model.ForceRebuild3), () => model.ForceRebuild3(true)))
                        throw new IOException("SolidWorks failed to rebuild the private working part.");
                    rebuilt = LivePartState.Capture(model, dimension, cancel, compareStrict: LivePartWritePreflight.StableRelease);
                    if (!before.Baseline.SameNativeContent(rebuilt))
                        throw new IOException("The private rebuild changed the approved native content.");
                    RequirePrivate(model, working);
                    int errors = 0, warnings = 0;
                    if (!model.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings) ||
                        errors != 0 || warnings != 0 || model.GetSaveFlag())
                        throw new IOException($"Saving the rebuilt private part failed (errors {errors}, warnings {warnings}).");
                    return 0;
                }, cancel, (int)swFileLoadWarning_e.swFileLoadWarning_NeedsRegen);
            }

            var persisted = LivePartWritePreflight.ReadFile(working);
            if (persisted.Identity != staged.Identity || persisted.Sha256 == staged.Sha256)
                throw new IOException("The verified private rebuild did not update the same working file.");
            hidden.With(working, model =>
            {
                using var checkedState = LivePartState.Capture(model, dimension, cancel,
                    compareStrict: LivePartWritePreflight.StableRelease);
                if (checkedState.Dirty || !rebuilt!.SameModel(checkedState, (PartDoc)model))
                    throw new IOException("The persisted private rebuild did not reopen with the verified solid and native state.");
                return 0;
            }, cancel, allowedOpenWarnings: 0);
            LivePartState.WithLive(app, source, model =>
            {
                before.RequireUnchanged(app, model, cancel);
                return 0;
            });

            directory.RequireCurrent();
            if (LivePartWritePreflight.ReadFile(raw) != preserved || LivePartWritePreflight.ReadFile(working) != persisted)
                throw new IOException("A private capture changed during verification.");
            using (var output = directory.Open(Path.GetFileName(working)))
            {
                var observed = output.State;
                if (StepOutputInventory.Wire(observed.Identity) != persisted.Identity ||
                    observed.Length != persisted.Length || observed.Sha256 != persisted.Sha256)
                    throw new IOException("The private rebuild changed before archival.");
                output.MoveNoReplace(directory, Path.GetFileName(archive));
            }
            if (LivePartWritePreflight.ReadFile(archive) != persisted)
                throw new IOException("The archived private rebuild differs from the independently reopened file.");
            return new(rebuilt!, persisted);
        }
        catch
        {
            rebuilt?.Dispose();
            throw;
        }
    }

    private static void RequirePrivate(ModelDoc2 model, string path)
    {
        if (model is not PartDoc || model.Visible || model.IsOpenedReadOnly() ||
            !StringComparer.OrdinalIgnoreCase.Equals(model.GetPathName(), path))
            throw new IOException("The rebuild requires the exact writable hidden private part.");
    }
}
