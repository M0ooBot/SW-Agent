using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using SwAgent.Core.Jobs;

namespace SwAgent.Core.Ipc;

/// <summary>A per-plane datum registered to a fixed native feature and canonical CAD axes.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StudyAircraftDatum(string PlaneId, string DatumId, string Profile, IReadOnlyList<double> OriginMm)
{
    /// <summary>Uses the centre of the fixed base cap of an axis-aligned rectangular extrusion.</summary>
    public const string FirewallBox = "offset-firewall-box-v1";
}

/// <summary>Rebuilds one verified captured native part without writing native inputs.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StudyVariantInput(JobId CaptureJobId, string CaptureSha256, string PartLeaf,
    double DimensionMetres, StudyAircraftDatum Datum, IReadOnlyList<string> RequiredRegions)
{
    /// <summary>Stable regions of the qualified extrusion.</summary>
    public static IReadOnlyList<string> SupportedRegions { get; } =
        Array.AsReadOnly(new[] { "base-cap-near", "base-cap-far", "base-side-left", "base-side-right" });

    /// <summary>Checks the supported geometry contract before submitting work.</summary>
    public void Validate()
    {
        if (!JobId.TryParse(CaptureJobId.ToString(), out _) ||
            CaptureSha256 is not { Length: 64 } || !CaptureSha256.All(char.IsAsciiHexDigit) ||
            PartLeaf is null || !ClosedStepPlan.IsPartLeaf(PartLeaf) ||
            !double.IsFinite(DimensionMetres) || DimensionMetres is < .010 or > .060)
            throw new ArgumentException("A variant requires the exact captured job, receipt hash, native part leaf and a 10–60 mm depth.");
        if (Datum is null || !ServiceProtocol.IsIdentifier(Datum.PlaneId) || !ServiceProtocol.IsIdentifier(Datum.DatumId) ||
            Datum.Profile != StudyAircraftDatum.FirewallBox || Datum.OriginMm is not { Count: 3 } ||
            Datum.OriginMm.Any(coordinate => !double.IsFinite(coordinate)))
            throw new ArgumentException("A variant requires a declared plane and fixed firewall datum supported by this geometry profile.");
        if (RequiredRegions is null || RequiredRegions.Count == 0 || RequiredRegions.Count > SupportedRegions.Count ||
            RequiredRegions.Distinct(StringComparer.Ordinal).Count() != RequiredRegions.Count ||
            RequiredRegions.Any(region => !SupportedRegions.Contains(region, StringComparer.Ordinal)))
            throw new ArgumentException("Required region IDs must be a nonempty, unique selection of supported planar regions.");
    }

    /// <summary>Encodes a typed service input.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.StudyVariantInput);

    /// <summary>Validates a typed service input.</summary>
    public static StudyVariantInput Parse(JsonElement payload)
    {
        var input = payload.Deserialize(IpcJsonContext.Default.StudyVariantInput) ??
            throw new ArgumentException("Missing study variant input.");
        input.Validate();
        return input;
    }
}

/// <summary>The bridge-authorized capture, request and exact hidden worker generation.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StudyVariantRequest(InstanceRef Instance, StudyVariantInput Input, string CaptureManifest,
    WriteFileIdentity CaptureManifestIdentity, WriteFileIdentity RunFolderIdentity,
    JobId ServiceJobId, string ClientId, string StudyId, string? InitiatingSessionId = null)
{
    /// <summary>The dedicated STA variant route.</summary>
    public const string Tool = "__studyVariant";

    /// <summary>The supported dedicated worker capability.</summary>
    public const string Capability = "study-variant-planar-v1";

    /// <summary>The file-only publication reconciliation capability.</summary>
    public const string RecoveryCapability = "study-variant-recovery-v1";

    /// <summary>The distinct immutable study change identity.</summary>
    [JsonIgnore]
    public string ChangeId => "c_" + ServiceJobId.Value[2..];

    /// <summary>The approved capture change from which the variant was derived.</summary>
    [JsonIgnore]
    public string CaptureChangeId => "c_" + Input.CaptureJobId.Value[2..];

    /// <summary>Hashes all admitted evidence for restart reconciliation.</summary>
    public string ComputeHash() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        this, IpcJsonContext.Default.StudyVariantRequest)));

    /// <summary>Encodes the exact worker admission.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.StudyVariantRequest);

    /// <summary>Decodes and validates the worker admission.</summary>
    public static StudyVariantRequest Parse(JsonElement payload)
    {
        var request = payload.Deserialize(IpcJsonContext.Default.StudyVariantRequest) ??
            throw new ArgumentException("Missing study variant approval.");
        request.Validate();
        return request;
    }

    internal void Validate()
    {
        if (Instance is not { Pid: > 0, Start: var start } || start == default ||
            Input is null || !JobId.TryParse(ServiceJobId.ToString(), out _) || ServiceJobId == Input.CaptureJobId ||
            !ClosedStepPlan.IsIdentity(CaptureManifestIdentity) || !ClosedStepPlan.IsIdentity(RunFolderIdentity) ||
            !string.Equals(StudyCaptureInspection.ParseDrivePath(CaptureManifest), "capture.json", StringComparison.OrdinalIgnoreCase) ||
            !ServiceProtocol.IsIdentifier(ClientId) || !ServiceProtocol.IsIdentifier(StudyId) ||
            (InitiatingSessionId is not null && !ServiceProtocol.IsIdentifier(InitiatingSessionId)))
            throw new ArgumentException("The study variant approval lacks its exact generation, capture identity or attribution.");
        Input.Validate();
    }
}

/// <summary>Reconciles an exact previously admitted variant without performing CAD.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StudyVariantRecoveryRequest(StudyVariantRequest Approval)
{
    /// <summary>The file-only worker route.</summary>
    public const string Tool = "__studyVariantRecover";

    /// <summary>Re-encodes the admitted variant.</summary>
    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.StudyVariantRecoveryRequest);

    /// <summary>Decodes and validates the exact original admission.</summary>
    public static StudyVariantRecoveryRequest Parse(JsonElement payload)
    {
        var request = payload.Deserialize(IpcJsonContext.Default.StudyVariantRecoveryRequest);
        if (request?.Approval is null)
            throw new ArgumentException("Missing original study variant approval.");
        request.Approval.Validate();
        return request;
    }
}
