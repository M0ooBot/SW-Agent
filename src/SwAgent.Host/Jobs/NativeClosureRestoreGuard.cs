using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Protects the unchanged dependency members while one archived root is restored or recovered.</summary>
internal sealed class NativeClosureRestoreGuard : IDisposable
{
    private sealed record Archive(string Path, WriteFileState State, string Backup, FileFingerprint BackupState);

    private readonly WriteNativeClosure _scope;
    private readonly FileWriteObservation _observation;
    private readonly List<Archive> _archives = [];

    private NativeClosureRestoreGuard(WriteNativeClosure scope, FileWriteObservation observation)
    {
        _scope = scope;
        _observation = observation;
    }

    internal static NativeClosureRestoreGuard? Start(WriteNativeClosure? scope, CancellationToken cancel)
    {
        if (scope is null)
            return null;
        var observation = FileWriteObservation.Arm(scope.Members.Skip(1).Select(member => member.Path), cancel);
        try
        {
            observation.CaptureBaseline(cancel);
            var guard = new NativeClosureRestoreGuard(scope, observation);
            guard.VerifyFiles(cancel);
            return guard;
        }
        catch
        {
            observation.Dispose();
            throw;
        }
    }

    internal void BackUp(OutputDirectory work, CancellationToken cancel)
    {
        using var folder = work.CreateChild("native-closure");
        foreach (var member in _scope.Members.Skip(1))
        {
            cancel.ThrowIfCancellationRequested();
            var path = Path.Combine(folder.Path, _archives.Count.ToString("D8", CultureInfo.InvariantCulture) +
                Path.GetExtension(member.Path));
            ClosedPartSnapshot.Copy(member.Path, path);
            var copy = FileFingerprint.Read(path);
            var original = ClosedStepAct.Identity(member.State.Identity);
            if (copy.Identity == original || copy.Identity.Volume != original.Volume || copy.Length != member.State.Length ||
                !string.Equals(copy.Sha256, member.State.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"The current referenced part '{member.Path}' could not be archived independently.");
            _archives.Add(new(member.Path, member.State, path, copy));
        }
        VerifyFiles(cancel);
        folder.RequireCurrent();
        AtomicFile.Write(Path.Combine(folder.Path, "manifest.json"),
            JsonSerializer.SerializeToUtf8Bytes(_archives, JsonSerializerOptions.Web), flushToDisk: true);
    }

    internal void Verify(AttachedInstance instance, string? root, CancellationToken cancel)
    {
        WritePreflight.RequireNativeClosureClosed(instance, _scope, cancel);
        if (root is not null)
            ClosedPartReferenceGraph.RequireRootReferences((ISldWorks)instance.App, root, _scope, cancel);
        VerifyFiles(cancel);
    }

    internal JsonNode Report() => JsonSerializer.SerializeToNode(_archives, JsonSerializerOptions.Web)!;

    private void VerifyFiles(CancellationToken cancel)
    {
        foreach (var member in _scope.Members.Skip(1))
        {
            cancel.ThrowIfCancellationRequested();
            var declared = WritePreflight.ResolveDeclaredPath(member.Path, "Native dependency");
            if (!ClosedPartReferenceGraph.Matches(member.State, FileFingerprint.Read(declared)))
                throw new IOException($"Referenced part '{member.Path}' changed after the approved native edit.");
        }
        foreach (var archive in _archives)
            if (FileFingerprint.Read(archive.Backup) != archive.BackupState)
                throw new IOException($"The restore archive of referenced part '{archive.Path}' changed.");
        if (_observation.Verify(cancel) is { Count: > 0 } findings)
            throw new IOException($"Continuous observation could not verify referenced part '{findings[0].Path}'.");
    }

    public void Dispose() => _observation.Dispose();
}
