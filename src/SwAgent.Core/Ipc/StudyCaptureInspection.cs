using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using SwAgent.Core.Paths;

namespace SwAgent.Core.Ipc;

/// <summary>One original document measured in the user's open assembly.</summary>
public sealed record StudyCaptureInput(string Path, WriteFileState Saved, bool Dirty, int UpdateStamp, string LiveSha256);

/// <summary>
/// The exact assembly preflight evidence to bind to a future guarded capture.
/// Inputs are the root assembly followed by its two resolved native parts.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StudyCaptureInspection(InstanceRef Instance, string RunFolder, WriteFileIdentity RunParentIdentity,
    IReadOnlyList<StudyCaptureInput> Inputs, string MateSha256)
{
    /// <summary>Rejects requests outside the measured assembly profile.</summary>
    public void Validate()
    {
        var runLeaf = ParseDrivePath(RunFolder);
        if (!ClosedStepPlan.IsPartLeaf(runLeaf + ".sldprt"))
            throw new ArgumentException("Capture requires an ordinary run folder name.");
        if (Instance is not { Pid: > 0, Start: var start } || start == default ||
            !ClosedStepPlan.IsIdentity(RunParentIdentity) || !IsDigest(MateSha256) ||
            Inputs is not [var assembly, var first, var second] || Inputs.Any(input => input is null) ||
            !ParseDrivePath(assembly.Path).EndsWith(".sldasm", StringComparison.OrdinalIgnoreCase) ||
            !ClosedStepPlan.IsPartLeaf(ParseDrivePath(first.Path)) || !ClosedStepPlan.IsPartLeaf(ParseDrivePath(second.Path)) ||
            (!first.Dirty && !second.Dirty) ||
            Inputs.Any(input => !ClosedStepPlan.IsFingerprint(input.Saved) || !IsDigest(input.LiveSha256)) ||
            Inputs.Select(input => input.Saved.Identity).Distinct().Count() != 3 ||
            Inputs.Select(input => input.Path).Distinct(PathIdentity.Comparer).Count() != 3 ||
            Inputs.Any(input => PathIdentity.Comparer.Equals(input.Path, RunFolder)))
            throw new ArgumentException("Expected one saved assembly and two distinct native parts, with dirty live child evidence and a fresh run scope.");
    }

    /// <summary>Encodes the observation in the canonical bridge-worker JSON form.</summary>
    public JsonElement ToPayload()
    {
        Validate();
        return JsonSerializer.SerializeToElement(this, IpcJsonContext.Default.StudyCaptureInspection);
    }

    /// <summary>Reads an observation and validates its fixed shape.</summary>
    public static StudyCaptureInspection Parse(JsonElement payload)
    {
        var inspection = payload.Deserialize(IpcJsonContext.Default.StudyCaptureInspection) ??
            throw new ArgumentException("The capture inspection is missing.");
        inspection.Validate();
        return inspection;
    }

    /// <summary>Hashes the full observation to bind the source and run scope across confirmation.</summary>
    public string ComputeHash()
    {
        Validate();
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this, IpcJsonContext.Default.StudyCaptureInspection)));
    }

    private static bool IsDigest(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigit);

    internal static string ParseDrivePath(string? value)
    {
        WindowsPath path;
        try { path = WindowsPath.Parse(value ?? ""); }
        catch (PathFormatException error) { throw new ArgumentException("Capture requires a canonical local drive path.", error); }
        if (!path.IsDrive || path.Segments.Length == 0 ||
            !string.Equals(value, path.ToString(), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Capture requires a canonical local drive path.");
        return path.Segments[^1];
    }
}
