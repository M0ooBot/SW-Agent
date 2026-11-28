using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;
using SwAgent.Host.Connection;

namespace SwAgent.Host.Jobs;

/// <summary>Prepares and restores a known in-memory pair without publishing a saved file.</summary>
internal static class PairedStandaloneRestore
{
    internal sealed record Observed(WriteFileState Disk, PairedStandaloneModelState Model, bool BodyVerified = true);
    internal sealed record Result(bool Restored, bool Compensated, IReadOnlyList<Item> Items, string? Problem);
    internal sealed record Item(string Path, Observed? After, string? Problem);

    internal static PairedStandaloneModelState Rehearse(OutputDirectory archiveDirectory, PairedStandaloneArchive archive,
        int index, PairedStandaloneModelState desired, OutputDirectory rehearsalDirectory,
        HiddenDoc<ModelDoc2> hidden, Action requirePair, Action<ModelDoc2> verifyShape, CancellationToken cancel) =>
        RehearseSaved(archiveDirectory, archive, index, rehearsalDirectory, hidden, requirePair,
            model =>
            {
                ReplayDimension(model, archive.Dimension, archive.SavedModel, desired, cancel);
                var measured = Measure(model, archive.Dimension, cancel);
                if (measured != desired)
                    throw new IOException("A paired prior live state could not be reconstructed from its unchanged saved file.");
                verifyShape(model);
                return measured;
            }, cancel);

    internal static PairedStandaloneModelState RehearseEdit(OutputDirectory archiveDirectory, PairedStandaloneArchive archive,
        int index, double metres, HiddenDoc<ModelDoc2> hidden, Action requirePair, Action<ModelDoc2> retainShape, CancellationToken cancel) =>
        RehearseSaved(archiveDirectory, archive, index, archiveDirectory, hidden, requirePair, model =>
        {
            if (model is not PartDoc part || model.IsOpenedReadOnly())
                throw new IOException("The independent paired rehearsal is not a writable private part.");
            using var baseline = LivePartState.Capture(model, archive.Dimension, cancel, compareStrict: true, compareBodyName: true);
            if (LivePartDimension.SameValue(baseline.Metres, metres))
                throw new IOException("The requested paired driving dimension already has that length.");
            LivePartDimension.Set(model, archive.Dimension, metres);
            LivePartDimension.Rebuild(model);
            using var after = LivePartState.Capture(model, archive.Dimension, cancel, compareStrict: true, compareBodyName: true);
            if (!after.Dirty || !LivePartDimension.SameValue(after.Metres, metres) ||
                !baseline.SameContent(after, disregardDrivingDimension: true) || !baseline.SameStructure(after) ||
                baseline.BodyName != after.BodyName || !baseline.GeometryChanged(part))
                throw new IOException("The private paired edit did not change only the approved dimension and rebuilt solid.");
            retainShape(model);
            return PairedStandaloneModelState.Read(after);
        }, cancel);

