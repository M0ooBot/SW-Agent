using System.Globalization;
using System.Text.Json;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;
using static SwAgent.Host.Jobs.PlanarStudyStep;

namespace SwAgent.Host.Jobs;

/// <summary>Retains all capture identity and read leases until the variant is published or refused.</summary>
internal sealed class StudyVariantCapture : IDisposable
{
    private static readonly StringComparer Paths = PathIdentity.Comparer;
    private readonly OutputDirectory.OutputFile _receipt;
    private readonly OutputDirectory.OutputFile[] _leases;

    private StudyVariantCapture(OutputDirectory run, OutputDirectory.OutputFile receipt, OutputDirectory.OutputFile[] leases,
        CapturedFile[] inputs, int targetIndex, double depth, string nativeSha256)
    {
        Run = run;
        _receipt = receipt;
        _leases = leases;
        Inputs = inputs;
        Assembly = inputs[0].Path;
        Part = inputs[targetIndex].Path;
        Sibling = inputs.Skip(1).Single(file => !Paths.Equals(file.Path, Part)).Path;
        DepthMetres = depth;
        NativeSha256 = nativeSha256;
    }

    internal OutputDirectory Run { get; }
    internal CapturedFile[] Inputs { get; }
    internal string Assembly { get; }
    internal string Part { get; }
    internal string Sibling { get; }
    internal double DepthMetres { get; }
    internal string NativeSha256 { get; }

    internal static StudyVariantCapture Open(StudyVariantRequest request, DataRoot data)
    {
        var runPath = Path.GetDirectoryName(request.CaptureManifest)!;
        StudyCaptureAct.RequireOutsideDataRoot(data, runPath);
        var run = OutputDirectory.Pin(runPath, FileId(request.RunFolderIdentity));
        OutputDirectory.OutputFile? receipt = null;
        var leases = new List<OutputDirectory.OutputFile>(3);
        try
        {
            receipt = run.OpenForBackup(StudyCapturePublication.ManifestName, StudyCapturePublication.MaxManifestBytes);
            Require(receipt.State.Identity == FileId(request.CaptureManifestIdentity), "The exact capture receipt identity is stale.");
            var capture = StudyCapturePublication.ReadCommitted(run, receipt, request.Input.CaptureSha256);
            Require(capture.GetProperty("schemaVersion").GetInt32() == 1 &&
                capture.GetProperty("serviceJobId").GetString() == request.Input.CaptureJobId.Value &&
                capture.GetProperty("changeId").GetString() == request.CaptureChangeId &&
                capture.GetProperty("clientId").GetString() == request.ClientId &&
                capture.GetProperty("studyId").GetString() == request.StudyId &&
                capture.TryGetProperty("authorizeVariants", out var authorized) && authorized.ValueKind == JsonValueKind.True &&
                capture.GetProperty("originalsPreserved").GetBoolean(),
                "The capture receipt lacks the approved change, client, study or authorization for variants.");

            var sourcePid = capture.GetProperty("sourcePid").GetInt32();
            Require(sourcePid > 0 &&
                long.TryParse(capture.GetProperty("sourceStartUtcTicks").GetString(), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var sourceStart) && sourceStart > 0 &&
                    (sourcePid != request.Instance.Pid || sourceStart != request.Instance.Start.UtcTicks),
                "The study generation must differ from the capture's SolidWorks generation.");

            var inputs = ReadFiles(capture, "capturedFiles");
            var originals = ReadFiles(capture, "originalInputs");
            var originalIds = originals.Select(file => file.State.Identity).ToHashSet();
            Require(inputs.Length == 3 && originals.Length == 3 && originalIds.Count == 3 &&
                inputs.Select(file => file.State.Identity).Distinct().Count() == 3 &&
                inputs.All(file => !originalIds.Contains(file.State.Identity) &&
                    Paths.Equals(Path.GetDirectoryName(file.Path), run.Path)) &&
                Paths.Equals(capture.GetProperty("assembly").GetString(), inputs[0].Path),
                "The capture is incomplete, misplaced or aliases an original input.");

            var target = inputs.Skip(1).Where(file => Paths.Equals(Path.GetFileName(file.Path), request.Input.PartLeaf)).ToArray();
            Require(target.Length == 1, "The requested native part is missing or ambiguous in this capture.");
            var targetIndex = Array.IndexOf(inputs, target[0]);
            var declared = capture.GetProperty("nativeParts").EnumerateArray()
                .Where(part => Paths.Equals(part.GetProperty("capturedPath").GetString(), target[0].Path)).ToArray();
            Require(declared.Length == 1 &&
                Paths.Equals(declared[0].GetProperty("source").GetString(), originals[targetIndex].Path) &&
                declared[0].GetProperty("drivingDimension").GetString() == StudyVariantAct.Dimension,
                "The captured part has no uniquely measured supported driving dimension.");
            var depth = declared[0].GetProperty("liveDimensionMetres").GetDouble();
            Require(depth is >= .010 and <= .060 && !LivePartDimension.SameValue(depth, request.Input.DimensionMetres),
                "The capture must contain a measured 10–60 mm depth distinct from the requested variant.");
            var nativeHash = capture.GetProperty("originalInputs")[targetIndex].GetProperty("liveSha256").GetString();
            Require(nativeHash is { Length: 64 } && nativeHash.All(char.IsAsciiHexDigit), "The capture lacks its native design fingerprint.");

            foreach (var input in inputs)
                leases.Add(run.OpenForBackup(Path.GetFileName(input.Path)));
            var scope = new StudyVariantCapture(run, receipt, leases.ToArray(), inputs, targetIndex, depth, nativeHash!);
            scope.RequireCurrent();
            return scope;
        }
        catch
        {
            foreach (var lease in leases)
                lease.Dispose();
            receipt?.Dispose();
            run.Dispose();
            throw;
        }
    }

    internal void RequireCurrent()
    {
        Run.RequireCurrent();
        Require(Run.Find(StudyCapturePublication.ManifestName) == _receipt.State.Identity,
            "The capture receipt has been replaced.");
        foreach (var (file, lease) in Inputs.Zip(_leases))
        {
            var state = lease.ReadCurrentState();
            Require(state.Identity == file.State.Identity && state.Length == file.State.Length &&
                state.Sha256 == file.State.Sha256 && Run.Find(Path.GetFileName(file.Path)) == state.Identity,
                "A pinned native capture input changed identity or fingerprint.");
        }
    }

    public void Dispose()
    {
        foreach (var lease in _leases)
            lease.Dispose();
        _receipt.Dispose();
        Run.Dispose();
    }

    internal static FileObjectIdentity FileId(WriteFileIdentity identity) => new(identity.Volume, identity.Low, identity.High);

    private static CapturedFile[] ReadFiles(JsonElement manifest, string name) =>
        manifest.GetProperty(name).EnumerateArray().Select(row => new CapturedFile(
            row.GetProperty("path").GetString() ?? throw new IOException("A capture path is missing."),
            row.GetProperty("state").Deserialize<FileFingerprint>() ?? throw new IOException("A capture fingerprint is missing."))).ToArray();

    internal sealed record CapturedFile(string Path, FileFingerprint State);
}
