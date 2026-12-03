using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Extensions;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Mcp;

internal sealed class ExtensionUnavailableException(ErrorCode code, string message) : Exception(message)
{
    public ErrorCode Code { get; } = code;
}

internal static class ExtensionJobs
{
    public const int MaxJobBytes = 192 * 1024;

    internal static (JsonElement Arguments, ExtensionInvocation Invocation) Prepare(JsonElement arguments,
        string dataRoot, string service, string? authenticatedExtensionId, bool developerEnabled, int currentApi = CurrentExtensionApi)
    {
        var fields = SnippetRequest.Fields(arguments, "runExtensionJob");
        if (fields.Keys.Any(key => key is not ("extension" or "entry" or "job" or "purpose" or "summary" or "effects" or
            "targets" or "outputFolder" or "newDocument" or "activeConfiguration" or "writeContract" or "recoveryPolicy" or
            "expectedState" or "timeoutMinutes" or "params" or "batch")))
            throw new ArgumentException("runExtensionJob contains an unsupported field.");
        var id = SnippetRequest.Text(fields.GetValueOrDefault("extension"), "extension", 40, "runExtensionJob");
        var entry = SnippetRequest.Text(fields.GetValueOrDefault("entry"), "entry", 150, "runExtensionJob");
        if (!ExtensionInvocation.IsId(id))
            throw new ArgumentException("Invalid extension id.");
        var job = fields.GetValueOrDefault("job");
        if (job.ValueKind == JsonValueKind.Undefined || Encoding.UTF8.GetByteCount(job.GetRawText()) > MaxJobBytes)
            throw new ArgumentException("job is required and must be at most 192 KiB of JSON.");
        var summaryField = fields.GetValueOrDefault("summary");
        if (summaryField.ValueKind != JsonValueKind.Array || summaryField.GetArrayLength() > 12)
            throw new ArgumentException("summary must be an array of up to 12 short lines.");
        var summary = summaryField.EnumerateArray().Select(line =>
            SnippetRequest.Text(line, "summary line", 240, "runExtensionJob")).ToArray();
        if (summary.Any(line => line.Any(character => char.IsControl(character) ||
            char.GetUnicodeCategory(character) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)))
            throw new ArgumentException("summary lines must be single lines of text.");

        var scope = JsonNode.Parse(arguments.GetRawText())!.AsObject();
        foreach (var name in new[] { "extension", "entry", "job", "summary" })
            scope.Remove(name);
        var effect = scope["effects"]?.GetValueKind() == JsonValueKind.String ? scope["effects"]!.GetValue<string>() : "read-only";
        if (effect != "read-only" && scope["writeContract"]?.ToJsonString() != "\"agent-v1\"")
            throw new ArgumentException("Extension writes require writeContract agent-v1 and an explicit recoveryPolicy.");

        var invocation = ReadInvocation(dataRoot, id, entry, service, authenticatedExtensionId, developerEnabled,
            effect, scope, job, summary, currentApi);
        scope.Add("code", ExtensionInvocation.SourceStub);
        return (JsonSerializer.SerializeToElement(scope), invocation);
    }

    internal static ExtensionRegistry ReadRegistry(string dataRoot)
    {
        var path = RegistryPath(dataRoot);
        if (!File.Exists(path))
            return new(1, []);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var registry = JsonSerializer.Deserialize<ExtensionRegistry>(input, JsonSerializerOptions.Web);
        if (registry is null || registry.Schema != 1 || registry.Extensions is null ||
            !ValidPackages(registry.Extensions) || (registry.Previous is not null && !ValidPackages(registry.Previous)))
            throw new InvalidDataException("The installed extension registry is invalid.");
        return registry;
    }

    private static bool ValidPackages(InstalledExtension[] packages) =>
        packages.All(package => package is not null && package.Manifest is not null &&
            ExtensionInvocation.IsId(package.Id) && ExtensionInvocation.IsVersion(package.Version) &&
            package.Manifest.Id == package.Id && package.Manifest.Version == package.Version &&
            package.WorkerHashes is { Count: > 0 } && package.AcceptedEffects is not null) &&
        packages.Select(package => package.Id).Distinct(StringComparer.Ordinal).Count() == packages.Length;

    internal static string RegistryPath(string dataRoot) => Path.Combine(dataRoot, "extensions", "installed.json");

