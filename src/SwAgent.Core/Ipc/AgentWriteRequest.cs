using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SwAgent.Core.Extensions;
using SwAgent.Core.Safety;

namespace SwAgent.Core.Ipc;

/// <summary>The declared scope and accepted recovery policy of a negotiated snippet.</summary>
public sealed record AgentWriteRequest(InstanceRef Instance, string Code, string Effect, string[] Targets,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? OutputFolder, JsonObject Params,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? NewDocument,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ActiveConfiguration, string RecoveryPolicy,
    string Purpose, string WorkerGeneration,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExpectedState = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExtensionInvocation? Extension = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExtensionBinding = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OwnerSessionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Batch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Waivable = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SafetyWaiver[]? CarriedWaivers = null)
{
    // Waivable (SPEC/11 §5.2 item 2): the rule classes the change's frozen mode lets the worker continue past where a relaxed
    // path exists; null in Guarded. CarriedWaivers (SPEC/11 §2.3 item 4): the act waivers of an earlier change that stopped with
    // reason waiver-found-at-act, which this preflight carries up front. Both are part of the plan hash through the plan's
    // request, and neither is part of the request key, which the bridge binds to the public arguments.
    /// <summary>Worker handshake capability.</summary>
    public const string Capability = "agent-directed-writes-v1";
    /// <summary>Worker support for attaching a live document observation to queries and writes.</summary>
    public const string StatePreconditionCapability = "document-state-preconditions-v1";
    /// <summary>Worker support for a journaled batch on the approved in-memory model.</summary>
    public const string CreatedPartBatchCapability = "created-part-batch-v1";
    /// <summary>Worker support for journaled application toggles during in-memory edits.</summary>
    public const string CreatedPartPreferencesCapability = "created-part-preferences-v1";
    /// <summary>Validate the reserved preference declaration before it is bound to a write.</summary>
    public static void ValidatePreferences(JsonObject parameters, string effect)
    {
        if (effect == "edits-open-document")
            _ = DeclaresInputDimensionToggle(parameters);
        else if (parameters.ContainsKey("preferences"))
            throw new ArgumentException("params.preferences requires an agent-v1 in-memory edit.");
    }

    /// <summary>Validate optional batch intent against the supported in-memory routes.</summary>
    public static void ValidateBatch(bool? batch, string effect, string? newDocument)
    {
        if (batch is not null && (effect != "edits-open-document" || newDocument is not (null or "part" or "assembly")))
            throw new ArgumentException("batch is available for agent-v1 live edits and isolated part or assembly creation.");
    }

    /// <summary>Whether the validated request needs the journaled preference capability.</summary>
    [JsonIgnore]
    public bool RequiresInMemoryPreferences => Params["preferences"] is JsonArray { Count: > 0 };

    /// <summary>Maximum length of an opaque state token.</summary>
    public const int MaxStateTokenLength = 256;
    /// <summary>Private preflight worker tool.</summary>
    public const string Tool = "agent_write_preflight";

    /// <summary>The application toggle available to an in-memory edit.</summary>
    public const string InputDimensionToggle = "swInputDimValOnCreate";

    /// <summary>Validates the in-memory edit declaration and reports whether the input dimension toggle is granted.</summary>
    public static bool DeclaresInputDimensionToggle(JsonObject parameters)
    {
        if (!parameters.TryGetPropertyValue("preferences", out var declaration))
            return false;
        if (declaration is not JsonArray names || names.Count > 1 || names.Any(name =>
                name is not JsonValue value || !value.TryGetValue<string>(out var text) || text != InputDimensionToggle))
            throw new ArgumentException($"params.preferences must be a string array of distinct supported toggle names. In-memory edits support {InputDimensionToggle}.");
        return names.Count != 0;
    }

    /// <summary>Serialize the request for the worker.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.AgentWriteRequest);

    /// <summary>Parse the private preflight payload.</summary>
    public static AgentWriteRequest Parse(JsonElement payload)
    {
        var request = payload.Deserialize(IpcJsonContext.Default.AgentWriteRequest)
            ?? throw new ArgumentException("An agent write request is required.", nameof(payload));
        request.Validate();
        if (request.ExtensionBinding is not null)
            throw new ArgumentException("A preflight cannot supply an approved extension binding.");
        request.Extension?.Validate();
        if (request.Extension is not null && request.Code != ExtensionInvocation.SourceStub)
            throw new ArgumentException("The extension preflight contains script source.");
        return request;
    }

    /// <summary>Limits the returned plan to the immutable extension binding, omitting the potentially large job JSON.</summary>
    public AgentWriteRequest ForPlan() => Extension is null ? this :
        this with { Extension = null, ExtensionBinding = Extension.ApprovalBinding() };

    internal void Validate()
    {
        if (Instance is not { Pid: > 0, Start: var start } || start == default ||
            string.IsNullOrWhiteSpace(Code) || Code.Length > VerifiedScriptRequest.MaxCodeLength ||
            Effect is not ("modifies-models" or "edits-open-document" or "writes-new-files") ||
            RecoveryPolicy is not ("agent-managed" or "verified-only") || Params is null ||
            string.IsNullOrWhiteSpace(Purpose) || string.IsNullOrWhiteSpace(WorkerGeneration) ||
            Targets is null || Targets.Any(string.IsNullOrWhiteSpace) ||
            ExpectedState is { } token && (token.Length > MaxStateTokenLength || string.IsNullOrWhiteSpace(token) ||
                token.Any(char.IsControl)) ||
            ActiveConfiguration is { } configuration && (NewDocument is not null || configuration.Length > 512 ||
                string.IsNullOrWhiteSpace(configuration) || configuration.Any(char.IsControl)))
            throw new ArgumentException("Invalid negotiated write scope, code, or recovery policy.");
        ValidatePreferences(Params, Effect);
        ValidateBatch(Batch, Effect, NewDocument);
        if (!SafetyWaivers.IsValidSet(Waivable) ||
            CarriedWaivers is not null && (Waivable is null || CarriedWaivers.Length is 0 or > SafetyWaiver.MaxCount ||
                CarriedWaivers.Any(waiver => waiver is null || !waiver.IsValid() || !SafetyWaivers.Allows(Waivable, waiver.RuleId))))
            throw new ArgumentException("Invalid waivable rule classes or carried waivers.");
    }
}

