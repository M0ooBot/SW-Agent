using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Separately retains the saved file and the captured in-memory part at an edit boundary.</summary>
internal sealed record LivePartBackup(string ChangeId, string PlanHash, string Target, string Dimension,
    WriteFileIdentity Directory, WriteFileState Disk, WriteFileState Live, double Metres, bool Dirty, bool Pair, DateTime DiskModifiedUtc,
    string? ExpectedResultSha256 = null, bool? ExpectedResultDirty = null, string? ExpectedResultDiskSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? DiskSavedVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LivePartLoadedParent? ExpectedLoadedParent = null)
{
    internal const string DiskLeaf = "backup.SLDPRT";
    internal const string LiveLeaf = "live-baseline.SLDPRT";
    internal const string ManifestLeaf = "live-part-manifest.json";
    private static JsonSerializerOptions Json => LivePartBackupJson.Default.Options;

    internal WriteFileState RestoreDisk => Pair ? Disk : Live;
    internal bool RestoreDirty => Pair && Dirty;

    internal string Commit(OutputDirectory directory)
    {
        RequireFiles(directory);
        var body = JsonSerializer.SerializeToUtf8Bytes(this, Json);
        AtomicFile.Write(Path.Combine(directory.Path, ManifestLeaf), body, flushToDisk: true);
        var digest = Convert.ToHexString(SHA256.HashData(body));
        RequireReceipt(directory, digest);
        return digest;
    }

    internal static LivePartBackup Read(DataRoot data, LivePartWriteScope scope)
    {
        using var directory = ClosedFileSetRecovery.OpenGroup(data, scope.PriorChangeId!);
        var body = ReadManifest(directory, scope.PriorManifestHash!);
        var manifest = JsonSerializer.Deserialize<LivePartBackup>(body, Json);
        if (manifest is null || manifest.ChangeId != scope.PriorChangeId || manifest.PlanHash != scope.PriorPlanHash ||
            !PathIdentity.Comparer.Equals(manifest.Target, scope.Edit.Target) || manifest.Dimension != scope.Edit.Dimension ||
            !double.IsFinite(manifest.Metres) ||
            (scope.OpenUpgrade is null ? manifest.DiskSavedVersion is not null :
                manifest.DiskSavedVersion is not > 0 || !manifest.Pair || manifest.Dirty) ||
            (scope.PriorLoadedParent is null ? manifest.ExpectedLoadedParent is not null :
                scope.LoadedReleaseHash is null &&
                !PathIdentity.Comparer.Equals(scope.PriorLoadedParent, manifest.ExpectedLoadedParent?.Path)))
            throw new IOException("The retained live part manifest does not match this change and target.");
        manifest.RequireFiles(directory);
        return manifest;
    }

    internal void RequireReceipt(OutputDirectory directory, string digest)
    {
        RequireFiles(directory);
        _ = ReadManifest(directory, digest);
    }

    private static byte[] ReadManifest(OutputDirectory directory, string digest)
    {
        var manifestPath = Path.Combine(directory.Path, ManifestLeaf);
        if (directory.Find(ManifestLeaf) is null || new FileInfo(manifestPath).Length > 32768)
            throw new IOException("The retained live part manifest is unavailable.");
        var body = File.ReadAllBytes(manifestPath);
        if (!Convert.ToHexString(SHA256.HashData(body)).Equals(digest, StringComparison.Ordinal))
            throw new IOException("The archived live part manifest differs from the verified change receipt.");
        return body;
    }

    internal void RequireFiles(OutputDirectory directory)
    {
        directory.RequireCurrent();
        if (StepOutputInventory.Wire(directory.Identity) != Directory ||
            LivePartWritePreflight.ReadFile(Path.Combine(directory.Path, DiskLeaf)) != Disk ||
            LivePartWritePreflight.ReadFile(Path.Combine(directory.Path, LiveLeaf)) != Live || Disk.Identity == Live.Identity)
            throw new IOException("The independent disk and live archives no longer match the retained manifest.");
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(LivePartBackup))]
internal sealed partial class LivePartBackupJson : JsonSerializerContext;
