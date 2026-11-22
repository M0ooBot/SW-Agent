using System.Security.Cryptography;
using System.Text.Json;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>The final receipt is the only publication boundary for a verified study capture.</summary>
internal static class StudyCapturePublication
{
    internal const string ManifestName = "capture.json";
    internal const int MaxManifestBytes = 128 * 1024;

    internal static string Commit(OutputDirectory staging, OutputDirectory run, ReadOnlySpan<byte> manifest, Action verify)
    {
        ArgumentNullException.ThrowIfNull(verify);
        ValidateSize(manifest.Length);
        if (staging.Identity == run.Identity)
            throw new IOException("The capture receipt requires a distinct private staging directory.");
        _ = Decode(run, manifest);
        staging.RequireCurrent();
        using (var file = new FileStream(Path.Combine(staging.Path, ManifestName), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(manifest);
            file.Flush(flushToDisk: true);
        }
        using var prepared = staging.Open(ManifestName);
        if (prepared.State.Length != manifest.Length ||
            prepared.State.Sha256 != Convert.ToHexString(SHA256.HashData(manifest)))
            throw new IOException("The prepared capture manifest changed.");
        verify();
        prepared.MoveNoReplace(run, ManifestName);
        return prepared.State.Sha256;
    }

    internal static OutputFileState Commit(OutputDirectory run, ReadOnlySpan<byte> manifest,
        Action<OutputFileState> prepare, Action<string, Action> publish)
    {
        ValidateSize(manifest.Length);
        _ = Decode(run, manifest);
        run.RequireCurrent();
        var stagedLeaf = $".{Guid.NewGuid():N}.capture-staged";
        using (var file = new FileStream(Path.Combine(run.Path, stagedLeaf), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(manifest);
            file.Flush(flushToDisk: true);
        }
        using var staged = run.Open(stagedLeaf);
        if (staged.State.Length != manifest.Length ||
            staged.State.Sha256 != Convert.ToHexString(SHA256.HashData(manifest)))
            throw new IOException("The staged study capture manifest changed.");
        prepare(staged.State);
        publish(stagedLeaf, () => staged.MoveNoReplace(run, ManifestName));
        return staged.State;
    }

    /// <summary>Reads a published receipt on restart. The caller retains the read pin while using the capture.</summary>
    internal static JsonElement ReadCommitted(OutputDirectory run, OutputDirectory.OutputFile receipt, string? expectedHash = null)
    {
        ValidateSize(receipt.State.Length);
        if (expectedHash is not null && !string.Equals(receipt.State.Sha256, expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The published capture manifest does not match its expected fingerprint.");
        return Decode(run, ReadPinned(run, receipt));
    }

    private static byte[] ReadPinned(OutputDirectory directory, OutputDirectory.OutputFile receipt)
    {
        if (directory.Find(ManifestName) != receipt.State.Identity)
            throw new IOException("The exact capture manifest no longer occupies its recorded path.");
        var bytes = File.ReadAllBytes(Path.Combine(directory.Path, ManifestName));
        if (bytes.LongLength != receipt.State.Length || Convert.ToHexString(SHA256.HashData(bytes)) != receipt.State.Sha256)
            throw new IOException("The pinned capture manifest changed.");
        return bytes;
    }

    private static JsonElement Decode(OutputDirectory run, ReadOnlySpan<byte> content)
    {
        try
        {
            var payload = JsonElement.Parse(content);
            var paths = PathIdentity.Comparer;
            if (!payload.GetProperty("verified").GetBoolean() || !payload.GetProperty("capturePublished").GetBoolean() ||
                !paths.Equals(payload.GetProperty("runFolder").GetString(), run.Path) ||
                !paths.Equals(payload.GetProperty("manifest").GetString(), Path.Combine(run.Path, ManifestName)) ||
                payload.GetProperty("runFolderIdentity").Deserialize<FileObjectIdentity>() != run.Identity)
                throw new IOException("The capture manifest is uncommitted or belongs to a different run directory.");
            var inputs = payload.GetProperty("capturedFiles").EnumerateArray().Select(row => new
            {
                Path = row.GetProperty("path").GetString(),
                State = row.GetProperty("state").Deserialize<FileFingerprint>(),
            }).ToArray();
            if (inputs is not [var assembly, var child, var sibling] ||
                inputs.Any(input => input.Path is null || !paths.Equals(Path.GetDirectoryName(input.Path), run.Path) ||
                    input.State is not { Length: > 0, Sha256.Length: 64 } state || !state.Sha256.All(char.IsAsciiHexDigit)) ||
                inputs.Select(input => input.Path).Distinct(paths).Count() != 3 ||
                inputs.Select(input => input.State!.Identity).Distinct().Count() != 3 ||
                !paths.Equals(Path.GetExtension(assembly.Path), ".sldasm") ||
                !ClosedStepPlan.IsPartLeaf(Path.GetFileName(child.Path)) ||
                !ClosedStepPlan.IsPartLeaf(Path.GetFileName(sibling.Path)))
                throw new IOException("The capture manifest does not declare a complete, distinct native file set in its run directory.");
            return payload;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new IOException("The capture manifest is incomplete or invalid.", ex);
        }
    }

    private static void ValidateSize(long bytes)
    {
        if (bytes is <= 0 or > MaxManifestBytes)
            throw new IOException("The capture manifest is empty or exceeds its bounded size.");
    }
}
