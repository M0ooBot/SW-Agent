using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static class AgentAssemblyCheckpoint
{
    internal static AgentDocumentCheckpoint Capture(ISldWorks app, AgentDocument live, AgentAssemblySnapshot baseline,
        string root, HiddenDoc<ModelDoc2> hidden, Action requireHold, double tolerance, CancellationToken cancel,
        bool allowUnprotectedChildRegen = false)
    {
        string id = "checkpoint-" + Guid.NewGuid().ToString("N");
        string directory = Path.Combine(root, id);
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, id + ".sldasm");
        if (Path.Exists(path))
            throw new IOException("The private assembly checkpoint destination is occupied.");
        var source = live.State;
        var original = source.Path.Length == 0 ? null : LivePartWritePreflight.ReadFile(source.Path);
        var assemblyFeatures = Features(live.Model, cancel);
        requireHold();
        var extension = live.Model.Extension;
        try
        {
            const swSaveAsOptions_e options = swSaveAsOptions_e.swSaveAsOptions_Copy | swSaveAsOptions_e.swSaveAsOptions_Silent;
            int errors = 0, warnings = 0;
            if (!extension.SaveAs3(path, 0, (int)options, null, null, ref errors, ref warnings) || errors != 0 || warnings != 0)
                throw new IOException($"SolidWorks did not produce a clean native assembly copy ({errors}/{warnings}).");
        }
        finally { ComObjects.Release(extension); }
        using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            file.Flush(flushToDisk: true);

        using var storage = OutputDirectory.Pin(directory, FileObjectIdentity.ReadDirectory(directory));
        using var pin = storage.OpenForBackup(Path.GetFileName(path));
        var copy = new WriteFileState(StepOutputInventory.Wire(pin.State.Identity), pin.State.Length, pin.State.Sha256);
        if (copy.Length == 0)
            throw new IOException("SolidWorks produced an empty native assembly copy.");
        var references = baseline.Components.Where(item => !item.Virtual).Select(item => item.Path).ToHashSet(PathIdentity.Comparer);
        var retained = AgentDocuments.Inventory(app).Select(item => item.Path).Where(references.Contains).ToHashSet(PathIdentity.Comparer);
        int permittedOpenWarnings = PermittedOpenWarnings(baseline, allowUnprotectedChildRegen);
        int nativeOpenWarnings = 0;
        requireHold();
        _ = hidden.With(path, model =>
        {
            var state = AgentAssemblySnapshot.Read(model, cancel);
            if (!baseline.EquivalentCopy(state, tolerance) || !assemblyFeatures.SequenceEqual(Features(model, cancel)))
                throw new IOException("The reopened assembly copy's native features, occurrences, mates, transforms or equations differ.");
            return true;
        }, cancel, allowedOpenWarnings: permittedOpenWarnings, retainedDependencies: retained, allowVisibleRetainedDependencies: true,
            observeOpenWarnings: warnings => nativeOpenWarnings = warnings);

        storage.RequireCurrent();
        if (pin.ReadCurrentState() != pin.State)
            throw new IOException("The retained assembly copy changed while its native checkpoint was verified.");
        var observedSource = AgentDocuments.Observe(app, live.Model);
        if (observedSource.Stamp != source.Stamp)
            throw new IOException($"The live assembly update stamp changed during checkpoint capture ({source.Stamp} to {observedSource.Stamp}).");
        if (observedSource != source)
            throw new IOException("The live assembly identity, configuration, visibility or save state changed during checkpoint capture.");
        var sourceDifference = baseline.Compare(live.Model, AgentAssemblySnapshot.Read(live.Model, cancel), tolerance);
        if (!sourceDifference.IsEmpty)
            throw new IOException("The live assembly structure changed during checkpoint capture: " + DescribeSourceDifference(sourceDifference));
        if (original is not null && LivePartWritePreflight.ReadFile(source.Path) != original)
            throw new IOException("The original saved assembly changed during checkpoint capture.");
        if (LivePartWritePreflight.ReadFile(path) != copy)
            throw new IOException("The checkpoint path no longer names the verified assembly copy.");

        string[] observationGaps = ["reopened in the source process with original dependency paths",
            "loaded child geometry and unsaved component state are outside the checkpoint"];
        if (nativeOpenWarnings == (int)swFileLoadWarning_e.swFileLoadWarning_NeedsRegen)
        {
            var dirtyOccurrences = baseline.Components.Where(component => component.DocumentDirty == true).Select(component => component.Name);
            observationGaps = [.. observationGaps,
                $"SolidWorks reported NeedsRegen (32) on the copy with dirty loaded occurrences ({string.Join(", ", dirtyOccurrences)}). Capture verified the observed assembly state without rebuilding it."];
        }
        var witness = new AgentDocumentCheckpoint(id, source, "manual-assembly-copy", path, copy.Sha256,
            baseline.Fingerprint(), original,
            ["native assembly features, occurrence paths and poses, mate features and equations matched the reopened copy",
                "source identity, stamp, save flag and saved bytes matched"],
            observationGaps);
        AtomicFile.Write(Path.Combine(directory, "checkpoint.json"),
            JsonSerializer.SerializeToUtf8Bytes(witness, AgentWritePreflight.Wire), flushToDisk: true);
        return witness;
    }

    internal static string DescribeSourceDifference(AssemblyDifference difference)
    {
        const int itemLimit = 4;
        List<string> details = [];
        Add("created occurrences", difference.Created.Components, DescribeOccurrence);
        Add("removed occurrences", difference.Removed.Components, DescribeOccurrence);
        Add("changed occurrences", difference.ChangedComponents, change =>
        {
            var before = change.Before;
            var after = change.After;
            List<string> fields = [];
            if (before.Name != after.Name) fields.Add("name");
            if (!PathIdentity.Comparer.Equals(before.Path, after.Path)) fields.Add("path");
            if (before.Configuration != after.Configuration) fields.Add("configuration");
            if (before.Suppression != after.Suppression) fields.Add($"suppression {before.Suppression} to {after.Suppression}");
            if (before.Fixed != after.Fixed) fields.Add("fixed");
            if (before.Virtual != after.Virtual) fields.Add("virtual");
            if ((before.DocumentDirty is null) != (after.DocumentDirty is null))
                fields.Add($"loaded {before.DocumentDirty is not null} to {after.DocumentDirty is not null}");
            if ((before.Transform is null) != (after.Transform is null)) fields.Add("transform availability");
            return $"{DescribeOccurrence(before)} [{string.Join(", ", fields)}]";
        });
        Add("moved occurrences", difference.Moved, move => DescribeOccurrence(move.Before));
        Add("created mates", difference.Created.Mates, item => Label(item.Name, item.Identity));
        Add("removed mates", difference.Removed.Mates, item => Label(item.Name, item.Identity));
        Add("changed mates", difference.ChangedMates, item => Label(item.Before.Name, item.Before.Identity));
        if (difference.EquationsChanged) details.Add("equations");
        if (difference.FeaturesChanged is not null) details.Add("ordinary features or properties");
        if (difference.ConfigurationsChanged) details.Add("configurations");
        return string.Join("; ", details) + ".";

        void Add<T>(string category, T[] values, Func<T, string> describe)
        {
            if (values.Length != 0)
                details.Add($"{category} ({values.Length}) [{string.Join(", ", values.Take(itemLimit).Select(describe))}]");
        }

        static string DescribeOccurrence(AssemblyOccurrence item) => Label(item.Name, item.Identity) +
            $" (suppression {item.Suppression}, loaded {item.DocumentDirty is not null})";

        static string Label(string name, string identity)
        {
            var token = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)))[..12];
            return $"'{name[..Math.Min(name.Length, 48)]}' token {token}";
        }
    }

    internal static int PermittedOpenWarnings(AgentAssemblySnapshot baseline, bool allowUnprotectedChildRegen) =>
        allowUnprotectedChildRegen && baseline.Components.Any(component => component.DocumentDirty == true)
            ? (int)swFileLoadWarning_e.swFileLoadWarning_NeedsRegen
            : 0;

    internal static string[] Features(ModelDoc2 model, CancellationToken cancel)
    {
        using var reads = new AssemblyReads();
        var names = new List<string>();
        for (var feature = reads.Keep(model.FirstFeature() as Feature); feature is not null;
             feature = reads.Keep(feature.GetNextFeature() as Feature))
        {
            cancel.ThrowIfCancellationRequested();
            names.Add($"{feature.GetTypeName2()}:{feature.Name}:{feature.IsSuppressed()}");
        }
        return names.ToArray();
    }
}
