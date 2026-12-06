using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Tools;

/// <summary>Advisory boundary capabilities advertised by the worker on this attachment.</summary>
internal static class WriteCapabilityStatus
{
    internal static bool Supports(SupervisorSnapshot snapshot, string capability) =>
        snapshot.State == BridgeState.Ready && !snapshot.SelectionPending &&
        snapshot.Attached is not null && snapshot.WorkerGeneration is not null &&
        snapshot.WriteCapabilities?.Contains(capability, StringComparer.Ordinal) == true;

    internal static bool SupportsEquationCurves(SupervisorSnapshot snapshot, bool parentAvailable,
        string capability, IReadOnlyDictionary<string, RevisionPolicy> policies) =>
        parentAvailable && Supports(snapshot, capability) &&
        snapshot.Connection?.Revision is { Length: > 0 } revision &&
        policies.TryGetValue(capability, out var policy) &&
        policy.Verified.Any(evidence => evidence.Revision == revision) &&
        !policy.KnownLimits.Any(limit => limit.Revision == revision);

    internal static string AgentFilePolicy(string capability) => capability == WriteCapabilities.ClosedStepRecovery
        ? StepRevisionQualification.AgentFileRecovery : StepRevisionQualification.AgentFileRestore;

    internal static bool SupportsAgentFileCapability(SupervisorSnapshot snapshot, string capability) =>
        StepRevisionQualification.AllowsCapability(snapshot.Connection?.Revision, AgentFilePolicy(capability)) &&
        Supports(snapshot, AgentWriteRequest.Capability) && Supports(snapshot, capability);

    internal const string AgentPartCreationNextStep =
        "Submit newDocument: \"part\" with effects: \"edits-open-document\", writeContract: \"agent-v1\", and recoveryPolicy: \"agent-managed\".";
    internal const string UnavailableNextStep = "Check the attached worker and revision in sw_status.";
    internal const string CapabilityNextStep = "Use sw_status.writeCapabilities to find a supported attachment or route.";

    /// <summary>A demonstrated limit that refuses a closed-file route on this attachment, with what the caller can do instead.</summary>
    /// <param name="Reason">The limit, the release and what it makes unavailable.</param>
    /// <param name="NextStep">The supported alternative.</param>
    /// <param name="Limit">The qualification table's entry.</param>
    internal sealed record ClosedRouteLimit(string Reason, string NextStep, RevisionLimit Limit)
    {
        public JsonObject ToJson(string? revision) => new()
        {
            ["revision"] = revision,
            ["release"] = StepRevisionQualification.Release(revision),
            ["reason"] = Limit.Reason,
            ["evidence"] = Limit.Evidence,
        };
    }

