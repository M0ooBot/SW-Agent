using System.Runtime.InteropServices;

namespace SwAgent.Spikes;

/// <summary>
/// Releases, at the end of a step, every COM pointer the step took, newest first, so nothing it read can keep a
/// document from closing (HiddenDoc's rule). Use on the session's STA: <c>using var com = new ComScope();</c> and wrap
/// each pointer as it is taken (<c>com.Add(doc.Extension)</c>). Anything that is not a COM object is ignored.
/// </summary>
public sealed class ComScope : IDisposable
{
    private readonly List<object> _items = [];

    public T Add<T>(T item)
    {
        if (item is not null && Marshal.IsComObject(item)) _items.Add(item);
        return item;
    }

    public void Dispose()
    {
        for (int i = _items.Count - 1; i >= 0; i--) Snap.Release(_items[i]);
        _items.Clear();
    }
}
