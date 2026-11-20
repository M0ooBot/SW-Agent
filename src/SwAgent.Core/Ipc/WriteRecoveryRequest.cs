using System.Text.Json;

namespace SwAgent.Core.Ipc;

/// <summary>Scope of a previously approved file change already placed into recovery by its bridge.</summary>
public sealed record WriteRecoveryRequest(string ChangeId, InstanceRef Instance,
    string OutputFolder, WriteFileIdentity OutputIdentity, string FileName)
{
    /// <summary>Internal worker tool name, absent from MCP discovery.</summary>
    public const string Tool = "write_recover";

    /// <summary>Writes the private recovery payload.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.WriteRecoveryRequest);

    /// <summary>Validates the recovery credentials before any disk action.</summary>
    public static WriteRecoveryRequest Parse(JsonElement payload)
    {
        var fields = SnippetRequest.Fields(payload, Tool);
        if (fields.Count != 5)
            throw new ArgumentException("Unexpected write recovery fields.");
        var request = payload.Deserialize(IpcJsonContext.Default.WriteRecoveryRequest);
        if (request is null || !WriteActRequest.IsChangeId(request.ChangeId) ||
            request.Instance is not { Pid: > 0, Start: var start } || start == default ||
            string.IsNullOrWhiteSpace(request.OutputFolder) || !Path.IsPathFullyQualified(request.OutputFolder) ||
            !ClosedStepPlan.IsIdentity(request.OutputIdentity) || !ClosedStepPlan.IsStepLeaf(request.FileName))
            throw new ArgumentException("The interrupted STEP change scope is invalid.");
        return request;
    }
}
