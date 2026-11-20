using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>The approved single STEP output restore, including both current and previous bytes.</summary>
public sealed record StepRestorePlan(InstanceRef Instance, string PriorChangeId, string OutputFolder,
    WriteFileIdentity OutputIdentity, string FileName, WriteFileState? Current = null, WriteFileState? Archived = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<WriteOutputEntry>? OutputTree = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PackagedFileProvenance? Package = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool NativePart = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WriteNativeRestoreBatch? NativeBatch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WriteNativeClosure? NativeClosure = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool NativeOutput = false)
{
    /// <summary>Hashes the exact restore plan approved for this change.</summary>
    public string ComputeHash() => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(this, IpcJsonContext.Default.StepRestorePlan)));

    internal void Validate()
    {
        if (Instance is not { Pid: > 0, Start: var start } || start == default ||
            !WriteActRequest.IsChangeId(PriorChangeId) || string.IsNullOrWhiteSpace(OutputFolder) ||
            !Path.IsPathFullyQualified(OutputFolder) || !ClosedStepPlan.IsIdentity(OutputIdentity) ||
            !(NativePart || NativeOutput ? ClosedStepPlan.IsPartLeaf(FileName) : ClosedStepPlan.IsStepLeaf(FileName)) ||
            (NativeOutput && (NativePart || OutputTree is null)) ||
            (NativeBatch is null && Current is null && Archived is null) ||
            (NativePart && (OutputTree is not null || (NativeBatch is null && Archived is null))) ||
            (Current is not null && !ClosedStepPlan.IsFingerprint(Current)) ||
            (Archived is not null && !ClosedStepPlan.IsFingerprint(Archived)))
            throw new ArgumentException("The approved file restore scope is invalid.");
        if (OutputTree is not null)
            WriteOutputTree.RequireSelected(OutputTree, OutputIdentity, FileName, Current);
        Package?.ValidateArchived();
        if (Package is { } package && (PackagedFileProvenance.IsNativeScript(package.Id) != NativePart ||
            (package.Id == PackagedFileProvenance.ImportPartScriptId) != NativeOutput))
            throw new ArgumentException("The archived package does not match the restore profile.");
        if (Package is { } nativePackage &&
            ((nativePackage.Id == PackagedFileProvenance.LinkedDimensionScriptId) != (NativeClosure is not null)))
            throw new ArgumentException("The archived package does not match the native dependency closure.");
        if (NativeBatch is { } batch)
        {
            if (!NativePart || Package is not null)
                throw new ArgumentException("The native restore file set has an invalid profile.");
            batch.Validate(this);
        }
        if (NativeClosure is { } closure)
        {
            if (!NativePart || NativeBatch is not null)
                throw new ArgumentException("The native dependency closure has an invalid restore profile.");
            closure.ValidateLocator(Path.Combine(OutputFolder, FileName), OutputIdentity.Volume);
        }
    }
}

/// <summary>The present and archived bytes of one selected file.</summary>
public sealed record WriteNativeRestoreFile(WriteNativeFile Scope,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] WriteFileState? Current,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] WriteFileState? Archived);

/// <summary>Approved native restore destinations and their independent disk evidence.</summary>
public sealed record WriteNativeRestoreBatch(string PriorPlanHash, IReadOnlyList<WriteNativeRestoreFile> Files)
{
    internal void Validate(StepRestorePlan plan)
    {
        var first = new WriteNativeFile(plan.OutputFolder, plan.OutputIdentity, plan.FileName);
        if (Files is not { Count: >= 2 } || Files[0] != new WriteNativeRestoreFile(first, plan.Current, plan.Archived) ||
            Files.Any(item => item is null || item.Scope is null || !Valid(item.Archived) || !Valid(item.Current)) ||
            !Files.Any(item => item.Current is not null || item.Archived is not null))
            throw new ArgumentException("The native restore requires independently approved paths and archive fingerprints.");
        var present = Files.Select(item => item.Current?.Identity).OfType<WriteFileIdentity>().ToArray();
        if (present.Distinct().Count() != present.Length)
            throw new ArgumentException("Multiple native restore targets alias the same file.");
        new WriteNativeFileSet(PriorPlanHash, Files.Select(file => file.Scope).ToArray()).Validate(first);

        bool Valid(WriteFileState? state) => state is null ||
            (ClosedStepPlan.IsFingerprint(state) && state.Identity.Volume == first.OutputIdentity.Volume);
    }
}

/// <summary>Fresh restore scope and user-facing evidence returned before confirmation.</summary>
public sealed record StepRestoreInputs(StepRestorePlan Plan,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ArchivePath, bool CurrentChanged)
{
    /// <summary>Serialize the exact observed restore scope.</summary>
    public JsonNode ToJson() => JsonSerializer.SerializeToNode(this, IpcJsonContext.Default.StepRestoreInputs)!;

    /// <summary>Validate the output of the private preview route.</summary>
    public static StepRestoreInputs Read(JsonNode value)
    {
        var input = value.Deserialize(IpcJsonContext.Default.StepRestoreInputs);
        if (input?.Plan is null || (input.Plan.Archived is null) != (input.ArchivePath is null) ||
            input.ArchivePath is { } path && !Path.IsPathFullyQualified(path))
            throw new ArgumentException("The observed STEP restore evidence is invalid.");
        input.Plan.Validate();
        return input;
    }
}

/// <summary>Bridge-to-worker scope and handshake credentials for a confirmed single STEP restore.</summary>
public sealed record WriteRestoreRequest(string ChangeId, string OwnerSessionId, string Nonce,
    string PlanHash, StepRestorePlan Plan)
{
    /// <summary>Internal worker tool name, absent from MCP discovery.</summary>
    public const string Tool = "write_restore";

    /// <summary>Writes the private worker payload.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.WriteRestoreRequest);

    /// <summary>Checks the immutable approved restore plan.</summary>
    public static WriteRestoreRequest Parse(JsonElement payload)
    {
        var fields = SnippetRequest.Fields(payload, Tool);
        if (fields.Count != 5)
            throw new ArgumentException("Unexpected confirmed restore fields.");
        var request = payload.Deserialize(IpcJsonContext.Default.WriteRestoreRequest);
        if (request?.Plan is null || !WriteActRequest.IsChangeId(request.ChangeId) ||
            request.ChangeId == request.Plan.PriorChangeId ||
            string.IsNullOrWhiteSpace(request.OwnerSessionId) || !Guid.TryParseExact(request.Nonce, "N", out _) ||
            !string.Equals(request.PlanHash, request.Plan.ComputeHash(), StringComparison.Ordinal))
            throw new ArgumentException("The confirmed restore credentials do not match their plan.");
        request.Plan.Validate();
        return request;
    }
}