    private static PairedStandaloneModelState RehearseSaved(OutputDirectory archiveDirectory, PairedStandaloneArchive archive,
        int index, OutputDirectory rehearsalDirectory, HiddenDoc<ModelDoc2> hidden, Action requirePair,
        Func<ModelDoc2, PairedStandaloneModelState> replay, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        requirePair();
        using var predecessor = archiveDirectory.OpenForBackup(PairedStandaloneBackup.SavedLeaf(index));
        if (StepOutputInventory.Wire(predecessor.State.Identity) != archive.Saved.Identity ||
            predecessor.State.Length != archive.Saved.Length || predecessor.State.Sha256 != archive.Saved.Sha256)
            throw new IOException("The saved part for the paired rehearsal changed.");
        rehearsalDirectory.RequireCurrent();
        var replayPath = Path.Combine(rehearsalDirectory.Path, $"pair-rehearsal-{Guid.NewGuid():N}.SLDPRT");
        predecessor.CopyBackup(replayPath);
        var rehearsalDisk = LivePartWritePreflight.ReadFile(replayPath);
        if (rehearsalDisk.Identity == archive.Saved.Identity || rehearsalDisk.Length != archive.Saved.Length ||
            rehearsalDisk.Sha256 != archive.Saved.Sha256)
            throw new IOException("The paired replay rehearsal is not an independent exact file.");
        var result = hidden.With(replayPath, model =>
        {
            if (model.Visible || !PathIdentity.Comparer.Equals(model.GetPathName(), replayPath) ||
                Measure(model, archive.Dimension, cancel) != archive.SavedModel)
                throw new IOException("The independent paired rehearsal differs from the saved native baseline.");
            return replay(model);
        }, cancel, allowedOpenWarnings: 0);
        requirePair();
        if (LivePartWritePreflight.ReadFile(replayPath) != rehearsalDisk || predecessor.ReadCurrentState() != predecessor.State)
            throw new IOException("A paired saved state or rehearsal file changed during the private replay.");
        return result;
    }

    // Called only after the actor has confirmed both paths, the exact visible models,
    // saved files, the two native backups, and each private reconstruction.
    internal static Result Run(PairedStandaloneScope scope, PairedStandaloneBackup current, PairedStandaloneBackup prior,
        Func<CancellationToken, IReadOnlyList<Observed>> observePair,
        Action<int, Observed, PairedStandaloneModelState, CancellationToken> reloadAndReplay,
        Action<string> startCompensation, CancellationToken cancel, CancellationToken compensation)
    {
        if (current.Instance != prior.Instance || current.Parts is not [var first, var second] ||
            prior.Parts is not [var firstPrior, var secondPrior] || !SameTarget(first, firstPrior) || !SameTarget(second, secondPrior))
            throw new IOException("The paired restore changed the exact approved models or saved files.");
        var before = current.Parts.Select(part => new Observed(part.Disk, part.LiveModel)).ToArray();
        var desired = prior.Parts.Select(part => new Observed(part.Disk, part.LiveModel)).ToArray();
        if (!current.Parts.Select(part => part.ExpectedResult).SequenceEqual(desired.Select(item => item.Model)) ||
            !prior.Parts.Select((_, index) => prior.PredecessorEndpoint(scope, index)).SequenceEqual(before))
            throw new IOException("The exact current and desired live pair does not match both sealed receipts.");
        var attempted = 0;
        var expected = before.ToArray();
        try
        {
            RequirePair(before, cancel);
            for (var index = 0; index < desired.Length; index++)
            {
                RequirePair(expected, cancel);
                if (expected[index] == desired[index])
                    continue;
                attempted = index + 1;
                reloadAndReplay(index, expected[index], desired[index].Model, cancel);
                expected[index] = desired[index];
                RequirePair(expected, cancel);
            }
            return new(true, false, Items(expected), null);
        }
        catch (Exception error) when (IsObservedFailure(error))
        {
            return Compensate(current, attempted, error, observePair, reloadAndReplay, startCompensation, compensation);
        }

        IReadOnlyList<Observed> Observe(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var currentState = observePair(token);
            if (currentState.Count != before.Length)
                throw new IOException("The exact visible pair could not be observed. Its original archives are retained.");
            return currentState;
        }

        void RequirePair(IReadOnlyList<Observed> wanted, CancellationToken token)
        {
            if (!Observe(token).SequenceEqual(wanted))
                throw new IOException("An exact paired endpoint changed during the restore.");
        }

        IReadOnlyList<Item> Items(IReadOnlyList<Observed>? actual, string?[]? problems = null) =>
            current.Parts.Select((part, index) => new Item(part.Path, actual?[index], problems?[index])).ToArray();
    }

