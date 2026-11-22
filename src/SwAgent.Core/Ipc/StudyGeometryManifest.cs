using System.Text.Json;
using System.Text.Json.Serialization;
using SwAgent.Core.Jobs;

namespace SwAgent.Core.Ipc;

/// <summary>A supporting plane in aircraft millimetres and its trimmed surface area.</summary>
public sealed record StudyPlanarLocator(IReadOnlyList<double> Normal, double OffsetMm, double AreaMm2);

/// <summary>Stable consumer-facing region and native shape provenance.</summary>
public sealed record StudyGeometryRegion(string RegionId, StudyPlanarLocator Locator,
    string FaceReference, string FeatureReference, string FeatureName, string FeatureType);

/// <summary>A proper STEP-to-aircraft rigid transform. Rotation is row-major.</summary>
public sealed record StudyAircraftTransform(IReadOnlyList<double> Rotation, IReadOnlyList<double> TranslationMm);

/// <summary>The exact immutable STEP outcome and independently located CFD regions.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StudyGeometryManifest(int SchemaVersion, JobId ServiceJobId, string ChangeId,
    string ClientId, string StudyId, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? InitiatingSessionId,
    JobId CaptureJobId, string CaptureChangeId,
    string CaptureSha256, WriteFileIdentity CaptureManifestIdentity, WriteFileIdentity RunFolderIdentity,
    InstanceRef Instance, string SolidWorksRevision, string PartLeaf, string DrivingDimension,
    double CapturedDimensionMetres, double VariantDimensionMetres, string CapturedNativeSha256,
    string VariantNativeSha256, string StepSha256, string Units, StudyAircraftDatum Datum, string AxisConvention,
    StudyAircraftTransform StepToAircraft, IReadOnlyList<StudyGeometryRegion> Regions)
{
    /// <summary>Encodes the immutable companion using the service wire naming conventions.</summary>
    public byte[] ToJson() => JsonSerializer.SerializeToUtf8Bytes(this, IpcJsonContext.Default.StudyGeometryManifest);

    /// <summary>Decodes the immutable companion.</summary>
    public static StudyGeometryManifest Parse(ReadOnlySpan<byte> data) =>
        JsonSerializer.Deserialize(data, IpcJsonContext.Default.StudyGeometryManifest) ??
        throw new JsonException("Missing study geometry companion.");
}
