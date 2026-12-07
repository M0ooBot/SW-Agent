using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Safety;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;

namespace SwAgent.Bridge.Tools;

/// <summary>Advisory boundary capabilities advertised by the worker on this attachment.</summary>
internal static class WriteCapabilityStatus
{
    internal static bool Supports(SupervisorSnapshot snapshot, string capability) =>
        snapshot.State == BridgeState.Ready && !snapshot.SelectionPending &&
        snapshot.Attached is not null && snapshot.WorkerGeneration is not null &&
        snapshot.WriteCapabilities?.Contains(capability, StringComparer.Ordinal) == true;

    // An equation-curve route qualifies like every other route: evidence on one service pack counts for the whole SolidWorks
    // major version, and only a recorded limit refuses one exact revision (StepRevisionQualification, PR #50).
    internal static bool SupportsEquationCurves(SupervisorSnapshot snapshot, bool parentAvailable, string capability) =>
        parentAvailable && Supports(snapshot, capability) &&
        snapshot.Connection?.Revision is { Length: > 0 } revision &&
        StepRevisionQualification.AllowsCapability(revision, capability);

    internal static string AgentFilePolicy(string capability) => capability == WriteCapabilities.ClosedStepRecovery
        ? StepRevisionQualification.AgentFileRecovery : StepRevisionQualification.AgentFileRestore;

    internal static bool SupportsAgentFileCapability(SupervisorSnapshot snapshot, string capability) =>
        StepRevisionQualification.AllowsCapability(snapshot.Connection?.Revision, AgentFilePolicy(capability)) &&
        Supports(snapshot, AgentWriteRequest.Capability) && Supports(snapshot, capability);

    internal const string AgentPartCreationNextStep =
        "Submit newDocument: \"part\" with effects: \"edits-open-document\", writeContract: \"agent-v1\", and recoveryPolicy: \"agent-managed\".";
    internal const string UnavailableNextStep = "Check the attached worker and revision in sw_status.";
    internal const string CapabilityNextStep = "Use sw_status.writeCapabilities to find a supported attachment or route.";

    /// <summary>
    /// A demonstrated limit that refuses a closed-file route on this attachment, from the qualification table. Checks the
    /// route and the backup restore it depends on. Null when no recorded failure applies to the attached revision.
    /// </summary>
    /// <param name="revision">The attached revision.</param>
    /// <param name="route"><see cref="AgentWritePlan.Export"/> or <see cref="AgentWritePlan.ClosedEdit"/>.</param>
    /// <returns>The limit, or null.</returns>
    internal static RevisionLimit? ClosedLimit(string? revision, string route)
    {
        if (route is not (AgentWritePlan.Export or AgentWritePlan.ClosedEdit))
            throw new ArgumentOutOfRangeException(nameof(route), route, "Only closed-file routes depend on backup restore.");
        return ClosedRouteRows(route).Select(row => StepRevisionQualification.KnownLimit(revision, row)).FirstOrDefault(limit => limit is not null);
    }

    /// <summary>The revision-policy refusal of a closed-file route or the backup restore it depends on, or null.</summary>
    internal static string? ClosedRefusal(string? revision, string route) =>
        ClosedRouteRows(route).Select(row => StepRevisionQualification.Refusal(revision, row)).FirstOrDefault(refusal => refusal is not null);

    private static string[] ClosedRouteRows(string route) =>
    [
        route, route == AgentWritePlan.Export ? WriteCapabilities.ClosedStep : WriteCapabilities.NativeClosedPart,
        StepRevisionQualification.AgentFileRestore, WriteCapabilities.ClosedStepRestore,
    ];

    private static JsonObject LimitJson(string? revision, RevisionLimit limit) => new()
    {
        ["revision"] = revision,
        ["release"] = StepRevisionQualification.Release(revision),
        ["reason"] = limit.Reason,
        ["evidence"] = limit.Evidence,
    };

    internal static string? AgentPartCreationBlocker(SupervisorSnapshot snapshot)
    {
        if (!Supports(snapshot, AgentWriteRequest.Capability))
            return "The attached worker does not advertise the agent-v1 write contract.";
        if (!Supports(snapshot, AgentDocumentTools.Capability))
            return "The attached worker lacks scoped document tools for isolated part creation and cleanup.";
        return StepRevisionQualification.Refusal(snapshot.Connection?.Revision, AgentWritePlan.CreatePart);
    }

