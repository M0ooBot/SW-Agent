using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace SwAgent.Host.Verification;

#if DEBUG
/// <summary>Debug only: the <c>treeRead</c> test job turns the reuse off to time and compare a read without it.</summary>
internal static class FeatureVisitsSwitch
{
    [ThreadStatic] internal static bool Off;
}
#endif

/// <summary>
/// What one tree walk read of each feature, so a feature met twice, as a consumed sketch is (before its feature and again as its
/// sub-feature), is read once. Features are matched by COM identity, never by name: two features of different documents can share
/// a name. A visit that SolidWorks hands out as another object is simply read again.
/// </summary>
internal sealed class FeatureVisits<T> : IDisposable
{
    private readonly Dictionary<nint, T> _read = [];

    /// <summary>How many visits took an earlier one's read.</summary>
    internal int Reused { get; private set; }

    internal bool TryGet(object feature, [MaybeNullWhen(false)] out T read)
    {
#if DEBUG
        if (FeatureVisitsSwitch.Off)
        {
            read = default;
            return false;
        }
#endif
        var identity = Marshal.GetIUnknownForObject(feature);
        Marshal.Release(identity);
        if (!_read.TryGetValue(identity, out read))
            return false;
        Reused++;
        return true;
    }

    internal void Add(object feature, T read)
    {
        // The reference held keeps the object alive, so its address cannot be given to another one during the walk.
        var identity = Marshal.GetIUnknownForObject(feature);
        if (!_read.TryAdd(identity, read))
            Marshal.Release(identity);
    }

    public void Dispose()
    {
        foreach (var identity in _read.Keys)
            Marshal.Release(identity);
        _read.Clear();
    }
}
