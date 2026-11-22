using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>Observed export inputs independent of the exact snippet kept by the bridge.</summary>
public sealed record ClosedStepInputs(string Source, WriteFileState SourceState, string OutputFolder,
    WriteFileIdentity OutputIdentity, string FileName, WriteFileState? ExistingOutput = null,
    IReadOnlyList<WriteOutputEntry>? OutputTree = null, WriteNativeClosure? NativeClosure = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LiveSourceToken = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativePartVersion? Version = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ServiceOpenStepProvenance? ServiceOpenStep = null)
{
    /// <summary>Write the evidence as a field on the worker's preflight result.</summary>
    public JsonNode ToJson() => JsonSerializer.SerializeToNode(this, IpcJsonContext.Default.ClosedStepInputs)!;

    /// <summary>Read the worker's scoped evidence.</summary>
    public static ClosedStepInputs? Read(JsonNode node) => node.Deserialize(IpcJsonContext.Default.ClosedStepInputs);
}
