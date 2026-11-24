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

    // The standard restore actor on 34.1.1 requires the specific service STEP provenance.
    internal static bool SupportsAgentFileCapability(SupervisorSnapshot snapshot, string capability) =>
        snapshot.Connection?.Revision is { } revision && revision != "34.1.1" &&
        Supports(snapshot, AgentWriteRequest.Capability) && Supports(snapshot, capability);

    internal static JsonObject Answer(SupervisorSnapshot snapshot)
    {
        var revision = snapshot.Connection?.Revision;
        var agent = Supports(snapshot, AgentWriteRequest.Capability);
        var documents = Supports(snapshot, AgentDocumentTools.Capability);
        var restore = SupportsAgentFileCapability(snapshot, WriteCapabilities.ClosedStepRestore);
        var native = Qualified(WriteCapabilities.NativeClosedPart);
        var legacyExport = Qualified(WriteCapabilities.ClosedStep);
        var legacyLive = Qualified(LivePartWriteScope.Capability);
        var legacyCreate = Qualified(CreatedPartWriteScope.QualifiedPartCapability) || Qualified(CreatedPartWriteScope.Capability);
        var legacyFirstSave = Qualified(FirstSaveWriteScope.Capability);
        var liveSave = agent && documents;
        var legacySave = Qualified(LivePartWriteScope.SaveCapability);
        var legacy = native || legacyExport || legacyLive || legacyCreate || legacyFirstSave || legacySave;

        bool Qualified(string capability) => StepRevisionQualification.AllowsCapability(revision, capability) &&
            Supports(snapshot, capability);

        return new JsonObject
        {
            ["solidWorksRevision"] = revision,
            ["instance"] = snapshot.Attached is { } instance
                ? new JsonObject { ["pid"] = instance.Pid, ["started"] = instance.Start }
                : null,
            ["workerGeneration"] = snapshot.WorkerGeneration,
            ["acceptedContracts"] = Texts(agent ? legacy ? ["legacy", "agent-v1"] : ["agent-v1"] : legacy ? ["legacy"] : []),
            ["requestKey"] = agent,
            ["documentStatePreconditions"] = Supports(snapshot, AgentWriteRequest.StatePreconditionCapability),
            ["closedNativeEdit"] = Boundary(restore, native,
                "Closed standalone part on the backup volume. The worker checks the dependency scope and retained backup.",
                "tray-confirmation", ["agent-managed", "verified-only"], "An attached executor with guarded native edit and backup restore is required."),
            ["liveEdit"] = Boundary(agent && documents, legacyLive,
                "Explicit standalone open part with a checked live baseline. The worker checks user-owned changes and bystanders.",
                "risk-based", ["agent-managed"], "An attached live edit executor with a checked-copy boundary is required."),
            ["isolatedPartCreation"] = Boundary(agent && documents, legacyCreate,
                "New isolated untitled part with a supported template and preserved bystanders.",
                "risk-based", ["agent-managed"], "An attached part creation executor with scoped document identities is required."),
            ["nativeSave"] = new JsonObject
            {
                ["state"] = liveSave || legacyFirstSave || legacySave || native || restore ? "conditional" : "unavailable",
                ["saveClosedToCurrentPath"] = Boundary(restore, native,
                    "Checked publication of a closed standalone part to its current native path.", "tray-confirmation",
                    ["agent-managed", "verified-only"], "A guarded native publication boundary and backup restore are required."),
                ["firstSave"] = Boundary(agent && documents, legacyFirstSave,
                    "Save a supported active untitled part to an explicitly declared native destination. An occupied path requires explicit overwrite and an observed backup.",
                    "tray-confirmation", ["agent-managed"], "The attached worker lacks the guarded first-save and identity remap boundary."),
                ["saveOpenToCurrentPath"] = Boundary(liveSave, legacySave,
                    "Checked save of an eligible active standalone part to its current native path with separate live and disk backups.",
                    "tray-confirmation", ["agent-managed"], "The attached worker lacks the checked open-part save boundary.")
            },
            ["export"] = Boundary(restore, legacyExport,
                "Standalone saved part to an explicitly declared STEP destination. Live source and preservation rules depend on preflight.",
                "tray-confirmation", ["agent-managed", "verified-only"], "An attached executor with guarded STEP export and backup restore is required."),
            ["documentTools"] = new JsonObject
            {
                ["state"] = documents ? "conditional" : "unavailable",
                ["scope"] = "Inspect a live identity, checkpoint a supported standalone part, or request confirmed cleanup of a proven owned artifact.",
                ["approvalPolicy"] = "tray-confirmation-for-cleanup",
                ["unmetPrerequisite"] = documents ? null : "The attached worker lacks scoped document tools.",
                ["nextStep"] = documents ? "Call sw_describe_document for a current identity." : "Check the attachment and worker version in sw_status."
            }
        };
    }

    private static JsonObject Boundary(bool agent, bool legacy, string scope, string approval, string[] policies, string blocker) =>
        new()
        {
            ["state"] = agent || legacy ? "conditional" : "unavailable",
            ["scope"] = scope,
            ["approvalPolicy"] = approval,
            ["acceptedContracts"] = Texts(agent ? legacy ? ["legacy", "agent-v1"] : ["agent-v1"] : legacy ? ["legacy"] : []),
            ["agentV1RecoveryPolicies"] = Texts(agent ? policies : []),
            ["legacyRecoveryPolicies"] = Texts(legacy ? ["verified-only"] : []),
            ["unmetPrerequisite"] = agent || legacy ? null : blocker,
            ["nextStep"] = agent || legacy ? "Submit the exact scope for preflight." : "Check the attached worker and revision in sw_status."
        };

    private static JsonArray Texts(string[] values) => new([.. values.Select(value => (JsonNode?)JsonValue.Create(value))]);
}
