using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;
using SwAgent.Win32.Processes;
using SwAgent.Core.Timing;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Jobs;

internal static class AgentAssemblyCheckpoint
{
    /// <summary>
    /// The capture's only difference is the live assembly's update stamp, moved by one, and at most the save flag turned on across
    /// our own save-copy: the copy matched, and the live structure, content, state and saved bytes are what they were. Neither is
    /// accepted here; a checked edit may repeat the capture once from a new baseline (SPEC/12).
    /// </summary>
    internal sealed class StampMovedException(string message, int from, int to, bool flagTurnedOn, string step, string directory)
        : IOException(message)
    {
        internal int From { get; } = from;
        internal int To { get; } = to;
        /// <summary>The save flag was off just before our save-copy and on just after it, where the stamp moved too.</summary>
        internal bool FlagTurnedOn { get; } = flagTurnedOn;
        /// <summary>The first step of the capture after which the new stamp was read.</summary>
        internal string Step { get; } = step;
        /// <summary>The folder of the copy this capture made and does not vouch for.</summary>
        internal string Directory { get; } = directory;
        /// <summary>The capture ended right after the save-copy: the copy was not opened and is already discarded.</summary>
        internal bool Unopened { get; init; }
    }

    internal static AgentDocumentCheckpoint Capture(ISldWorks app, AgentDocument live, AgentAssemblySnapshot baseline,
        InstanceRef instance, string root, HiddenDoc<ModelDoc2> hidden, Action requireHold, double tolerance, CancellationToken cancel,
        bool allowUnprotectedChildRegen = false, Action<string>? phase = null, SplineRecord splines = SplineRecord.Refused, bool unchangedSince = false,
        Action? turnedOnByCopy = null, bool mayRepeat = false, Action<string>? discard = null)
    {
        using var timed = JobMeasurements.Phase("backup");
        if (LightweightCamBlocker(baseline, instance) is { } blocker)
            throw new IOException(blocker);
        string id = "checkpoint-" + Guid.NewGuid().ToString("N");
        string directory = Path.Combine(root, id);
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, id + ".sldasm");
        if (Path.Exists(path))
            throw new IOException("The private assembly checkpoint destination is occupied.");
        var source = live.State;
        // Which step moved the stamp, for the receipt and the log: each sample is one cheap read.
        string? movedAt = null;
        void Sample(string step)
        {
            if (movedAt is null && live.Model.GetUpdateStamp() != source.Stamp)
                movedAt = step;
        }
        Sample("the reads before the capture");
        var original = source.Path.Length == 0 ? null : LivePartWritePreflight.ReadFile(source.Path);
        var assemblyFeatures = Features(live.Model, cancel);
        var sourceOwner = Path.GetFileNameWithoutExtension(source.Path.Length == 0 ? source.Title : source.Path);
        var virtualRoot = Path.Combine(Path.GetTempPath(), "swx" + instance.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture), "VC~~");
        using var embeddedIdentities = new UiDocumentScope();
        using var embeddedSource = AssemblyVirtualCheckpoint.ReadParts(live.Model, baseline, embeddedIdentities, retainGeometry: true, splines, cancel);
        // The baseline is the repeated preflight's read, taken before this capture. Compare does not see a save flag flipping or a move
        // within the edit's tolerance, so those are checked strictly up to here, before our own copy and reopen. From there on the
        // edit's tolerance applies, as it did to this comparison before.
        if (unchangedSince && SourceDrift(baseline, AgentAssemblySnapshot.ReadPlacements(live.Model, cancel)) is { } drift)
            throw new IOException($"{AgentWriteAct.ChangedAfterApproval}: {drift}");
        Sample("the live reads");
        requireHold();
        phase?.Invoke("saveAs.begin");
        // Read on both sides of our save-copy: SolidWorks' first one of a freshly opened assembly moves the stamp and marks it unsaved.
        var (stampBefore, dirtyBefore) = (live.Model.GetUpdateStamp(), live.Model.GetSaveFlag());
        var extension = live.Model.Extension;
        try
        {
            const swSaveAsOptions_e options = swSaveAsOptions_e.swSaveAsOptions_Copy | swSaveAsOptions_e.swSaveAsOptions_Silent;
            int errors = 0, warnings = 0;
            if (!extension.SaveAs3(path, 0, (int)options, null, null, ref errors, ref warnings) || errors != 0 || warnings != 0)
                throw new IOException($"SolidWorks did not produce a clean native assembly copy ({errors}/{warnings}).");
        }
        finally { ComObjects.Release(extension); }
        var (stampAfter, dirtyAfter) = (live.Model.GetUpdateStamp(), live.Model.GetSaveFlag());
        phase?.Invoke("saveAs.end");
        Sample("the save-copy");
        // Told at once: the mark stays on the user's document however the capture ends.
        if (!source.Dirty && !dirtyBefore && dirtyAfter)
            turnedOnByCopy?.Invoke();
        // SPEC/12: seen right here, a stamp moved by one by our own save-copy, the save flag at most turned on with it, ends the capture
        // before the copy is opened. It is thrown away unvouched for: the caller repeats the preflight against the approval and
        // captures again, which is what would show any other difference in the assembly. The other open documents are compared by
        // the caller, and the virtual parts, which the preflight does not read, are compared here. Anything else goes on to the full
        // verification, which names it.
        if (mayRepeat && movedAt == "the save-copy" && stampBefore == source.Stamp && stampAfter == source.Stamp + 1 &&
            dirtyBefore == source.Dirty && (dirtyAfter || !dirtyBefore) &&
            AgentDocuments.Observe(app, live.Model) == source with { Stamp = stampAfter, Dirty = dirtyAfter })
        {
            // Before the checks, so that a refusal by them leaves no copy behind that looks like a backup.
            discard?.Invoke(directory);
            RequireEmbeddedUnchanged(baseline);
            RequireSavedUnchanged();
            throw new StampMovedException($"The live assembly update stamp changed during checkpoint capture ({source.Stamp} to {stampAfter}).",
                source.Stamp, stampAfter, dirtyAfter && !dirtyBefore, movedAt, directory) { Unopened = true };
        }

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
        phase?.Invoke("reopen.begin");
        _ = hidden.With(path, model =>
        {
            var state = AgentAssemblySnapshot.Read(model, cancel);
            var nativeFeatures = Features(model, cancel);
            var copyOwner = Path.GetFileNameWithoutExtension(model.GetPathName());
            using var embeddedCopy = AssemblyVirtualCheckpoint.ReadParts(model, state, embeddedIdentities, retainGeometry: false, splines,
                cancel, reopenedCopy: true);
            var normalized = AssemblyVirtualCheckpoint.NormalizeCopy(baseline, state, sourceOwner, copyOwner, virtualRoot,
                embeddedSource.Parts, embeddedCopy.Parts, splines == SplineRecord.Exact ? VerifyReopenedContent : null);
            AssemblyVirtualCheckpoint.VerifyChildren(embeddedSource, embeddedCopy, normalized.ReferenceNames,
                independentCopy: true, allowBooleanProof: splines == SplineRecord.Exact);
            var normalizedFeatures = AssemblyVirtualCheckpoint.NormalizeReferenceFeatures(nativeFeatures, normalized.ReferenceNames);
            if (!baseline.EquivalentCopy(normalized.Snapshot, tolerance) || !assemblyFeatures.SequenceEqual(normalizedFeatures))
            {
                var differences = baseline.DescribeCopyDifference(normalized.Snapshot, tolerance);
                if (!assemblyFeatures.SequenceEqual(normalizedFeatures))
                {
                    var rows = assemblyFeatures.Zip(normalizedFeatures).Where(pair => pair.First != pair.Second).Take(4)
                        .Select(pair => $"'{Limit(pair.First)}' -> '{Limit(pair.Second)}'");
                    differences += $"; native top-level feature inventory {assemblyFeatures.Length} -> {nativeFeatures.Length}: {string.Join(", ", rows)}";
                }
                throw new IOException("The reopened assembly copy differs from the live source: " + differences);
            }

            void VerifyReopenedContent(AssemblyOccurrence original, AssemblyOccurrence reopened)
            {
                var sourceChild = embeddedSource.Children[original.Name];
                var copyChild = embeddedCopy.Children[reopened.Name];
                var sourceContent = embeddedSource.Parts[original.Name];
                var copyContent = embeddedCopy.Parts[reopened.Name];
                if (sourceChild.Identity == copyChild.Identity)
                    throw new IOException($"The reopened embedded part '{reopened.Name}' shares its source model identity.");
                var sourcePart = (ModelDoc2)sourceChild.Part;
                var copyPart = (ModelDoc2)copyChild.Part;
                string? mismatch;
                try
                {
                    var firstMatch = AgentDocuments.MatchReopenedContent(sourceContent.NativeContent, copyContent.NativeContent,
                        copyContent.Variants);
                    if (firstMatch.Mismatch is not null)
                        mismatch = firstMatch.Mismatch;
                    else if (sourceContent.Variants.Raw is not { } rawSource || copyContent.Variants.Raw is not { } rawCopy)
                        mismatch = "the raw native curve readings were unavailable";
                    else
                        (mismatch, _) = AgentDocuments.FullSupportIdentity(sourcePart, copyPart, original.Configuration,
                            reopened.Configuration, sourceContent.NativeContent, rawSource, rawCopy, firstMatch.UseTiltedCopy,
                            original.Name, timing: null, requireBudget: null, cancel);
                }
                catch (IOException error) when (error is not AgentDocuments.CheckpointLiveMismatch)
                {
                    throw new IOException($"The reopened embedded part of '{original.Name}' could not be verified. {error.Message}", error);
                }
                if (mismatch is not null)
                    throw new IOException($"The reopened embedded part of '{original.Name}' has changed content. {mismatch}");
            }

            static string Limit(string value) => value.Length <= 96 ? value : value[..96] + "…";
            return true;
        }, cancel, allowedOpenWarnings: permittedOpenWarnings, retainedDependencies: retained, allowVisibleRetainedDependencies: true,
            observeOpenWarnings: warnings => nativeOpenWarnings = warnings);
        phase?.Invoke("reopen.end");
        Sample("the hidden reopen of the copy");

        storage.RequireCurrent();
        if (pin.ReadCurrentState() != pin.State)
            throw new IOException("The retained assembly copy changed while its native checkpoint was verified.");
        var observedSource = AgentDocuments.Observe(app, live.Model);
        var stampMoved = observedSource.Stamp != source.Stamp
            ? $"The live assembly update stamp changed during checkpoint capture ({source.Stamp} to {observedSource.Stamp})."
            : null;
        // The one save flag difference let through to the repeat: off and the stamp unmoved just before our save-copy, on and the
        // stamp moved just after it.
        var flagTurnedOn = !source.Dirty && !dirtyBefore && stampBefore == source.Stamp && dirtyAfter && stampAfter == source.Stamp + 1 &&
            observedSource.Dirty && observedSource.Stamp == stampAfter;
        // A moved stamp is refused below, after everything else is compared, so that it is known whether anything else differs.
        if (observedSource != source with { Stamp = observedSource.Stamp, Dirty = flagTurnedOn || source.Dirty })
            // With a moved stamp the refusal names what else differs and where the stamp was first seen moved.
            throw new IOException(stampMoved is null
                ? "The live assembly identity, configuration, visibility or save state changed during checkpoint capture."
                : $"{stampMoved} The new stamp was first read after {movedAt ?? "the verification of the source"}. " +
                    (observedSource.Dirty != source.Dirty
                        ? $"The save flag went from {(source.Dirty ? "on" : "off")} to {(observedSource.Dirty ? "on" : "off")} as well."
                        : "The identity, configuration or visibility changed as well."));
        phase?.Invoke("source.verify.begin");
        var sourceAfter = AgentAssemblySnapshot.Read(live.Model, cancel);
        var sourceDifference = baseline.Compare(live.Model, sourceAfter, tolerance);
        if (!sourceDifference.IsEmpty)
            throw new IOException("The live assembly structure changed during checkpoint capture: " + DescribeSourceDifference(sourceDifference));
        RequireEmbeddedUnchanged(sourceAfter);
        RequireSavedUnchanged();
        if (LivePartWritePreflight.ReadFile(path) != copy)
            throw new IOException("The checkpoint path no longer names the verified assembly copy.");

        phase?.Invoke("source.verify.end");
        if (stampMoved is not null)
        {
            // Still moving while the source was verified: nothing to start again from.
            if (AgentDocuments.Observe(app, live.Model) != observedSource || observedSource.Stamp != source.Stamp + 1)
                throw new IOException(stampMoved);
            throw new StampMovedException(stampMoved, source.Stamp, observedSource.Stamp, flagTurnedOn,
                movedAt ?? "the verification of the source", directory);
        }
        string[] verifiedChecks =
        [
            "native assembly features, occurrence paths and poses, mate features and equations matched the reopened copy",
            "source identity, stamp, save flag and saved bytes matched"
        ];
        string[] observationGaps = ["reopened in the source process with original dependency paths"];
        if (baseline.Components.Any(item => !item.Virtual))
            observationGaps = [.. observationGaps, embeddedSource.Parts.Count == 0
                ? "loaded child geometry and unsaved component state are outside the checkpoint"
                : "external child geometry and unsaved external component state are outside the checkpoint"];
        observationGaps = [.. observationGaps, .. AssemblyVirtualCheckpoint.ObservationGaps(embeddedSource.Parts)];
        if (embeddedSource.Parts.Count != 0)
            verifiedChecks = [.. verifiedChecks, "loaded virtual parts matched active configuration, supported native part content and solid geometry (or had no bodies)"];
        if (baseline.Components.Any(item => item.Virtual && item.DocumentDirty is null))
            observationGaps = [.. observationGaps, "Unloaded virtual parts were checked by occurrence metadata and native owner binding. Their content was unavailable."];
        if (nativeOpenWarnings == (int)swFileLoadWarning_e.swFileLoadWarning_NeedsRegen)
        {
            var dirtyOccurrences = baseline.Components.Where(component => component.DocumentDirty == true).Select(component => component.Name);
            observationGaps = [.. observationGaps,
                $"SolidWorks reported NeedsRegen (32) on the copy with dirty loaded occurrences ({string.Join(", ", dirtyOccurrences)}). Capture verified the observed assembly state without rebuilding it."];
        }
        var witness = new AgentDocumentCheckpoint(id, source, "manual-assembly-copy", path, copy.Sha256,
            baseline.Fingerprint(), original,
            verifiedChecks, observationGaps);
        AtomicFile.Write(Path.Combine(directory, "checkpoint.json"),
            JsonSerializer.SerializeToUtf8Bytes(witness, AgentWritePreflight.Wire), flushToDisk: true);
        return witness;

        // The loaded virtual parts, read again, are what they were before our save-copy.
        void RequireEmbeddedUnchanged(AgentAssemblySnapshot read)
        {
            using var after = AssemblyVirtualCheckpoint.ReadParts(live.Model, read, embeddedIdentities, retainGeometry: false, splines, cancel);
            if (after.Parts.Count != embeddedSource.Parts.Count ||
                embeddedSource.Parts.Any(item => !after.Parts.TryGetValue(item.Key, out var verified) ||
                    item.Value.NativeContent != verified.NativeContent || item.Value.BodyCount != verified.BodyCount))
                throw new IOException("The live embedded part content changed during checkpoint capture.");
            var names = embeddedSource.Parts.Keys.ToDictionary(name => name, StringComparer.Ordinal);
            AssemblyVirtualCheckpoint.VerifyChildren(embeddedSource, after, names,
                independentCopy: false, allowBooleanProof: splines == SplineRecord.Exact);
        }

        void RequireSavedUnchanged()
        {
            if (original is not null && LivePartWritePreflight.ReadFile(source.Path) != original)
                throw new IOException("The original saved assembly changed during checkpoint capture.");
        }
    }

    /// <summary>
    /// What <see cref="AgentAssemblySnapshot.Compare"/> lets pass between two reads that nothing was meant to happen between: a
    /// component's save flag flipping, and a move within the edit's own tolerance. Null when there is none.
    /// </summary>
    internal static string? SourceDrift(AgentAssemblySnapshot baseline, IReadOnlyList<AssemblyPlacement> now)
    {
        if (now.Count != baseline.Components.Length)
            return "the number of components changed.";
        var byName = now.ToDictionary(item => item.Name, StringComparer.Ordinal);
        foreach (var before in baseline.Components)
        {
            if (!byName.TryGetValue(before.Name, out var current))
                return $"'{before.Name}' is no longer a component.";
            if (before.DocumentDirty != current.DocumentDirty)
                return $"the save state of '{before.Name}' changed.";
            if (!AgentAssemblySnapshot.SameTransform(before.Transform, current.Transform, AgentAssemblySnapshot.DefaultTolerance))
                return $"'{before.Name}' moved.";
        }
        return null;
    }

    internal static string? LightweightCamBlocker(AgentAssemblySnapshot baseline, InstanceRef instance) =>
        LightweightCamBlocker(baseline, () => LoadedCamModule(instance));

    internal static string? LightweightCamBlocker(AgentAssemblySnapshot baseline, Func<bool> loadedCam)
    {
        if (!baseline.HasLightweightOccurrences())
            return null;

        return loadedCam()
            ? "The attached SolidWorks process has the SOLIDWORKS CAM module loaded and this assembly contains lightweight occurrences. " +
              "A checked native copy can prompt to discard CAM data. Resolve the lightweight occurrences in SolidWorks before requesting a checked assembly copy."
            : null;
    }

    internal static bool IsCamModule(string fileName, Func<string?> readProduct)
    {
        if (!string.Equals(fileName, "cwaddinu.dll", StringComparison.OrdinalIgnoreCase))
            return false;
        var product = readProduct();
        if (string.IsNullOrWhiteSpace(product))
            throw new IOException("A loaded cwaddinu.dll candidate has no readable product metadata.");
        return string.Equals(product, "CAMWorks", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LoadedCamModule(InstanceRef instance)
    {
        try
        {
            return ProcessScan.LoadedModulePaths(instance.Pid, instance.Start).Any(path =>
                IsCamModule(Path.GetFileName(path), () => FileVersionInfo.GetVersionInfo(path).ProductName));
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception or IOException or UnauthorizedAccessException)
        {
            throw new IOException("Could not verify whether SOLIDWORKS CAM is loaded in the attached process before the lightweight assembly copy.", error);
        }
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
        using var flag = JobCommandScope.Reads();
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
