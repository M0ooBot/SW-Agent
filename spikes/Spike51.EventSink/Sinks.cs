using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using SolidWorks.Interop.sldworks;
using SwAgent.Spikes;

namespace SwAgent.Spikes.Spike51;

/// <summary>IDispatch as a vtable, so a managed sink can answer any dispinterface by DISPID.</summary>
[ComImport]
[Guid("00020400-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IRawDispatch
{
    [PreserveSig] int GetTypeInfoCount(out uint count);
    [PreserveSig] int GetTypeInfo(uint index, uint lcid, out IntPtr info);
    [PreserveSig] int GetIDsOfNames(ref Guid riid, IntPtr names, uint count, uint lcid, IntPtr ids);
    [PreserveSig] int Invoke(int dispId, ref Guid riid, uint lcid, ushort flags, IntPtr parameters, IntPtr result, IntPtr exception, IntPtr argumentError);
}

/// <summary>What the matrix counts: every callback by event name, with the thread it arrived on.</summary>
public sealed class Tally(JsonLog log, int staThread)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _threads = new(StringComparer.Ordinal);

    public int Hit(string name)
    {
        lock (_gate)
        {
            _counts[name] = _counts.GetValueOrDefault(name) + 1;
            _threads.Add(System.Environment.CurrentManagedThreadId == staThread ? "sta" : "other:" + System.Environment.CurrentManagedThreadId);
        }
        return 0;
    }

    public object Snapshot()
    {
        lock (_gate) return new { counts = new Dictionary<string, int>(_counts), threads = _threads.ToArray() };
    }

    public void Note(string what, object detail) => log.Event("sink." + what, detail);
}

/// <summary>The document event interfaces and DISPIDs, read from the interop's dispinterfaces.</summary>
public static class DocEvents
{
    public static readonly string[] Common =
    [
        "ModifyNotify", "DimensionChangeNotify", "ActiveConfigChangePostNotify", "UndoPostNotify", "RedoPostNotify",
        "ChangeCustomPropertyNotify", "AddCustomPropertyNotify", "DeleteCustomPropertyNotify", "RenameItemNotify",
        "AddItemNotify", "DeleteItemNotify", "FileSavePostNotify", "NewSelectionNotify", "DestroyNotify2",
    ];

    public static Type Interface(ModelDoc2 doc) => doc switch
    {
        IPartDoc => typeof(DPartDocEvents),
        IAssemblyDoc => typeof(DAssemblyDocEvents),
        IDrawingDoc => typeof(DDrawingDocEvents),
        _ => throw new ArgumentException("Not a part, assembly or drawing."),
    };

    /// <summary>The names ReadSessionNotices.Track subscribes for this document type.</summary>
    public static string[] Names(ModelDoc2 doc) => doc is AssemblyDoc ? [.. Common, "ComponentConfigurationChangeNotify"] : Common;

    public static int DispId(Type dispinterface, string name) =>
        (dispinterface.GetMethod(name) ?? throw new MissingMethodException(dispinterface.Name, name))
            .GetCustomAttribute<DispIdAttribute>()?.Value ?? throw new InvalidOperationException($"{dispinterface.Name}.{name} has no DISPID.");

    /// <summary>The interop's own delegate type for an event (DAssemblyDocEvents_ModifyNotifyEventHandler, ...).</summary>
    public static Type DelegateType(Type dispinterface, string name) =>
        dispinterface.Assembly.GetType($"{dispinterface.FullName}_{name}EventHandler")
        ?? throw new TypeLoadException($"{dispinterface.FullName}_{name}EventHandler");

    /// <summary>A delegate of the interop's type for the event that only counts the call.</summary>
    public static Delegate Counter(Type dispinterface, string name, Tally tally)
    {
        var type = DelegateType(dispinterface, name);
        var invoke = type.GetMethod("Invoke")!;
        var parameters = invoke.GetParameters().Select(p => System.Linq.Expressions.Expression.Parameter(p.ParameterType, p.Name)).ToArray();
        var call = System.Linq.Expressions.Expression.Call(System.Linq.Expressions.Expression.Constant(tally),
            typeof(Tally).GetMethod(nameof(Tally.Hit))!, System.Linq.Expressions.Expression.Constant(name));
        return System.Linq.Expressions.Expression.Lambda(type, call, parameters).Compile();
    }
}

/// <summary>A subscription the matrix can undo, with how many connection-point Advise calls it made.</summary>
public sealed record Subscription(string Variant, int Advises, Action Undo);

/// <summary>One raw connection-point sink: one Advise, every DISPID in the table, any marshaling.</summary>
public class RawSink : IRawDispatch, ICustomQueryInterface
{
    private const int S_OK = 0;
    private const int E_NOTIMPL = unchecked((int)0x80004001);
    private readonly Guid _source;
    private readonly Dictionary<int, string> _names;
    private readonly Tally _tally;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private IConnectionPoint? _point;
    private int _cookie;

    public RawSink(Type dispinterface, IEnumerable<string> names, Tally tally)
    {
        _source = dispinterface.GUID;
        _names = names.ToDictionary(n => DocEvents.DispId(dispinterface, n), n => n);
        _tally = tally;
    }

    public void Advise(object source)
    {
        var iid = _source;
        ((IConnectionPointContainer)source).FindConnectionPoint(ref iid, out var point);
        _point = point ?? throw new InvalidOperationException("No connection point.");
        point.Advise(this, out _cookie);
    }

    public void Unadvise()
    {
        _point?.Unadvise(_cookie);
        if (_point is not null) Marshal.ReleaseComObject(_point);
        _point = null;
    }

    CustomQueryInterfaceResult ICustomQueryInterface.GetInterface(ref Guid iid, out IntPtr ppv)
    {
        ppv = IntPtr.Zero;
        _tally.Note("qi", new { iid, ms = _clock.Elapsed.TotalMilliseconds, thread = System.Environment.CurrentManagedThreadId });
        if (iid == _source || iid == typeof(IRawDispatch).GUID)
        {
            ppv = Marshal.GetComInterfaceForObject(this, typeof(IRawDispatch), CustomQueryInterfaceMode.Ignore);
            return CustomQueryInterfaceResult.Handled;
        }
        return CustomQueryInterfaceResult.NotHandled;
    }

    public int GetTypeInfoCount(out uint count)
    {
        count = 0;
        _tally.Note("getTypeInfoCount", new { ms = _clock.Elapsed.TotalMilliseconds });
        return S_OK;
    }

    public int GetTypeInfo(uint index, uint lcid, out IntPtr info)
    {
        info = IntPtr.Zero;
        _tally.Note("getTypeInfo", new { ms = _clock.Elapsed.TotalMilliseconds });
        return E_NOTIMPL;
    }

    public int GetIDsOfNames(ref Guid riid, IntPtr names, uint count, uint lcid, IntPtr ids)
    {
        _tally.Note("getIDsOfNames", new { ms = _clock.Elapsed.TotalMilliseconds });
        return E_NOTIMPL;
    }

    public int Invoke(int dispId, ref Guid riid, uint lcid, ushort flags, IntPtr parameters, IntPtr result, IntPtr exception, IntPtr argumentError)
    {
        string name = _names.GetValueOrDefault(dispId) ?? "dispid:" + dispId;
        _tally.Hit(name);
        if (result != IntPtr.Zero) Marshal.GetNativeVariantForObject(0, result);
        return S_OK;
    }
}

/// <summary>The same sink, marshaled by OLE back to the subscribing STA (as AssemblyRebuildStaSink is).</summary>
public sealed class StaRawSink : StandardOleMarshalObject, IRawDispatch, ICustomQueryInterface
{
    private readonly RawSink _inner;
    private readonly Guid _source;

    public StaRawSink(Type dispinterface, IEnumerable<string> names, Tally tally)
    {
        _inner = new RawSink(dispinterface, names, tally);
        _source = dispinterface.GUID;
    }

    private IConnectionPoint? _point;
    private int _cookie;

    public void Advise(object source)
    {
        var iid = _source;
        ((IConnectionPointContainer)source).FindConnectionPoint(ref iid, out var point);
        _point = point ?? throw new InvalidOperationException("No connection point.");
        point.Advise(this, out _cookie);
    }

    public void Unadvise()
    {
        _point?.Unadvise(_cookie);
        if (_point is not null) Marshal.ReleaseComObject(_point);
        _point = null;
    }

    CustomQueryInterfaceResult ICustomQueryInterface.GetInterface(ref Guid iid, out IntPtr ppv)
    {
        ppv = IntPtr.Zero;
        if (iid == _source || iid == typeof(IRawDispatch).GUID)
        {
            ppv = Marshal.GetComInterfaceForObject(this, typeof(IRawDispatch), CustomQueryInterfaceMode.Ignore);
            return CustomQueryInterfaceResult.Handled;
        }
        return CustomQueryInterfaceResult.NotHandled;
    }

    public int GetTypeInfoCount(out uint count) => _inner.GetTypeInfoCount(out count);
    public int GetTypeInfo(uint index, uint lcid, out IntPtr info) => _inner.GetTypeInfo(index, lcid, out info);
    public int GetIDsOfNames(ref Guid riid, IntPtr names, uint count, uint lcid, IntPtr ids) => _inner.GetIDsOfNames(ref riid, names, count, lcid, ids);
    public int Invoke(int dispId, ref Guid riid, uint lcid, ushort flags, IntPtr parameters, IntPtr result, IntPtr exception, IntPtr argumentError) =>
        _inner.Invoke(dispId, ref riid, lcid, flags, parameters, result, exception, argumentError);
}

/// <summary>The subscription variants of the matrix.</summary>
public static class Variants
{
    public static readonly string[] All =
        ["interop15", "static15", "partcast", "partcast+interop15", "partcast+product", "partcast+interop1", "product+sta1", "rawfcp", "rawfcp-assembly", "rawfcp-own", "interop2", "interop1", "helper15", "agile15", "sta15", "agile15+sta1", "agile15x2", "helper15+sta1", "product"];

    public static Subscription Subscribe(string variant, ModelDoc2 doc, Tally tally)
    {
        var itf = DocEvents.Interface(doc);
        var names = DocEvents.Names(doc);
        switch (variant)
        {
            case "interop15": return Interop(variant, doc, itf, names, tally);
            case "static15": return Static(variant, (DAssemblyDocEvents_Event)doc);
            // ReadSessionNotices.Track and Spike11 test "case DPartDocEvents_Event" first: on a COM object the runtime
            // answers that cast with IConnectionPointContainer.FindConnectionPoint(DPartDocEvents), even on an assembly.
            case "partcast": return PartCast(variant, doc, null, tally);
            case "partcast+interop15": return PartCast(variant, doc, () => Interop(variant, doc, itf, names, tally), tally);
            case "partcast+interop1": return PartCast(variant, doc, () => Interop(variant, doc, itf, ["ModifyNotify"], tally), tally);
            case "partcast+product": return PartCast(variant, doc, () => ProductVariant.Subscribe(doc, tally), tally);
            // FindConnectionPoint called directly, with no CLR cast: the part event interface (not sourced by an assembly
            // or a drawing), the assembly event interface, or the document's own (the control).
            case "rawfcp": return RawFind(variant, doc, typeof(DPartDocEvents), tally);
            case "rawfcp-assembly": return RawFind(variant, doc, typeof(DAssemblyDocEvents), tally);
            case "rawfcp-own": return RawFind(variant, doc, itf, tally);
            case "product+sta1":
            {
                // The worker's shared sink plus AssemblyRebuildSubscription's own STA sink: two Advises on one assembly.
                var shared = ProductVariant.Subscribe(doc, tally);
                var rebuild = new StaRawSink(itf, ["RegenPostNotify2"], tally);
                rebuild.Advise(doc);
                return new(variant, 2, () => { rebuild.Unadvise(); shared.Undo(); });
            }
            case "interop2": return Interop(variant, doc, itf, ["ModifyNotify", "DestroyNotify2"], tally);
            case "interop1": return Interop(variant, doc, itf, ["ModifyNotify"], tally);
            case "helper15": return Helper(variant, doc, itf, names, tally);
            case "agile15": return Agile(variant, doc, itf, names, tally);
            case "sta15":
            {
                var sink = new StaRawSink(itf, names, tally);
                sink.Advise(doc);
                return new(variant, 1, sink.Unadvise);
            }
            case "agile15x2":
            {
                var a = Agile(variant, doc, itf, names, tally);
                var b = Agile(variant, doc, itf, ["ModifyNotify"], tally);
                return new(variant, 2, () => { b.Undo(); a.Undo(); });
            }
            case "agile15+sta1":
            case "helper15+sta1":
            {
                var a = variant.StartsWith("agile", StringComparison.Ordinal) ? Agile(variant, doc, itf, names, tally) : Helper(variant, doc, itf, names, tally);
                // AssemblyRebuildSubscription's shape: a second, STA-marshaled sink for one event.
                string one = doc is AssemblyDoc ? "RegenPostNotify2" : "RegenPostNotify2";
                var sink = new StaRawSink(itf, [one], tally);
                sink.Advise(doc);
                return new(variant, 2, () => { sink.Unadvise(); a.Undo(); });
            }
            case "product":
                return ProductVariant.Subscribe(doc, tally);
            default: throw new ArgumentException($"Unknown variant {variant}.");
        }
    }

    private static Subscription Interop(string variant, ModelDoc2 doc, Type itf, string[] names, Tally tally)
    {
        // The interop's own event interface (DAssemblyDocEvents_Event, ...): each += is one Advise.
        var events = itf.Assembly.GetType(itf.FullName + "_Event")!;
        var undo = new List<Action>();
        foreach (var name in names)
        {
            var info = events.GetEvent(name)!;
            var handler = DocEvents.Counter(itf, name, tally);
            info.AddEventHandler(doc, handler);
            undo.Add(() => info.RemoveEventHandler(doc, handler));
        }
        return new(variant, names.Length, () => { for (int i = undo.Count - 1; i >= 0; i--) undo[i](); });
    }

    /// <summary>Spike11 Fixture26.Subscribe's assembly case, verbatim: compiled += of typed lambdas.</summary>
    private static Subscription Static(string variant, DAssemblyDocEvents_Event e)
    {
        var detach = new List<Action>();
        void Add(Action attach, Action remove) { attach(); detach.Add(remove); }
        DAssemblyDocEvents_ModifyNotifyEventHandler m = () => 0;
        DAssemblyDocEvents_DimensionChangeNotifyEventHandler d = _ => 0;
        DAssemblyDocEvents_ActiveConfigChangePostNotifyEventHandler c = () => 0;
        DAssemblyDocEvents_UndoPostNotifyEventHandler u = () => 0;
        DAssemblyDocEvents_RedoPostNotifyEventHandler r = () => 0;
        DAssemblyDocEvents_ChangeCustomPropertyNotifyEventHandler cp = (_, _, _, _, _) => 0;
        DAssemblyDocEvents_AddCustomPropertyNotifyEventHandler ap = (_, _, _, _) => 0;
        DAssemblyDocEvents_DeleteCustomPropertyNotifyEventHandler dp = (_, _, _, _) => 0;
        DAssemblyDocEvents_RenameItemNotifyEventHandler ri = (_, _, _) => 0;
        DAssemblyDocEvents_AddItemNotifyEventHandler ai = (_, _) => 0;
        DAssemblyDocEvents_DeleteItemNotifyEventHandler di = (_, _) => 0;
        DAssemblyDocEvents_FileSavePostNotifyEventHandler s = (_, _) => 0;
        DAssemblyDocEvents_NewSelectionNotifyEventHandler ns = () => 0;
        DAssemblyDocEvents_DestroyNotify2EventHandler de = _ => 0;
        DAssemblyDocEvents_ComponentConfigurationChangeNotifyEventHandler cc = (_, _, _) => 0;
        Add(() => e.ModifyNotify += m, () => e.ModifyNotify -= m);
        Add(() => e.DimensionChangeNotify += d, () => e.DimensionChangeNotify -= d);
        Add(() => e.ActiveConfigChangePostNotify += c, () => e.ActiveConfigChangePostNotify -= c);
        Add(() => e.UndoPostNotify += u, () => e.UndoPostNotify -= u);
        Add(() => e.RedoPostNotify += r, () => e.RedoPostNotify -= r);
        Add(() => e.ChangeCustomPropertyNotify += cp, () => e.ChangeCustomPropertyNotify -= cp);
        Add(() => e.AddCustomPropertyNotify += ap, () => e.AddCustomPropertyNotify -= ap);
        Add(() => e.DeleteCustomPropertyNotify += dp, () => e.DeleteCustomPropertyNotify -= dp);
        Add(() => e.RenameItemNotify += ri, () => e.RenameItemNotify -= ri);
        Add(() => e.AddItemNotify += ai, () => e.AddItemNotify -= ai);
        Add(() => e.DeleteItemNotify += di, () => e.DeleteItemNotify -= di);
        Add(() => e.FileSavePostNotify += s, () => e.FileSavePostNotify -= s);
        Add(() => e.NewSelectionNotify += ns, () => e.NewSelectionNotify -= ns);
        Add(() => e.DestroyNotify2 += de, () => e.DestroyNotify2 -= de);
        Add(() => e.ComponentConfigurationChangeNotify += cc, () => e.ComponentConfigurationChangeNotify -= cc);
        return new(variant, detach.Count, () => { for (int i = detach.Count - 1; i >= 0; i--) detach[i](); });
    }

    private static Subscription RawFind(string variant, ModelDoc2 doc, Type asked, Tally tally)
    {
        var iid = asked.GUID;
        var clock = Stopwatch.StartNew();
        int hr = 0;
        bool found = false;
        try
        {
            ((IConnectionPointContainer)doc).FindConnectionPoint(ref iid, out var point);
            found = point is not null;
            if (point is not null) Marshal.ReleaseComObject(point);
        }
        catch (COMException error) { hr = error.HResult; }
        tally.Note("rawfcp", new { asked = asked.Name, found, hr = $"0x{hr:X8}", ms = clock.Elapsed.TotalMilliseconds });
        return new(variant, 0, () => { });
    }

    private static Subscription PartCast(string variant, ModelDoc2 doc, Func<Subscription>? then, Tally tally)
    {
        var clock = Stopwatch.StartNew();
        bool isPart = doc is DPartDocEvents_Event;
        bool isAssembly = doc is DAssemblyDocEvents_Event;
        tally.Note("partcast", new { isPart, isAssembly, ms = clock.Elapsed.TotalMilliseconds });
        var inner = then?.Invoke();
        return new(variant, inner?.Advises ?? 0, inner?.Undo ?? (() => { }));
    }

    private static Subscription Helper(string variant, ModelDoc2 doc, Type itf, string[] names, Tally tally)
    {
        // The runtime's multiplexing sink: one ComEventsSink (one Advise) per RCW and event interface.
        var undo = new List<Action>();
        foreach (var name in names)
        {
            int dispId = DocEvents.DispId(itf, name);
            var handler = DocEvents.Counter(itf, name, tally);
            ComEventsHelper.Combine(doc, itf.GUID, dispId, handler);
            undo.Add(() => ComEventsHelper.Remove(doc, itf.GUID, dispId, handler));
        }
        return new(variant, 1, () => { for (int i = undo.Count - 1; i >= 0; i--) undo[i](); });
    }

    private static Subscription Agile(string variant, ModelDoc2 doc, Type itf, string[] names, Tally tally)
    {
        var sink = new RawSink(itf, names, tally);
        sink.Advise(doc);
        return new(variant, 1, sink.Unadvise);
    }
}
