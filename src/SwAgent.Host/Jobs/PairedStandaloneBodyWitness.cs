using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Holds the independently replayed solid and its exact native archive.</summary>
internal sealed class PairedStandaloneBodyWitness(LiveStepGeometry shape, WriteFileState file) : IDisposable
{
    internal WriteFileState File => file;

    internal static PairedStandaloneBodyWitness Capture(OutputDirectory directory, int index, ModelDoc2 model, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        directory.RequireCurrent();
        var leaf = PairedStandaloneBackup.ExpectedLeaf(index);
        var path = Path.Combine(directory.Path, leaf);
        if (model.Visible || model is not PartDoc part || directory.Find(leaf) is not null || Path.Exists(path))
            throw new IOException("A paired result witness requires a private rehearsal and a vacant archive path.");
        var shape = LiveStepGeometry.Capture(part, compareName: true);
        try
        {
            LiveStepSource.SaveNativeCopy(model, path);
            var file = LivePartWritePreflight.ReadFile(path);
            if (file.Length <= 0 || !shape.Matches(part))
                throw new IOException("The private native result did not remain coincident across its expected archive capture.");
            return new(shape, file);
        }
        catch
        {
            shape.Dispose();
            throw;
        }
    }

    internal bool Matches(PartDoc part) => shape.Matches(part);

    internal static void RequireArchive(OutputDirectory directory, string leaf, WriteFileState state,
        string dimension, PairedStandaloneModelState model, HiddenDoc<ModelDoc2> hidden, Func<PartDoc, bool> matches,
        CancellationToken cancel)
    {
        var absolute = Path.Combine(directory.Path, leaf);
        using var pinned = directory.OpenForBackup(leaf);
        if (State(pinned.State) != state)
            throw new IOException("The exact native paired solid witness changed.");
        hidden.With(absolute, recovered =>
        {
            if (recovered is not PartDoc part || recovered.Visible || !recovered.IsOpenedReadOnly() ||
                !PathIdentity.Comparer.Equals(recovered.GetPathName(), absolute) ||
                PairedStandaloneRestore.Measure(recovered, dimension, cancel) != (model with { Dirty = false }) ||
                !matches(part))
                throw new IOException("The exact native paired solid witness differs in oriented topology or live content.");
            return 0;
        }, cancel, allowedOpenWarnings: 0);
        if (State(pinned.ReadCurrentState()) != state)
            throw new IOException("The exact native paired result witness changed during its independent reopen.");

        static WriteFileState State(OutputFileState file) =>
            new(StepOutputInventory.Wire(file.Identity), file.Length, file.Sha256);
    }

    public void Dispose() => shape.Dispose();
}
