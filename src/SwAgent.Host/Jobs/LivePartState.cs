using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Detached observations of the native part, including the evidence shared by edit and restore.</summary>
internal sealed class LivePartState(ReadModelState state, string qualifiedDimension, double metres, LiveStepGeometry solid,
    LivePartStructure structure)
    : IDisposable
{
    internal bool Dirty => state.Dirty;
    internal double Metres => metres;
    private ReadModelState State => state;
    private string QualifiedDimension => qualifiedDimension;
    private LivePartStructure Structure => structure;

    internal static LivePartState Capture(ModelDoc2 model, string dimension, CancellationToken cancel)
    {
        var initial = ReadModelState.Capture(model, full: true, cancel);
        RequireStandalone(model, initial.Configuration);
        var value = LivePartDimension.Read(model, dimension);
        var qualified = model.Parameter(dimension);
        string name;
        try
        {
            if (qualified is not Dimension parameter || string.IsNullOrEmpty(parameter.FullName))
                throw new IOException($"Could not bind the fully qualified dimension '{dimension}'.");
            name = parameter.FullName;
        }
        finally { ComObjects.Release(qualified); }
        if (!initial.Content!.Dimensions.Any(row => row.Name == name && LivePartDimension.SameValue(row.Value, value)))
            throw new IOException($"Dimension '{dimension}' is missing from the complete live dimension inventory.");
        var structure = LivePartStructure.Capture(model, cancel);
        var solid = LiveStepGeometry.Capture((PartDoc)model);
        if (model.GetUpdateStamp() != initial.Stamp || model.GetSaveFlag() != initial.Dirty)
        {
            solid.Dispose();
            throw new IOException("The part changed while SolidWorks captured its solid.");
        }
        return new(initial, name, value, solid, structure);
    }

    internal bool SameLiveState(LivePartState other, PartDoc current) =>
        state.SameAs(other.State) && structure.SameAs(other.Structure) && solid.Matches(current);

    internal bool SameModel(LivePartState other, PartDoc current) =>
        LivePartDimension.SameValue(metres, other.Metres) &&
        SameContent(other, disregardDrivingDimension: false) && structure.SameAs(other.Structure) && solid.Matches(current);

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

    internal bool GeometryChanged(PartDoc current) => !solid.Matches(current);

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
    }

    private static void RequireStandalone(ModelDoc2 model, string? configuration)
    {
        if (model is not PartDoc || configuration != "Default" ||
            ComObjects.AsStrings(model.GetConfigurationNames()) is not ["Default"])
            throw new IOException("The live route requires a standalone part in its single Default configuration.");
        var extension = model.Extension;
        try
        {
            ClosedPartStepExport.RequireConfiguration(model, extension, "Default");
            if (extension.NeedsRebuild2 != (int)swModelRebuildStatus_e.swModelRebuildStatus_FullyRebuilt ||
                extension.GetWhatsWrongCount() != 0 || extension.ListExternalFileReferencesCount() != 0 ||
                ComObjects.AsStrings(extension.GetDependencies(false, false, false, true, false)).Length != 0)
                throw new IOException("The live route requires a fully rebuilt part without diagnostics or external references.");
        }
        finally { ComObjects.Release(extension); }
    }

    public void Dispose() => solid.Dispose();
}
