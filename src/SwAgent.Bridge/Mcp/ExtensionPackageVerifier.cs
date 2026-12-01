using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using SwAgent.Bridge.Knowledge;
using SwAgent.Core.Extensions;

namespace SwAgent.Bridge.Mcp;

internal sealed record ExtensionToolDefinition(string Name, string Title, string Effect, int TimeoutMinutes,
    bool NeedsSolidWorks, JsonElement Definition);

internal static class ExtensionPackageVerifier
{
    private static readonly JsonSerializerOptions ExactJson = new(JsonSerializerOptions.Web)
    {
        PropertyNameCaseInsensitive = false,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict,
    };

    internal static (InstalledExtension Package, ExtensionToolDefinition[] Tools) Verify(
        string path, string tree, ExtensionRelease? release, IReadOnlyCollection<InstalledExtension> installed, int currentApi = ExtensionJobs.CurrentExtensionApi)
    {
        var limits = VerifierLimits.Default;
        using var input = File.OpenRead(path);
        if (input.Length > limits.MaxAssetBytes)
            throw new InvalidDataException($"The zip exceeds the {limits.MaxAssetBytes}-byte size limit.");
        var digest = Convert.ToHexStringLower(SHA256.HashData(input));
        if (release is not null && (input.Length != release.Size || digest != release.Digest))
            throw new InvalidDataException("The package does not match the release asset's SHA-256 and size.");
        input.Position = 0;
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > limits.MaxEntries)
            throw new InvalidDataException("The zip has too many entries.");
        foreach (var entry in zip.Entries)
        {
            if (PackagePath.Problem(entry.FullName.TrimEnd('/')) is { } problem)
                throw new InvalidDataException($"The zip entry '{entry.FullName}' breaks the path rule: {problem}.");
            if (entry.FullName.EndsWith('/') && (entry.Length != 0 || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000))
                throw new InvalidDataException($"Invalid directory entry '{entry.FullName}'.");
        }
        PackageVerifier.Extract(zip, tree, limits);
        var inventory = ReadInventory(tree);
        var manifest = ReadJson<ExtensionManifest>(tree, "extension.json");
        if (!inventory.ContainsKey("README.md") || !inventory.ContainsKey("LICENSE"))
            throw new InvalidDataException("The package must contain README.md and LICENSE.");
        ValidateManifest(manifest, inventory, release, currentApi);
        if (inventory.Keys.FirstOrDefault(path => path is not ("README.md" or "LICENSE" or "extension.json" or "tools.json") &&
                path != manifest.Skill && !path.StartsWith("worker/", StringComparison.Ordinal) &&
                !path.StartsWith("frontend/", StringComparison.Ordinal)) is { } unexpected)
            throw new InvalidDataException($"'{unexpected}' is outside the extension package layout.");
        CheckPrefix(manifest, installed);
        var tools = ReadTools(tree, manifest);
        var hashes = inventory.Where(file => file.Key.StartsWith("worker/", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(file => file.Key["worker/".Length..], file => file.Value, StringComparer.OrdinalIgnoreCase);
        if (hashes.Keys.FirstOrDefault(file => !ExtensionInvocation.ValidWorkerPath(file)) is { } invalidWorkerFile)
            throw new InvalidDataException($"Worker file 'worker/{invalidWorkerFile}' must be a managed DLL in an ordinary path.");
        var worker = manifest.Worker;
        var first = worker.Entries[0];
        var job = JsonSerializer.SerializeToElement<object?>(null);
        var invocation = new ExtensionInvocation(manifest.Id, manifest.Name, manifest.Version, digest, release?.Owner ?? "unknown",
            first.Name, first.Type, Path.Combine(tree, "worker"), worker.Assembly["worker/".Length..],
            hashes, job, ExtensionInvocation.HashJob(job), [], false, manifest.VerifiedOn);
        WorkerLibraryFiles.Resolve(invocation, worker.Entries.Select(entry => entry.Type));
        return (new(manifest.Id, manifest.Version, release?.Source.AbsoluteUri, digest, manifest, hashes, true,
            DateTimeOffset.UtcNow, worker.Entries.SelectMany(entry => entry.Effects).Distinct(StringComparer.Ordinal).ToArray(),
            PackageVerifier.Sha256File(Path.Combine(tree, "package.json"))), tools);
    }

    internal static void ValidateInstalled(string folder, InstalledExtension package)
    {
        if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint) || package.InventoryDigest is null ||
            PackageVerifier.Sha256File(Path.Combine(folder, "package.json")) != package.InventoryDigest)
            throw new InvalidDataException($"Extension '{package.Id}' does not match its accepted package inventory SHA-256.");
        ReadInventory(folder);
    }

    internal static Dictionary<string, string> ReadInventory(string folder)
    {
        var limits = VerifierLimits.Default;
        var manifest = ReadJson<Inventory>(folder, "package.json");
        if (manifest.Files is null || manifest.Files.Length >= limits.MaxEntries)
            throw new InvalidDataException("package.json must list every file in its files array.");
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in manifest.Files)
        {
            if (file?.Path is not { } path || file.Sha256 is not { Length: 64 } || path == "package.json" ||
                PackagePath.Problem(path) is not null || !hashes.TryAdd(path, file.Sha256))
                throw new InvalidDataException($"Invalid or duplicate path or SHA-256 in package.json: '{file?.Path}'.");
        }
        var files = PackageVerifier.ExtractedFiles(folder, limits.MaxEntries);
        files.Remove("package.json");
        var remaining = limits.MaxExtractedBytes - new FileInfo(Path.Combine(folder, "package.json")).Length;
        foreach (var path in files)
        {
            if (!hashes.TryGetValue(path, out var expected))
                throw new InvalidDataException($"'{path}' is in the zip but unlisted in package.json.");
            using var file = File.OpenRead(Path.Combine(folder, path));
            remaining -= file.Length;
            if (remaining < 0)
                throw new InvalidDataException("The package exceeds the extracted size limit.");
            if (expected != Convert.ToHexStringLower(SHA256.HashData(file)))
                throw new InvalidDataException($"'{path}' does not match the SHA-256 in package.json.");
        }
        if (hashes.Keys.FirstOrDefault(path => !files.Contains(path)) is { } missing)
            throw new InvalidDataException($"'{missing}' is listed in package.json but missing from the zip.");
        return hashes;
    }

    internal static void CheckPrefix(ExtensionManifest manifest, IEnumerable<InstalledExtension> installed)
    {
        string[] reserved = ["sw_", "db_", "kit_", "api_", "gotchas_", "scripts_", "extension_", "test_"];
        if (reserved.Any(prefix => Overlap(manifest.ToolPrefix, prefix)))
            throw new InvalidDataException($"Tool prefix '{manifest.ToolPrefix}' is reserved.");
        if (installed.FirstOrDefault(item => item.Id != manifest.Id && Overlap(manifest.ToolPrefix, item.Manifest.ToolPrefix)) is { } conflict)
            throw new InvalidDataException($"Tool prefix '{manifest.ToolPrefix}' clashes with '{conflict.Id}'.");
    }

    private static bool Overlap(string left, string right) =>
        left.StartsWith(right, StringComparison.Ordinal) || right.StartsWith(left, StringComparison.Ordinal);

    private static void ValidateManifest(ExtensionManifest manifest, Dictionary<string, string> inventory, ExtensionRelease? release, int currentApi)
    {
        if (manifest.Schema != 1)
            throw new InvalidDataException($"Unsupported extension.json schema {manifest.Schema}.");
        if (!ExtensionInvocation.IsId(manifest.Id) || !ExtensionInvocation.IsVersion(manifest.Version) ||
            !SemanticVersion.TryParse(manifest.Version, out _))
            throw new InvalidDataException("The extension id or version is invalid.");
        if (!SingleLine(manifest.Name, 160) || !SingleLine(manifest.Description, 160) ||
            manifest.Publisher is null || !SingleLine(manifest.Publisher.Name, 160) ||
            manifest.Publisher.Github is null || manifest.Publisher.Github.Length > 100 || manifest.Publisher.Github.Any(char.IsControl))
            throw new InvalidDataException("The manifest must declare a name, a one-line description of at most 160 characters, and a publisher.");
        if (release is not null)
        {
            if (!manifest.Publisher.Github.Equals(release.Owner, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"publisher.github does not match the release owner ({release.Owner}).");
            if (release.FileName != $"{manifest.Id}-{manifest.Version}.swext.zip")
                throw new InvalidDataException("The release asset name does not match the manifest id and version.");
        }
        if (ExtensionJobs.Compatibility(manifest, currentApi) is { } incompatible)
            throw new InvalidDataException(incompatible);
        if (manifest.VerifiedOn is null || manifest.VerifiedOn.Any(revision => !SemanticVersion.TryParse(revision, out _)))
            throw new InvalidDataException("verifiedOn must list SolidWorks revision numbers.");
        if (manifest.ToolPrefix is not { Length: > 0 and < 32 } || !ToolName(manifest.ToolPrefix))
            throw new InvalidDataException("The tool prefix is invalid.");
        if (manifest.Worker is not { Entries.Length: > 0 } worker ||
            worker.Entries.Any(entry => !ExtensionJobs.ValidEntry(entry)) ||
            worker.Entries.Select(entry => entry.Name).Distinct(StringComparer.Ordinal).Count() != worker.Entries.Length ||
            worker.Assembly is null || !worker.Assembly.StartsWith("worker/", StringComparison.Ordinal) ||
            !ExtensionInvocation.ValidWorkerPath(worker.Assembly["worker/".Length..]) || !inventory.ContainsKey(worker.Assembly))
            throw new InvalidDataException("The worker assembly and entry declarations are invalid.");
        if (manifest.Frontend is not { Command.Length: > 0 } frontend || !ValidFrontendStartup(frontend.StartupSeconds) ||
            frontend.Service != manifest.Id || frontend.Command.Any(argument => argument is null || argument.Contains('\0')) ||
            !frontend.Command[0].StartsWith("frontend/", StringComparison.Ordinal) || !inventory.ContainsKey(frontend.Command[0]))
            throw new InvalidDataException("The frontend must name a packaged command, the extension's service and startupSeconds from 1 to 60.");
        if (manifest.Tools != "tools.json" || !inventory.ContainsKey(manifest.Tools) ||
            (manifest.Skill is not null && (manifest.Skill != "skill/SKILL.md" || !inventory.ContainsKey(manifest.Skill))))
            throw new InvalidDataException("The tools or skill path does not match the package layout.");
    }

    internal static bool ValidFrontendStartup(int seconds) => seconds is >= 1 and <= 60;

    internal static ExtensionToolDefinition[] ReadTools(string folder, ExtensionManifest manifest)
    {
        const string toolsPath = "tools.json";
        var root = ReadJson<JsonElement>(folder, toolsPath);
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (Property(root, "tools") is not { ValueKind: JsonValueKind.Array } list || list.GetArrayLength() > 32)
            throw new InvalidDataException("tools.json must be a tools/list result with at most 32 tools.");
        return list.EnumerateArray().Select(ReadTool).ToArray();

        ExtensionToolDefinition ReadTool(JsonElement definition)
        {
            var name = StringProperty(definition, "name");
            if (name is not { Length: > 0 and <= 32 } || !ToolName(name) ||
                !name.StartsWith(manifest.ToolPrefix, StringComparison.Ordinal) || !names.Add(name))
                throw new InvalidDataException($"Tool name '{name}' is invalid, duplicate, longer than 32 characters, or missing the declared prefix.");
            if (StringProperty(definition, "description") is not { Length: > 0 and < 2048 })
                throw new InvalidDataException($"Tool '{name}' needs a description shorter than 2,048 characters.");
            var input = Property(definition, "inputSchema");
            if (StringProperty(input, "type") != "object")
                throw new InvalidDataException($"Tool '{name}' needs an object inputSchema.");
            var annotations = Property(definition, "annotations");
            var read = Property(annotations, "readOnlyHint");
            var destructive = Property(annotations, "destructiveHint");
            if (!IsBoolean(read) && read.ValueKind != JsonValueKind.Undefined ||
                !IsBoolean(destructive) && destructive.ValueKind != JsonValueKind.Undefined ||
                !IsBoolean(read) && !IsBoolean(destructive))
                throw new InvalidDataException($"Tool '{name}' needs a boolean readOnlyHint or destructiveHint.");
            var meta = Property(definition, "_meta");
            if (meta.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
                throw new InvalidDataException($"Tool '{name}' has invalid _meta.");
            var effectValue = Property(meta, "sw-agent/effects");
            var effect = effectValue.ValueKind == JsonValueKind.Undefined ? "read-only" : StringProperty(meta, "sw-agent/effects");
            if (effect is not ("read-only" or "writes-new-files" or "modifies-models" or "edits-open-document") ||
                (read.ValueKind == JsonValueKind.True && effect != "read-only"))
                throw new InvalidDataException($"Tool '{name}' has invalid effects or declares readOnlyHint for an effect other than read-only.");
            var timeout = Property(meta, "sw-agent/timeoutMinutes");
            var minutes = 2;
            if (timeout.ValueKind != JsonValueKind.Undefined &&
                (timeout.ValueKind != JsonValueKind.Number || !timeout.TryGetInt32(out minutes) || minutes is < 1 or > 150))
                throw new InvalidDataException($"Tool '{name}' needs a timeoutMinutes from 1 to 150.");
            var solidWorks = Property(meta, "sw-agent/needsSolidWorks");
            if (solidWorks.ValueKind != JsonValueKind.Undefined && !IsBoolean(solidWorks) ||
                solidWorks.ValueKind == JsonValueKind.False && effect != "read-only")
                throw new InvalidDataException($"Tool '{name}' has invalid needsSolidWorks metadata.");
            var title = StringProperty(definition, "title") ?? StringProperty(annotations, "title") ?? name;
            if (!SingleLine(title, 160))
                throw new InvalidDataException($"Tool '{name}' has an invalid title.");
            return new(name, title, effect, minutes, solidWorks.ValueKind != JsonValueKind.False, definition);
        }
    }

    private static bool SingleLine(string? text, int limit) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= limit && !text.Any(char.IsControl);
    private static bool ToolName(string value) => value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    private static bool IsBoolean(JsonElement value) => value.ValueKind is JsonValueKind.True or JsonValueKind.False;
    private static JsonElement Property(JsonElement root, string key) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var value) ? value : default;
    private static string? StringProperty(JsonElement root, string key) =>
        Property(root, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static T ReadJson<T>(string folder, string path)
    {
        var bytes = KnowledgeFiles.Read(Path.Combine(folder, path), KnowledgeFiles.MaxJsonBytes);
        if (!System.Text.Unicode.Utf8.IsValid(bytes))
            throw new InvalidDataException($"'{path}' must use UTF-8.");
        using var json = JsonDocument.Parse(bytes);
        CheckDuplicateProperties(json.RootElement, path);
        return json.RootElement.Deserialize<T>(ExactJson)
            ?? throw new InvalidDataException($"'{path}' is required.");
    }

    private static void CheckDuplicateProperties(JsonElement node, string path)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in node.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                    throw new InvalidDataException($"'{path}' repeats JSON property '{property.Name}'.");
                CheckDuplicateProperties(property.Value, path);
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray())
                CheckDuplicateProperties(item, path);
        }
    }

    private sealed record Inventory(InventoryFile[] Files);
    private sealed record InventoryFile(string Path, string Sha256);
}