    internal static Result Compensate(PairedStandaloneBackup current, int attempted, Exception error,
        Func<CancellationToken, IReadOnlyList<Observed>> observePair,
        Action<int, Observed, PairedStandaloneModelState, CancellationToken> reloadAndReplay,
        Action<string> startCompensation, CancellationToken compensation)
    {
        var before = current.Parts.Select(part => new Observed(part.Disk, part.LiveModel)).ToArray();
        var desired = current.Parts.Select(part => new Observed(part.Disk, part.ExpectedResult!)).ToArray();
        var problems = new string?[before.Length];
        try
        {
            startCompensation(error.Message);
            for (var index = attempted - 1; index >= 0; index--)
            {
                try
                {
                    var observed = Observe();
                    if (observed[index] == before[index])
                        continue;
                    if (observed[index] != desired[index])
                    {
                        problems[index] = "The visible part has an unrecognized intermediate or newer state. Its exact archives are retained.";
                        continue;
                    }
                    var expected = observed.ToArray();
                    reloadAndReplay(index, observed[index], before[index].Model, compensation);
                    expected[index] = before[index];
                    if (!Observe().SequenceEqual(expected))
                        throw new IOException("The exact endpoint could not be verified after paired compensation.");
                }
                catch (Exception restoreError) when (IsObservedFailure(restoreError))
                {
                    problems[index] = restoreError.Message;
                }
            }
            var final = Observe();
            return new(false, final.SequenceEqual(before), Items(final), error.Message);
        }
        catch (Exception observeError) when (IsObservedFailure(observeError))
        {
            return new(false, false, Items(null), $"{error.Message} The exact paired state could not be re-established: {observeError.Message}");
        }

        IReadOnlyList<Observed> Observe()
        {
            compensation.ThrowIfCancellationRequested();
            var observed = observePair(compensation);
            if (observed.Count != before.Length)
                throw new IOException("The exact visible pair could not be observed.");
            return observed;
        }

        IReadOnlyList<Item> Items(IReadOnlyList<Observed>? observed) =>
            current.Parts.Select((part, index) => new Item(part.Path, observed?[index], problems[index])).ToArray();
    }

    internal static void Reload(ModelDoc2 model, string path, Action requireOwned, CancellationToken cancel)
    {
        var extension = model.Extension;
        try
        {
            cancel.ThrowIfCancellationRequested();
            requireOwned();
            var status = extension.ReloadOrReplace(false, path, true, true);
            if (status != 0)
                throw new IOException($"SOLIDWORKS could not reload the exact standalone part (status {status}).");
        }
        finally { ComObjects.Release(extension); }
    }

    internal static void ReplayDimension(ModelDoc2 model, string dimension, PairedStandaloneModelState saved,
        PairedStandaloneModelState desired, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (!desired.Dirty)
        {
            if (desired != saved)
                throw new IOException("A clear paired save flag cannot recreate a live state that differs from its unchanged saved file.");
            return;
        }
        if (LivePartDimension.SameValue(saved.Metres, desired.Metres))
            throw new IOException("The retained dirty part cannot be reconstructed from its known driving length.");
        LivePartDimension.Set(model, dimension, desired.Metres);
        LivePartDimension.Rebuild(model);
    }

    internal static PairedStandaloneModelState Measure(ModelDoc2 model, string dimension, CancellationToken cancel)
    {
        using var state = LivePartState.Capture(model, dimension, cancel, compareStrict: true, compareBodyName: true);
        return PairedStandaloneModelState.Read(state);
    }

    private static bool SameTarget(PairedStandaloneArchive current, PairedStandaloneArchive prior) =>
        PathIdentity.Comparer.Equals(current.Path, prior.Path) && current.Dimension == prior.Dimension &&
        current.Disk == prior.Disk && current.SavedModel == prior.SavedModel;

    internal static bool IsObservedFailure(Exception error)
    {
        ComErrors.NoteServerFault(error); // issue #12: a fault caught here still marks the job
        return error is IOException or COMException or
            InvalidComObjectException or InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception or
            System.Reflection.TargetInvocationException;
    }
}
