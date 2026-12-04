using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using SwAgent.Core.Extensions;

namespace SwAgent.Extensions.Packaging;

/// <summary>Verifies extension archives and prepares tool calls using the installer's package rules.</summary>
public static partial class ExtensionPackage
{
    private static readonly JsonSerializerOptions ExactJson = new(JsonSerializerOptions.Web)
    {
        PropertyNameCaseInsensitive = false,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict,
    };

    /// <summary>Extension API versions this library verifies.</summary>
    public static IReadOnlyList<int> SupportedExtensionApis { get; } =
        Array.AsReadOnly(Enumerable.Range(1, ExtensionCompatibility.CurrentExtensionApi).ToArray());

    private static readonly Lazy<(string Bridge, SemanticVersion Kit)> Runtime = new(() =>
    {
        var metadata = typeof(ExtensionPackage).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .ToDictionary(attribute => attribute.Key, attribute => attribute.Value, StringComparer.Ordinal);
        return (metadata["SwAgent.BridgeVersion"]!, SemanticVersion.Parse(metadata["SwAgent.KitVersion"]!));
    });

    /// <summary>
    /// Verifies an archive without loading its assemblies or starting its front end.
    /// The extraction destination must be absent or empty. The caller owns the extracted tree, including on refusal.
    /// </summary>
    public static PackageReport Verify(string zipPath, VerifyOptions options) =>
        Verify(zipPath, options, Runtime.Value.Bridge, Runtime.Value.Kit);

    internal static PackageReport Verify(string zipPath, VerifyOptions options, string bridge, SemanticVersion kit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ExtractTo);
        var tree = Path.GetFullPath(options.ExtractTo);
        if (Directory.Exists(tree) && (File.GetAttributes(tree).HasFlag(FileAttributes.ReparsePoint) ||
            Directory.EnumerateFileSystemEntries(tree).Any()))
            throw new ArgumentException("ExtractTo must be an ordinary empty directory or an absent path.", nameof(options));
        if (options.ExtensionApi is <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "ExtensionApi must be positive.");
        var currentApi = options.ExtensionApi ?? ExtensionCompatibility.CurrentExtensionApi;
        var release = options.Release;
        if (release is not null && (string.IsNullOrWhiteSpace(release.Owner) || string.IsNullOrWhiteSpace(release.FileName) ||
            release.Size < 0 || !IsSha256(release.Sha256)))
            throw new ArgumentException("The release binding is incomplete or invalid.", nameof(options));
        if (options.Installed?.Any(item => item is null || !ExtensionInvocation.IsId(item.Id) ||
            string.IsNullOrWhiteSpace(item.ToolPrefix)) == true)
            throw new ArgumentException("The installed package identities are invalid.", nameof(options));

