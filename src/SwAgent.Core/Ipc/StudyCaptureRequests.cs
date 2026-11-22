using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using SwAgent.Core.Jobs;

namespace SwAgent.Core.Ipc;

/// <summary>Inspects one visible native assembly and a vacant local run folder.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StudyCapturePreflightRequest(InstanceRef Instance, string Source, string RunFolder)
{
    /// <summary>The worker inspection tool.</summary>
    public const string Tool = "__studyCapturePreflight";

    /// <summary>Encodes the explicitly scoped inspection.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.StudyCapturePreflightRequest);

    /// <summary>Validates both local paths before queueing or inspecting the assembly.</summary>
    public static void ValidatePaths(string source, string runFolder)
    {
        if (!StudyCaptureInspection.ParseDrivePath(source).EndsWith(".sldasm", StringComparison.OrdinalIgnoreCase) ||
            !ClosedStepPlan.IsPartLeaf(StudyCaptureInspection.ParseDrivePath(runFolder) + ".sldprt"))
            throw new ArgumentException("Capture requires a native assembly and an ordinary local run folder.");
    }

    /// <summary>Reads a worker inspection request.</summary>
    public static StudyCapturePreflightRequest Parse(JsonElement payload)
    {
        var request = payload.Deserialize(IpcJsonContext.Default.StudyCapturePreflightRequest);
        if (request?.Instance is not { Pid: > 0, Start: var start } || start == default)
            throw new ArgumentException("Capture requires an exact SolidWorks process generation.");
        ValidatePaths(request.Source, request.RunFolder);
        return request;
    }
}

/// <summary>Authorizes one native capture for the observed scope and authenticated service attribution.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StudyCaptureActRequest(string ChangeId, string OwnerSessionId, string Nonce,
    string PlanHash, StudyCaptureInspection Plan, JobId ServiceJobId, string ClientId, string StudyId, string? InitiatingSessionId = null,
    bool? AuthorizeVariants = null)
{
    /// <summary>The worker publication tool.</summary>
    public const string Tool = "__studyCaptureAct";

    /// <summary>The measured native capture actor and recovery capability.</summary>
    public const string Capability = "study-capture-native-v1";

    /// <summary>Hashes the measured scope, durable change and authenticated service attribution.</summary>
    public string ComputePlanHash() => Convert.ToHexStringLower(PlanDigest());

    private byte[] PlanDigest() => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        this with { PlanHash = "" }, IpcJsonContext.Default.StudyCaptureActRequest));

    /// <summary>Encodes the approved capture.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.StudyCaptureActRequest);

    /// <summary>Validates the exact credentials and observation.</summary>
    public static StudyCaptureActRequest Parse(JsonElement payload)
    {
        var request = payload.Deserialize(IpcJsonContext.Default.StudyCaptureActRequest) ??
            throw new ArgumentException("Missing study capture approval.");
        request.Validate();
        return request;
    }

    internal void Validate()
    {
        if (!JobId.TryParse(ServiceJobId.ToString(), out _) || ChangeId != "c_" + ServiceJobId.Value[2..] ||
            OwnerSessionId != "service:" + ServiceJobId.Value || !Guid.TryParseExact(Nonce, "N", out var nonce) || nonce == Guid.Empty ||
            !ServiceProtocol.IsIdentifier(ClientId) || !ServiceProtocol.IsIdentifier(StudyId) ||
            (InitiatingSessionId is not null && !ServiceProtocol.IsIdentifier(InitiatingSessionId)) || Plan is null)
            throw new ArgumentException("Invalid study capture approval or attribution.");
        Plan.Validate();
        var digest = PlanDigest();
        if (PlanHash != Convert.ToHexStringLower(digest) && (AuthorizeVariants is not null || PlanHash != Convert.ToHexString(digest)))
            throw new ArgumentException("The study capture approval digest does not match its plan.");
    }
}

/// <summary>Reconciles only a previously approved run and its retained publication evidence.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StudyCaptureRecoveryRequest(StudyCaptureActRequest Approval)
{
    /// <summary>The worker reconciliation tool.</summary>
    public const string Tool = "__studyCaptureRecover";

    /// <summary>The file-only actor can independently verify a retained capture publication.</summary>
    public const string Capability = "study-capture-recovery-v1";

    /// <summary>Encodes the exact original approval.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.StudyCaptureRecoveryRequest);

    /// <summary>Validates the retained approval.</summary>
    public static StudyCaptureRecoveryRequest Parse(JsonElement payload)
    {
        var request = payload.Deserialize(IpcJsonContext.Default.StudyCaptureRecoveryRequest);
        if (request?.Approval is null)
            throw new ArgumentException("Missing original study capture approval.");
        request.Approval.Validate();
        return request;
    }
}
