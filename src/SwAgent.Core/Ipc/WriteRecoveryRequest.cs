using System.Text.Json;
using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>Sealed output locator for the private restore preview and recovery routes.</summary>
public sealed record WriteRecoveryRequest(string ChangeId, InstanceRef Instance,
    string OutputFolder, WriteFileIdentity OutputIdentity, string FileName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool NativePart = false)
{
    /// <summary>Internal worker tool name, absent from MCP discovery.</summary>
    public const string Tool = "write_recover";

    /// <summary>Internal read-only preview before a new change can restore this output.</summary>
    public const string RestorePreviewTool = "write_restore_preflight";

    /// <summary>Writes the private recovery payload.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.WriteRecoveryRequest);

    /// <summary>Validates the recovery credentials before any disk action.</summary>
    public static WriteRecoveryRequest Parse(JsonElement payload)
    {
        var fields = SnippetRequest.Fields(payload, Tool);
        if (fields.Count != (fields.ContainsKey("nativePart") ? 6 : 5))
            throw new ArgumentException("Unexpected write recovery fields.");
        var request = payload.Deserialize(IpcJsonContext.Default.WriteRecoveryRequest);
        if (request is null || !WriteActRequest.IsChangeId(request.ChangeId) ||
            request.Instance is not { Pid: > 0, Start: var start } || start == default ||
            string.IsNullOrWhiteSpace(request.OutputFolder) || !Path.IsPathFullyQualified(request.OutputFolder) ||
            !ClosedStepPlan.IsIdentity(request.OutputIdentity) ||
            !(request.NativePart ? ClosedStepPlan.IsPartLeaf(request.FileName) : ClosedStepPlan.IsStepLeaf(request.FileName)))
            throw new ArgumentException("The interrupted STEP change scope is invalid.");
        return request;
    }
}