        var limits = VerifierLimits.Default;
        ExtensionManifest? manifest = null;
        string? digest = null;
        ToolInfo[] tools = [];
        Dictionary<string, string>? hashes = null;
        string? inventoryDigest = null;
        List<PackageProblem> problems = [];
        string[] command = [];
        var stage = "archive";
        string? problemPath = null;
        try
        {
            using (var input = File.OpenRead(zipPath))
            {
                if (input.Length > limits.MaxAssetBytes)
                    throw new InvalidDataException($"The zip exceeds the {limits.MaxAssetBytes}-byte size limit.");
                digest = Convert.ToHexStringLower(SHA256.HashData(input));
                if (release is not null && (input.Length != release.Size || digest != release.Sha256))
                {
                    stage = "release";
                    throw new InvalidDataException("The package does not match the release asset's SHA-256 and size.");
                }
                input.Position = 0;
                using var zip = new ZipArchive(input, ZipArchiveMode.Read);
                if (zip.Entries.Count > limits.MaxEntries)
                    throw new InvalidDataException("The zip has too many entries.");
                foreach (var entry in zip.Entries)
                {
                    if (PackagePath.Problem(entry.FullName.TrimEnd('/')) is { } problem)
                        throw new InvalidDataException($"The zip entry '{entry.FullName}' breaks the path rule: {problem}.");
                    if (entry.FullName.EndsWith('/') && (entry.Length != 0 || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000))
                        throw new InvalidDataException($"Invalid directory entry '{entry.FullName}'.");
                }
                PackageArchive.Extract(zip, tree, limits);
            }
            stage = "inventory";
            problemPath = "package.json";
            var inventory = ReadInventory(tree);
            inventoryDigest = PackageArchive.Sha256File(Path.Combine(tree, "package.json"));
            stage = "manifest";
            problemPath = "extension.json";
            manifest = ReadJson<ExtensionManifest>(tree, "extension.json");
            if (!inventory.ContainsKey("README.md") || !inventory.ContainsKey("LICENSE"))
                problems.Add(new("layout", "The package must contain README.md and LICENSE."));
            var checks = ValidateManifest(manifest, inventory, release, currentApi, bridge, kit, problems);
            if (checks.Layout &&
                inventory.Keys.FirstOrDefault(path => path is not ("README.md" or "LICENSE" or "extension.json" or "tools.json") &&
                    path != manifest.Skill && !path.StartsWith("worker/", StringComparison.Ordinal) &&
                    !path.StartsWith("frontend/", StringComparison.Ordinal)) is { } unexpected)
                problems.Add(new("layout", $"'{unexpected}' is outside the extension package layout.", unexpected));

            if (checks.Prefix)
                Check("prefix", "extension.json", () => CheckPrefix(manifest, options.Installed ?? []));
            if (checks.Tools)
                Check("tools", "tools.json", () => tools = ReadTools(tree, manifest));
            if (checks.Worker)
                Check("worker", manifest.Worker.Assembly, CheckWorker);
            if (checks.FrontEnd && problems.Count == 0)
                command = [Path.Combine(tree, manifest.Frontend.Command[0].Replace('/', Path.DirectorySeparatorChar)),
                    .. manifest.Frontend.Command[1..]];

            void CheckWorker()
            {
                hashes = inventory.Where(file => file.Key.StartsWith("worker/", StringComparison.Ordinal))
                    .ToDictionary(file => file.Key["worker/".Length..], file => file.Value, StringComparer.OrdinalIgnoreCase);
                if (hashes.Keys.FirstOrDefault(file => !ExtensionInvocation.ValidWorkerPath(file)) is { } invalid)
                    throw new InvalidDataException($"Worker file 'worker/{invalid}' must be a managed DLL in an ordinary path.");
                var worker = manifest.Worker;
                var first = worker.Entries[0];
                var job = JsonSerializer.SerializeToElement<object?>(null);
                var invocation = new ExtensionInvocation(manifest.Id, manifest.Name, manifest.Version, digest,
                    release?.Owner ?? "unknown", first.Name, first.Type, Path.Combine(tree, "worker"),
                    worker.Assembly["worker/".Length..], hashes, job, ExtensionInvocation.HashJob(job), [], false, manifest.VerifiedOn);
                WorkerLibraryFiles.ResolvePackage(invocation, worker.Entries.Select(entry => entry.Type));
            }
        }
        catch (Exception error) when (IsContentProblem(error) || stage == "archive" && error is EndOfStreamException)
        {
            problems.Add(new(stage, error.Message, problemPath));
        }

        return new PackageReport(problems.Count == 0, manifest?.Id, manifest?.Version, manifest?.Requires?.ExtensionApi,
            digest, tree, Array.AsReadOnly(command), Array.AsReadOnly(tools), problems.AsReadOnly())
        {
            Manifest = manifest,
            WorkerHashes = hashes,
            InventoryDigest = inventoryDigest,
        };

