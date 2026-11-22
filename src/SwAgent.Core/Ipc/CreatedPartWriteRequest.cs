using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>One visible untitled part and the previous receipt authorizing its inverse, if any.</summary>
public sealed record CreatedPartWriteScope(InstanceRef Instance, string? PriorChangeId = null,
    Guid? PriorLease = null, string? PriorManifestHash = null, string? Kind = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool QualifiedAssembly = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool QualifiedPart = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool QualifiedDrawing = false)
{
    /// <summary>The only approved body for the initial creation candidate.</summary>
    public const string Code = "ctx.SetResult(ctx.Document is not null);";

    /// <summary>The attached worker capability.</summary>
    public const string Capability = "create-visible-untitled-part-v1";

    /// <summary>Separate opt-in capability for the clean assembly and drawing candidate.</summary>
    public const string OtherTypesCapability = "create-visible-untitled-assembly-drawing-v1";

    /// <summary>Admission for a configured empty assembly qualified before visibility.</summary>
    public const string QualifiedAssemblyCapability = "create-visible-qualified-empty-assembly-v1";

    /// <summary>Admission for a configured empty part qualified before visibility.</summary>
    public const string QualifiedPartCapability = "create-visible-qualified-empty-part-v1";

    /// <summary>Admission for a clean drawing preserving the configured default paper and sheet.</summary>
    public const string QualifiedDrawingCapability = "create-visible-qualified-empty-drawing-v1";

    /// <summary>The default template must independently match the visible model before it can be used.</summary>
    [JsonIgnore]
    public bool QualifiedTemplate => QualificationField is not null;

    /// <summary>The receipt field bound to the exact qualified template profile.</summary>
    [JsonIgnore]
    public string? QualificationField => QualifiedAssembly ? "qualifiedAssembly" :
        QualifiedPart ? "qualifiedPart" : QualifiedDrawing ? "qualifiedDrawing" : null;

    /// <summary>The supported recovery must preserve the initial clean content and update stamp.</summary>
    [JsonIgnore]
    public bool RequiresClean => Kind is not null || QualifiedPart;

    /// <summary>The native kind, with absent kind representing the legacy part route.</summary>
    [JsonIgnore]
    public string DocumentKind => Kind ?? "part";

    /// <summary>The worker capability required for this exact document kind.</summary>
    [JsonIgnore]
    public string RequiredCapability => QualifiedAssembly ? QualifiedAssemblyCapability :
        QualifiedPart ? QualifiedPartCapability :
        QualifiedDrawing ? QualifiedDrawingCapability :
        Kind is null ? Capability : OtherTypesCapability;

    /// <summary>The private native filename for this kind.</summary>
    [JsonIgnore]
    public string NativeLeaf => Kind switch
    {
        "assembly" => "displaced.SLDASM",
        "drawing" => "displaced.SLDDRW",
        _ => "displaced.SLDPRT",
    };

    /// <summary>The internal preflight tool.</summary>
    public const string Tool = "created_part_preflight";

    /// <summary>Recognizes the reviewed, targetless creation snippet.</summary>
    public static bool Accepts(JsonElement payload, DocumentWriteInspection inspection, bool allowOtherTypes = false)
    {
        if (inspection is not { Effect: "edits-open-document", Targets.Length: 0 } ||
            !(inspection.NewDocument == "part" || allowOtherTypes && inspection.NewDocument is "assembly" or "drawing"))
            return false;
        var fields = SnippetRequest.Fields(payload);
        var parameters = fields.GetValueOrDefault("params");
        return fields.GetValueOrDefault("code").GetString()?.Trim() == Code &&
            (parameters.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ||
             parameters.ValueKind == JsonValueKind.Object && !parameters.EnumerateObject().Any());
    }

    /// <summary>Serializes preflight scope.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.CreatedPartWriteScope);

    /// <summary>Parses a worker preflight request.</summary>
    public static CreatedPartWriteScope Parse(JsonElement payload)
    {
        var scope = payload.Deserialize(IpcJsonContext.Default.CreatedPartWriteScope) ??
            throw new ArgumentException("The untitled part scope is missing.");
        scope.Validate();
        return scope;
    }

    internal void Validate()
    {
        if (Instance is not { Pid: > 0, Start: var started } || started == default ||
            Kind is not (null or "assembly" or "drawing") ||
            (QualifiedAssembly && Kind != "assembly") || (QualifiedPart && Kind is not null) ||
            (QualifiedDrawing && Kind != "drawing") ||
            (PriorChangeId is null ? PriorLease is not null || PriorManifestHash is not null :
                !WriteActRequest.IsChangeId(PriorChangeId) ||
                (PriorLease is { } lease ? lease == Guid.Empty || PriorManifestHash is not null :
                    !LivePartWriteScope.IsHash(PriorManifestHash))))
            throw new ArgumentException("The untitled part scope does not bind an exact creation or recovery receipt.");
    }
}

