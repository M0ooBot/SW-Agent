using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Win32.Files;

namespace SwAgent.Bridge.Slots;

/// <summary>Pins the authority for the exact native files the private study worker may open.</summary>
internal sealed class StudyScopePins : IDisposable
{
    private readonly OutputDirectory _directory;
    private readonly List<OutputDirectory.OutputFile> _pins = [];

    private StudyScopePins(OutputDirectory directory) => _directory = directory;

    public StudyPeerScope Scope { get; private set; } = null!;

    public static StudyScopePins Open(InstanceRef instance, string manifestPath, string sha256)
    {
        const int MaximumManifestBytes = 2 * 1024 * 1024;
        if (!string.Equals(Path.GetFileName(manifestPath), "capture.json", StringComparison.OrdinalIgnoreCase))
            throw new IOException("The private study scope requires an approved capture manifest.");
        byte[] snapshot;
        using (var file = File.OpenRead(manifestPath))
        {
            if (file.Length > MaximumManifestBytes)
                throw new IOException("The capture manifest exceeds its size limit.");
            snapshot = new byte[file.Length];
            file.ReadExactly(snapshot);
        }
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(snapshot)), sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The capture manifest differs from the approved fingerprint.");
        using var json = JsonDocument.Parse(snapshot);
        var manifest = json.RootElement;
        var path = Path.GetDirectoryName(manifestPath)!;
        if (!manifest.GetProperty("verified").GetBoolean() || !manifest.GetProperty("capturePublished").GetBoolean() ||
            !PathIdentity.Comparer.Equals(path, manifest.GetProperty("runFolder").GetString()))
            throw new IOException("The capture manifest does not authorize its private run folder.");
        var run = new StudyScopePins(OutputDirectory.Pin(path, manifest.GetProperty("runFolderIdentity").Deserialize<FileObjectIdentity>()));
        try
        {
            var pinnedManifest = run._directory.OpenForBackup("capture.json", MaximumManifestBytes);
            run._pins.Add(pinnedManifest);
            if (!string.Equals(pinnedManifest.State.Sha256, sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The capture manifest changed while admitting the private study.");
            var files = new List<StudyPeerFile>();
            foreach (var input in manifest.GetProperty("capturedFiles").EnumerateArray())
            {
                var inputPath = input.GetProperty("path").GetString();
                var leaf = Path.GetFileName(inputPath) ?? "";
                if (inputPath is null || !PathIdentity.Comparer.Equals(inputPath, Path.Combine(path, leaf)) ||
                    !ClosedStepPlan.IsPartLeaf(Path.GetFileNameWithoutExtension(leaf) + ".sldprt") ||
                    Path.GetExtension(leaf).ToLowerInvariant() is not (".sldprt" or ".sldasm"))
                    throw new IOException("A captured native input is outside its private run folder.");
                var expected = input.GetProperty("state").Deserialize<OutputFileState>();
                var pinned = run._directory.OpenForBackup(leaf);
                run._pins.Add(pinned);
                var state = pinned.State;
                if (state != expected)
                    throw new IOException("A captured native input differs from its published fingerprint.");
                files.Add(new(inputPath, new(state.Identity.Volume, state.Identity.Low, state.Identity.High)));
                if (files.Count > 3)
                    throw new IOException("The study file reservation requires the qualified three-file capture.");
            }
            if (files.Count != 3 || files.Select(file => file.Identity).Distinct().Count() != 3 ||
                files.Count(file => string.Equals(Path.GetExtension(file.Path), ".sldasm", StringComparison.OrdinalIgnoreCase)) != 1)
                throw new IOException("The study file reservation requires one captured assembly and two distinct captured parts.");
            run.Scope = new(instance, files);
            return run;
        }
        catch
        {
            run.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var pin in _pins)
            pin.Dispose();
        _directory.Dispose();
    }
}
