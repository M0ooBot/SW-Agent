using System.Security.Cryptography;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Mutates only the exact released NTFS object while the assembly stays open.</summary>
internal static class LoadedAssemblyFileExchange
{
    internal static void Release(ModelDoc2 component, string path)
    {
        if (component.Visible || component.GetSaveFlag() || component.IsOpenedReadOnly() ||
            !component.SetReadOnlyState(true) || !component.IsOpenedReadOnly())
            throw new IOException($"'{path}' did not become the exact clean released component.");
    }

    internal static WriteFileState Replace(OutputDirectory folder, string leaf, string archive,
        WriteFileState current, WriteFileState desired)
    {
        var target = Path.Combine(folder.Path, leaf);
        using var pin = folder.PinForInPlaceEdit(leaf, ClosedStepAct.Identity(current.Identity));
        using (var source = ClosedPartSnapshot.OpenForBackup(archive))
        using (var destination = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            if (Fingerprint(source) != desired || Fingerprint(destination) != current)
                throw new IOException($"The exact released file or retained archive for '{target}' changed.");
            source.Position = 0;
            destination.Position = 0;
            source.CopyTo(destination);
            destination.SetLength(source.Length);
            destination.Flush(flushToDisk: true);
        }
        folder.RequireCurrent();
        var published = LivePartWritePreflight.ReadFile(target);
        if (published != desired with { Identity = current.Identity })
            throw new IOException($"'{target}' did not acquire the archived bytes on the approved original object.");
        return published;
    }

    internal static void Reload(ModelDoc2 released, string path)
    {
        if (released.Visible || !released.IsOpenedReadOnly())
            throw new IOException($"'{path}' is no longer the released component.");
        var extension = released.Extension;
        try
        {
            var code = extension.ReloadOrReplace(false, path, true, true);
            if (code != 0)
                throw new IOException($"SolidWorks could not reload '{path}' writable (status {code}).");
        }
        finally { ComObjects.Release(extension); }
    }

    private static WriteFileState Fingerprint(FileStream stream)
    {
        var id = FileObjectIdentity.ReadSingleStream(stream.SafeFileHandle);
        return new(StepOutputInventory.Wire(id), stream.Length, Convert.ToHexString(SHA256.HashData(stream)));
    }
}
