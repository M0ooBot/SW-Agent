using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>An exclusively created cleanup staging directory. Only a verified checkpoint may survive a clean budget stop.</summary>
internal sealed class OwnedCleanupCheckpoint : IDisposable
{
    private readonly OutputDirectory _parent;
    private readonly OutputDirectory _directory;
    private readonly string _leaf;
    private readonly string _artifactRef;
    private const string ManifestLeaf = "checkpoint.json";
    private FileObjectIdentity? _copyIdentity;
    private OutputDirectory.OutputFile? _copy;
    private OutputDirectory.OutputFile? _manifest;

    internal sealed class Collection : IDisposable
    {
        internal List<OwnedCleanupCheckpoint> Items { get; } = [];

        public void Dispose()
        {
            foreach (var item in Items)
                item.Dispose();
        }
    }

    internal OwnedCleanupCheckpoint(OutputDirectory parent, string artifactRef, bool assembly)
    {
        _parent = parent;
        _artifactRef = artifactRef;
        Id = "checkpoint-" + Guid.NewGuid().ToString("N");
        _directory = parent.CreateChild(Id);
        _leaf = Id + (assembly ? ".sldasm" : ".sldprt");
        CopyPath = Path.Combine(_directory.Path, _leaf);
    }

    internal string Id { get; }
    internal string DirectoryPath => _directory.Path;
    internal string CopyPath { get; }
    internal string ManifestPath => Path.Combine(DirectoryPath, ManifestLeaf);

    internal WriteFileState SealSavedCopy()
    {
        // Keep the leaf anchored through the writable flush and until the read-only pin takes over.
        using var identityPin = _directory.PinAgainstReplacement(_leaf, out var identity);
        _copyIdentity = identity;
        using (var file = new FileStream(CopyPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            file.Flush(flushToDisk: true);
        _copy = _directory.OpenForBackup(_leaf);
        if (_copy.State.Identity != identity)
            throw new IOException("The private native checkpoint changed identity after SolidWorks saved it.");
        return new(StepOutputInventory.Wire(identity), _copy.State.Length, _copy.State.Sha256);
    }

    internal void RequireCopy(string expectedDigest)
    {
        if (_copy is not { } copy || _directory.Find(_leaf) != copy.State.Identity ||
            copy.State.Sha256 != expectedDigest || copy.ReadCurrentState() != copy.State)
            throw new IOException("The private native checkpoint no longer matches its pinned identity and digest.");
    }

    internal void RequirePublished(AgentDocumentCheckpoint checkpoint)
    {
        RequireCopy(checkpoint.Sha256);
        if (_manifest is not { } manifest || _directory.Find(ManifestLeaf) != manifest.State.Identity ||
            manifest.ReadCurrentState() != manifest.State)
            throw new IOException("The private checkpoint manifest no longer matches its pinned identity and digest.");
    }

    internal void Publish(AgentDocumentCheckpoint checkpoint)
    {
        RequireCopy(checkpoint.Sha256);
        var manifest = JsonSerializer.SerializeToNode(checkpoint, JsonSerializerOptions.Web)!.AsObject();
        manifest["artifactRef"] = _artifactRef;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonSerializerOptions.Web);
        AtomicFile.Write(ManifestPath, bytes, flushToDisk: true, overwrite: false);
        _manifest = _directory.OpenForBackup(ManifestLeaf);
        if (_manifest.State.Length != bytes.Length || _manifest.State.Sha256 != Convert.ToHexString(SHA256.HashData(bytes)))
            throw new IOException("The published private checkpoint manifest does not match the verified evidence.");
        RequirePublished(checkpoint);
    }

    internal void Retire(CleanupBudgetStop stop, Func<bool> copyIsClosed)
    {
        try
        {
            if (_copyIdentity is { } identity)
            {
                if (!copyIsClosed())
                    throw new IOException("SolidWorks still holds the private copy or its closure could not be verified.");
                _copy?.Dispose();
                _copy = null;
                _directory.DeleteChildFile(_leaf, identity);
            }
            else if (_directory.Find(_leaf) is not null)
                throw new IOException("The private copy's identity was not recorded.");
            RetireDirectory(_parent, _directory, Id, stop);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception ||
            error is System.Runtime.InteropServices.COMException && !ComErrors.IsDisconnect(error))
        {
            stop.IncompleteCheckpoint = DirectoryPath;
            stop.RetirementFailure = error.Message;
        }
    }

    internal static void RetireDirectory(OutputDirectory parent, OutputDirectory directory, string leaf, CleanupBudgetStop stop)
    {
        try
        {
            directory.Dispose();
            parent.DeleteEmptyChild(leaf, directory.Identity);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            stop.IncompleteCheckpoint = directory.Path;
            stop.RetirementFailure = error.Message;
        }
    }

    public void Dispose()
    {
        _manifest?.Dispose();
        _copy?.Dispose();
        _directory.Dispose();
    }
}