    internal static JsonObject Answer(SupervisorSnapshot snapshot, SafetyMode mode = SafetyMode.Guarded)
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
        // A revision refusal (a demonstrated limit or an unverified major) explains an unavailable closed-file boundary
        // better than a generic prerequisite.
        var closedEditRefusal = closedEdit || native ? null : ClosedRefusal(revision, AgentWritePlan.ClosedEdit);
        var exportRefusal = export || legacyExport ? null : ClosedRefusal(revision, AgentWritePlan.Export);
        var closedEditLimit = closedEditRefusal is null ? null : ClosedLimit(revision, AgentWritePlan.ClosedEdit);
        var exportLimit = exportRefusal is null ? null : ClosedLimit(revision, AgentWritePlan.Export);

        bool Qualified(string capability) => StepRevisionQualification.AllowsCapability(revision, capability) &&
            Supports(snapshot, capability);

        bool AgentDocumentRoute(string route) => agent && documents && StepRevisionQualification.AllowsCapability(revision, route);

        var answer = new JsonObject
        {
            ["solidWorksRevision"] = revision,
            // Each approvalPolicy below is the one that applies in this mode (SPEC/11 §5.1 item 7).
            ["safetyMode"] = SafetyModeText.ToWire(mode),
            ["instance"] = snapshot.Attached is { } instance
                ? new JsonObject { ["pid"] = instance.Pid, ["started"] = instance.Start }
                : null,
            ["workerGeneration"] = snapshot.WorkerGeneration,
            ["acceptedContracts"] = Texts(agent ? legacy ? ["legacy", "agent-v1"] : ["agent-v1"] : legacy ? ["legacy"] : []),
            ["requestKey"] = agent,
            ["documentStatePreconditions"] = Supports(snapshot, AgentWriteRequest.StatePreconditionCapability),
            ["closedNativeEdit"] = Boundary(mode, closedEdit, native,
                "Closed standalone part on the backup volume. The worker checks the dependency scope and retained backup.",
                "tray-confirmation", ["agent-managed", "verified-only"],
                closedEditRefusal ?? "An attached executor with guarded native edit and backup restore is required.",
                nextStep: closedEditRefusal is null ? null : CapabilityNextStep,
                limit: closedEditLimit is null ? null : LimitJson(revision, closedEditLimit)),
            ["liveEdit"] = Boundary(mode, live, legacyLive,
                "Explicit standalone open part with a checked live baseline. The worker checks user-owned changes and bystanders. " +
                "A part an open assembly loads is edited in place only where the safety mode waives that check (Ask or Auto).",
                "risk-based", ["agent-managed"], "An attached live edit executor with a checked-copy boundary is required."),
            ["liveAssemblyEdit"] = Boundary(mode, assemblyEdit, false,
                "Open visible writable assembly with one observed configuration and direct part occurrences, for edits of the assembly " +
                "itself (components, mates, assembly features). It never keeps a change to a part the assembly loads: such an edit is refused and " +
                "the part reloaded from its saved file where that file is provably the version loaded; otherwise the part keeps the change and the " +
                "refusal says why (a part with unsaved changes has a live copy when the snippet names a call reaching part documents, which assembly " +
                "snippets should avoid). Edit the part with liveEdit. " +
                "Preflight checks an assembly copy and reports child coverage. Resolve lightweight occurrences before submitting an edit.",
                "risk-based", ["agent-managed"], StepRevisionQualification.Refusal(revision, AgentWritePlan.LiveAssemblyEdit) ??
                    "An attached worker with agent-v1 document tools and guarded live assembly editing is required.",
                recoveryGuarantee: "manual-assembly-copy"),
            ["isolatedPartCreation"] = Boundary(mode, creationBlocker is null, legacyCreate,
                "New isolated untitled part with a supported template and preserved bystanders.",
                "none", ["agent-managed"], creationBlocker,
                recoveryGuarantee: "retain-artifacts", legacyApprovalPolicy: "tray-confirmation",
                nextStep: creationBlocker is null ? AgentPartCreationNextStep : null),
            ["isolatedAssemblyCreation"] = Boundary(mode, assemblyCreation, false,
                "New isolated untitled assembly with declared saved part inputs and preserved bystanders.",
                "none", ["agent-managed"], "The attached worker lacks isolated assembly creation.",
                recoveryGuarantee: "retain-artifacts",
                nextStep: assemblyCreation ? "Submit newDocument assembly with effects edits-open-document and writeContract agent-v1." : null),
            ["firstSaveSet"] = Boundary(mode, firstSaveSet, false,
                "First save of same-session owned untitled parts and up to one assembly. One approval lists every native destination.",
                "tray-confirmation", ["agent-managed"], "The attached worker lacks the guarded owned document set first-save route."),
            ["nativeSave"] = new JsonObject
            {
                ["state"] = liveSave || firstSave || firstSaveSet || legacyFirstSave || legacySave || native || restore ? "conditional" : "unavailable",
                ["saveClosedToCurrentPath"] = Boundary(mode, closedEdit, native,
                    "Checked publication of a closed standalone part to its current native path.", "tray-confirmation",
                    ["agent-managed", "verified-only"], closedEditRefusal ?? "A guarded native publication boundary and backup restore are required.",
                    nextStep: closedEditRefusal is null ? null : CapabilityNextStep,
                    limit: closedEditLimit is null ? null : LimitJson(revision, closedEditLimit)),
                ["firstSave"] = Boundary(mode, firstSave, legacyFirstSave,
                    "Save a supported active untitled part to an explicitly declared native destination. An occupied path requires explicit overwrite and an observed backup.",
                    "tray-confirmation", ["agent-managed"], "The attached worker lacks the guarded first-save and identity remap boundary."),
                ["saveOpenToCurrentPath"] = Boundary(mode, liveSave, legacySave,
                    "Checked save of an eligible active standalone part to its current native path with separate live and disk backups.",
                    "tray-confirmation", ["agent-managed"], "The attached worker lacks the checked open-part save boundary.")
            },
            ["export"] = Boundary(mode, export, legacyExport,
                "Standalone saved part to an explicitly declared STEP destination. Live source and preservation rules depend on preflight.",
                "tray-confirmation", ["agent-managed", "verified-only"],
                exportRefusal ?? "An attached executor with guarded STEP export and backup restore is required.",
                nextStep: exportRefusal is null ? null : CapabilityNextStep,
                limit: exportLimit is null ? null : LimitJson(revision, exportLimit)),
            ["documentTools"] = new JsonObject
            {
                ["state"] = documents ? "conditional" : "unavailable",
                ["scope"] = "Inspect a live identity, checkpoint a supported standalone part, or request confirmed cleanup of a proven owned artifact.",
                ["approvalPolicy"] = SafetyModePolicy.ApprovalPolicy("tray-confirmation-for-cleanup", mode),
                ["unmetPrerequisite"] = documents ? null : "The attached worker lacks scoped document tools.",
                ["nextStep"] = documents ? "Call sw_describe_document for a current identity." : "Check the attachment and worker version in sw_status."
            }
        };
        AddInMemoryEditFeatures(answer["isolatedPartCreation"]!, creationBlocker is null);
        AddInMemoryEditFeatures(answer["isolatedAssemblyCreation"]!, assemblyCreation);
        AddInMemoryEditFeatures(answer["liveEdit"]!, live);
        AddInMemoryEditFeatures(answer["liveAssemblyEdit"]!, assemblyEdit);
        answer["firstSaveSet"]!["equationCurves"] = SupportsEquationCurves(snapshot, firstSaveSet,
            AgentWritePlan.FirstSaveSetEquationCurves);
        answer["liveAssemblyEdit"]!["equationCurves"] = SupportsEquationCurves(snapshot, assemblyEdit,
            AgentWritePlan.LiveAssemblyEditEquationCurves);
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

