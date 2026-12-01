using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Fingerprints the same ordinary output entries as the ownership gate.</summary>
internal static class StepOutputInventory
{
    internal static WriteOutputEntry[] Read(OutputDirectory output, IReadOnlySet<FileObjectIdentity> protectedFiles,
        CancellationToken cancel, string? excludeLeaf = null, bool recursive = true, Predicate<string>? includeFile = null, bool allowObservedBackup = false,
        Action<IReadOnlyList<WritePreflight.OutputEntry>>? validateBeforeRead = null)
    {
        output.RequireCurrent();
        var inventory = WritePreflight.Inventory(output.Path, protectedFiles, cancel, recursive, includeFile);
        validateBeforeRead?.Invoke(inventory);
        var result = new List<WriteOutputEntry>(inventory.Count);
        foreach (var entry in inventory)
        {
            cancel.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(output.Path, entry.Path);
            if (PathIdentity.Comparer.Equals(relative, excludeLeaf))
                continue;
            if (entry.Directory)
            {
                using var directory = OutputDirectory.Pin(entry.Path, entry.Identity);
                result.Add(new(relative, Wire(entry.Identity), true, null, Directory.GetLastWriteTimeUtc(directory.Path), null));
                continue;
            }
            using var parent = PinParent(output, entry.Path);
            var owner = parent ?? output;
            using var file = allowObservedBackup ? owner.OpenForObservedBackup(Path.GetFileName(entry.Path))
                : owner.OpenForBackup(Path.GetFileName(entry.Path));
            if (file.State.Identity != entry.Identity || file.State.Length != entry.Length || file.LastWriteUtc != entry.LastWriteUtc)
                throw new IOException($"Output file '{entry.Path}' changed while its content was read.");
            result.Add(new(relative, Wire(file.State.Identity), false, file.State.Length, file.LastWriteUtc, file.State.Sha256));
        }
        var ordered = result.OrderBy(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray();
        WriteOutputTree.Validate(ordered, Wire(output.Identity));
        return ordered;
    }

    internal static OutputDirectory? PinParent(OutputDirectory root, string file)
    {
        var parent = Path.GetDirectoryName(file) ?? throw new IOException($"Cannot resolve the parent of '{file}'.");
        return PathIdentity.Comparer.Equals(root.Path, parent) ? null :
            OutputDirectory.Pin(parent, FileObjectIdentity.ReadDirectory(parent));
    }

    internal static WriteFileIdentity Wire(FileObjectIdentity identity) => new(identity.Volume, identity.Low, identity.High);
}
