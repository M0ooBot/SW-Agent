#if HOLD_OFF_PROBE
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Reads the durable public capture of an already validated disposable fixture.</summary>
internal static class PublicStudyCaptureProbe
{
    private static readonly StringComparer Paths = PathIdentity.Comparer;

    internal sealed record Request(string Manifest, string CaptureSha256, FileObjectIdentity ManifestIdentity,
        FileObjectIdentity RunFolderIdentity, string ServiceJobId, string ChangeId, string StudyId, string PlanHash);

    internal static Request Parse(string proof) =>
        JsonSerializer.Deserialize<Request>(proof, JsonSerializerOptions.Web)
        ?? throw new IOException("The public capture proof is missing.");

    internal static JsonObject Observe(Request request, string fixtureRoot, int sourcePid, long sourceStartUtcTicks,
        (string Path, FileFingerprint State)[] originals, CancellationToken cancel)
    {
        var manifest = request.Manifest;
        var run = Path.GetDirectoryName(manifest);
        var leaf = Path.GetFileName(run);
        Require(manifest is not null && Path.IsPathFullyQualified(manifest) && Paths.Equals(Path.GetFullPath(manifest), manifest) &&
            Path.GetFileName(manifest) == StudyCapturePublication.ManifestName &&
            run is not null && Paths.Equals(Path.GetDirectoryName(run), fixtureRoot) &&
            leaf is not null && (IsRun(leaf, "capture-") || IsRun(leaf, "release-capture-")) &&
            request.CaptureSha256 is { Length: 64 } && request.CaptureSha256.All(char.IsAsciiHexDigit) &&
            JobId.TryParse(request.ServiceJobId, out var job) && request.ChangeId == "c_" + job.Value[JobId.Prefix.Length..],
            "The proof must identify an exact public capture for the disposable run.");
        cancel.ThrowIfCancellationRequested();
        using var folder = OutputDirectory.Pin(run!, request.RunFolderIdentity);
        using var receipt = folder.OpenForBackup(StudyCapturePublication.ManifestName, StudyCapturePublication.MaxManifestBytes);
        Require(receipt.State.Identity == request.ManifestIdentity, "The exact public capture receipt identity changed.");
        var capture = StudyCapturePublication.ReadCommitted(folder, receipt, request.CaptureSha256);
        Require(capture.GetProperty("schemaVersion").GetInt32() == 1 &&
            capture.GetProperty("originalsPreserved").GetBoolean() && capture.GetProperty("authorizeVariants").GetBoolean() &&
            capture.GetProperty("clientId").GetString() == "sim" &&
            capture.GetProperty("serviceJobId").GetString() == request.ServiceJobId &&
            capture.GetProperty("changeId").GetString() == request.ChangeId &&
            capture.GetProperty("studyId").GetString() == request.StudyId &&
            capture.GetProperty("planHash").GetString() == request.PlanHash &&
            capture.GetProperty("sourcePid").GetInt32() == sourcePid &&
            capture.GetProperty("sourceStartUtcTicks").GetString() == sourceStartUtcTicks.ToString(CultureInfo.InvariantCulture),
            "The public capture is not bound to the exact approved job, study, and SolidWorks generation.");

        var sourceFiles = ReadFiles(capture, "originalInputs");
        var trusted = originals.ToDictionary(file => file.Path, file => file.State, Paths);
        var inputs = ReadFiles(capture, "capturedFiles");
        Require(sourceFiles.Length == trusted.Count && sourceFiles.Select(row => row.Path).Distinct(Paths).Count() == trusted.Count &&
            sourceFiles.All(row => trusted.TryGetValue(row.Path, out var state) && row.State == state) &&
            inputs.All(row => originals.All(original => row.State.Identity != original.State.Identity)),
            "The public capture does not contain only independent copies of the exact disposable source.");

        var leases = new List<OutputDirectory.OutputFile>(inputs.Length);
        try
        {
            foreach (var file in inputs)
            {
                cancel.ThrowIfCancellationRequested();
                leases.Add(folder.OpenForBackup(Path.GetFileName(file.Path)));
            }
            var observed = inputs.Zip(leases, (file, lease) =>
            {
                cancel.ThrowIfCancellationRequested();
                var state = lease.ReadCurrentState();
                Require(folder.Find(Path.GetFileName(file.Path)) == state.Identity &&
                    state.Identity == file.State.Identity && state.Length == file.State.Length && state.Sha256 == file.State.Sha256,
                    "A pinned public native capture file changed identity or fingerprint.");
                return new { path = file.Path, state };
            }).ToArray();
            Require(folder.Find(StudyCapturePublication.ManifestName) == receipt.State.Identity,
                "The public capture receipt was replaced.");
            return new JsonObject
            {
                ["manifest"] = manifest,
                ["captureSha256"] = receipt.State.Sha256,
                ["capturedFiles"] = JsonSerializer.SerializeToNode(observed),
            };
        }
        finally
        {
            foreach (var lease in leases)
                lease.Dispose();
        }
    }

    private static bool IsRun(string leaf, string prefix) =>
        leaf.StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(leaf[prefix.Length..], "N", out _);

    private static (string Path, FileFingerprint State)[] ReadFiles(JsonElement capture, string property) =>
        [.. capture.GetProperty(property).EnumerateArray().Select(file =>
            (file.GetProperty("path").GetString() ?? throw new IOException("A public capture path is missing."),
                file.GetProperty("state").Deserialize<FileFingerprint>() ?? throw new IOException("A public capture fingerprint is missing.")))];

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new IOException(message);
    }
}
#endif
