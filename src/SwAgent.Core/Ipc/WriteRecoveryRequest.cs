using System.Text.Json;
using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>Sealed output locator for the private restore preview and recovery routes.</summary>
public sealed record WriteRecoveryRequest(string ChangeId, InstanceRef Instance,
    string OutputFolder, WriteFileIdentity OutputIdentity, string FileName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool NativePart = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WriteNativeFileSet? NativeBatch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WriteNativeClosure? NativeClosure = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool NativeOutput = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WriteLoadedBatchPrior? LoadedPrior = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ServiceOpenStepProvenance? ServiceOpenStep = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ServiceRestorePriorChangeId = null)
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
        if (fields.Keys.Any(field => field is not ("changeId" or "instance" or "outputFolder" or "outputIdentity" or "fileName" or "nativePart" or "nativeBatch" or "nativeClosure" or "nativeOutput" or "loadedPrior" or "serviceOpenStep" or "serviceRestorePriorChangeId")))
            throw new ArgumentException("Unexpected write recovery fields.");
        var request = payload.Deserialize(IpcJsonContext.Default.WriteRecoveryRequest);
        if (request is null || !WriteActRequest.IsChangeId(request.ChangeId) ||
            request.Instance is not { Pid: > 0, Start: var start } || start == default ||
            string.IsNullOrWhiteSpace(request.OutputFolder) || !Path.IsPathFullyQualified(request.OutputFolder) ||
            !ClosedStepPlan.IsIdentity(request.OutputIdentity) ||
            (request.NativePart && request.NativeOutput) ||
            !(request.NativePart || request.NativeOutput ? ClosedStepPlan.IsPartLeaf(request.FileName) : ClosedStepPlan.IsStepLeaf(request.FileName)))
            throw new ArgumentException("The interrupted file change scope is invalid.");
        if (request.NativeBatch is { } batch)
        {
            if (!request.NativePart)
                throw new ArgumentException("The native batch has an invalid recovery profile.");
            batch.Validate(new(request.OutputFolder, request.OutputIdentity, request.FileName));
        }
        if (request.NativeClosure is { } closure)
        {
            if (!request.NativePart || request.NativeBatch is not null)
                throw new ArgumentException("The native dependency closure has an invalid recovery profile.");
            closure.ValidateLocator(Path.Combine(request.OutputFolder, request.FileName), request.OutputIdentity.Volume);
        }
        request.LoadedPrior?.Validate(request.NativeBatch);
        if (request.ServiceRestorePriorChangeId is not null && (request.ServiceOpenStep is null ||
            request.ServiceRestorePriorChangeId == request.ChangeId))
            throw new ArgumentException("Interrupted service restore requires a distinct approved original change.");
        if (request.ServiceOpenStep is { } service)
        {
            service.Validate();
            if (!service.MatchesChange(request.ServiceRestorePriorChangeId ?? request.ChangeId) || request.NativePart || request.NativeOutput ||
                request.NativeBatch is not null || request.NativeClosure is not null || request.LoadedPrior is not null)
                throw new ArgumentException("The service recovery requires the original approved standalone STEP change.");
        }
        return request;
    }
}