        void Check(string code, string path, Action check)
        {
            try { check(); }
            catch (Exception error) when (IsContentProblem(error))
            {
                problems.Add(new(code, error.Message, path));
            }
        }
    }

    private static bool IsContentProblem(Exception error) =>
        error is InvalidDataException or JsonException or PackageContentException or WorkerPackageException;

    private static bool IsSha256(string? digest) => digest is { Length: 64 } &&
        digest.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static void ValidateInstalled(string folder, InstalledExtension package)
    {
        if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint) || package.InventoryDigest is null ||
            PackageArchive.Sha256File(Path.Combine(folder, "package.json")) != package.InventoryDigest)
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
            if (file?.Path is not { } path || !IsSha256(file.Sha256) || path == "package.json" ||
                PackagePath.Problem(path) is not null || !hashes.TryAdd(path, file.Sha256!))
                throw new InvalidDataException($"Invalid or duplicate path or SHA-256 in package.json: '{file?.Path}'.");
        }
        var files = PackageArchive.ExtractedFiles(folder, limits.MaxEntries);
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

    internal static void CheckPrefix(ExtensionManifest manifest, IEnumerable<InstalledPackage> installed)
    {
        string[] reserved = ["sw_", "db_", "kit_", "api_", "gotchas_", "scripts_", "extension_", "test_"];
        if (reserved.Any(prefix => Overlap(manifest.ToolPrefix, prefix)))
            throw new InvalidDataException($"Tool prefix '{manifest.ToolPrefix}' is reserved.");
        if (installed.FirstOrDefault(item => item.Id != manifest.Id && Overlap(manifest.ToolPrefix, item.ToolPrefix)) is { } conflict)
            throw new InvalidDataException($"Tool prefix '{manifest.ToolPrefix}' clashes with '{conflict.Id}'.");
    }

    private static bool Overlap(string left, string right) =>
        left.StartsWith(right, StringComparison.Ordinal) || right.StartsWith(left, StringComparison.Ordinal);

    private static ManifestChecks ValidateManifest(ExtensionManifest manifest, Dictionary<string, string> inventory,
        ReleaseBinding? release, int currentApi, string bridge, SemanticVersion kit, List<PackageProblem> problems)
    {
        if (manifest.Schema != 1)
        {
            Report($"Unsupported extension.json schema {manifest.Schema}.");
            return default;
        }

        var identity = ExtensionInvocation.IsId(manifest.Id) && ExtensionInvocation.IsVersion(manifest.Version) &&
            SemanticVersion.TryParse(manifest.Version, out _);
        if (!identity)
            Report("The extension id or version is invalid.");
        var publisher = manifest.Publisher?.Github;
        var publisherValid = publisher is { Length: <= 100 } && !publisher.Any(char.IsControl);
        if (!SingleLine(manifest.Name, 160) || !SingleLine(manifest.Description, 160) ||
            !SingleLine(manifest.Publisher?.Name, 160) || !publisherValid)
            Report("The manifest must declare a name, a one-line description of at most 160 characters, and a publisher.");
        if (release is not null)
        {
            if (publisherValid && !string.Equals(publisher, release.Owner, StringComparison.OrdinalIgnoreCase))
                Report($"publisher.github does not match the release owner ({release.Owner}).", "release");
            if (identity && release.FileName != $"{manifest.Id}-{manifest.Version}.swext.zip")
                Report("The release asset name does not match the manifest id and version.", "release");
        }

        if (ExtensionCompatibility.Compatibility(manifest, currentApi, bridge, kit) is { } incompatible)
            Report(incompatible);
        if (manifest.VerifiedOn is null || manifest.VerifiedOn.Any(revision => !SemanticVersion.TryParse(revision, out _)))
            Report("verifiedOn must list SolidWorks revision numbers.");
        var prefix = manifest.ToolPrefix is { Length: > 0 and < 32 } && ToolName(manifest.ToolPrefix);
        if (!prefix)
            Report("The tool prefix is invalid.");

        var workerValid = manifest.Worker is { Entries.Length: > 0 } worker &&
            worker.Entries.All(ExtensionCompatibility.ValidEntry) &&
            worker.Entries.Select(entry => entry.Name).Distinct(StringComparer.Ordinal).Count() == worker.Entries.Length &&
            worker.Assembly is { } assembly && assembly.StartsWith("worker/", StringComparison.Ordinal) &&
            ExtensionInvocation.ValidWorkerPath(assembly["worker/".Length..]) && inventory.ContainsKey(assembly);
        if (!workerValid)
            Report("The worker assembly and entry declarations are invalid.");

        var frontendValid = manifest.Frontend is { Command.Length: > 0 } frontend && ValidFrontendStartup(frontend.StartupSeconds) &&
            frontend.Service == manifest.Id && frontend.Command.All(argument => argument is not null && !argument.Contains('\0')) &&
            frontend.Command[0].StartsWith("frontend/", StringComparison.Ordinal) && inventory.ContainsKey(frontend.Command[0]);
        if (!frontendValid)
            Report("The frontend must name a packaged command, the extension's service and startupSeconds from 1 to 60.");

        var toolsValid = manifest.Tools == "tools.json" && inventory.ContainsKey(manifest.Tools);
        if (!toolsValid || manifest.Skill is not null && (manifest.Skill != "skill/SKILL.md" || !inventory.ContainsKey(manifest.Skill)))
            Report("The tools or skill path does not match the package layout.");

        return new(true, prefix, prefix && toolsValid, identity && workerValid, frontendValid);

        void Report(string message, string code = "manifest") => problems.Add(new(code, message, "extension.json"));
    }

    private readonly record struct ManifestChecks(bool Layout, bool Prefix, bool Tools, bool Worker, bool FrontEnd);

    internal static bool ValidFrontendStartup(int seconds) => seconds is >= 1 and <= 60;

    internal static ToolInfo[] ReadTools(string folder, ExtensionManifest manifest)
    {
        const string toolsPath = "tools.json";
        var root = ReadJson<JsonElement>(folder, toolsPath);
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (Property(root, "tools") is not { ValueKind: JsonValueKind.Array } list || list.GetArrayLength() > 32)
            throw new InvalidDataException("tools.json must be a tools/list result with at most 32 tools.");
        return list.EnumerateArray().Select(ReadTool).ToArray();

        ToolInfo ReadTool(JsonElement definition)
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
        using var input = OpenPackageJson(folder, path);
        const int maxJsonBytes = 16 << 20;
        if (input.Length > maxJsonBytes)
            throw new InvalidDataException($"'{path}' exceeds the {maxJsonBytes}-byte limit.");
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1)
            throw new InvalidDataException($"'{path}' exceeds its declared length.");
        if (!System.Text.Unicode.Utf8.IsValid(bytes))
            throw new InvalidDataException($"'{path}' must use UTF-8.");
        using var json = JsonDocument.Parse(bytes);
        ValidateJson(json.RootElement, path);
        return json.RootElement.Deserialize<T>(ExactJson)
            ?? throw new InvalidDataException($"'{path}' is required.");
    }

    private static FileStream OpenPackageJson(string folder, string path)
    {
        var source = Path.Combine(folder, path);
        try
        {
            var attributes = File.GetAttributes(source);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException($"Package slot '{path}' must be an ordinary JSON file.");
            return File.OpenRead(source);
        }
        catch (FileNotFoundException error)
        {
            throw new InvalidDataException($"Package is missing '{path}'.", error);
        }
    }

    private static void ValidateJson(JsonElement node, string path)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in node.EnumerateObject())
            {
                string name;
                try { name = property.Name; }
                catch (InvalidOperationException error) { throw InvalidJsonString(path, error); }
                if (!seen.Add(name))
                    throw new InvalidDataException($"'{path}' repeats JSON property '{name}'.");
                ValidateJson(property.Value, path);
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray())
                ValidateJson(item, path);
        }
        else if (node.ValueKind == JsonValueKind.String)
        {
            try { _ = node.GetString(); }
            catch (InvalidOperationException error) { throw InvalidJsonString(path, error); }
        }
    }

    private static InvalidDataException InvalidJsonString(string path, InvalidOperationException error) =>
        new($"'{path}' contains an invalid JSON string.", error);

    private sealed record Inventory(InventoryFile[] Files);
    private sealed record InventoryFile(string Path, string Sha256);
}
