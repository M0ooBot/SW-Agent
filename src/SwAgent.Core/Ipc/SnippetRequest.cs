using System.Text.Json;
using SwAgent.Core.Paths;

namespace SwAgent.Core.Ipc;

/// <summary>Arguments for a trusted full-API read, validated by both the bridge and worker.</summary>
public sealed record SnippetRequest(string Code, string Purpose, IReadOnlyList<string> Targets, IReadOnlyDictionary<string, object?> Parameters)
{
    /// <summary>The public tool name.</summary>
    public const string Tool = "sw_run_snippet";

    /// <summary>
    /// How the read is observed (SPEC/11 §6.1 item 1): the request's <c>verification</c>, verified when omitted. The bridge decides
    /// it from the user's safety mode before the job is sent, and forwards only <c>observed</c> or, in Auto, <c>auto</c>.
    /// </summary>
    public ReadVerification Verification { get; init; } = ReadVerification.Verified;

    /// <summary>Validate the read-only contract and bind primitive parameters.</summary>
    public static SnippetRequest Parse(JsonElement payload, CallerInfo caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        caller.Validate();
        var fields = Fields(payload);
        var code = RequiredText("code", VerifiedScriptRequest.MaxCodeLength);
        var purpose = RequiredText("purpose", 4096);
        if (RequiredText("effects", 32) != "read-only")
            throw Invalid("effects must be read-only.");
        if (!fields.TryGetValue("targets", out var targets) || targets.ValueKind != JsonValueKind.Array ||
            targets.GetArrayLength() == 0)
            throw Invalid("targets must name at least one explicit model.");
        var names = targets.EnumerateArray().Select(target => Text(target, "target", 32_767)).ToArray();
        foreach (var name in names)
            ValidateTarget(name, caller);

        var verification = ReadVerification.Verified;
        foreach (var field in fields.Keys)
        {
            if (field is "code" or "purpose" or "effects" or "targets" or "params")
                continue;
            if (field == ReadVerifications.Field)
            {
                verification = ReadVerifications.Parse(fields[field].ValueKind == JsonValueKind.String ? fields[field].GetString() : null) ??
                    throw Invalid("verification must be verified, observed or auto.");
                continue;
            }
            if (field == "activeConfiguration" &&
                (fields[field].ValueKind == JsonValueKind.Null || RequiredText(field, 7) == "restore"))
                continue;
            if (field is "outputFolder" or "newDocument" && fields[field].ValueKind == JsonValueKind.Null)
                continue;
            throw Invalid($"'{field}' is unsupported for a verified read.");
        }

        var parameters = ParseParameters(fields.GetValueOrDefault("params"));
        return new(code, purpose, names, parameters) { Verification = verification };

        string RequiredText(string name, int limit) => Text(fields.GetValueOrDefault(name), name, limit);
    }

    /// <summary>Binds the supported scalar parameters of a snippet.</summary>
    public static IReadOnlyDictionary<string, object?> ParseParameters(JsonElement supplied)
        => supplied.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            ? new Dictionary<string, object?>(StringComparer.Ordinal)
            : BindParameterFields(Fields(supplied));

    internal static IReadOnlyDictionary<string, object?> BindParameterFields(Dictionary<string, JsonElement> fields)
    {
        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in fields)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Equals("targets", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("output", StringComparison.OrdinalIgnoreCase))
                throw Invalid($"'{name}' is not an available parameter name.");
            parameters.Add(name, Bind(name, value));
        }
        return parameters;
    }

    internal static void ValidateTarget(string name, CallerInfo caller, string tool = Tool)
    {
        if (name.StartsWith("doc:", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(name[4..]) || name.Any(char.IsControl))
                throw Invalid("An untitled target must have a document title after 'doc:'.", tool);
            return;
        }

        if (!PathTranslator.TryToWindows(name, caller, out var path, out var reason))
            throw Invalid($"Invalid target: {SnippetWireLimits.Clip(reason, 512)}", tool);
        var extension = Path.GetExtension(path);
        if (!ModelExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            throw Invalid("Each target must name a SolidWorks part, assembly or drawing.", tool);
    }

    private static readonly string[] ModelExtensions = [".sldprt", ".sldasm", ".slddrw"];

    internal static Dictionary<string, JsonElement> Fields(JsonElement element, string tool = Tool)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw Invalid("expected a JSON object.", tool);
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in element.EnumerateObject())
            if (!values.TryAdd(field.Name, field.Value))
                throw Invalid($"'{field.Name}' occurs more than once.", tool);
        return values;
    }

    internal static string Text(JsonElement element, string name, int limit, string tool = Tool)
    {
        var value = element.ValueKind == JsonValueKind.String ? element.GetString() : null;
        if (string.IsNullOrWhiteSpace(value) || value.Length > limit)
            throw Invalid($"'{name}' must be a nonblank string of at most {limit} characters.", tool);
        return value;
    }

    private static object? Bind(string name, JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => value.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when value.TryGetInt32(out var integer) => integer,
        JsonValueKind.Number when value.TryGetDouble(out var number) && double.IsFinite(number) => number,
        JsonValueKind.Array when value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String) =>
            Array.AsReadOnly(value.EnumerateArray().Select(item => item.GetString()!).ToArray()),
        _ => throw Invalid($"'{name}' must be a string, boolean, finite number, string array, or null."),
    };

    private static ArgumentException Invalid(string message, string tool = Tool) => new($"{tool}: {SnippetWireLimits.Clip(message, 4096)}");
}
