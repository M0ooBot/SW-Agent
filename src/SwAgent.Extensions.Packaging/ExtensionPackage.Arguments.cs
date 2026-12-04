using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using SwAgent.Core.Paths;

namespace SwAgent.Extensions.Packaging;

/// <summary>The normalized front-end payload or a typed refusal.</summary>
/// <param name="Accepted">Whether the payload passed validation and translation.</param>
/// <param name="Arguments">The JSON object to send to the front end on success.</param>
/// <param name="Problems">The validation or path problems on refusal.</param>
public sealed record ArgumentsResult(bool Accepted, JsonElement? Arguments, IReadOnlyList<PackageProblem> Problems);

public static partial class ExtensionPackage
{
    /// <summary>Prepares a call to a tool declared by an accepted package.</summary>
    public static ArgumentsResult PrepareArguments(PackageReport package, string tool, JsonElement arguments,
        PackagingCaller caller)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);
        ArgumentNullException.ThrowIfNull(caller);
        if (!package.Accepted)
            return Refuse("package_rejected", "The package has not passed verification.");
        var definition = package.Tools.FirstOrDefault(candidate => candidate.Name == tool);
        return definition is null
            ? Refuse("tool_not_found", $"The package has no tool '{tool}'.")
            : PrepareArguments(definition, arguments, caller.Caller);
    }

    // The bridge already resolved the tool definition from its verified package.
    internal static ArgumentsResult PrepareArguments(ToolInfo tool, JsonElement arguments, CallerInfo caller)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(caller);
        if (arguments.ValueKind != JsonValueKind.Object)
            return Refuse("invalid_arguments", "Extension tool arguments must be an object.");
        if (HasDuplicateMembers(arguments))
            return Refuse("invalid_arguments", "Duplicate JSON object member.");

        EvaluationResults evaluation;
        try
        {
            var schema = JsonSchema.FromText(tool.Definition.GetProperty("inputSchema").GetRawText(), new BuildOptions());
            evaluation = schema.Evaluate(arguments, new EvaluationOptions { OutputFormat = OutputFormat.Hierarchical });
        }
        catch (Exception error) when (error is JsonException or JsonSchemaException or ArgumentException
            or InvalidOperationException or KeyNotFoundException)
        {
            return Refuse("invalid_schema", $"The schema for '{tool.Name}' cannot be evaluated.");
        }
        if (!evaluation.IsValid)
            return Refuse("schema_mismatch",
                $"Arguments for '{tool.Name}' do not match its input schema. See extension_tools for the schema.");

        var translated = JsonNode.Parse(arguments.GetRawText())!.AsObject();
        var problem = Translate(evaluation);
        return problem is null
            ? new ArgumentsResult(true, JsonSerializer.SerializeToElement(translated), [])
            : new ArgumentsResult(false, null, [problem]);

        PackageProblem? Translate(EvaluationResults node)
        {
            if (!node.IsValid)
                return null;
            if (node.Annotations?.TryGetValue("format", out var format) == true && format.ValueKind == JsonValueKind.String &&
                format.GetString() == "sw-path" && node.InstanceLocation.TryEvaluate(translated, out var found) &&
                found is JsonValue value && value.TryGetValue<string>(out var path))
            {
                if (!PathTranslator.TryToWindows(path, caller, out var windows, out var error))
                    return new PackageProblem("invalid_path", $"Path argument {node.InstanceLocation} is invalid. {error}",
                        node.InstanceLocation.ToString());
                value.ReplaceWith(JsonValue.Create(windows));
            }
            foreach (var child in node.Details ?? [])
            {
                var issue = Translate(child);
                if (issue is not null)
                    return issue;
            }
            return null;
        }
    }

    private static ArgumentsResult Refuse(string code, string message) => new(false, null, [new PackageProblem(code, message)]);

    private static bool HasDuplicateMembers(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
            return value.EnumerateArray().Any(HasDuplicateMembers);
        if (value.ValueKind != JsonValueKind.Object)
            return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().Any(property => !names.Add(property.Name) || HasDuplicateMembers(property.Value));
    }
}