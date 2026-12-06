using System.Text.Json;
using System.Text.RegularExpressions;
using SwAgent.Core.Paths;
using SwAgent.Core.Extensions;

namespace SwAgent.Core.Ipc;

/// <summary>The worker contract common to snippets and resolved, read-only packaged scripts.</summary>
public sealed partial record VerifiedScriptRequest(
    string Code, string Purpose, IReadOnlyList<string> Targets, IReadOnlyDictionary<string, object?> Parameters,
    string TargetParameter, bool SingleTarget, bool OpenTargets, bool DryRun, int TimeoutMinutes, string? PackageVersion = null,
    ExtensionInvocation? Extension = null)
{
    /// <summary>The public packaged script tool. Its worker payload is built only by the bridge.</summary>
    public const string PackageTool = "sw_run_script";

    /// <summary>The maximum source length in UTF-16 code units.</summary>
    public const int MaxCodeLength = 65_536;

    /// <summary>How a plain snippet is observed (SPEC/11 §6.1); packaged scripts and extension reads are always verified.</summary>
    public ReadVerification Verification { get; init; } = ReadVerification.Verified;

    /// <summary>Bind a verified read from its tool-specific worker payload.</summary>
    public static VerifiedScriptRequest Parse(JsonElement payload, CallerInfo caller)
    {
        if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("verifiedSnippet", out var input))
        {
            var extension = ExtensionInvocation.Parse(payload.GetProperty("extension"));
            var scope = SnippetRequest.Parse(input, caller);
            if (scope.Code != ExtensionInvocation.SourceStub)
                throw new ArgumentException("The verified extension request contains script source.");
            // Extensions keep Guarded behaviour in every mode (SPEC/11 §5.2 item 6).
            if (scope.Verification != ReadVerification.Verified)
                throw new ArgumentException("An extension read is always verified.");
            return new(scope.Code, scope.Purpose, scope.Targets, scope.Parameters, "targets", false, true, false, 10,
                Extension: extension);
        }

        // Only the bridge adds metadata. The public snippet contract rejects this field.
        if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("metadata", out _))
            return ParsePackage(payload, caller);

        var snippet = SnippetRequest.Parse(payload, caller);
        return new(snippet.Code, snippet.Purpose, snippet.Targets, snippet.Parameters, "targets", false, true, false, 10)
        {
            Verification = snippet.Verification,
        };
    }

    private static VerifiedScriptRequest ParsePackage(JsonElement payload, CallerInfo caller)
    {
        caller.Validate();
        var fields = Fields(payload);
        var code = Text(fields.GetValueOrDefault("code"), "code", MaxCodeLength);
        if (fields.Keys.Any(key => key is not ("code" or "metadata" or "params" or "dryRun" or "packageVersion")))
            throw Invalid("Unsupported worker payload field.");
        var packageVersion = Text(fields.GetValueOrDefault("packageVersion"), "packageVersion", 150);
        var metadata = Fields(fields.GetValueOrDefault("metadata"));
        foreach (var name in metadata.Keys)
        {
            if (name is not ("id" or "title" or "entry" or "status" or "evidence" or "effects" or "irreversible" or
                "supportsDryRun" or "timeoutMinutes" or "openTargets" or "params"))
                throw Invalid($"Unsupported script metadata '{name}'.");
        }
        var id = Text(metadata.GetValueOrDefault("id"), "id", 150);
        var title = Text(metadata.GetValueOrDefault("title"), "title", 4096);
        if (Text(metadata.GetValueOrDefault("effects"), "effects", 32) != "read-only")
            throw Invalid($"Script '{id}' does not declare read-only effects.");
        if (Flag(metadata, "irreversible"))
            throw Invalid($"Script '{id}' declares irreversible effects.");
        var openTargets = Flag(metadata, "openTargets");
        var dryRun = Flag(fields, "dryRun");
        if (!Flag(metadata, "supportsDryRun") && dryRun)
            throw Invalid($"Script '{id}' does not support dry runs.");
        var timeout = 30;
        if (metadata.TryGetValue("timeoutMinutes", out var minutes) &&
            (minutes.ValueKind != JsonValueKind.Number || !minutes.TryGetInt32(out timeout) || timeout <= 0 || timeout > int.MaxValue / 60_000))
            throw Invalid("Script timeoutMinutes is outside the supported range.");

        var supplied = Fields(fields.GetValueOrDefault("params"));
        var declared = metadata.GetValueOrDefault("params");
        if (declared.ValueKind != JsonValueKind.Array)
            throw Invalid("Script metadata params must be an array.");
        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        string[]? targets = null;
        string? targetParameter = null;
        var singleTarget = false;
        foreach (var element in declared.EnumerateArray())
        {
            var declaration = Fields(element);
            if (declaration.Keys.Any(key => key is not ("name" or "type" or "required" or "description" or "role" or "default")))
                throw Invalid("Unsupported parameter metadata.");
            var name = Text(declaration.GetValueOrDefault("name"), "parameter name", 150);
            var type = Text(declaration.GetValueOrDefault("type"), "parameter type", 16);
            if (!ParameterName().IsMatch(name) || !names.Add(name) || name.Equals("output", StringComparison.OrdinalIgnoreCase))
                throw Invalid($"Parameter name '{name}' is invalid, reserved or duplicated.");
            if (type is not ("string" or "bool" or "int" or "number" or "file" or "files" or "folder"))
                throw Invalid($"Parameter '{name}' declares unsupported type '{type}'.");
            var required = Flag(declaration, "required");
            if (declaration.TryGetValue("role", out var role))
            {
                if (role.ValueKind != JsonValueKind.String || role.GetString() != "targets" ||
                    !required || type is not ("file" or "files") || targetParameter is not null)
                    throw Invalid("A read-only script needs exactly one required file or files parameter with role 'targets' and no other role.");
                targetParameter = name;
                singleTarget = type == "file";
            }
            else if (name.Equals("targets", StringComparison.OrdinalIgnoreCase))
                throw Invalid($"Parameter name '{name}' is reserved for the targets role.");

            var isTarget = name == targetParameter;
            var fallback = declaration.TryGetValue("default", out var defaultValue)
                ? Bind(name, type, defaultValue, caller, isTarget)
                : null;
            var value = supplied.Remove(name, out var argument)
                ? Bind(name, type, argument, caller, isTarget)
                : isTarget ? null : fallback;
            if (value is null && required)
                throw Invalid($"Parameter '{name}' is required.");
            if (isTarget)
                targets = singleTarget ? [(string)value!] : [.. (IReadOnlyList<string>)value!];
            else if (value is not null)
                parameters.Add(name, value);
        }

        if (targetParameter is null || targets is not { Length: > 0 })
            throw Invalid($"Script '{id}' must declare at least one explicit model in a required targets parameter.");
        if (supplied.Count > 0)
            throw Invalid($"Unknown parameter '{supplied.Keys.First()}'.");
        return new(code, $"{id} ({packageVersion}): {title}", targets, parameters, targetParameter, singleTarget, openTargets, dryRun, timeout, packageVersion);
    }

    private static object Bind(string name, string type, JsonElement value, CallerInfo caller, bool target) => type switch
    {
        "string" when value.ValueKind == JsonValueKind.String => value.GetString()!,
        "bool" when value.ValueKind is JsonValueKind.False or JsonValueKind.True => value.GetBoolean(),
        "int" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var integer) => integer,
        "number" when value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) => number,
        "file" or "folder" => BindPath(name, value, caller, target),
        "files" when value.ValueKind == JsonValueKind.Array =>
            Array.AsReadOnly(value.EnumerateArray().Select(item => BindPath(name, item, caller, target)).ToArray()),
        _ => throw Invalid($"Parameter '{name}' must have type '{type}'."),
    };

    private static string BindPath(string name, JsonElement value, CallerInfo caller, bool target)
    {
        var path = Text(value, name, 32_767);
        if (target)
        {
            SnippetRequest.ValidateTarget(path, caller, PackageTool);
            if (path.StartsWith("doc:", StringComparison.OrdinalIgnoreCase))
                return path;
        }
        return PathTranslator.TryToWindows(path, caller, out var windows, out var reason)
            ? windows!
            : throw Invalid($"Parameter '{name}' has an invalid path. {SnippetWireLimits.Clip(reason, 512)}");
    }

    private static bool Flag(Dictionary<string, JsonElement> fields, string name) =>
        fields.GetValueOrDefault(name).ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Invalid($"'{name}' must be true or false."),
        };

    private static Dictionary<string, JsonElement> Fields(JsonElement value) => SnippetRequest.Fields(value, PackageTool);

    private static string Text(JsonElement value, string name, int limit) => SnippetRequest.Text(value, name, limit, PackageTool);

    private static ArgumentException Invalid(string message) =>
        new($"{PackageTool}: {SnippetWireLimits.Clip(message, 4096)}");

    [GeneratedRegex(@"\A[a-z][a-zA-Z0-9]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex ParameterName();
}