/// <summary>Worker-observed scope bound to dispatch and approval.</summary>
public sealed record AgentWritePlan(AgentWriteRequest Request, string Route, string Revision, bool RequiresApproval,
    string RecoveryGuarantee,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Source,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Destination,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] JsonObject? Document, JsonObject Evidence,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SafetyWaiver[]? Waivers = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RecoveryLevel = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? VerificationLevel = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? SkippedComparisons = null)
{
    // Waivers (SPEC/11 §2.3 item 1): the relaxable rules the preflight continued past, merged per rule. They are in the plan
    // hash, and the act-time recheck must reproduce them exactly.
    // RecoveryLevel, VerificationLevel and SkippedComparisons (SPEC/11 §6.5): declared only when a waived backup rule leaves the
    // route a weaker recovery than its verified checkpoint, or fewer comparisons. Null keeps the route's usual recovery and full
    // verification, so a Guarded plan and its hash are unchanged. The bridge accepts only the declared level in the receipt.

    /// <summary>
    /// The evidence key of what a first save says about its destination before approval: sentences for the user. It binds nothing,
    /// so it may differ between preflight and the act-time recheck.
    /// </summary>
    public const string DestinationAdviceEvidence = "destinationAdvice";

    /// <summary>The destination advice of the plan as one passage, starting with a space; empty without any.</summary>
    /// <returns>The passage.</returns>
    public string DestinationAdvice() => Evidence[DestinationAdviceEvidence] is JsonArray { Count: > 0 } advice
        ? " " + string.Join(" ", advice.Select(sentence => sentence!.GetValue<string>()))
        : "";

    /// <summary>Whether another reading of the plan binds the same scope: everything but the destination advice.</summary>
    /// <param name="other">The other plan.</param>
    /// <returns>Whether it does.</returns>
    public bool BindsAs(AgentWritePlan other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return JsonNode.DeepEquals(Binding(this), Binding(other));

        static JsonNode? Binding(AgentWritePlan plan)
        {
            var evidence = (JsonObject)plan.Evidence.DeepClone();
            evidence.Remove(DestinationAdviceEvidence);
            return (plan with { Evidence = evidence }).ToJson();
        }
    }

    /// <summary>The recovery guarantee of a live route that keeps its verified checkpoint.</summary>
    public const string CheckedCopyGuarantee = "manual-checked-copy";

    /// <summary>
    /// The recovery guarantee a live route states (SPEC/11 §6.5): its declared weaker level, or <see cref="CheckedCopyGuarantee"/>
    /// when it keeps the verified checkpoint. No plan claims a checked copy it does not take.
    /// </summary>
    [JsonIgnore]
    public string LiveRecoveryGuarantee => RecoveryLevel ?? CheckedCopyGuarantee;

    /// <summary>The recovery level the plan keeps: the declared weaker one, or the route's verified checkpoint.</summary>
    [JsonIgnore]
    public string EffectiveRecoveryLevel => RecoveryLevel ?? SwAgent.Core.Safety.RecoveryLevels.VerifiedCheckpoint;

    /// <summary>Whether the plan keeps full verification.</summary>
    [JsonIgnore]
    public bool VerificationReduced => VerificationLevel == SwAgent.Core.Safety.RecoveryLevels.VerificationReduced;

    /// <summary>
    /// The plan's declared recovery must be one its route allows, justified by a waived backup rule, and reduced verification must
    /// name what it skipped (SPEC/11 §6.5).
    /// </summary>
    /// <returns>Whether it is.</returns>
    public bool HasValidRecovery()
    {
        if (RecoveryLevel is null)
            return VerificationLevel is null && SkippedComparisons is null;
        var waivedBackup = Waivers?.Any(waiver => SafetyRules.Find(waiver?.RuleId)?.Class == SafetyRuleClass.Backup) == true;
        var allowed = Route switch
        {
            LiveEdit => RecoveryLevel is SwAgent.Core.Safety.RecoveryLevels.UnverifiedCopy ||
                RecoveryLevel == SwAgent.Core.Safety.RecoveryLevels.DiskBackup && !string.IsNullOrEmpty(Source) ||
                RecoveryLevel == SwAgent.Core.Safety.RecoveryLevels.None && string.IsNullOrEmpty(Source),
            LiveSave => RecoveryLevel == SwAgent.Core.Safety.RecoveryLevels.DiskBackup,
            FirstSave or FirstSaveSet => RecoveryLevel == SwAgent.Core.Safety.RecoveryLevels.UnverifiedCopy,
            _ => false,
        };
        var reducible = Route is FirstSave or FirstSaveSet;
        var verification = VerificationLevel switch
        {
            null => SkippedComparisons is null && !reducible,
            SwAgent.Core.Safety.RecoveryLevels.VerificationReduced => reducible && SkippedComparisons is { Length: > 0 and <= 16 } skipped &&
                skipped.All(item => item is { Length: > 0 and <= 96 }) && skipped.Distinct(StringComparer.Ordinal).Count() == skipped.Length,
            _ => false,
        };
        return waivedBackup && allowed && verification && RecoveryGuarantee == RecoveryLevel;
    }

    /// <summary>Whether the preflight waived <paramref name="ruleId"/> for this plan.</summary>
    /// <param name="ruleId">The rule.</param>
    /// <returns>Whether the plan carries a waiver of it.</returns>
    public bool Waives(string ruleId) => Waivers?.Any(waiver => waiver.RuleId == ruleId) == true;

    /// <summary>
    /// Whether the plan waives the rule for every one of these targets (SPEC/11 §2.3 item 4). An act that meets a rule passes on
    /// the plan's waiver only where that waiver names the same targets; a waiver carried up front for one file does not cover another.
    /// </summary>
    /// <param name="ruleId">The rule.</param>
    /// <param name="targets">What the act met it on.</param>
    /// <returns>Whether one waiver of the rule names them all.</returns>
    public bool Waives(string ruleId, IEnumerable<string> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        return Waivers?.FirstOrDefault(waiver => waiver.RuleId == ruleId) is { } waiver &&
            targets.All(target => waiver.Targets.Contains(target, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The plan's waivers must be well formed and allowed by its request's waivable set.</summary>
    /// <returns>Whether they are.</returns>
    public bool HasValidWaivers() => Waivers is null || Waivers.Length is > 0 and <= SafetyWaiver.MaxCount &&
        Waivers.All(waiver => waiver is not null && waiver.IsValid() && SafetyWaivers.Allows(Request.Waivable, waiver.RuleId)) &&
        Waivers.Select(waiver => waiver.RuleId).Distinct(StringComparer.Ordinal).Count() == Waivers.Length;

    /// <summary>Closed native file edit.</summary>
    public const string ClosedEdit = "closed-native-edit";
    /// <summary>Live in-memory part edit.</summary>
    public const string LiveEdit = "live-edit";
    /// <summary>Live in-memory assembly edit.</summary>
    public const string LiveAssemblyEdit = "live-assembly-edit";
    /// <summary>Isolated untitled native part creation.</summary>
    public const string CreatePart = "isolated-part-creation";
    /// <summary>Isolated untitled native assembly creation with saved part inputs.</summary>
    public const string CreateAssembly = "isolated-assembly-creation";
    /// <summary>Worker support for isolated assembly creation and reference-aware owned-document cleanup.</summary>
    public const string CreateAssemblyCapability = "isolated-assembly-creation-v1";
    /// <summary>First save of a named untitled part.</summary>
    public const string FirstSave = "first-native-save";
    /// <summary>First native save of an owned document set.</summary>
    public const string FirstSaveSet = "first-native-save-set";
    /// <summary>Worker support for guarded equation-curve proof during owned set first save.</summary>
    public const string FirstSaveSetEquationCurves = "firstSaveSet.equationCurves";
    /// <summary>Worker support for protecting equation curves during live assembly edit.</summary>
    public const string LiveAssemblyEditEquationCurves = "liveAssemblyEdit.equationCurves";
    /// <summary>Guarded STEP publication.</summary>
    public const string Export = "export";
    /// <summary>Save to the current native path of a live part.</summary>
    public const string LiveSave = "live-native-save";

    /// <summary>Serialize the plan for approval.</summary>
    public JsonNode ToJson() => JsonSerializer.SerializeToNode(this, IpcJsonContext.Default.AgentWritePlan)!;

    /// <summary>Parse the approved plan.</summary>
    public static AgentWritePlan Parse(JsonNode node) =>
        node.Deserialize(IpcJsonContext.Default.AgentWritePlan) ?? throw new ArgumentException("An agent write plan is required.", nameof(node));

    /// <summary>Hash the exact plan bound to approval and dispatch.</summary>
    public string ComputeHash() => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(this, IpcJsonContext.Default.AgentWritePlan)));

    /// <summary>Recovery locator for the standard guarded closed file publication.</summary>
    public WriteRecoveryRequest? Recovery(string changeId) =>
        Route is ClosedEdit or Export && Evidence["files"] is { } node && ClosedStepInputs.Read(node) is { } inputs
            ? new(changeId, Request.Instance, inputs.OutputFolder, inputs.OutputIdentity, inputs.FileName,
                NativePart: Route == ClosedEdit)
            : null;
}

/// <summary>Dispatch for an exact approved agent write plan.</summary>
public sealed record AgentWriteActRequest(string ChangeId, string OwnerSessionId, string Nonce,
    string PlanHash, AgentWritePlan Plan,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExtensionInvocation? Extension = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? ActWaivable = null)
{
    // ActWaivable (SPEC/11 §2.3 item 4): the classes the act may waive on its own when it meets a rule the preflight could not
    // probe. Auto sends the waivable set; Ask sends none, so the act stops before its first write with reason
    // waiver-found-at-act. It is outside the plan hash: act waivers are not part of the approved plan.
    /// <summary>Private worker dispatch tool.</summary>
    public const string Tool = "agent_write_act";
    /// <summary>Field containing the inspected plan.</summary>
    public const string ApprovalField = "agentWritePlan";

    /// <summary>Serialize the approved dispatch payload.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.AgentWriteActRequest);

    /// <summary>Parse the payload and validate its approval binding.</summary>
    public static AgentWriteActRequest Parse(JsonElement payload)
    {
        var request = payload.Deserialize(IpcJsonContext.Default.AgentWriteActRequest)
            ?? throw new ArgumentException("An agent write dispatch is required.", nameof(payload));
        request.Plan.Request.Validate();
        if (request.Plan.Request.Batch is not null &&
            request.Plan.Route is not (AgentWritePlan.CreatePart or AgentWritePlan.CreateAssembly or
                AgentWritePlan.LiveEdit or AgentWritePlan.LiveAssemblyEdit))
            throw new ArgumentException("The approved route does not support batch intent.", nameof(payload));
        request.Extension?.Validate();
        if (request.Plan.Request.Extension is not null ||
            !string.Equals(request.Extension?.ApprovalBinding(), request.Plan.Request.ExtensionBinding, StringComparison.Ordinal))
            throw new ArgumentException("The extension payload does not match the approved plan.", nameof(payload));
        if (request.Plan.Request.OwnerSessionId is { } owner && owner != request.OwnerSessionId)
            throw new ArgumentException("The owner does not match the approved plan.");
        if (!request.Plan.HasValidWaivers() || !request.Plan.HasValidRecovery() || !SafetyWaivers.IsValidSet(request.ActWaivable) ||
            request.ActWaivable is not null && (request.Plan.Request.Waivable is not { } waivable ||
                request.ActWaivable.Any(@class => !waivable.Contains(@class, StringComparer.Ordinal))))
            throw new ArgumentException("The agent write dispatch has invalid waivers.", nameof(payload));
        if (!WriteActRequest.IsChangeId(request.ChangeId) || string.IsNullOrWhiteSpace(request.OwnerSessionId) ||
            !Guid.TryParseExact(request.Nonce, "N", out var nonce) || nonce == Guid.Empty ||
            !string.Equals(request.PlanHash, request.Plan.ComputeHash(), StringComparison.Ordinal))
            throw new ArgumentException("The agent write dispatch has an invalid approval binding.", nameof(payload));
        return request;
    }
}