    private static ExtensionInvocation ReadInvocation(string dataRoot, string id, string entryName, string service,
        string? authenticatedExtensionId, bool developerEnabled, string effect, JsonObject scope, JsonElement job, string[] summary, int currentApi)
    {
        try
        {
            if (ExtensionFaults.Disabled(dataRoot, id) is { } disabled)
                throw new ExtensionUnavailableException(ErrorCode.ExtensionDisabled, disabled);
            var installed = ReadRegistry(dataRoot).Extensions.SingleOrDefault(item => item.Id == id);
            var development = installed is null;
            if (!development && !installed!.Enabled)
                throw new ExtensionUnavailableException(ErrorCode.ExtensionDisabled, installed.DisabledReason ?? $"Extension '{id}' is disabled.");
            if (development && !developerEnabled)
                throw new ExtensionUnavailableException(ErrorCode.ExtensionDisabled, "Enable Developer extensions in the tray to use development copies.");
            var directory = development ? ReadDevelopmentPath(dataRoot, id) :
                Path.Combine(dataRoot, "extensions", id, installed!.Version);
            var manifest = installed?.Manifest ?? ReadManifest(directory);
            if (manifest.Id != id || !ExtensionInvocation.IsVersion(manifest.Version) ||
                string.IsNullOrWhiteSpace(manifest.Name) || manifest.Name.Any(char.IsControl) ||
                manifest.Schema != 1 || manifest.Worker is null ||
                manifest.Worker.Entries is null || manifest.Frontend is null || manifest.VerifiedOn is null)
                throw new ExtensionUnavailableException(ErrorCode.ExtensionDisabled, $"Extension '{id}' has an invalid or unsupported manifest.");
            if (Compatibility(manifest, currentApi) is { } incompatible)
                throw new ExtensionUnavailableException(ErrorCode.ExtensionDisabled, $"Extension '{id}' is unavailable. {incompatible}");
            if (manifest.Frontend.Service != service || !development && authenticatedExtensionId != id)
                throw new ArgumentException($"Only the authorized service for extension '{id}' can submit its jobs.");
            var entries = manifest.Worker.Entries;
            if (entries.Any(entry => !ValidEntry(entry)) ||
                entries.Select(entry => entry.Name).Distinct(StringComparer.Ordinal).Count() != entries.Length ||
                manifest.Worker.Assembly is not { } assembly || !assembly.StartsWith("worker/", StringComparison.Ordinal) ||
                !ExtensionInvocation.ValidWorkerPath(assembly["worker/".Length..]))
                throw new ExtensionUnavailableException(ErrorCode.PreflightFailed, $"Extension '{id}' has invalid worker entry declarations.");
            var entry = entries.SingleOrDefault(item => item.Name == entryName) ??
                throw new ArgumentException($"Extension '{id}' does not declare entry '{entryName}'.");
            RequireScope(entry, installed?.AcceptedEffects, effect, scope);
            var worker = Path.Combine(directory, "worker");
            var hashes = installed?.WorkerHashes ?? WorkerLibraryFiles.Capture(worker);
            var publisher = installed?.Source is { } source && Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
                uri.Segments.Length > 1 ? uri.Segments[1].TrimEnd('/') : "unknown";
            var invocation = new ExtensionInvocation(id, manifest.Name, manifest.Version, installed?.Digest, publisher, entry.Name,
                entry.Type, worker, assembly["worker/".Length..], hashes, job.Clone(), ExtensionInvocation.HashJob(job),
                summary, development, manifest.VerifiedOn);
            invocation.Validate();
            return invocation;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            throw new ExtensionUnavailableException(ErrorCode.PreflightFailed, $"Cannot resolve extension '{id}'. {error.Message}");
        }
    }

    internal const int CurrentExtensionApi = 1;

    internal static int MinimumExtensionApi(int currentApi) => Math.Max(1, currentApi - 1);

    internal static string? Compatibility(ExtensionManifest manifest, int currentApi)
    {
        if (manifest.Requires is not { } requirements || requirements.ExtensionApi < MinimumExtensionApi(currentApi) ||
            requirements.ExtensionApi > currentApi)
            return $"Unsupported extension API {manifest.Requires?.ExtensionApi}. This bridge offers {MinimumExtensionApi(currentApi)} through {currentApi}.";
        var bridge = BridgeVersions.Current().Bridge;
        if (!SemanticVersion.TryParse(bridge, out var version) || !Includes(requirements.SwAgent, version!))
            return $"Requires SW-Agent {requirements.SwAgent}; this bridge is {bridge}.";
        return Includes(requirements.Kit, BuiltKit.Version) ? null :
            $"Requires Kit {requirements.Kit}; this bridge has {BuiltKit.Version}.";
    }

