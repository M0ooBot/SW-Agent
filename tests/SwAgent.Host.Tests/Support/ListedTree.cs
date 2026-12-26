using SolidWorks.Interop.sldworks;

namespace SwAgent.Host.Tests.Support;

/// <summary>The top level of a stand-in's feature tree, as <c>IFeatureManager.GetFeatures(true)</c> lists it.</summary>
internal static class ListedTree
{
    internal static object[] Of(object? first)
    {
        var listed = new List<object>();
        for (var feature = first as Feature; feature is not null; feature = feature.GetNextFeature() as Feature)
            listed.Add(feature);
        return [.. listed];
    }
}
