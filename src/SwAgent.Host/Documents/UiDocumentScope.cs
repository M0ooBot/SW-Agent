using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SwAgent.Internal;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Documents;

internal sealed record UiDocument(string Path, string Title, Guid Identity);

/// <summary>Stable identities for one observation on the worker STA.</summary>
internal sealed class UiDocumentScope : IDisposable
{
    private readonly int _thread = System.Environment.CurrentManagedThreadId;
    private readonly Dictionary<nint, Guid> _identities = [];
    private readonly Dictionary<Guid, string> _names = [];

    /// <summary>The file name, or title, an identified document last had: what is left to call it once it is closed.</summary>
    internal string? NameOf(Guid identity) => _names.GetValueOrDefault(identity);
    private bool _disposed;

    internal UiDocument Identify(ModelDoc2 doc)
    {
        CheckThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
        var unknown = Marshal.GetIUnknownForObject(doc);
        try
        {
            if (!_identities.TryGetValue(unknown, out var identity))
            {
                identity = Guid.NewGuid();
                // Keep the COM identity alive to prevent address reuse. Actual open membership
                // must still be read from SolidWorks; a held pointer does not establish it.
                _identities.Add(unknown, identity);
                unknown = 0;
            }
            var seen = new UiDocument(doc.GetPathName(), doc.GetTitle(), identity);
            _names[identity] = seen.Path.Length != 0 ? System.IO.Path.GetFileName(seen.Path) : seen.Title;
            return seen;
        }
        finally
        {
            if (unknown != 0)
                Marshal.Release(unknown);
        }
    }

    internal UiDocument? Active(ISldWorks app)
    {
        var active = app.ActiveDoc;
        try { return active is ModelDoc2 model ? Identify(model) : null; }
        finally { ComObjects.Release(active); }
    }

    internal UiDocument[] Inventory(ISldWorks app)
    {
        using var reads = JobCommandScope.Reads();
        var open = ComObjects.AsArray(app.GetDocuments());
        try
        {
            return open.Select(item =>
            {
                JobCommandScope.Between();
                return item is ModelDoc2 doc ? Identify(doc) :
                    throw new InvalidOperationException("The worker could not identify an open document.");
            }).ToArray();
        }
        finally
        {
            foreach (var item in open)
                ComObjects.Release(item);
        }
    }

    public void Dispose()
    {
        CheckThread();
        foreach (var unknown in _identities.Keys)
            Marshal.Release(unknown);
        _identities.Clear();
        _disposed = true;
    }

    private void CheckThread()
    {
        if (_thread != System.Environment.CurrentManagedThreadId || Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("The document identity scope belongs on the worker STA.");
    }
}
