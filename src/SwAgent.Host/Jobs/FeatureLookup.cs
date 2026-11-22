using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Looks up a feature on the job STA and transfers one reference for a match.</summary>
internal static class FeatureLookup
{
    private const int MaximumSubfeatureDepth = 4;

    internal static Feature? Walk(ModelDoc2 document, string name, CancellationToken cancel, int limit = 5000,
        StringComparison comparison = StringComparison.Ordinal)
    {
        cancel.ThrowIfCancellationRequested();
        var remaining = limit;
        return WalkSiblings(document.FirstFeature(), depth: 0);

        Feature? WalkSiblings(object? item, int depth)
        {
            // Keep each canonical IUnknown alive while this sibling chain is searched. A cycle
            // ends only this chain. The same feature may legitimately occur in another chain.
            var siblings = new Dictionary<nint, Feature>();
            try
            {
                while (item is Feature feature)
                {
                    cancel.ThrowIfCancellationRequested();
                    var identity = Marshal.GetIUnknownForObject(feature);
                    if (!siblings.TryAdd(identity, feature))
                    {
                        Marshal.Release(identity);
                        return null;
                    }
                    item = null;

                    if (remaining == 0)
                        throw new InvalidOperationException(
                            $"The feature search for '{name}' reached its traversal limit of {limit} entries.");
                    remaining--;
                    if (string.Equals(feature.Name, name, comparison))
                    {
                        siblings.Remove(identity);
                        Marshal.Release(identity);
                        return feature;
                    }

                    if (depth < MaximumSubfeatureDepth &&
                        WalkSiblings(feature.GetFirstSubFeature(), depth + 1) is { } found)
                        return found;

                    item = depth == 0 ? feature.GetNextFeature() : feature.GetNextSubFeature();
                }
                return null;
            }
            finally
            {
                ComObjects.Release(item);
                foreach (var (identity, feature) in siblings)
                {
                    Marshal.Release(identity);
                    ComObjects.Release(feature);
                }
            }
        }
    }
}