/// <summary>Preflight evidence bound to the same live worker across approval.</summary>
public sealed record CreatedPartWritePlan(CreatedPartWriteScope Scope, Guid Token, string Title, bool Dirty,
    string? Content = null, int? Stamp = null, string? TemplateFile = null, WriteFileState? TemplateState = null,
    string? TemplateQualification = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CreatedDrawingPaper? DrawingPaper = null)
{
    /// <summary>Hashes the exact plan at the durable write boundary.</summary>
    public string ComputeHash() => Convert.ToHexStringLower(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this, IpcJsonContext.Default.CreatedPartWritePlan)));

    /// <summary>Serializes a plan to the Bridge.</summary>
    public JsonNode ToJson() => JsonSerializer.SerializeToNode(this, IpcJsonContext.Default.CreatedPartWritePlan)!;

    /// <summary>Reads preflight evidence.</summary>
    public static CreatedPartWritePlan Read(JsonNode node)
    {
        var plan = node.Deserialize(IpcJsonContext.Default.CreatedPartWritePlan) ??
            throw new ArgumentException("The untitled part plan is missing.");
        plan.Validate();
        return plan;
    }

    internal void Validate()
    {
        if (Scope is null || Token == Guid.Empty || string.IsNullOrWhiteSpace(Title) || Title.Length > 512 ||
            Title.Any(char.IsControl) || (Scope.RequiresClean && Dirty) ||
            (Scope.QualifiedDrawing ? DrawingPaper?.Valid != true : DrawingPaper is not null) ||
            (Scope.QualifiedTemplate && Scope.PriorChangeId is null
                ? !LivePartWriteScope.IsHash(TemplateQualification) : TemplateQualification is not null) ||
            (Scope.PriorLease is not null ? !LivePartWriteScope.IsHash(Content) || Stamp is null ||
                TemplateFile is not null || TemplateState is not null :
                Content is not null || Stamp is not null ||
                (Scope.PriorChangeId is null ? string.IsNullOrWhiteSpace(TemplateFile) || !ClosedStepPlan.IsFingerprint(TemplateState) :
                    TemplateFile is not null || TemplateState is not null)))
            throw new ArgumentException("The untitled part preflight evidence is invalid.");
        Scope.Validate();
    }
}

/// <summary>Independently measured native drawing sheet and paper, in metres.</summary>
public sealed record CreatedDrawingPaper(string Sheet, int Size, double Width, double Height)
{
    [JsonIgnore]
    internal bool Valid => !string.IsNullOrWhiteSpace(Sheet) && Sheet.Length <= 128 && !Sheet.Any(char.IsControl) &&
        Size >= 0 && double.IsFinite(Width) && Width > 0 && double.IsFinite(Height) && Height > 0;
}

/// <summary>The approved, durable act for untitled creation, close, or recovery.</summary>
public sealed record CreatedPartWriteRequest(string ChangeId, string OwnerSessionId, string Nonce, string PlanHash,
    [property: JsonPropertyName(CreatedPartWriteRequest.ApprovalField)] CreatedPartWritePlan Plan)
{
    /// <summary>The internal write tool.</summary>
    public const string Tool = "created_part_act";

    /// <summary>The discriminator in the durable approval record.</summary>
    public const string ApprovalField = "createdPartPlan";

    /// <summary>Serializes the exact approval and act payload.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.CreatedPartWriteRequest);

    /// <summary>Parses and authenticates the bound approval.</summary>
    public static CreatedPartWriteRequest Parse(JsonElement payload)
    {
        if (SnippetRequest.Fields(payload, Tool).Count != 5)
            throw new ArgumentException("Unexpected untitled part approval fields.");
        var request = payload.Deserialize(IpcJsonContext.Default.CreatedPartWriteRequest);
        if (request?.Plan is null || !WriteActRequest.IsChangeId(request.ChangeId) ||
            request.ChangeId == request.Plan.Scope?.PriorChangeId || string.IsNullOrWhiteSpace(request.OwnerSessionId) ||
            !Guid.TryParseExact(request.Nonce, "N", out var nonce) || nonce == Guid.Empty ||
            !string.Equals(request.PlanHash, request.Plan.ComputeHash(), StringComparison.Ordinal))
            throw new ArgumentException("The untitled part approval does not match its plan.");
        request.Plan.Validate();
        return request;
    }
}
