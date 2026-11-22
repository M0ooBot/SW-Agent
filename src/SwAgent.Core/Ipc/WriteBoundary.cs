using SwAgent.Core.Jobs;

namespace SwAgent.Core.Ipc;

/// <summary>Versioned write features announced by the worker at ready.</summary>
public static class WriteCapabilities
{
    /// <summary>The worker can classify live targets and respect closed-only package admission.</summary>
    public const string DocumentWriteInspection = "document-write-inspection-v1";

    /// <summary>The worker can stage, verify and restore a closed native part edit.</summary>
    public const string NativeClosedPart = "native-closed-part-edit-v1";

    /// <summary>The worker understands one approved native write spanning independent files.</summary>
    public const string NativeClosedPartBatch = "native-closed-part-batch-v1";

    /// <summary>The worker can restore two clean loaded native components under a protected in-place parent.</summary>
    public const string LoadedAssemblyRestore = "loaded-assembly-restore-v1";

    /// <summary>The worker can archive, stage and restore an explicitly bound native dependency closure.</summary>
    public const string NativePartClosure = "native-part-closure-v1";

    /// <summary>The worker can run hash-bound C# bodies through declared file-operation grants.</summary>
    public const string ScopedFileScripts = "scoped-file-scripts-v1";

    /// <summary>The native edit and restore actors can validate and report packaged provenance.</summary>
    public const string PackagedNativeClosedPart = "package-native-closed-part-v1";

    /// <summary>Opt-in single closed independent part file-version upgrade.</summary>
    public const string PackagedNativeUpgrade = "package-native-upgrade-v1";

    /// <summary>The native actor supports verified packaged top-level feature rename and grouping.</summary>
    public const string PackagedNativeFeature = "package-native-feature-edit-v1";

    /// <summary>A compiled export from one closed independent part to one STEP file.</summary>
    public const string ClosedStep = "closed-step-v1";

    /// <summary>The guarded built-in STEP export can bind an eligible open source to the approved plan.</summary>
    public const string OpenStepSource = "open-step-source-v1";

    /// <summary>Explicit restore of a closed STEP output through a new approved change.</summary>
    public const string ClosedStepRestore = "closed-step-restore-v1";

    /// <summary>Conservative reconciliation of a durably interrupted closed STEP change.</summary>
    public const string ClosedStepRecovery = "closed-step-recovery-v1";

    /// <summary>A backed-up dry run of the pinned convert-step script.</summary>
    public const string PackageStepDryRun = "package-step-dry-run-v1";

    /// <summary>A reviewed package can use the guarded closed-part STEP actor and backup restore.</summary>
    public const string PackagedStepExport = "package-closed-step-v1";

    /// <summary>Imports an approved neutral STEP source into a new native part and restores that output.</summary>
    public const string PackagedStepImport = "package-import-step-part-v1";

    /// <summary>Closed STEP export with an explicitly approved, journal-backed AP214 preference.</summary>
    public const string ClosedStepPreferences = "closed-step-prefs-v1";
}

/// <summary>A durable write boundary that only the bridge may commit.</summary>
public enum WriteBoundaryStage
{
    /// <summary>The worker is revalidating the approval and taking backups.</summary>
    Backup,
    /// <summary>The gate is about to allow effectful operations.</summary>
    Acting,
    /// <summary>The act has ended and verification may start.</summary>
    Verifying,
}

/// <summary>Identity of one approved work item in one SolidWorks process generation.</summary>
public sealed record WriteBoundaryIdentity(JobId JobId, string ChangeId, string SessionId, InstanceRef Instance,
    Guid ApprovalNonce, string PlanSha256);

/// <summary>Worker to bridge. Request the next durable stage before proceeding on the STA.</summary>
public sealed record WriteBoundaryRequest(WriteBoundaryIdentity Identity, string WorkerGeneration, Guid Nonce,
    WriteBoundaryStage Expected, WriteBoundaryStage Next) : IpcMessage
{
    /// <inheritdoc/>
    public override void Validate()
    {
        if (Identity is null)
            throw new IpcProtocolException("writeBoundary: approved identity is missing.");
        ValidateEnvelope(Identity.JobId, Identity.ChangeId, WorkerGeneration, Nonce);
        Wire.Require(!string.IsNullOrWhiteSpace(Identity.SessionId), "writeBoundary: session is empty.");
        Wire.Require(Identity.ApprovalNonce != Guid.Empty, "writeBoundary: approval nonce is missing.");
        Wire.Require(Identity.Instance is { Pid: > 0, Start: var started } && started != default,
            "writeBoundary: SolidWorks process generation is missing.");
        Wire.Require(Identity.PlanSha256 is { Length: 64 } && Identity.PlanSha256.All(char.IsAsciiHexDigit),
            "writeBoundary: approval SHA-256 is invalid.");
        Wire.Require((Expected, Next) is (WriteBoundaryStage.Backup, WriteBoundaryStage.Acting) or
            (WriteBoundaryStage.Acting, WriteBoundaryStage.Verifying), "writeBoundary: invalid durable transition.");
    }

    internal static void ValidateEnvelope(JobId job, string change, string worker, Guid nonce)
    {
        Wire.Require(JobId.TryParse(job.ToString(), out _), "writeBoundary: job ID is invalid.");
        Wire.Require(change is { Length: 28 } && change.StartsWith("c_", StringComparison.Ordinal) &&
            JobId.TryParse("j_" + change[2..], out _), "writeBoundary: change ID is invalid.");
        Wire.Require(!string.IsNullOrWhiteSpace(worker) && worker.Length <= 128 && nonce != Guid.Empty,
            "writeBoundary: worker generation or nonce is invalid.");
    }
}

/// <summary>Bridge to worker. An affirmative decision means that the requested stage is durable.</summary>
public sealed record WriteBoundaryAck(JobId JobId, string ChangeId, string WorkerGeneration, Guid Nonce,
    WriteBoundaryStage Next, bool Committed, string? Reason = null) : IpcMessage
{
    /// <inheritdoc/>
    public override void Validate()
    {
        WriteBoundaryRequest.ValidateEnvelope(JobId, ChangeId, WorkerGeneration, Nonce);
        Wire.Require(Next is WriteBoundaryStage.Acting or WriteBoundaryStage.Verifying, "writeBoundaryAck: invalid stage.");
        Wire.Require(Committed ? Reason is null : !string.IsNullOrWhiteSpace(Reason),
            "writeBoundaryAck: a refusal must include a reason and a committed ack must omit it.");
    }
}
