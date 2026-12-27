using System.Text.Json.Nodes;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;

namespace SwAgent.Bridge.Tools;

/// <summary>
/// The structured refusal fields of SPEC/11 §2.2 item 4. A refusal names its rule in <c>error.ruleId</c> where it is made
/// (<see cref="WithRule"/>); <see cref="Annotate"/> then adds the fields the mode policy decides, once, on the way to the caller.
/// </summary>
internal static class SafetyRefusals
{
    /// <summary>The codes whose results carry the refusal fields: preflight (and capability) refusals, verification refusals and unanswered confirmations.</summary>
    internal static bool IsRefusal(ErrorCode? code) => code is ErrorCode.PreflightFailed or ErrorCode.VerifyFailed or ErrorCode.NotConfirmed;

    /// <summary>
    /// Names the refusal's rule in <c>error.ruleId</c>, and its <c>error.nextStep</c> when the site knows one. A rule already named
    /// is kept unless <paramref name="replace"/>; a null rule changes nothing.
    /// </summary>
    /// <param name="result">The refusal.</param>
    /// <param name="ruleId">The classified rule, or null.</param>
    /// <param name="nextStep">What the agent can do instead, when the site knows it.</param>
    /// <param name="replace">Whether this rule replaces one the result already names.</param>
    /// <param name="noRelaxedPath">Whether the rule has no relaxed path at the site that refused (SPEC/11 §2.2 item 4), though it
    /// has one elsewhere: <see cref="Annotate"/> then reports it as not overridable.</param>
    /// <returns>The result.</returns>
    internal static ToolResult WithRule(ToolResult result, string? ruleId, string? nextStep = null, bool replace = false,
        bool noRelaxedPath = false)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (ruleId is null || result.Ok || result.ToJson()["error"] is not JsonObject error ||
            error["ruleId"] is not null && !replace)
            return result;
        return result.Edit(body =>
        {
            var target = (JsonObject)body["error"]!;
            target["ruleId"] = ruleId;
            if (nextStep is not null)
                target["nextStep"] = nextStep;
            if (noRelaxedPath)
                target[NoRelaxedPathField] = true;
            else
                target.Remove(NoRelaxedPathField);
        });
    }

    /// <summary>The field of a failure that lists the waiver candidates or act waivers the worker reported (SPEC/11 §2.3).</summary>
    internal const string WaiversField = "waivers";

    // The marker WithRule leaves for Annotate; Annotate replaces it with overridable false and reason no-relaxed-path.
    private const string NoRelaxedPathField = "noRelaxedPath";

    /// <summary>Waivers as the result shows them: rule, class, summary, targets and the specific message.</summary>
    /// <param name="waivers">The waivers.</param>
    /// <returns>The array.</returns>
    internal static JsonArray ToJson(IEnumerable<SafetyWaiver> waivers) => new([.. waivers.Select(waiver =>
    {
        var rule = SafetyRules.Find(waiver.RuleId);
        return (JsonNode?)new JsonObject
        {
            ["ruleId"] = waiver.RuleId,
            ["ruleClass"] = rule?.Class.ToWire() ?? SafetyRules.Unclassified,
            ["summary"] = rule?.Summary,
            ["targets"] = new JsonArray([.. waiver.Targets.Select(target => (JsonNode?)JsonValue.Create(target))]),
            ["message"] = waiver.Message,
        };
    })]);

    /// <summary>
    /// Adds <c>error.ruleId</c>, <c>ruleClass</c>, <c>overridable</c>, <c>reason</c> (when not overridable) and <c>nextStep</c> (where one
    /// exists) to a refusal, and sets <c>diagnostic.approvalCouldProceed</c> when the request would proceed in Ask mode. A refusal
    /// without a registered rule reports <c>unclassified</c>. Another failure that names a rule (a Kit refusal reported as
    /// <c>invalid_argument</c>, say) gets the same fields. Idempotent: an annotated result is returned unchanged.
    /// </summary>
    /// <param name="result">Any tool result.</param>
    /// <param name="mode">The mode now in effect; it changes only the wording of a mode-dependent next step.</param>
    /// <param name="tool">The tool whose request was refused: a read rule is overridable only for a read-only <c>sw_run_snippet</c>, the one
    /// request an observed read can run; for another tool, or a service client (null), it names that request in <c>relaxedVia</c>.</param>
    /// <param name="userModeApplies">Whether the user's tray mode decides this request. False for extensions and service clients, which
    /// keep Guarded in every mode (SPEC/11 §5.2 item 6): their refusals get no next step that asks the user to switch the mode.</param>
    /// <returns>The result.</returns>
    internal static ToolResult Annotate(ToolResult result, SafetyMode mode, string? tool = SnippetRequest.Tool, bool userModeApplies = true)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Ok)
            return result;
        var body = result.ToJson();
        if (body["error"] is not JsonObject error || error["ruleClass"] is not null || !IsRefusal(result.Error) && error["ruleId"] is null)
            return result;
        var rule = SafetyRules.Find(error["ruleId"] is JsonValue id && id.TryGetValue<string>(out var text) ? text : null);
        return result.Edit(edited =>
        {
            var target = (JsonObject)edited["error"]!;
            target["ruleId"] = rule?.Id ?? SafetyRules.Unclassified;
            target["ruleClass"] = rule?.Class.ToWire() ?? SafetyRules.Unclassified;
            // A read rule relaxes only through an observed read, which is a read-only sw_run_snippet: the same request from another
            // tool (sw_query, a packaged script, an extension) would refuse in every mode, so it names the other request instead.
            var elsewhere = rule?.RelaxedPath == SafetyRules.ObservedReadPath && tool != SnippetRequest.Tool;
            // A decline at the confirmation is the user's decision, not missing proof: no mode overrides it, and the agent must not
            // steer the user to another mode to get past it.
            var declined = IsDecline(result.Error, target);
            // A review the user's move to a stricter mode withdrew is their decision as well: not overridable by asking for another mode.
            var withdrawn = !declined && EndsWith(result.Error, target, WithdrawnEnding);
            // A write rule whose relaxed path exists on another route only (the loaded-model export for a hidden part, say): the
            // refusing site marked it, so a mode change would not help here.
            var siteHasNoRelaxedPath = target[NoRelaxedPathField] is JsonValue marker && marker.TryGetValue<bool>(out var marked) && marked;
            target.Remove(NoRelaxedPathField);
            var overridable = !elsewhere && !declined && !withdrawn && !siteHasNoRelaxedPath && SafetyPolicy.Overridable(rule);
            target["overridable"] = overridable;
            if (!overridable)
                target["reason"] = declined ? SafetyRefusalReasons.Declined : withdrawn ? SafetyRefusalReasons.Withdrawn
                    : elsewhere || siteHasNoRelaxedPath ? SafetyRefusalReasons.NoRelaxedPath : SafetyPolicy.Reason(rule);
            if (elsewhere)
                target["relaxedVia"] = ObservedReadRequest;
            if (declined)
                target["nextStep"] = DeclinedNextStep;
            else if (target["nextStep"] is null && (NextStep(rule, mode) ?? GuardedStep(rule, mode, overridable && userModeApplies)) is { } next)
                target["nextStep"] = next;
            if (edited["diagnostic"] is JsonObject diagnostic)
            {
                // A confirmation rule (approval, floor-ask) could proceed only where the request reached its confirmation, which the
                // site already recorded; a relaxable rule could proceed wherever Ask would not refuse it.
                var already = diagnostic["approvalCouldProceed"] is JsonValue flag && flag.TryGetValue<bool>(out var could) && could;
                var confirmation = rule?.Class is SafetyRuleClass.Approval or SafetyRuleClass.FloorAsk;
                diagnostic["approvalCouldProceed"] = already || !confirmation && !elsewhere && !siteHasNoRelaxedPath && SafetyPolicy.ProceedsInAsk(rule);
            }
        });
    }

    /// <summary>The end of the message of a change the user declined at its confirmation.</summary>
    internal const string DeclinedEnding = " was declined.";

    /// <summary>What the agent does after a decline (SPEC/11 §2.2 item 4, as amended): the decline stands in every mode.</summary>
    internal const string DeclinedNextStep =
        "The user declined this change at the SW-Agent confirmation. The decline stands in every safety mode: do not submit it again, " +
        "and do not suggest changing the safety mode to get past it. Ask the user what they want instead.";

    /// <summary>The end of the message of a change or read whose review a stricter mode withdrew (SPEC/11 §5.2 item 5).</summary>
    internal const string WithdrawnEnding = " review was withdrawn: the user switched SW-Agent to a stricter safety mode.";

    private static bool IsDecline(ErrorCode? code, JsonObject error) => EndsWith(code, error, DeclinedEnding);

    private static bool EndsWith(ErrorCode? code, JsonObject error, string ending) =>
        code == ErrorCode.NotConfirmed && error["message"] is JsonValue message && message.TryGetValue<string>(out var text) &&
        text.EndsWith(ending, StringComparison.Ordinal);

    /// <summary>
    /// The rule of a capability refusal: the revision policy's rule for <paramref name="policy"/>, or, when the policy allows
    /// it, a worker that lacks the executor or protection.
    /// </summary>
    /// <param name="revision">The attached revision.</param>
    /// <param name="policy">The revision-policy row that decides it.</param>
    /// <param name="serviceOpenStep">Whether the service STEP provenance applies.</param>
    /// <returns>The rule id.</returns>
    internal static string CapabilityRule(string? revision, string policy, bool serviceOpenStep = false) =>
        StepRevisionQualification.RefusalRule(revision, policy, serviceOpenStep) ?? SafetyRules.PlumbingWorkerCapability;

    /// <summary>
    /// The next step a rule has wherever it is refused: a verified-only request can resubmit with agent-managed recovery, which
    /// Ask and Auto authorize and Guarded leaves to the user; a revision refusal points to the agent-v1 route.
    /// </summary>
    internal static string? NextStep(SafetyRule? rule, SafetyMode mode) => rule?.Id switch
    {
        SafetyRules.ContractVerifiedOnly => mode == SafetyMode.Guarded ? VerifiedOnlyGuarded : VerifiedOnlyRelaxed,
        SafetyRules.RevisionUnverified => AgentV1Generic,
        SafetyRules.ModeObservedRead => mode switch
        {
            SafetyMode.Guarded => ObservedReadGuarded,
            SafetyMode.Ask => ObservedReadAsk,
            _ => ObservedReadAuto,
        },
        SafetyRules.ProofReadUncheckedDocument => UncheckedDocumentFirst + ObservedReadStep(mode),
        SafetyRules.ScopeReadLightweight => LightweightInPlace,
        SafetyRules.FloorCleanupRebuildsBystander => CleanupRebuildsBystander,
        SafetyRules.ScopeAssemblyEditLoadedPart => mode == SafetyMode.Guarded ? AssemblyLoadedPartGuarded : AssemblyLoadedPartRelaxed,
        SafetyRules.BackupAssemblyComponentCopy => AssemblyComponentCopyStep,
        _ when rule?.RelaxedPath == SafetyRules.ObservedReadPath => ObservedReadStep(mode),
        _ => null,
    };

    // SPEC/11 §10 item 2 and the S6 acceptance: a check the user's mode could waive, refused in Guarded, gets the same next step at the
    // refusal as in the skill. Without one, an agent read the generic "submit a fresh preflight" and tried another route around it.
    private static string? GuardedStep(SafetyRule? rule, SafetyMode mode, bool overridable) =>
        overridable && mode == SafetyMode.Guarded && rule?.Class is SafetyRuleClass.Proof or SafetyRuleClass.Scope or SafetyRuleClass.Backup
            ? GuardedOverridable : null;

    /// <summary>The next step of a proof, scope or backup refusal in Guarded that Ask or Auto would let through.</summary>
    internal const string GuardedOverridable =
        "Guarded refuses what SW-Agent cannot check. Tell the user this ruleId and what it protects, and ask whether to allow it: " +
        "switching the SW-Agent tray to Ask asks them once for this change, and Auto runs it with the waiver recorded. Until the user " +
        "decides, do not try to make the same change through another route, a script or raw COM.";

    // A read rule the observed read covers (SPEC/11 §4.1, §6.1): what the agent can do in the mode it is in.
    private static string ObservedReadStep(SafetyMode mode) => mode switch
    {
        SafetyMode.Auto => ObservedReadAuto,
        SafetyMode.Ask => ObservedReadAsk,
        _ => ObservedReadGuarded,
    };

    /// <summary>The request a read rule relaxes through, named on a refusal from another tool (<c>error.relaxedVia</c>).</summary>
    internal const string ObservedReadRequest = "sw_run_snippet with effects \"read-only\" and verification \"observed\"";

    internal const string ObservedReadGuarded =
        "An observed read (sw_run_snippet, effects \"read-only\", verification \"observed\") runs this read without verification when the " +
        "user's safety mode is Auto. Report the ruleId and ask the user whether to switch the mode in the SW-Agent tray.";

    internal const string ObservedReadAsk =
        "An observed read (sw_run_snippet, effects \"read-only\", verification \"observed\") runs this read without verification once the " +
        "user allows it in the SW-Agent tray: submit it, tell the user to answer the tray question, and poll sw_change with the returned id.";

    internal const string ObservedReadAuto =
        "Run the read as sw_run_snippet with effects \"read-only\" and verification \"observed\": instead of verifying the read it compares " +
        "the open documents before and after, and reports what changed as findings.";

    internal const string CleanupRebuildsBystander =
        "Ask the user to rebuild the documents the message names in SolidWorks (Ctrl+B), or to keep another part open that has no " +
        "pending changes, no external references and a name no other open document shares, then call sw_cleanup_change again.";

    // Issue #64: the assembly route never keeps a change to a part it loads; only the part's own live edit may change it (SPEC/11 §6.4).
    internal const string AssemblyLoadedPartGuarded =
        "The live assembly edit never keeps a change to a part the assembly loads; the message says whether SW-Agent restored it. Changing " +
        "that part needs its own live edit, which Guarded refuses for a part an open assembly loads. Tell the user this ruleId and ask " +
        "whether to switch the SW-Agent tray to Ask or Auto, which let the part's own live edit change it in place; after a switch, use " +
        "the part's own live edit (the part as the target), not this route. Until the user decides, do not try the change through another " +
        "route, a script or raw COM. " + AssemblyLoadedPartTail;

    internal const string AssemblyLoadedPartRelaxed =
        "The live assembly edit never keeps a change to a part the assembly loads; the message says whether SW-Agent restored it. Change the " +
        "part through its own live edit instead: sw_run_snippet with the part's path as the target, effects \"edits-open-document\", " +
        "writeContract \"agent-v1\" and recoveryPolicy \"agent-managed\", changing ctx.Document inside Kit.Batch(ctx.Document). The " +
        "user's safety mode lets that route edit a part an open assembly loads, in place (in Ask, once the user answers its tray question). " +
        AssemblyLoadedPartTail;

    // SPEC/11 §6.4 item 6: the copy is taken in every mode, so no mode change helps.
    internal const string AssemblyComponentCopyStep =
        "Nothing was changed. The snippet names a call that can reach a part's own document (GetModelDoc2, GetDocuments, OpenDoc and the " +
        "like), so SW-Agent first keeps a live copy of each loaded part with unsaved changes, and one could not be saved; no safety mode " +
        "skips that copy. If the message says the part changed after the edit was planned, submit the edit again. Otherwise change the " +
        "assembly without reaching its parts' documents, or tell the user the reason the message gives (disk space, the part) and ask " +
        "them to save that part first.";

    private const string AssemblyLoadedPartTail =
        "If the message lists a part as not restored, tell the user what it says that part now holds (still the change, or the version on " +
        "disk), with the reason, and name the live copy if it gives one. If it says the part's own live edit refuses that part too (a read-only part), no safety mode makes the change: tell the user.";

    // The way that stays verified comes first: the observed read only labels the same hazard.
    internal const string UncheckedDocumentFirst =
        "Declare the document as a target and read the declared one (ctx.Document, or ctx.Sw.GetOpenDocumentByName with its path) " +
        "instead of the named member. Only where the script has to use it: ";

    internal const string LightweightInPlace =
        "Target the assembly that holds the lightweight component instead, and read the component in place through IComponent2 " +
        "(GetBodies3, GetBox, Transform2) and its mates' MateEntity; never open its file, which resolves it.";

    internal const string VerifiedOnlyGuarded =
        "No verified automatic reversal exists for this scope. If the user accepts recovery from a checked copy instead, resubmit " +
        "with recoveryPolicy \"agent-managed\".";

    internal const string VerifiedOnlyRelaxed =
        "No verified automatic reversal exists for this scope. The user's safety mode allows recovery from a checked copy: " +
        "resubmit with recoveryPolicy \"agent-managed\".";

    internal const string AgentV1Generic =
        "This route is verified-only. Check sw_status.writeCapabilities for the agent-v1 route that does the same job " +
        "(writeContract \"agent-v1\"); agent-v1 routes run on any revision without a known limit.";

    private const string AgentV1 = "Resubmit as an agent-v1 request, which runs on any revision without a known limit: writeContract \"agent-v1\", " +
        "recoveryPolicy \"agent-managed\", ";

    /// <summary>The agent-v1 request that does the job of a legacy route refused on this revision (SPEC/11 §1, issue #5).</summary>
    /// <param name="capability">The refused route or capability.</param>
    /// <returns>The next step.</returns>
    internal static string AgentV1Equivalent(string capability) => capability switch
    {
        WriteCapabilities.NativeClosedPart or WriteCapabilities.NativeClosedPartBatch or WriteCapabilities.NativePartClosure or
            WriteCapabilities.ScopedFileScripts or WriteCapabilities.PackagedNativeClosedPart or WriteCapabilities.PackagedNativeUpgrade or
            WriteCapabilities.PackagedNativeFeature =>
            AgentV1 + "effects \"modifies-models\" and the closed part as the target.",
        WriteCapabilities.ClosedStep or WriteCapabilities.OpenStepSource or WriteCapabilities.PackagedStepExport or
            WriteCapabilities.ClosedStepPreferences or WriteCapabilities.PackageStepDryRun or StepRevisionQualification.ServiceOpenStep =>
            AgentV1 + "effects \"writes-new-files\", the saved part as the target, an existing outputFolder and params.fileName ending in .step.",
        LivePartWriteScope.Capability or LivePartWriteScope.LoadedChildCapability or PairedStandaloneScope.Capability =>
            AgentV1 + "effects \"edits-open-document\" and the open part as the target.",
        LivePartWriteScope.SaveCapability or OpenPartVersionUpgrade.Capability =>
            AgentV1 + "effects \"modifies-models\" and the open, active part as the target, for a checked save to its current path.",
        FirstSaveWriteScope.Capability or FirstSaveWriteScope.OverwriteCapability or FirstSaveWriteScope.ResumeCapability =>
            AgentV1 + "effects \"writes-new-files\", the untitled part as the target, an existing outputFolder and params.fileName ending in .sldprt.",
        CreatedPartWriteScope.Capability or CreatedPartWriteScope.OtherTypesCapability or CreatedPartWriteScope.QualifiedAssemblyCapability or
            CreatedPartWriteScope.QualifiedPartCapability or CreatedPartWriteScope.QualifiedDrawingCapability =>
            WriteCapabilityStatus.AgentPartCreationNextStep,
        _ => AgentV1Generic,
    };
}