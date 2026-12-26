using System.Security.Cryptography;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Jobs;

/// <summary>Detached observations of the native part, including the evidence shared by edit and restore.</summary>
internal sealed class LivePartState(ReadModelState state, string qualifiedDimension, double metres, LiveStepGeometry? solid,
    LivePartStructure structure, string documentMetadata)
    : IDisposable
{
    internal bool Dirty => state.Dirty;
    internal int Stamp => state.Stamp;
    internal double Metres => metres;
    internal string? BodyName => solid?.OriginalName;
    internal bool RequiresPrivateRebuild => solid is null;
    private ReadModelState State => state;
    private string QualifiedDimension => qualifiedDimension;
    private LivePartStructure Structure => structure;
    private string DocumentMetadata => documentMetadata;

    internal static LivePartState Capture(ModelDoc2 model, string dimension, CancellationToken cancel,
        bool allowCleanPendingRebuild = false, bool compareStrict = false, bool compareBodyName = false)
    {
        using var reads = JobCommandScope.Reads();
        var initial = ReadModelState.Capture(model, full: true, cancel);
        var pendingRebuild = RequireStandalone(model, initial.Configuration, allowCleanPendingRebuild && !initial.Dirty);
        var value = 0d;
        var name = string.Empty;
        if (dimension.Length != 0)
        {
            value = LivePartDimension.Read(model, dimension);
            var qualified = model.Parameter(dimension);
            try
            {
                if (qualified is not Dimension parameter || string.IsNullOrEmpty(parameter.FullName))
                    throw new IOException($"Could not bind the fully qualified dimension '{dimension}'.");
                name = parameter.FullName;
            }
            finally { ComObjects.Release(qualified); }
            if (!initial.Content!.Dimensions.Any(row => row.Name == name && LivePartDimension.SameValue(row.Value, value)))
                throw new IOException($"Dimension '{dimension}' is missing from the complete live dimension inventory.");
        }
        var structure = LivePartStructure.Capture(model, cancel, compareRelations: compareStrict);
        var metadata = compareStrict ? ReadDocumentMetadata((PartDoc)model, model) : string.Empty;
        var solid = pendingRebuild ? null : LiveStepGeometry.Capture((PartDoc)model, compareBodyName);
        if (model.GetUpdateStamp() != initial.Stamp || model.GetSaveFlag() != initial.Dirty)
        {
            solid?.Dispose();
            throw new IOException("The part changed while SolidWorks captured its solid.");
        }
        return new(initial, name, value, solid, structure, metadata);
    }

    internal bool SameLiveState(LivePartState other, PartDoc current) =>
        state.SameAs(other.State) && SameStructure(other) &&
        RequiresPrivateRebuild == other.RequiresPrivateRebuild && (solid?.Matches(current) ?? true);

    internal bool SameModel(LivePartState other, PartDoc current) =>
        LivePartDimension.SameValue(metres, other.Metres) &&
        SameNativeContent(other) && solid is not null && solid.Matches(current);

    internal bool SameNativeContent(LivePartState other) =>
        SameContent(other, disregardDrivingDimension: false) && SameStructure(other);

    internal bool SameStructure(LivePartState other) =>
        structure.SameAs(other.Structure) && documentMetadata == other.DocumentMetadata;

    /// <summary>Whether another reading recorded this content. The hash that is written down keeps the sign of a negative
    /// zero, as earlier versions wrote it, so their backups still match; a reading that has a "-0" also matches what was
    /// recorded without one (<see cref="LivePartStructure.Unsigned()"/>).</summary>
    internal bool MatchesNativeContent(string recorded) =>
        NativeContentSha256() == recorded || NativeContentSha256(unsigned: true) == recorded;

    internal string NativeContentSha256(bool includeBodyName = false, bool unsigned = false)
    {
        var content = state.Content!;
        var read = unsigned ? structure.Unsigned() : structure;
        var dimensions = Dimensions(content, qualifiedDimension, ignoreTarget: false)
            .Select(row => unsigned ? row with { Value = LivePartStructure.Unsigned(row.Value) } : row).ToArray();
        var contentHash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            state.Configuration,
            content.Features,
            content.Properties,
            Dimensions = dimensions,
            NativeFeatures = read.Features,
            read.Sketches,
            documentMetadata,
        })));
        if (!includeBodyName)
            return contentHash;
        var bodyName = BodyName ?? throw new IOException("The exact solid body name was unavailable.");
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { contentHash, bodyName })));
    }

    internal static string ReadDocumentMetadata(PartDoc part, ModelDoc2 model)
    {
        var extension = model.Extension;
        try
        {
            if (extension.GetRenderMaterialsCount() != 0 || part.GetNamedEntitiesCount() != 0)
                throw new IOException("The standalone edit cannot compare render materials or named geometry.");
            var material = part.GetMaterialPropertyName2("Default", out var database);
            return JsonSerializer.Serialize(new
            {
                material,
                database,
                Units = ComObjects.AsArray(model.GetUnits()),
                AngularUnits = ComObjects.AsArray(model.GetAngularUnits()),
                Appearance = ComObjects.AsArray(model.MaterialPropertyValues),
            });
        }
        finally { ComObjects.Release(extension); }
    }

    internal bool SameContent(LivePartState other, bool disregardDrivingDimension)
    {
        var expected = state.Content!;
        var actual = other.State.Content!;
        return state.Configuration == other.State.Configuration &&
            expected.Features.SequenceEqual(actual.Features, StringComparer.Ordinal) &&
            expected.Properties.SequenceEqual(actual.Properties) &&
            Dimensions(expected, qualifiedDimension, disregardDrivingDimension)
                .SequenceEqual(Dimensions(actual, other.QualifiedDimension, disregardDrivingDimension));
    }

    internal bool GeometryChanged(PartDoc current) =>
        !(solid ?? throw new IOException("The part has no independently verified rebuilt solid.")).Matches(current);

    internal static T WithLive<T>(ISldWorks app, string path, Func<ModelDoc2, T> inspect)
    {
        var candidate = app.GetOpenDocumentByName(path);
        try
        {
            if (candidate is not ModelDoc2 model || model is not PartDoc || !model.Visible ||
                !PathIdentity.Comparer.Equals(model.GetPathName(), path) || model.IsOpenedReadOnly())
                throw new IOException($"'{path}' is no longer the bound visible writable saved part.");
            return inspect(model);
        }
        finally { ComObjects.Release(candidate); }
    }

    private static IEnumerable<ReadModelContent.ReadDimension> Dimensions(ReadModelContent content, string target,
        bool ignoreTarget)
    {
        // SolidWorks includes the document title as the last FullName segment. The private native
        // copies have distinct titles to avoid its open-document collision behavior.
        if (target.Length == 0)
            return content.Dimensions.Select(row => row with { Name = WithoutDocument(row.Name) })
                .OrderBy(row => row.Name, StringComparer.Ordinal).ThenBy(row => row.Value);
        var last = target.LastIndexOf('@');
        if (last <= target.IndexOf('@'))
            throw new IOException("SolidWorks did not return a fully qualified part dimension name.");
        var suffix = target[last..];
        return content.Dimensions
            .Where(row => !ignoreTarget || row.Name != target)
            .Select(row => row.Name.EndsWith(suffix, StringComparison.Ordinal)
                ? row with { Name = row.Name[..^suffix.Length] }
                : throw new IOException("A dimension name is outside the standalone part."))
            .OrderBy(row => row.Name, StringComparer.Ordinal).ThenBy(row => row.Value);

        static string WithoutDocument(string name)
        {
            var separator = name.LastIndexOf('@');
            return separator > name.IndexOf('@') ? name[..separator] :
                throw new IOException("SolidWorks returned a dimension without a stable owning feature and document.");
        }
    }

    private static bool RequireStandalone(ModelDoc2 model, string? configuration, bool allowPendingRebuild)
    {
        if (model is not PartDoc || configuration != "Default" ||
            ComObjects.AsStrings(model.GetConfigurationNames()) is not ["Default"])
            throw new IOException("The live route requires a standalone part in its single Default configuration.");
        var extension = model.Extension;
        try
        {
            ClosedPartStepExport.RequireConfiguration(model, extension, "Default");
            var rebuild = extension.NeedsRebuild2;
            var pendingRebuild = rebuild == (int)swModelRebuildStatus_e.swModelRebuildStatus_NonFrozenFeatureNeedsRebuild;
            if ((rebuild != (int)swModelRebuildStatus_e.swModelRebuildStatus_FullyRebuilt &&
                !(allowPendingRebuild && pendingRebuild)) ||
                extension.GetWhatsWrongCount() != 0 || extension.ListExternalFileReferencesCount() != 0 ||
                ComObjects.AsStrings(extension.GetDependencies(false, false, false, true, false)).Length != 0)
                throw new IOException("The standalone live route refused the rebuild status, diagnostics or external references.");
            return pendingRebuild;
        }
        finally { ComObjects.Release(extension); }
    }

    public void Dispose() => solid?.Dispose();
}
