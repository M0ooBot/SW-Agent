using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using SolidWorks.Interop.sldworks;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

// The default interop event helper uses the CLR's free-threaded COM marshaler. A SolidWorks
// callback can then arrive on an RPC thread where it cannot read the worker's STA-owned RCWs.
// So this sink stays outside SolidWorksEvents (whose shared sink is agile): a second Advise on the
// assembly, which is safe (docs/spikes/51-assembly-event-crash.md).
internal sealed class AssemblyRebuildSubscription : IDisposable
{
    private IConnectionPoint? _connection;
    private readonly int _cookie;
    private readonly AssemblyRebuildStaSink _sink;

    internal AssemblyRebuildSubscription(ModelDoc2 model, Func<object?, int> callback)
    {
        var eventInterface = typeof(DAssemblyDocEvents).GUID;
        ((IConnectionPointContainer)model).FindConnectionPoint(ref eventInterface, out var connection);
        if (connection is null)
            throw new IOException("SolidWorks did not expose the assembly rebuild notification connection point.");
        _sink = new(callback);
        try
        {
            connection.Advise(_sink, out _cookie);
            _connection = connection;
        }
        catch
        {
            _sink.Deactivate();
            ComObjects.Release(connection);
            throw;
        }
    }

    public void Dispose()
    {
        var connection = _connection;
        if (connection is null) return;
        _connection = null;
        _sink.Deactivate();
        try { connection.Unadvise(_cookie); }
        catch (COMException error) { throw new IOException("SolidWorks could not detach the assembly rebuild notification sink.", error); }
        finally { ComObjects.Release(connection); }
    }
}

/// <summary>The native assembly rebuild notification's dispatch contract.</summary>
[ComVisible(true)]
[Guid("83A33D35-37C5-11CE-BFD4-00400513BB57")]
[InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IAssemblyRebuildDispatch
{
    /// <summary>Post-notifies on the sink's owning STA after SolidWorks resolves an assembly rebuild.</summary>
    [DispId(81)]
    [PreserveSig]
    int RegenPostNotify2([MarshalAs(UnmanagedType.IDispatch)] object? stopFeature);
}

/// <summary>COM-visible sink marshaled by OLE back to the assembly worker's STA.</summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
[ComDefaultInterface(typeof(IAssemblyRebuildDispatch))]
public sealed class AssemblyRebuildStaSink : StandardOleMarshalObject, IAssemblyRebuildDispatch
{
    private Func<object?, int>? _callback;

    internal AssemblyRebuildStaSink(Func<object?, int> callback) => _callback = callback;

    /// <inheritdoc/>
    public int RegenPostNotify2(object? stopFeature) => Volatile.Read(ref _callback)?.Invoke(stopFeature) ?? 0;

    internal void Deactivate() => Interlocked.Exchange(ref _callback, null);
}
