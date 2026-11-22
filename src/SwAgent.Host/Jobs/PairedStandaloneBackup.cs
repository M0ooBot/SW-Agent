using System.Security.Cryptography;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>The native saved and live pair retained for each exact standalone part.</summary>
internal sealed record PairedStandaloneBackup(string ChangeId, string PlanHash, InstanceRef Instance,
    WriteFileIdentity Storage, IReadOnlyList<PairedStandaloneArchive> Parts)
{
    private const string ManifestLeaf = "paired-standalone-manifest.json";
    private const int MaximumManifestLength = 32_768;
    private static JsonSerializerOptions Json => JsonSerializerOptions.Web;

    internal sealed record Source(LivePartDimensionEdit Edit, ModelDoc2 Model, LivePartState Baseline, WriteFileState Disk);

    internal static PairedStandaloneBackup Capture(string changeId, string planHash, InstanceRef instance,
        OutputDirectory directory, HiddenDoc<ModelDoc2> hidden, IReadOnlyList<Source> sources,
        Action requirePair, Action<ModelDoc2, string> copyLive, CancellationToken cancel)
    {
        if (sources is not [var a, var b] || PathIdentity.Comparer.Equals(a.Edit.Target, b.Edit.Target) ||
            a.Disk.Identity == b.Disk.Identity || sources.Any(source => source.Edit.SaveToCurrentPath))
            throw new IOException("The paired backup requires two distinct standalone parts and saved files.");
        var paths = sources.Select(source => source.Edit.Target).ToArray();
        using var observation = FileWriteObservation.Arm(paths, cancel);
        observation.CaptureBaseline(cancel);
        var archives = new List<PairedStandaloneArchive>(sources.Count);
        for (var index = 0; index < sources.Count; index++)
        {
            var source = sources[index];
            var path = source.Edit.Target;
            var dimension = source.Edit.Dimension;
            RequireOriginals();
            var savedPath = Path.Combine(directory.Path, SavedLeaf(index));
            var livePath = Path.Combine(directory.Path, LiveLeaf(index));
            ClosedPartSnapshot.Copy(path, savedPath);
            RequireOriginals();
            copyLive(source.Model, livePath);
            RequireOriginals();
            using var savedPin = directory.OpenForBackup(SavedLeaf(index));
            using var livePin = directory.OpenForBackup(LiveLeaf(index));
            var saved = State(savedPin);
            var live = State(livePin);
            if (saved.Length != source.Disk.Length || saved.Sha256 != source.Disk.Sha256 ||
                saved.Identity == source.Disk.Identity || live.Identity == source.Disk.Identity || saved.Identity == live.Identity)
                throw new IOException("The paired saved and live archives are not independent exact files.");
            var savedModel = Inspect(savedPath, dimension, source.Baseline.Dirty ? null : source.Baseline);
            RequireOriginals();
            var liveModel = Inspect(livePath, dimension, source.Baseline);
            RequireOriginals();
            if (savedModel != liveModel && !source.Baseline.Dirty)
                throw new IOException("The clear save flag does not account for a divergent saved and live part.");
            if (State(savedPin, fresh: true) != saved || State(livePin, fresh: true) != live)
                throw new IOException("A paired archive changed during its independent native read.");
            archives.Add(new(path, dimension, source.Disk, saved, live, savedModel, liveModel with { Dirty = source.Baseline.Dirty }));
        }
        var result = new PairedStandaloneBackup(changeId, planHash, instance, StepOutputInventory.Wire(directory.Identity), archives);
        result.RequireFiles(directory);
        RequireOriginals();
        return result;

        void RequireOriginals()
        {
            cancel.ThrowIfCancellationRequested();
            directory.RequireCurrent();
            requirePair();
            if (observation.Verify(cancel).Count != 0 || sources.Any(source =>
                    LivePartWritePreflight.ReadFile(source.Edit.Target) != source.Disk))
                throw new IOException("A saved standalone part changed during paired backup.");
        }

        PairedStandaloneModelState Inspect(string path, string dimension, LivePartState? expectedLive) =>
            hidden.With(path, model =>
            {
                if (model is not PartDoc part || model.Visible || !model.IsOpenedReadOnly() ||
                    !PathIdentity.Comparer.Equals(model.GetPathName(), path))
                    throw new IOException("A paired archive did not independently reopen read-only under its exact private path.");
                using var measured = LivePartState.Capture(model, dimension, cancel, compareStrict: true, compareBodyName: true);
                if (measured.Dirty || expectedLive is not null && !expectedLive.SameModel(measured, part))
                    throw new IOException("An independently reopened paired archive did not verify its native live content.");
                return PairedStandaloneModelState.Read(measured);
            }, cancel, allowedOpenWarnings: 0);
    }

    internal PairedStandaloneBackup WithExpectedResults(IReadOnlyList<PairedStandaloneModelState> expected,
        IReadOnlyList<WriteFileState> witnesses)
    {
        if (expected.Count != Parts.Count || witnesses.Count != Parts.Count || expected.Any(result => !result.Valid))
            throw new IOException("The paired backup requires independently verified result states for both parts.");
        return this with { Parts = Parts.Select((archive, index) => archive with
        {
            ExpectedResult = expected[index],
            ExpectedNative = witnesses[index],
        }).ToArray() };
    }

    internal string Commit(OutputDirectory directory)
    {
        RequireFiles(directory);
        RequireExpectedResults();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this, Json);
        if (bytes.Length > MaximumManifestLength || directory.Find(ManifestLeaf) is not null)
            throw new IOException("The paired backup manifest is oversized or already present.");
        AtomicFile.Write(Path.Combine(directory.Path, ManifestLeaf), bytes, flushToDisk: true);
        var seal = Convert.ToHexString(SHA256.HashData(bytes));
        _ = ReadManifest(directory, seal);
        return seal;
    }

    internal static PairedStandaloneBackup Read(OutputDirectory directory, string changeId, string planHash, string seal,
        InstanceRef instance, IReadOnlyList<LivePartDimensionEdit> edits)
    {
        var archive = JsonSerializer.Deserialize<PairedStandaloneBackup>(ReadManifest(directory, seal), Json);
        if (archive is null || archive.ChangeId != changeId || archive.PlanHash != planHash || archive.Instance != instance ||
            archive.Parts is not [var a, var b] || edits is not [var first, var second] ||
            !Matches(a, first) || !Matches(b, second))
            throw new IOException("The retained paired archive does not match the approved change, generation, and targets.");
        archive.RequireFiles(directory);
        archive.RequireExpectedResults();
        return archive;

        static bool Matches(PairedStandaloneArchive archive, LivePartDimensionEdit edit) =>
            PathIdentity.Comparer.Equals(archive.Path, edit.Target) && archive.Dimension == edit.Dimension;
    }

    private void RequireExpectedResults()
    {
        if (Parts.Any(archive => !archive.SavedModel.Valid || archive.SavedModel.Dirty || !archive.LiveModel.Valid ||
            archive.ExpectedResult is not { Valid: true } expected || archive.ExpectedNative is null ||
            !expected.Dirty && expected != archive.SavedModel))
            throw new IOException("The exact paired archive lacks a verified native result.");
    }

    internal void RequireFiles(OutputDirectory directory)
    {
        directory.RequireCurrent();
        if (StepOutputInventory.Wire(directory.Identity) != Storage || Parts is not [var a, var b] ||
            PathIdentity.Comparer.Equals(a.Path, b.Path) ||
            new[] { a.Disk.Identity, a.Saved.Identity, a.Live.Identity, b.Disk.Identity, b.Saved.Identity, b.Live.Identity }
                .Distinct().Count() != 6 || Parts.Any(part => part.Saved.Length != part.Disk.Length || part.Saved.Sha256 != part.Disk.Sha256))
            throw new IOException("The exact paired storage or independent native archive identities changed.");
        var identities = new HashSet<WriteFileIdentity> { a.Disk.Identity, a.Saved.Identity, a.Live.Identity,
            b.Disk.Identity, b.Saved.Identity, b.Live.Identity };
        for (var index = 0; index < Parts.Count; index++)
        {
            using var saved = directory.OpenForBackup(SavedLeaf(index));
            using var live = directory.OpenForBackup(LiveLeaf(index));
            if (State(saved) != Parts[index].Saved || State(live) != Parts[index].Live)
                throw new IOException("An exact paired native archive no longer matches its approved receipt.");
            if (Parts[index].ExpectedNative is { } expected)
            {
                using var witness = directory.OpenForBackup(ExpectedLeaf(index));
                if (!identities.Add(expected.Identity) || State(witness) != expected)
                    throw new IOException("A paired native result witness aliases a baseline or changed.");
            }
        }
    }

    internal void RequireReceipt(OutputDirectory directory, string seal)
    {
        RequireFiles(directory);
        _ = ReadManifest(directory, seal);
    }

    internal static bool UsesExpectedEndpoint(PairedStandaloneScope scope, int index) =>
        scope.InterruptedFirstMember != true || index == 0;

    internal PairedStandaloneRestore.Observed PredecessorEndpoint(PairedStandaloneScope scope, int index)
    {
        var part = Parts[index];
        return new(part.Disk, UsesExpectedEndpoint(scope, index) ? part.ExpectedResult! : part.LiveModel);
    }

    internal static string SavedLeaf(int index) => $"part-{index + 1}-saved.SLDPRT";
    internal static string LiveLeaf(int index) => $"part-{index + 1}-live.SLDPRT";
    internal static string ExpectedLeaf(int index) => $"part-{index + 1}-expected.SLDPRT";

    private static byte[] ReadManifest(OutputDirectory directory, string seal)
    {
        using var pin = directory.OpenForBackup(ManifestLeaf);
        if (pin.State.Length > MaximumManifestLength || pin.State.Sha256 != seal)
            throw new IOException("The paired backup manifest differs from the verified receipt.");
        var bytes = File.ReadAllBytes(Path.Combine(directory.Path, ManifestLeaf));
        if (Convert.ToHexString(SHA256.HashData(bytes)) != seal ||
            !Equals(pin.ReadCurrentState(), pin.State))
            throw new IOException("The paired backup manifest changed during validation.");
        return bytes;
    }

    private static WriteFileState State(OutputDirectory.OutputFile file, bool fresh = false)
    {
        var observed = fresh ? file.ReadCurrentState() : file.State;
        return new(StepOutputInventory.Wire(observed.Identity), observed.Length, observed.Sha256);
    }
}

internal sealed record PairedStandaloneArchive(string Path, string Dimension, WriteFileState Disk,
    WriteFileState Saved, WriteFileState Live, PairedStandaloneModelState SavedModel, PairedStandaloneModelState LiveModel,
    PairedStandaloneModelState? ExpectedResult = null, WriteFileState? ExpectedNative = null);

internal sealed record PairedStandaloneModelState(string ContentSha256, double Metres, bool Dirty)
{
    internal bool Valid => ContentSha256 is { Length: 64 } && ContentSha256.All(char.IsAsciiHexDigit) &&
        double.IsFinite(Metres) && Metres > 0;

    internal static PairedStandaloneModelState Read(LivePartState state) =>
        new(state.NativeContentSha256(includeBodyName: true), state.Metres, state.Dirty);
}