    private static JsonObject Boundary(SafetyMode mode, bool agent, bool legacy, string scope, string approval, string[] policies, string? blocker,
        string? recoveryGuarantee = null, string? legacyApprovalPolicy = null, string? nextStep = null, JsonObject? limit = null)
    {
        var boundary = new JsonObject
        {
            ["state"] = agent || legacy ? "conditional" : "unavailable",
            ["scope"] = scope,
            ["approvalPolicy"] = SafetyModePolicy.ApprovalPolicy(approval, mode),
            ["acceptedContracts"] = Texts(agent ? legacy ? ["legacy", "agent-v1"] : ["agent-v1"] : legacy ? ["legacy"] : []),
            ["agentV1RecoveryPolicies"] = Texts(agent ? policies : []),
            ["legacyRecoveryPolicies"] = Texts(legacy ? ["verified-only"] : []),
            ["unmetPrerequisite"] = agent || legacy ? null : blocker,
            ["nextStep"] = nextStep ?? (agent || legacy ? "Submit the exact scope for preflight." : UnavailableNextStep)
        };
        if (recoveryGuarantee is not null)
            boundary["recoveryGuarantee"] = recoveryGuarantee;
        if (legacy && legacyApprovalPolicy is not null)
            boundary["legacyApprovalPolicy"] = SafetyModePolicy.ApprovalPolicy(legacyApprovalPolicy, mode);
        if (limit is not null)
            boundary["knownLimit"] = limit;
        return boundary;
    }

    private static JsonArray Texts(string[] values) => new([.. values.Select(value => (JsonNode?)JsonValue.Create(value))]);
}
