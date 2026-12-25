using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>
/// Source-generated JSON metadata for the pipe messages (AOT-safe; no reflection). camelCase
/// properties, enums as names only (<see cref="StrictStringEnumConverter{TEnum}"/>), nulls omitted,
/// constructor parameters without defaults required, so a nullable one must be marked
/// <c>[JsonIgnore(Condition = JsonIgnoreCondition.Never)]</c> to be read back when null. <see cref="IpcSerializer"/> validates every
/// message after reading it.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    AllowOutOfOrderMetadataProperties = true,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(IpcMessage))]
[JsonSerializable(typeof(SelectionMessage))]
[JsonSerializable(typeof(AgentHello))]
[JsonSerializable(typeof(HelloReply))]
[JsonSerializable(typeof(WritePreflightRequest))]
[JsonSerializable(typeof(SwAgent.Core.Extensions.ExtensionInvocation))]
[JsonSerializable(typeof(AgentDocumentArtifact))]
[JsonSerializable(typeof(Jobs.OwnedDocumentInventory))]
[JsonSerializable(typeof(AgentWriteRequest))]
[JsonSerializable(typeof(AgentWriteActRequest))]
[JsonSerializable(typeof(AgentWritePlan))]
[JsonSerializable(typeof(UnrestrictedSnippetRequest))]
[JsonSerializable(typeof(UnrestrictedSnippetPlan))]
[JsonSerializable(typeof(UnrestrictedSnippetActRequest))]
[JsonSerializable(typeof(UnrestrictedCopies))]
[JsonSerializable(typeof(AgentFirstSaveSetScope))]
[JsonSerializable(typeof(AgentCleanupRequest))]
[JsonSerializable(typeof(AgentCleanupPlan))]
[JsonSerializable(typeof(AgentCleanupActRequest))]
[JsonSerializable(typeof(StudyCaptureInspection))]
[JsonSerializable(typeof(StudyCapturePreflightRequest))]
[JsonSerializable(typeof(StudyCaptureActRequest))]
[JsonSerializable(typeof(StudyCaptureRecoveryRequest))]
[JsonSerializable(typeof(StudyVariantInput))]
[JsonSerializable(typeof(StudyVariantRequest))]
[JsonSerializable(typeof(StudyVariantRecoveryRequest))]
[JsonSerializable(typeof(StudyGeometryManifest))]
[JsonSerializable(typeof(DocumentWriteInspection))]
[JsonSerializable(typeof(LivePartWriteScope))]
[JsonSerializable(typeof(LivePartWritePlan))]
[JsonSerializable(typeof(LivePartWriteRequest))]
[JsonSerializable(typeof(PairedStandaloneScope))]
[JsonSerializable(typeof(PairedStandaloneWritePlan))]
[JsonSerializable(typeof(PairedStandaloneWriteRequest))]
[JsonSerializable(typeof(CreatedPartWriteScope))]
[JsonSerializable(typeof(CreatedPartWritePlan))]
[JsonSerializable(typeof(CreatedPartWriteRequest))]
[JsonSerializable(typeof(FirstSaveWriteScope))]
[JsonSerializable(typeof(FirstSaveWritePlan))]
[JsonSerializable(typeof(FirstSaveWriteRequest))]
[JsonSerializable(typeof(UpgradeTargetInspection.Scope), TypeInfoPropertyName = "UpgradeTargetScope")]
[JsonSerializable(typeof(WriteActRequest))]
[JsonSerializable(typeof(PackageDryRunPreflightRequest))]
[JsonSerializable(typeof(PackageDryRunActRequest))]
[JsonSerializable(typeof(PackageDryRunPlan))]
[JsonSerializable(typeof(PackageFolders))]
[JsonSerializable(typeof(ClosedStepPlan))]
[JsonSerializable(typeof(ClosedStepInputs))]
[JsonSerializable(typeof(ConfigurationSplitInspection))]
[JsonSerializable(typeof(ConfigurationSplitPlan))]
[JsonSerializable(typeof(ConfigurationSplitWriteRequest))]
[JsonSerializable(typeof(ConfigurationSplitRestoreScope))]
[JsonSerializable(typeof(ConfigurationSplitRestoreRequest))]
[JsonSerializable(typeof(ConfigurationSplitRecovery))]
[JsonSerializable(typeof(WriteRestoreRequest))]
[JsonSerializable(typeof(StepRestorePlan))]
[JsonSerializable(typeof(StepRestoreInputs))]
[JsonSerializable(typeof(WriteRecoveryRequest))]
[JsonSerializable(typeof(AgentDiskRestoreRequest))]
[JsonSerializable(typeof(AgentDiskRestorePlan))]
[JsonSerializable(typeof(AgentDiskRestoreActRequest))]
internal sealed partial class IpcJsonContext : JsonSerializerContext;
