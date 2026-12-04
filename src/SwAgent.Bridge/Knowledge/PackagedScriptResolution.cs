using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Knowledge;

internal sealed record ResolvedPackagedFileWrite(WritePreflightRequest Scope, PackagedFileProvenance Provenance,
    string Code, string Title, int TimeoutMinutes, bool DryRun = false, bool AllowOpenUpgrade = false);
internal sealed record ResolvedConfigurationSplit(ConfigurationSplitInspection Scope, PackagedFileProvenance Package, int TimeoutMinutes);

internal sealed record PackagedScriptResolution(JsonElement Payload, int TimeoutMinutes, ToolResult? Error,
    PackageWriteBinding? Write = null, ResolvedPackagedFileWrite? Export = null, bool InspectUpgradeTargets = false,
    IReadOnlyList<string>? ReadTargets = null, bool InspectConfigurationSplit = false, ResolvedConfigurationSplit? Split = null)
{
    internal static PackagedScriptResolution Failed(ErrorCode code, string message) =>
        new(default, 0, ToolResult.Failure(code, $"{VerifiedScriptRequest.PackageTool}: {message}"));

    // Called with a lease on package. Only the checked bytes travel to the worker.
    internal static PackagedScriptResolution Resolve(KnowledgePackage package, string? verifiedManifestSha256, string id,
        JsonElement parameters, bool dryRun, CallerInfo caller)
    {
        var script = package.Scripts.FirstOrDefault(candidate => candidate.Id == id);
        if (script is null)
            return Failed(ErrorCode.NotFound, $"Package {package.Version} has no script '{id}'.");
        var write = script.Effects != "read-only";
        var inspectUpgrade = script.Id == UpgradeTargetInspection.ScriptId &&
            script.Effects == "modifies-models" && script.Irreversible && !script.OpenTargets &&
            script.Sha256 == UpgradeTargetInspection.ScriptSha256;
        if (write && !inspectUpgrade && (script.Effects is not ("writes-new-files" or "modifies-models") ||
            (script.OpenTargets && script.Id is not (UpgradeTargetInspection.ScriptId or ConfigurationSplitInspection.ScriptId))))
            return Failed(ErrorCode.InvalidArgument, $"No write executor supports packaged script '{id}' with effect '{script.Effects}'.");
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
            if (inspectUpgrade)
                return new(UpgradeTargetInspection.Bind(parameters, caller), 0, null, InspectUpgradeTargets: true);
            if (script.Id == ConfigurationSplitInspection.ScriptId && StrictUtf8.GetString(codeBytes) is
                (ConfigurationSplitInspection.SourceCode or ConfigurationSplitInspection.OpenSourceCode))
            {
                var splitCode = StrictUtf8.GetString(codeBytes);
                var allowOpen = splitCode == ConfigurationSplitInspection.OpenSourceCode;
                using var splitMetadata = JsonDocument.Parse(metadataBytes);
                var declared = splitMetadata.RootElement;
                if (script.Effects != "writes-new-files" || script.Irreversible || script.OpenTargets != allowOpen ||
                    !declared.TryGetProperty("supportsDryRun", out var supports) || supports.ValueKind != JsonValueKind.True)
                    return Failed(ErrorCode.PreflightFailed, "The split candidate does not declare the reviewed master profile.");
                var scope = ConfigurationSplitInspection.Bind(parameters, caller) with { AllowOpenMaster = allowOpen };
                if (dryRun)
                    return new(scope.ToPayload(), 0, null, InspectConfigurationSplit: true);
                if (!declared.TryGetProperty("timeoutMinutes", out var splitDuration) || splitDuration.ValueKind != JsonValueKind.Number ||
                    !splitDuration.TryGetInt32(out var splitTimeout) || splitTimeout <= 0 || splitTimeout > int.MaxValue / 60_000)
                    return Failed(ErrorCode.InvalidArgument, "The split timeout is outside the supported range.");
                var splitPackage = new PackagedFileProvenance(package.Version, verifiedManifestSha256, script.Sha256,
                    StrictUtf8.GetString(metadataBytes), VerifiedMajors(package, script, declared), splitCode);
                return new(default, splitTimeout, null, Split: new(scope with { IncludeWriteEvidence = true }, splitPackage, splitTimeout));
            }
            if (write)
            {
                using var metadata = JsonDocument.Parse(metadataBytes);
                if (!metadata.RootElement.TryGetProperty("timeoutMinutes", out var duration) ||
                    duration.ValueKind != JsonValueKind.Number || !duration.TryGetInt32(out var timeout) ||
                    timeout <= 0 || timeout > int.MaxValue / 60_000)
                    return Failed(ErrorCode.InvalidArgument, "The script timeout is outside the supported range.");
                if (script.Id != PackageWriteBinding.SupportedId)
                {
                    if (dryRun && script.Id != PackagedFileProvenance.UpgradePartScriptId)
                        return Failed(ErrorCode.InvalidArgument, $"Script '{id}' does not support dry runs.");
                    var code = StrictUtf8.GetString(codeBytes);
                    var provenance = new PackagedFileProvenance(package.Version, verifiedManifestSha256, script.Sha256,
                        StrictUtf8.GetString(metadataBytes), VerifiedMajors(package, script, metadata.RootElement), code);
                    var title = provenance.Validate(code);
                    provenance = provenance.PreserveHistoricalWire(code);
                    var scope = WritePreflightRequest.FromPackage(provenance, parameters, caller);
                    if ((scope.NativeEdit is null ? "writes-new-files" : "modifies-models") != script.Effects ||
                        provenance.Irreversible != script.Irreversible)
                        return Failed(ErrorCode.PreflightFailed, "The installed script declaration does not match its manifest.");
                    return new(default, timeout, null, Export: new(scope, provenance, code, title, timeout, dryRun,
                        AllowOpenUpgrade: script.OpenTargets && code == OpenPartVersionUpgrade.Code));
                }
                if (script.Sha256 != PackageWriteBinding.SupportedScriptSha256)
                    return Failed(ErrorCode.PreflightFailed, $"The installed package does not match the supported convert-step script.");
                if (!dryRun)
                    return Failed(ErrorCode.InvalidArgument, "convert-step currently supports dryRun: true only. Native import and publication are unavailable.");
                var binding = new PackageWriteBinding(package.Version, verifiedManifestSha256, script.Sha256,
                    StrictUtf8.GetString(codeBytes), StrictUtf8.GetString(metadataBytes),
                    PackageWriteBinding.BindParameters(parameters, caller), dryRun);
                binding.Validate();
                return new(default, timeout, null, binding);
            }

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
            return new(payload, request.TimeoutMinutes, null, ReadTargets: request.Targets);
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

    private static IReadOnlyList<int> VerifiedMajors(KnowledgePackage package, PackagedScript script, JsonElement metadata)
    {
        if (script.Status != "verified" || !metadata.TryGetProperty("evidence", out var evidence) ||
            evidence.ValueKind != JsonValueKind.Array || evidence.GetArrayLength() > 64)
            return [];
        var verified = new SortedSet<int>();
        foreach (var reference in evidence.EnumerateArray())
        {
            if (reference.ValueKind != JsonValueKind.String || reference.GetString() is not { Length: > 0 and <= 150 } id ||
                !id.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'))
                continue;
            var path = $"skills/sw-macro-database/evidence/{id}.json";
            if (!package.Files.Any(file => file.Path == path))
                continue;
            var bytes = ReadFile(package, path, 64 * 1024);
            try
            {
                using var document = JsonDocument.Parse(bytes);
                var record = document.RootElement;
                if (record.ValueKind == JsonValueKind.Object &&
                    HasText(record, "id", id) && HasText(record, "subject", script.Id) &&
                    HasText(record, "language", "csharp") && HasText(record, "scope", "full") &&
                    HasText(record, "result", "pass") && record.TryGetProperty("major", out var major) &&
                    major.ValueKind == JsonValueKind.Number && major.TryGetInt32(out var version) &&
                    script.Majors.Contains(version) && RevisionMatchesMajor(record, version))
                    verified.Add(version);
            }
            catch (JsonException)
            {
                // An unusable evidence record cannot waive approval.
            }
        }
        return [.. verified];
    }

    private static bool HasText(JsonElement element, string key, string expected) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && value.ValueEquals(expected);

    private static bool RevisionMatchesMajor(JsonElement evidence, int major) =>
        evidence.TryGetProperty("swRevision", out var revision) && (revision.ValueKind == JsonValueKind.Null ||
            (revision.ValueKind == JsonValueKind.String && Version.TryParse(revision.GetString(), out var parsed) && parsed.Major == major));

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
