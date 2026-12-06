using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SwAgent.Bridge.Jobs;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Mcp;

/// <summary>Normalizes the meaning of the public call before it is bound to a durable change.</summary>
internal sealed record AgentWriteArguments(string Code, string Purpose, string Effect, string[] Targets,
    string? OutputFolder, JsonObject Parameters, string? NewDocument, string Configuration, string RecoveryPolicy,
    int TimeoutMinutes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExpectedState = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Batch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PriorChangeId = null)
{
    // PriorChangeId (SPEC/11 §2.3 item 4): the change of this session that stopped before its first write with reason
    // waiver-found-at-act. Its act waivers are carried into this preflight, so they are reviewed up front.
    public const string Contract = "agent-v1";
    public const string DescribeTool = "sw_describe_document";
    public const string CheckpointTool = "sw_checkpoint_document";
    public const string CleanupTool = "sw_cleanup_change";

    public static AgentWriteArguments Bind(ToolArguments args, CallerInfo caller)
    {
        var code = args.String("code")!;
        var purpose = args.String("purpose")!;
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(purpose))
            throw new ArgumentException("Code and purpose must be nonblank.");
        var effect = args.String("effects")!;
        var targets = args.Strings("targets")?.Select(target => Target(target, caller)).ToArray() ?? [];
        var create = args.String("newDocument");
        var configuration = args.String("activeConfiguration")!;
        if (string.IsNullOrWhiteSpace(configuration) || configuration.Any(char.IsControl))
            throw new ArgumentException("activeConfiguration must be restore or a nonblank configuration name.");
        if (create is not null && configuration != "restore")
            throw new ArgumentException("New documents inherit their active configuration from the approved template.");
        var folder = args.String("outputFolder") is { } output ? PathTranslator.ToWindows(output, caller) : null;
        if (create is not null && (effect != "edits-open-document" || folder is not null || create != "assembly" && targets.Length != 0))
            throw new ArgumentException("New document creation requires edits-open-document and no output folder. Only assembly creation accepts saved part targets.");
        if (create is null && targets.Length == 0)
            throw new ArgumentException("This write requires explicit targets.");
        if (effect == "writes-new-files" ? folder is null : folder is not null)
            throw new ArgumentException("Declare outputFolder for writes-new-files and omit it for in-place or in-memory edits.");
        var expectedState = args.String("expectedState");
        if (expectedState is not null &&
            (create is not null || targets.Length != 1 || string.IsNullOrWhiteSpace(expectedState) || expectedState.Any(char.IsControl)))
            throw new ArgumentException("expectedState requires one explicit live target and a nonblank observation token.");

        var parameters = NormalizeParameters(args);
        AgentWriteRequest.ValidatePreferences(parameters, effect);
        bool? batch = args.Has("batch") ? args.Bool("batch", false) : null;
        AgentWriteRequest.ValidateBatch(batch, effect, create);
        var prior = args.String("priorChangeId");
        if (prior is not null && !WriteActRequest.IsChangeId(prior))
            throw new ArgumentException("priorChangeId must be a change ID returned by SW-Agent.");
        return new(code, purpose, effect, targets, folder, parameters, create, configuration,
            args.String("recoveryPolicy")!, args.Int("timeoutMinutes", 10), expectedState, batch, prior);
    }

    /// <summary>The call's params, normalized: sorted, reserved names refused, values limited to primitives and string arrays.</summary>
    internal static JsonObject NormalizeParameters(ToolArguments args)
    {
        var parameters = new JsonObject();
        foreach (var field in args.ObjectValue("params").EnumerateObject().OrderBy(field => field.Name, StringComparer.Ordinal))
        {
            var value = field.Value;
            if (string.IsNullOrWhiteSpace(field.Name) || parameters.ContainsKey(field.Name) ||
                field.Name.Equals("targets", StringComparison.OrdinalIgnoreCase) ||
                field.Name.Equals("output", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Parameter '{field.Name}' is reserved, duplicated, or blank.");
            parameters.Add(field.Name, value.ValueKind switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.String => JsonValue.Create(value.GetString()),
                JsonValueKind.True or JsonValueKind.False => JsonValue.Create(value.GetBoolean()),
                JsonValueKind.Number when value.TryGetInt32(out var integer) => JsonValue.Create(integer),
                JsonValueKind.Number when value.TryGetDouble(out var number) && double.IsFinite(number) => JsonNode.Parse(value.GetRawText()),
                JsonValueKind.Array when value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String) =>
                    new JsonArray([.. value.EnumerateArray().Select(item => (JsonNode?)JsonValue.Create(item.GetString()))]),
                _ => throw new ArgumentException($"Parameter '{field.Name}' must be a string, boolean, finite number, string array, or null."),
            });
        }
        return parameters;
    }

    public static string Target(string target, CallerInfo caller)
    {
        if (target.StartsWith("document:", StringComparison.Ordinal))
            return DocumentRef(target);
        if (target.StartsWith("doc:", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(target[4..]) || target.Any(char.IsControl))
                throw new ArgumentException("Supply a nonblank title after doc:.");
            return "doc:" + target[4..];
        }
        return PathTranslator.ToWindows(target, caller);
    }

    public static string DocumentRef(string reference) =>
        reference.StartsWith("document:", StringComparison.Ordinal) && Guid.TryParseExact(reference.AsSpan(9), "N", out _)
            ? reference : throw new ArgumentException("Supply a documentRef returned by sw_describe_document.");

    public AgentWriteRequest ForWorker(InstanceRef instance, string generation) =>
        new(instance, Code, Effect, Targets, OutputFolder, Parameters, NewDocument,
            Configuration == "restore" ? null : Configuration, RecoveryPolicy, Purpose, generation, ExpectedState, Batch: Batch);

    public ChangeRequestBinding? BindKey(string? key)
    {
        if (key is null)
            return null;
        if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl))
            throw new ArgumentException("requestKey must be nonblank and contain no control characters.");
        // The pipe authenticates the Windows SID. An MCP name or reconnecting session ID is not an authenticated principal.
        var hash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Contract, Arguments = this })));
        return new(CurrentUser.Sid(), key, hash);
    }
}
