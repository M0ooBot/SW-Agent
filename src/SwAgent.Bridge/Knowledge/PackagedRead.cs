using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Knowledge;

internal sealed record PackagedRead(JsonElement Payload, int TimeoutMinutes, ToolResult? Error)
{
    internal static PackagedRead Failed(ErrorCode code, string message) =>
        new(default, 0, ToolResult.Failure(code, $"{VerifiedScriptRequest.PackageTool}: {message}"));

    // Called with a lease on package. Only the checked bytes travel to the worker.
    internal static PackagedRead Resolve(KnowledgePackage package, string? verifiedManifestSha256, string id,
        JsonElement parameters, bool dryRun, CallerInfo caller)
    {
        var script = package.Scripts.FirstOrDefault(candidate => candidate.Id == id);
        if (script is null)
            return Failed(ErrorCode.NotFound, $"Package {package.Version} has no script '{id}'.");
        if (script.Effects != "read-only")
            return Failed(ErrorCode.InvalidArgument, $"Script '{id}' declares '{script.Effects}'. Only read-only packaged scripts can run.");
        if (verifiedManifestSha256 is null || package.PackageJsonSha256 != verifiedManifestSha256)
            return Failed(ErrorCode.PreflightFailed, $"Package {package.Version} has no verified installation manifest.");

        try
        {
            var prefix = $"scripts/{script.Id}";
            var metadataBytes = ReadFile(package, $"{prefix}/script.json", 256 * 1024);
            var codeBytes = ReadFile(package, $"{prefix}/script.csx", VerifiedScriptRequest.MaxCodeLength * 4);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(metadataBytes);
            hash.AppendData(codeBytes);
            if (Convert.ToHexStringLower(hash.GetHashAndReset()) != script.Sha256)
                throw new KnowledgePackageException($"Script '{id}' no longer matches the verified manifest.");

            CheckUtf8(metadataBytes);
            CheckUtf8(codeBytes);
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("packageVersion", package.Version);
                writer.WritePropertyName("metadata");
                writer.WriteRawValue(metadataBytes);
                writer.WriteString("code", StrictUtf8.GetString(codeBytes));
                writer.WritePropertyName("params");
                parameters.WriteTo(writer);
                writer.WriteBoolean("dryRun", dryRun);
                writer.WriteEndObject();
            }
            using var document = JsonDocument.Parse(buffer.WrittenMemory);
            var payload = document.RootElement.Clone();
            var request = VerifiedScriptRequest.Parse(payload, caller);
            return new(payload, request.TimeoutMinutes, null);
        }
        catch (ArgumentException ex)
        {
            return new(default, 0, ToolResult.Failure(ErrorCode.InvalidArgument, ex.Message));
        }
        catch (Exception ex) when (ex is KnowledgePackageException or IOException or UnauthorizedAccessException or JsonException)
        {
            return Failed(ErrorCode.PreflightFailed, $"Cannot verify script '{id}' in package {package.Version}. {ex.Message}");
        }
    }

    private static byte[] ReadFile(KnowledgePackage package, string relative, int maxBytes)
    {
        if (PackagePath.Problem(relative) is { } problem)
            throw new KnowledgePackageException($"Invalid path '{relative}': {problem}.");
        var file = package.Files.SingleOrDefault(item => item.Path == relative);
        if (file is null || file.Size < 0 || file.Size > maxBytes)
            throw new KnowledgePackageException($"'{relative}' is missing from the manifest or exceeds {maxBytes} bytes.");

        var path = package.Root;
        CheckPath(path, directory: true);
        var parts = relative.Split('/');
        foreach (var part in parts[..^1])
        {
            path = Path.Combine(path, part);
            CheckPath(path, directory: true);
        }
        path = Path.Combine(path, parts[^1]);
        CheckPath(path, directory: false);
        using var stream = File.OpenRead(path);
        if (stream.Length != file.Size)
            throw new KnowledgePackageException($"'{relative}' has changed size.");
        var bytes = new byte[(int)file.Size];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1 || PackageVerifier.Sha256(bytes) != file.Sha256)
            throw new KnowledgePackageException($"'{relative}' no longer matches the verified manifest.");
        return bytes;
    }

    private static void CheckPath(string path, bool directory)
    {
        var attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != directory)
            throw new KnowledgePackageException($"'{path}' is an unexpected file type or redirect.");
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static void CheckUtf8(byte[] bytes)
    {
        if (bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            throw new KnowledgePackageException("The script contains a UTF-8 byte-order mark.");
        if (!System.Text.Unicode.Utf8.IsValid(bytes))
            throw new KnowledgePackageException("The script contains invalid UTF-8.");
    }
}
