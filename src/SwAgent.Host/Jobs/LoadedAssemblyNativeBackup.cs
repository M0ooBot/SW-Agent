using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Captures and independently reopens the kept-open parent's native live state.</summary>
internal sealed record LoadedAssemblyNativeBackup(string Path, WriteFileState File)
{
    internal static LoadedAssemblyNativeBackup Capture(ISldWorks app, ModelDoc2 parent, string destination,
        LiveAssemblyWriteScope scope, string expectedContent, string first, string second, double firstMetres, double secondMetres,
        HiddenDoc<ModelDoc2> hidden, OutputDirectory storage, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var sourcePath = parent.GetPathName();
        var baseline = LoadedAssemblyRestoreEvidence.ReadParent(parent, sourcePath, cancel);
        if (baseline.ContentSha256 != expectedContent)
            throw new IOException($"The protected parent '{sourcePath}' changed since preflight.");
        var mate = LoadedAssemblyRestoreEvidence.ReadMate(parent, first, firstMetres, second, secondMetres);
        var dependencies = new HashSet<string>([first, second], PathIdentity.Comparer);
        using var identities = new UiDocumentScope();
        var parentId = identities.Identify(parent);
        var original = identities.Inventory(app).ToHashSet();
        storage.RequireCurrent();
        LiveStepSource.SaveNativeCopy(parent, destination);
        using var pin = storage.OpenForBackup(System.IO.Path.GetFileName(destination));
        var file = new WriteFileState(StepOutputInventory.Wire(pin.State.Identity), pin.State.Length, pin.State.Sha256);
        if (!ClosedPartReferenceGraph.ReadDirect(app, destination).ToHashSet(PathIdentity.Comparer).SetEquals(dependencies))
            throw new IOException("The protected parent's live archive did not retain the exact component references.");
        hidden.With(destination, model =>
        {
            var id = identities.Identify(model);
            if (model is not AssemblyDoc || model.Visible || !model.IsOpenedReadOnly() || model.GetSaveFlag() ||
                original.Contains(id) || !identities.Inventory(app).ToHashSet().SetEquals(original.Append(id)) ||
                LoadedAssemblyRestoreEvidence.ReadParent(model, destination, cancel).ContentSha256 != expectedContent ||
                LoadedAssemblyRestoreEvidence.ReadMate(model, first, firstMetres, second, secondMetres) != mate)
                throw new IOException("The independent native archive did not reproduce the protected parent's live content and solved mate.");
            return true;
        }, cancel, allowedOpenWarnings: 0, retainedDependencies: dependencies);
        scope.WithOwnedAssembly((current, _, _) =>
        {
            if (identities.Identify(current) != parentId || !identities.Inventory(app).ToHashSet().SetEquals(original) ||
                LoadedAssemblyRestoreEvidence.ReadParent(current, sourcePath, cancel) != baseline ||
                LoadedAssemblyRestoreEvidence.ReadMate(current, first, firstMetres, second, secondMetres) != mate ||
                LivePartWritePreflight.ReadFile(destination) != file)
                throw new IOException("Capturing the native archive changed the protected assembly or its live state.");
            return true;
        }, cancel, allowReleased: true);
        return new(destination, file);
    }
}
