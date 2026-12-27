using System.Globalization;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;

namespace SwAgent.Host.Jobs;

/// <summary>Checks only the owner-name rewrite native Save As performs for direct embedded parts.</summary>
internal static class AssemblyVirtualCheckpoint
{
    internal sealed record PartContent(string NativeContent, int BodyCount, AgentDocuments.CheckpointContentVariants Variants = default);
    internal sealed record CopyWitness(AgentAssemblySnapshot Snapshot, IReadOnlyDictionary<string, string> ReferenceNames);

    internal sealed class EmbeddedChildren : IDisposable
    {
        internal sealed record Child(Guid Identity, PartDoc Part, LiveStepGeometry? Geometry);
        internal AssemblyReads Reads { get; } = new();
        internal Dictionary<string, PartContent> Parts { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, Child> Children { get; } = new(StringComparer.Ordinal);

        public void Dispose()
        {
            foreach (var child in Children.Values)
                child.Geometry?.Dispose();
            Reads.Dispose();
        }
    }

    /// <summary>What the embedded parts' content reads did not compare.</summary>
    internal static string[] ObservationGaps(IReadOnlyDictionary<string, PartContent> parts) =>
        LivePartStructure.UnreadRelationGap([.. parts.Values.Select(part => part.NativeContent)]);

    internal static EmbeddedChildren ReadParts(ModelDoc2 model, AgentAssemblySnapshot snapshot, UiDocumentScope identities,
        bool retainGeometry, SplineRecord splines, CancellationToken cancel, bool reopenedCopy = false)
    {
        var result = new EmbeddedChildren();
        try
        {
            Capture();
            return result;
        }
#pragma warning disable CA1031 // Only partially created witnesses are released on failure.
        catch
#pragma warning restore CA1031
        {
            result.Dispose();
            throw;
        }

        void Capture()
        {
            var reads = result.Reads;
            var extension = reads.Keep(model.Extension);
            var assembly = (AssemblyDoc)model;
            foreach (var item in snapshot.Components.Where(item => item.Virtual))
            {
                cancel.ThrowIfCancellationRequested();
                var component = reads.Keep(assembly.GetComponentByName(item.Name));
                if (component is null || !component.IsVirtual || component.Name2 != item.Name ||
                    !AgentAssemblySnapshot.SameIdentity(extension, item.Identity, AgentAssemblySnapshot.Token(extension, component)) ||
                    component.GetSuppression2() != item.Suppression || component.ReferencedConfiguration != item.Configuration ||
                    !PathIdentity.Comparer.Equals(component.GetPathName(), item.Path) ||
                    reads.Keep(assembly.FeatureByName(item.Name)) is not Feature feature ||
                    feature.GetTypeName2() != "Reference" ||
                    reads.Keep(feature.GetSpecificFeature2()) is not Component2 featureComponent ||
                    !AgentAssemblySnapshot.SameIdentity(extension, item.Identity, AgentAssemblySnapshot.Token(extension, featureComponent)))
                    throw new IOException($"The virtual occurrence '{item.Name}' cannot be bound to its exact native Reference feature.");

                var childModel = reads.Keep(component.GetModelDoc2());
                if ((childModel is null) != (item.DocumentDirty is null))
                    throw new IOException($"The virtual occurrence '{item.Name}' changed model availability during checkpoint capture.");
                if (childModel is null)
                    continue;
                if (childModel is not (ModelDoc2 child and PartDoc part) ||
                    !PathIdentity.Comparer.Equals(child.GetPathName(), item.Path) ||
                    reads.Keep(child.GetActiveConfiguration() as Configuration)?.Name != item.Configuration ||
                    child.GetSaveFlag() != item.DocumentDirty)
                    throw new IOException($"The loaded virtual part of '{item.Name}' cannot be bound to the assembly checkpoint.");
                var bodyCount = AgentDocuments.BodyCount(part);
                if (bodyCount is not (0 or 1))
                    throw new IOException($"The embedded part '{item.Name}' must expose zero bodies or one supported native solid.");
                var evidence = splines == SplineRecord.Exact
                    ? new LivePartStructure.NativeCurveEvidence(copy: reopenedCopy, collectTrace: false)
                    : null;
                var content = AgentDocuments.ReadAssemblyPartContent(child, item.Configuration, item.Name, splines,
                    evidence, out var variants, cancel);
                if (retainGeometry && bodyCount == 1)
                    result.Children.Add(item.Name, new(identities.Identify(child).Identity, part, LiveStepGeometry.Capture(part)));
                else
                    result.Children.Add(item.Name, new(identities.Identify(child).Identity, part, null));
                result.Parts.Add(item.Name, new PartContent(content, bodyCount, variants));
            }
        }
    }

    internal static void VerifyChildren(EmbeddedChildren source, EmbeddedChildren observed,
        IReadOnlyDictionary<string, string> names, bool independentCopy, bool allowBooleanProof = false)
    {
        foreach (var (currentName, originalName) in names)
        {
            if (!source.Children.TryGetValue(originalName, out var original))
                continue; // Unloaded embedded content is outside the checked geometry.
            if (!observed.Children.TryGetValue(currentName, out var current) ||
                (current.Identity != original.Identity) != independentCopy ||
                original.Geometry is { } shape && !shape.Matches(current.Part, allowBooleanProof: allowBooleanProof))
                throw new IOException($"The embedded part of '{originalName}' has changed native geometry or an invalid model identity.");
        }
    }