    private static bool Includes(string? range, SemanticVersion actual)
    {
        if (range == "*")
            return true;
        var clauses = range?.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (clauses is not { Length: > 0 })
            return false;
        foreach (var clause in clauses)
        {
            var length = clause.Length >= 2 && clause[0] is '<' or '>' && clause[1] == '=' ? 2 :
                clause[0] is '<' or '>' or '=' ? 1 : 0;
            if (!SemanticVersion.TryParse(clause[length..], out var boundary))
                return false;
            var order = actual.ComparePrecedence(boundary!);
            if (clause[..length] switch
            {
                ">=" => order < 0,
                ">" => order <= 0,
                "<=" => order > 0,
                "<" => order >= 0,
                _ => order != 0,
            })
                return false;
        }
        return true;
    }

    internal static bool ValidEntry(ExtensionEntry entry) => entry is { Name.Length: > 0 and <= 150, Type.Length: > 0 and <= 512,
            Effects.Length: > 0 } && entry.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') &&
        !entry.Type.Any(char.IsControl) &&
        entry.Effects.All(effect => effect is "read-only" or "writes-new-files" or "modifies-models" or "edits-open-document") &&
        entry.Effects.Distinct(StringComparer.Ordinal).Count() == entry.Effects.Length &&
        (entry.NewDocument is null || entry.NewDocument.All(kind => kind is "part" or "assembly")) &&
        (entry.Preferences is null || entry.Preferences.All(name => !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl)));

    internal static void RequireScope(ExtensionEntry entry, string[]? acceptedEffects, string effect, JsonObject scope)
    {
        if (!entry.Effects.Contains(effect, StringComparer.Ordinal) ||
            acceptedEffects is not null && !acceptedEffects.Contains(effect, StringComparer.Ordinal))
            throw new ArgumentException($"Entry '{entry.Name}' does not grant effect '{effect}'.");
        if (scope["newDocument"] is JsonValue kind && kind.TryGetValue<string>(out var document) &&
            entry.NewDocument?.Contains(document, StringComparer.Ordinal) != true)
            throw new ArgumentException($"Entry '{entry.Name}' does not grant newDocument '{document}'.");
        if (scope["params"] is null)
            return;
        if (scope["params"] is not JsonObject parameters)
            throw new ArgumentException("params must be an object.");
        if (parameters.Any(item => item.Key is not ("discardUnsaved" or "overwrite" or "fileName" or "fileNames" or "preferences" or
            "preserveExisting" or "mayChange" or "expectNoNetChange" or "transformTolerance" or "stepProtocol")))
            throw new ArgumentException("Extension params only accept gate request keys. Supply entry data in job.");
        if (parameters.TryGetPropertyValue("preferences", out var preferences) &&
            (preferences is not JsonArray list || list.Any(preference =>
                preference is not JsonValue value || !value.TryGetValue<string>(out var name) ||
                entry.Preferences?.Contains(name, StringComparer.Ordinal) != true)))
            throw new ArgumentException($"Entry '{entry.Name}' does not grant the requested preferences.");
        if (parameters.ContainsKey("stepProtocol") && entry.Preferences?.Contains("swStepAP", StringComparer.Ordinal) != true)
            throw new ArgumentException($"Entry '{entry.Name}' does not grant the swStepAP preference.");
    }

    internal static ExtensionManifest ReadManifest(string directory) =>
        JsonSerializer.Deserialize<ExtensionManifest>(File.ReadAllBytes(Path.Combine(directory, "extension.json")), JsonSerializerOptions.Web)
        ?? throw new InvalidDataException("An extension manifest is required.");

    internal static Dictionary<string, string> DevelopmentPaths(string dataRoot)
    {
        var path = Path.Combine(dataRoot, "settings.json");
        if (!File.Exists(path))
            return [];
        using var settings = JsonDocument.Parse(File.ReadAllBytes(path));
        if (!settings.RootElement.TryGetProperty("developmentExtensions", out var paths) || paths.ValueKind != JsonValueKind.Object)
            return [];
        return paths.EnumerateObject().Where(item => ExtensionInvocation.IsId(item.Name) &&
            item.Value.ValueKind == JsonValueKind.String && Path.IsPathFullyQualified(item.Value.GetString()!))
            .ToDictionary(item => item.Name, item => Path.GetFullPath(item.Value.GetString()!), StringComparer.Ordinal);
    }

    private static string ReadDevelopmentPath(string dataRoot, string id) =>
        DevelopmentPaths(dataRoot).GetValueOrDefault(id) ??
        throw new ExtensionUnavailableException(ErrorCode.ExtensionDisabled,
            $"Development extension '{id}' needs an explicit absolute folder in settings.json developmentExtensions.");
}