    /// <summary>
    /// The known limit that refuses closed-part export or closed native edit on this attachment, from the qualification
    /// table: on SolidWorks 2026 SP1.1 the standard backup restore needs service STEP provenance, so neither runs for an
    /// MCP client there. Null when no known limit applies.
    /// </summary>
    /// <param name="snapshot">The attachment.</param>
    /// <param name="route"><see cref="AgentWritePlan.Export"/> or <see cref="AgentWritePlan.ClosedEdit"/>.</param>
    /// <returns>The limit and guidance, or null.</returns>
    internal static ClosedRouteLimit? ClosedLimit(SupervisorSnapshot snapshot, string route)
    {
        var revision = snapshot.Connection?.Revision;
        var export = route == AgentWritePlan.Export;
        if (!export && route != AgentWritePlan.ClosedEdit)
            throw new ArgumentOutOfRangeException(nameof(route), route, "Only closed-file routes have a restore limit.");
        var legacy = export ? WriteCapabilities.ClosedStep : WriteCapabilities.NativeClosedPart;
        if ((StepRevisionQualification.KnownLimit(revision, route) ?? StepRevisionQualification.KnownLimit(revision, legacy) ??
            StepRevisionQualification.KnownLimit(revision, StepRevisionQualification.AgentFileRestore) ??
            StepRevisionQualification.KnownLimit(revision, WriteCapabilities.ClosedStepRestore)) is not { } limit)
            return null;
        var release = StepRevisionQualification.Release(revision) ?? "this release";
        var verified = string.Join(" and ", StepRevisionQualification.Describe(revision, route).VerifiedOn
            .Concat(StepRevisionQualification.Describe(revision, legacy).VerifiedOn)
            .Where(item => item != revision).Distinct(StringComparer.Ordinal)
            .Select(item => "SolidWorks " + (StepRevisionQualification.Release(item) ?? item)));
        var elsewhere = verified.Length == 0 ? "" : $" (verified on {verified})";
        // Every MCP STEP route on such a release needs that restore (agent-v1 and legacy export, from closed or open
        // parts) or is verified-only elsewhere (packaged and open-source routes). Only a registered service's linked
        // export runs there, and MCP clients cannot reach it.
        var reason = $"SolidWorks {release} (revision {revision}): {limit.Reason} " + (export
            ? "STEP export through SW-Agent's MCP tools is unavailable on this attachment, from closed and open parts alike."
            : "Closed-part native edits through SW-Agent are unavailable on this attachment.");
        var live = Supports(snapshot, AgentWriteRequest.Capability) && Supports(snapshot, AgentDocumentTools.Capability) &&
            StepRevisionQualification.AllowsCapability(revision, AgentWritePlan.LiveSave) &&
            StepRevisionQualification.AllowsCapability(revision, AgentWritePlan.LiveEdit);
        var otherRelease = $"use a SolidWorks release without this limit{elsewhere}";
        string next;
        if (export)
            next = $"Ask the user to save the STEP from SolidWorks, or {otherRelease}.";
        else if (live)
        {
            // SW-Agent has no supported route that opens a document for the user, so the user opens it.
            var liveCheck = StepRevisionQualification.Describe(revision, AgentWritePlan.LiveSave);
            var unverified = liveCheck.State == "unverified-revision" ||
                StepRevisionQualification.Describe(revision, AgentWritePlan.LiveEdit).State == "unverified-revision"
                ? $" These live routes are not yet verified on SolidWorks {release}" + (liveCheck.VerifiedOn.Count == 0 ? "." : " (verified on " +
                    string.Join(" and ", liveCheck.VerifiedOn.Select(item => "SolidWorks " + (StepRevisionQualification.Release(item) ?? item))) + ").")
                : "";
            next = "Ask the user to open the part in SolidWorks and make it the active document. Then submit writeContract \"agent-v1\" " +
                "with recoveryPolicy \"agent-managed\" and the open part as the target: effects \"modifies-models\" for a checked save " +
                $"to its current path, or \"edits-open-document\" for a live edit.{unverified} Or {otherRelease}.";
        }
        else
            next = $"Use a SolidWorks release without this limit{elsewhere}.";
        return new(reason, next, limit);
    }

    internal static string? AgentPartCreationBlocker(SupervisorSnapshot snapshot)
    {
        if (!Supports(snapshot, AgentWriteRequest.Capability))
            return "The attached worker does not advertise the agent-v1 write contract.";
        if (!Supports(snapshot, AgentDocumentTools.Capability))
            return "The attached worker lacks scoped document tools for isolated part creation and cleanup.";
        return StepRevisionQualification.Refusal(snapshot.Connection?.Revision, AgentWritePlan.CreatePart);
    }