    internal static CopyWitness NormalizeCopy(AgentAssemblySnapshot source, AgentAssemblySnapshot copy, string sourceOwner,
        string copyOwner, string virtualRoot, IReadOnlyDictionary<string, PartContent> sourceParts,
        IReadOnlyDictionary<string, PartContent> copyParts, Action<AssemblyOccurrence, AssemblyOccurrence>? verifyReopenedContent = null)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var restored = new Dictionary<string, AssemblyOccurrence>(StringComparer.Ordinal);
        var copyByName = copy.Components.ToDictionary(item => item.Name, StringComparer.Ordinal);
        foreach (var occurrence in source.Components.Where(item => item.Virtual))
        {
            var (member, ordinal) = QualifiedMember(occurrence, sourceOwner, virtualRoot, isCopy: false);
            var copyName = $"{member}^{copyOwner}-{ordinal}";
            if (!copyByName.TryGetValue(copyName, out var counterpart) || !counterpart.Virtual ||
                QualifiedMember(counterpart, copyOwner, virtualRoot, isCopy: true) != (member, ordinal) ||
                counterpart.Configuration != occurrence.Configuration ||
                (counterpart.DocumentDirty is null) != (occurrence.DocumentDirty is null) ||
                !SameEmbeddedPart(occurrence, counterpart))
                throw new IOException($"The reopened checkpoint cannot establish a unique matching embedded part for '{occurrence.Name}'.");
            if (!names.TryAdd(copyName, occurrence.Name) ||
                !restored.TryAdd(copyName, counterpart with { Name = occurrence.Name, Path = occurrence.Path }))
                throw new IOException("The reopened checkpoint has ambiguous embedded occurrence names.");
        }
        if (copy.Components.Count(item => item.Virtual) != names.Count)
            throw new IOException("The reopened checkpoint has an unmatched embedded occurrence.");
        if (names.Count == 0)
            return new(copy, names);

        var components = copy.Components.Select(item => restored.GetValueOrDefault(item.Name) ?? item)
            .OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
        if (components.Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() != components.Length)
            throw new IOException("Rewriting the checkpoint owner name would alias another occurrence.");

        var mates = copy.Mates.Select(mate => mate with
        {
            Endpoints = mate.Endpoints.Select(endpoint => names.TryGetValue(endpoint.Component, out var original)
                ? endpoint with { Component = original }
                : endpoint).ToArray(),
        }).ToArray();
        return new(copy with { Components = components, Mates = mates }, names);

        bool SameEmbeddedPart(AssemblyOccurrence original, AssemblyOccurrence counterpart)
        {
            if (original.DocumentDirty is null)
                return !sourceParts.ContainsKey(original.Name) && !copyParts.ContainsKey(counterpart.Name);
            if (!sourceParts.TryGetValue(original.Name, out var originalContent) ||
                !copyParts.TryGetValue(counterpart.Name, out var copyContent) || originalContent.BodyCount != copyContent.BodyCount)
                return false;
            if (originalContent.NativeContent == copyContent.NativeContent && originalContent.Variants.Raw == copyContent.Variants.Raw)
                return true;
            if (verifyReopenedContent is null)
                return false;

            verifyReopenedContent(original, counterpart);
            return true;
        }
    }

    internal static string[] NormalizeReferenceFeatures(string[] features, IReadOnlyDictionary<string, string> names)
    {
        if (names.Count == 0)
            return features;
        var references = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (copy, source) in names)
        {
            references.Add($"Reference:{copy}:False", $"Reference:{source}:False");
            references.Add($"Reference:{copy}:True", $"Reference:{source}:True");
        }
        return features.Select(row => references.GetValueOrDefault(row) ?? row).ToArray();
    }

    private static (string Member, string Ordinal) QualifiedMember(AssemblyOccurrence item, string owner,
        string virtualRoot, bool isCopy)
    {
        var stem = Path.GetFileNameWithoutExtension(item.Path);
        var ownerSuffix = "^" + owner;
        var directory = Path.GetDirectoryName(item.Path);
        var slot = Path.GetFileName(directory);
        if (string.IsNullOrWhiteSpace(owner) || !Path.IsPathFullyQualified(item.Path) ||
            !PathIdentity.Comparer.Equals(Path.GetDirectoryName(directory), virtualRoot) ||
            (!PathIdentity.Comparer.Equals(slot, owner) && (!isCopy || !uint.TryParse(slot, NumberStyles.None,
                CultureInfo.InvariantCulture, out var privateSlot) || privateSlot == 0)) ||
            !ClosedStepPlan.IsPartLeaf(Path.GetFileName(item.Path)) ||
            !stem.EndsWith(ownerSuffix, StringComparison.Ordinal) ||
            !item.Name.StartsWith(stem + "-", StringComparison.Ordinal))
            throw new IOException($"Virtual occurrence '{item.Name}' does not have the exact native assembly owner name.");
        var member = stem[..^ownerSuffix.Length];
        var ordinal = item.Name[(stem.Length + 1)..];
        if (member.Length == 0 || member.Contains('^') ||
            !int.TryParse(ordinal, NumberStyles.None, CultureInfo.InvariantCulture, out var instance) || instance <= 0)
            throw new IOException($"Virtual occurrence '{item.Name}' has an ambiguous native member name.");
        return (member, ordinal);
    }
}