    internal static JsonObject Answer(SupervisorSnapshot snapshot)
    {
        var revision = snapshot.Connection?.Revision;
        var agent = Supports(snapshot, AgentWriteRequest.Capability);
        var documents = Supports(snapshot, AgentDocumentTools.Capability);
        var restore = SupportsAgentFileCapability(snapshot, WriteCapabilities.ClosedStepRestore) &&
            SupportsAgentFileCapability(snapshot, WriteCapabilities.ClosedStepRecovery);
        var legacyRestore = Qualified(WriteCapabilities.ClosedStepRestore) && Qualified(WriteCapabilities.ClosedStepRecovery);
        var native = Qualified(WriteCapabilities.NativeClosedPart) && legacyRestore;
        var legacyExport = Qualified(WriteCapabilities.ClosedStep) && legacyRestore;
        var legacyLive = Qualified(LivePartWriteScope.Capability);
        var legacyCreate = Qualified(CreatedPartWriteScope.QualifiedPartCapability) || Qualified(CreatedPartWriteScope.Capability);
        var creationBlocker = AgentPartCreationBlocker(snapshot);
        var assemblyCreation = AgentDocumentRoute(AgentWritePlan.CreateAssembly) &&
            Supports(snapshot, AgentWritePlan.CreateAssemblyCapability);
        var assemblyEdit = AgentDocumentRoute(AgentWritePlan.LiveAssemblyEdit) &&
            Supports(snapshot, AgentWritePlan.LiveAssemblyEdit);
        var legacyFirstSave = Qualified(FirstSaveWriteScope.Capability);
        var live = AgentDocumentRoute(AgentWritePlan.LiveEdit);
        var liveSave = AgentDocumentRoute(AgentWritePlan.LiveSave);
        var firstSave = AgentDocumentRoute(AgentWritePlan.FirstSave);
        var firstSaveSet = AgentDocumentRoute(AgentWritePlan.FirstSaveSet) && Supports(snapshot, AgentWritePlan.FirstSaveSet);
        var closedEdit = restore && StepRevisionQualification.AllowsCapability(revision, AgentWritePlan.ClosedEdit);
        var export = restore && StepRevisionQualification.AllowsCapability(revision, AgentWritePlan.Export);
        var legacySave = Qualified(LivePartWriteScope.SaveCapability);
        var legacy = native || legacyExport || legacyLive || legacyCreate || legacyFirstSave || legacySave;
        // A demonstrated limit explains an unavailable closed-file boundary better than a generic prerequisite.
        var closedEditLimit = closedEdit || native ? null : ClosedLimit(snapshot, AgentWritePlan.ClosedEdit);
        var exportLimit = export || legacyExport ? null : ClosedLimit(snapshot, AgentWritePlan.Export);

        bool Qualified(string capability) => StepRevisionQualification.AllowsCapability(revision, capability) &&
            Supports(snapshot, capability);

        bool AgentDocumentRoute(string route) => agent && documents && StepRevisionQualification.AllowsCapability(revision, route);

        var answer = new JsonObject
        {
            ["solidWorksRevision"] = revision,
            ["instance"] = snapshot.Attached is { } instance
                ? new JsonObject { ["pid"] = instance.Pid, ["started"] = instance.Start }
                : null,
            ["workerGeneration"] = snapshot.WorkerGeneration,
            ["acceptedContracts"] = Texts(agent ? legacy ? ["legacy", "agent-v1"] : ["agent-v1"] : legacy ? ["legacy"] : []),
            ["requestKey"] = agent,
            ["documentStatePreconditions"] = Supports(snapshot, AgentWriteRequest.StatePreconditionCapability),
            ["closedNativeEdit"] = Boundary(closedEdit, native,
                "Closed standalone part on the backup volume. The worker checks the dependency scope and retained backup.",
                "tray-confirmation", ["agent-managed", "verified-only"],
                closedEditLimit?.Reason ?? "An attached executor with guarded native edit and backup restore is required.",
                nextStep: closedEditLimit?.NextStep, limit: closedEditLimit?.ToJson(revision)),
            ["liveEdit"] = Boundary(live, legacyLive,
                "Explicit standalone open part with a checked live baseline. The worker checks user-owned changes and bystanders.",
                "risk-based", ["agent-managed"], "An attached live edit executor with a checked-copy boundary is required."),
            ["liveAssemblyEdit"] = Boundary(assemblyEdit, false,
                "Open visible writable assembly with one observed configuration and direct part occurrences. " +
                "Preflight checks an assembly copy and reports child coverage. Resolve lightweight occurrences before submitting an edit.",
                "risk-based", ["agent-managed"], StepRevisionQualification.Refusal(revision, AgentWritePlan.LiveAssemblyEdit) ??
                    "An attached worker with agent-v1 document tools and guarded live assembly editing is required.",
                recoveryGuarantee: "manual-assembly-copy"),
            ["isolatedPartCreation"] = Boundary(creationBlocker is null, legacyCreate,
                "New isolated untitled part with a supported template and preserved bystanders.",
                "none", ["agent-managed"], creationBlocker,
                recoveryGuarantee: "retain-artifacts", legacyApprovalPolicy: "tray-confirmation",
                nextStep: creationBlocker is null ? AgentPartCreationNextStep : null),
            ["isolatedAssemblyCreation"] = Boundary(assemblyCreation, false,
                "New isolated untitled assembly with declared saved part inputs and preserved bystanders.",
                "none", ["agent-managed"], "The attached worker lacks isolated assembly creation.",
                recoveryGuarantee: "retain-artifacts",
                nextStep: assemblyCreation ? "Submit newDocument assembly with effects edits-open-document and writeContract agent-v1." : null),
            ["firstSaveSet"] = Boundary(firstSaveSet, false,
                "First save of same-session owned untitled parts and up to one assembly. One approval lists every native destination.",
                "tray-confirmation", ["agent-managed"], "The attached worker lacks the guarded owned document set first-save route."),
            ["nativeSave"] = new JsonObject
            {
                ["state"] = liveSave || firstSave || firstSaveSet || legacyFirstSave || legacySave || native || restore ? "conditional" : "unavailable",
                ["saveClosedToCurrentPath"] = Boundary(closedEdit, native,
                    "Checked publication of a closed standalone part to its current native path.", "tray-confirmation",
                    ["agent-managed", "verified-only"], closedEditLimit?.Reason ?? "A guarded native publication boundary and backup restore are required.",
                    nextStep: closedEditLimit?.NextStep, limit: closedEditLimit?.ToJson(revision)),
                ["firstSave"] = Boundary(firstSave, legacyFirstSave,
                    "Save a supported active untitled part to an explicitly declared native destination. An occupied path requires explicit overwrite and an observed backup.",
                    "tray-confirmation", ["agent-managed"], "The attached worker lacks the guarded first-save and identity remap boundary."),
                ["saveOpenToCurrentPath"] = Boundary(liveSave, legacySave,
                    "Checked save of an eligible active standalone part to its current native path with separate live and disk backups.",
                    "tray-confirmation", ["agent-managed"], "The attached worker lacks the checked open-part save boundary.")
            },
            ["export"] = Boundary(export, legacyExport,
                "Standalone saved part to an explicitly declared STEP destination. Live source and preservation rules depend on preflight.",
                "tray-confirmation", ["agent-managed", "verified-only"],
                exportLimit?.Reason ?? "An attached executor with guarded STEP export and backup restore is required.",
                nextStep: exportLimit?.NextStep, limit: exportLimit?.ToJson(revision)),
            ["documentTools"] = new JsonObject
            {
                ["state"] = documents ? "conditional" : "unavailable",
                ["scope"] = "Inspect a live identity, checkpoint a supported standalone part, or request confirmed cleanup of a proven owned artifact.",
                ["approvalPolicy"] = "tray-confirmation-for-cleanup",
                ["unmetPrerequisite"] = documents ? null : "The attached worker lacks scoped document tools.",
                ["nextStep"] = documents ? "Call sw_describe_document for a current identity." : "Check the attachment and worker version in sw_status."
            }
        };
        AddInMemoryEditFeatures(answer["isolatedPartCreation"]!, creationBlocker is null);
        AddInMemoryEditFeatures(answer["isolatedAssemblyCreation"]!, assemblyCreation);
        AddInMemoryEditFeatures(answer["liveEdit"]!, live);
        AddInMemoryEditFeatures(answer["liveAssemblyEdit"]!, assemblyEdit);
        answer["firstSaveSet"]!["equationCurves"] = SupportsEquationCurves(snapshot, firstSaveSet,
            AgentWritePlan.FirstSaveSetEquationCurves, StepRevisionQualification.Rows);
        answer["liveAssemblyEdit"]!["equationCurves"] = SupportsEquationCurves(snapshot, assemblyEdit,
            AgentWritePlan.LiveAssemblyEditEquationCurves, StepRevisionQualification.Rows);
        AddQualification((JsonObject)answer["closedNativeEdit"]!, AgentWritePlan.ClosedEdit, WriteCapabilities.NativeClosedPart,
            WriteCapabilities.NativeClosedPartBatch, WriteCapabilities.NativePartClosure, WriteCapabilities.LoadedAssemblyRestore,
            WriteCapabilities.PackagedNativeClosedPart, WriteCapabilities.PackagedNativeFeature, WriteCapabilities.PackagedNativeUpgrade,
            StepRevisionQualification.AgentFileRestore, StepRevisionQualification.AgentFileRecovery);
        AddQualification((JsonObject)answer["liveEdit"]!, AgentWritePlan.LiveEdit, LivePartWriteScope.Capability,
            LivePartWriteScope.LoadedChildCapability, PairedStandaloneScope.Capability);
        AddQualification((JsonObject)answer["isolatedPartCreation"]!, AgentWritePlan.CreatePart, CreatedPartWriteScope.Capability,
            CreatedPartWriteScope.QualifiedPartCapability, CreatedPartWriteScope.QualifiedAssemblyCapability,
            CreatedPartWriteScope.QualifiedDrawingCapability, CreatedPartWriteScope.OtherTypesCapability);
        AddQualification((JsonObject)answer["isolatedAssemblyCreation"]!, AgentWritePlan.CreateAssembly);
        AddQualification((JsonObject)answer["liveAssemblyEdit"]!, AgentWritePlan.LiveAssemblyEdit);
        AddQualification((JsonObject)answer["nativeSave"]!["saveClosedToCurrentPath"]!, AgentWritePlan.ClosedEdit, WriteCapabilities.NativeClosedPart);
        AddQualification((JsonObject)answer["nativeSave"]!["firstSave"]!, AgentWritePlan.FirstSave, FirstSaveWriteScope.Capability,
            FirstSaveWriteScope.OverwriteCapability, FirstSaveWriteScope.ResumeCapability);
        AddQualification((JsonObject)answer["firstSaveSet"]!, AgentWritePlan.FirstSaveSet);
        AddQualification((JsonObject)answer["nativeSave"]!["saveOpenToCurrentPath"]!, AgentWritePlan.LiveSave, LivePartWriteScope.SaveCapability,
            OpenPartVersionUpgrade.Capability);
        AddQualification((JsonObject)answer["export"]!, agent ? AgentWritePlan.Export : WriteCapabilities.ClosedStep, WriteCapabilities.ClosedStep,
            WriteCapabilities.ClosedStepRestore, WriteCapabilities.ClosedStepRecovery, WriteCapabilities.ClosedStepPreferences,
            WriteCapabilities.OpenStepSource, StepRevisionQualification.ServiceOpenStep, WriteCapabilities.PackagedStepExport,
            WriteCapabilities.ScopedFileScripts, WriteCapabilities.PackageStepDryRun, WriteCapabilities.PackagedStepImport,
            StepRevisionQualification.AgentFileRestore, StepRevisionQualification.AgentFileRecovery);
        answer["configurationSplit"] = Capabilities(ConfigurationSplitInspection.WriteCapability, ConfigurationSplitInspection.OpenWriteCapability);
        answer["study"] = Capabilities(StudyCaptureActRequest.Capability, StudyCaptureRecoveryRequest.Capability,
            StudyVariantRequest.Capability, StudyVariantRequest.RecoveryCapability);
        ((JsonObject)answer["documentTools"]!)["capabilities"] = Capabilities(WriteCapabilities.DocumentWriteInspection);
        return answer;

        void AddInMemoryEditFeatures(JsonNode boundary, bool available)
        {
            boundary["preferences"] = Texts(available &&
                Supports(snapshot, AgentWriteRequest.CreatedPartPreferencesCapability) ? [AgentWriteRequest.InputDimensionToggle] : []);
            boundary["batch"] = available && Supports(snapshot, AgentWriteRequest.CreatedPartBatchCapability);
        }

        void AddQualification(JsonObject boundary, string primary, params string[] alternatives)
        {
            boundary["qualification"] = Disclosure(primary);
            boundary["capabilities"] = Capabilities([primary, .. alternatives]);
        }

        JsonObject Capabilities(params string[] routes)
        {
            var capabilities = new JsonObject();
            foreach (var capability in routes)
                capabilities[capability] = new JsonObject { ["qualification"] = Disclosure(capability) };
            return capabilities;
        }

        JsonNode? Disclosure(string capability) => JsonSerializer.SerializeToNode(
            StepRevisionQualification.Describe(revision, capability), JsonSerializerOptions.Web);
    }

    private static JsonObject Boundary(bool agent, bool legacy, string scope, string approval, string[] policies, string? blocker,
        string? recoveryGuarantee = null, string? legacyApprovalPolicy = null, string? nextStep = null, JsonObject? limit = null)
    {
        var boundary = new JsonObject
        {
            ["state"] = agent || legacy ? "conditional" : "unavailable",
            ["scope"] = scope,
            ["approvalPolicy"] = approval,
            ["acceptedContracts"] = Texts(agent ? legacy ? ["legacy", "agent-v1"] : ["agent-v1"] : legacy ? ["legacy"] : []),
            ["agentV1RecoveryPolicies"] = Texts(agent ? policies : []),
            ["legacyRecoveryPolicies"] = Texts(legacy ? ["verified-only"] : []),
            ["unmetPrerequisite"] = agent || legacy ? null : blocker,
            ["nextStep"] = nextStep ?? (agent || legacy ? "Submit the exact scope for preflight." : UnavailableNextStep)
        };
        if (recoveryGuarantee is not null)
            boundary["recoveryGuarantee"] = recoveryGuarantee;
        if (legacy && legacyApprovalPolicy is not null)
            boundary["legacyApprovalPolicy"] = legacyApprovalPolicy;
        if (limit is not null)
            boundary["knownLimit"] = limit;
        return boundary;
    }

    private static JsonArray Texts(string[] values) => new([.. values.Select(value => (JsonNode?)JsonValue.Create(value))]);
}
