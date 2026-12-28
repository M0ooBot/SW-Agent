using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using SolidWorks.Interop.sldworks;

namespace SwAgent.Spikes.Spike16;

/// <summary>IDispatch as a plain vtable, as SW-Agent's own sink declares it (SwAgent.Host/Interop/SolidWorksEvents.cs).</summary>
[ComImport]
[Guid("00020400-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IRawDispatch
{
    /// <summary>IDispatch::GetTypeInfoCount.</summary>
    [PreserveSig]
    int GetTypeInfoCount(out uint count);

    /// <summary>IDispatch::GetTypeInfo.</summary>
    [PreserveSig]
    int GetTypeInfo(uint index, uint locale, out nint typeInfo);

    /// <summary>IDispatch::GetIDsOfNames.</summary>
    [PreserveSig]
    int GetIDsOfNames(ref Guid riid, nint names, uint count, uint locale, nint dispIds);

    /// <summary>IDispatch::Invoke: one SolidWorks event.</summary>
    [PreserveSig]
    int Invoke(int dispId, ref Guid riid, uint locale, ushort flags, nint parameters, nint result, nint exception, nint argumentError);
}

/// <summary>What a sink answers a save's pre-notification with: the value it writes (null: the result is left untouched) and the
/// HRESULT it returns.</summary>
public sealed record Answer(int? Value, int HResult);

/// <summary>A document's connection-point sink: reports the save notifications and answers the two pre-notifications.</summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class SaveSink : IRawDispatch, ICustomQueryInterface
{
    private readonly Type _events;
    private readonly Answer _answer;
    private readonly Action<string, object?[]> _heard;
    private readonly Dictionary<int, string> _names;
    private IConnectionPoint? _point;
    private int _cookie;

    private SaveSink(Type events, Answer answer, Action<string, object?[]> heard)
    {
        (_events, _answer, _heard) = (events, answer, heard);
        _names = events.GetMethods().ToDictionary(method => method.GetCustomAttribute<DispIdAttribute>()!.Value, method => method.Name);
    }

    public static SaveSink Advise(ModelDoc2 model, Answer answer, Action<string, object?[]> heard)
    {
        var events = model is IAssemblyDoc ? typeof(DAssemblyDocEvents) : model is IDrawingDoc ? typeof(DDrawingDocEvents) : typeof(DPartDocEvents);
        var sink = new SaveSink(events, answer, heard);
        var iid = events.GUID;
        ((IConnectionPointContainer)model).FindConnectionPoint(ref iid, out sink._point);
        sink._point!.Advise(sink, out sink._cookie);
        return sink;
    }

    public void Unadvise()
    {
        try { _point?.Unadvise(_cookie); }
        catch (COMException) { } // the document is gone
        _point = null;
    }

    CustomQueryInterfaceResult ICustomQueryInterface.GetInterface(ref Guid iid, out nint ppv)
    {
        ppv = 0;
        if (iid != _events.GUID && iid != typeof(IRawDispatch).GUID)
            return CustomQueryInterfaceResult.NotHandled;
        ppv = Marshal.GetComInterfaceForObject(this, typeof(IRawDispatch), CustomQueryInterfaceMode.Ignore);
        return CustomQueryInterfaceResult.Handled;
    }

    /// <inheritdoc/>
    public int GetTypeInfoCount(out uint count)
    {
        count = 0;
        return 0;
    }

    /// <inheritdoc/>
    public int GetTypeInfo(uint index, uint locale, out nint typeInfo)
    {
        typeInfo = 0;
        return unchecked((int)0x80004001);
    }

    /// <inheritdoc/>
    public int GetIDsOfNames(ref Guid riid, nint names, uint count, uint locale, nint dispIds) => unchecked((int)0x80004001);

    /// <inheritdoc/>
    public int Invoke(int dispId, ref Guid riid, uint locale, ushort flags, nint parameters, nint result, nint exception, nint argumentError)
    {
        var name = _names.GetValueOrDefault(dispId, "?");
        if (!name.StartsWith("FileSave", StringComparison.Ordinal))
            return 0;
        var pre = name is "FileSaveNotify" or "FileSaveAsNotify" or "FileSaveAsNotify2";
        _heard(name, Arguments(parameters));
        if (!pre)
            return 0;
        if (_answer.Value is { } value && result != 0)
            Marshal.GetNativeVariantForObject(value, result);
        return _answer.HResult;
    }

    private static object?[] Arguments(nint parameters)
    {
        if (parameters == 0)
            return [];
        var dispatch = Marshal.PtrToStructure<DISPPARAMS>(parameters);
        if (dispatch.cArgs == 0)
            return [];
        var values = Marshal.GetObjectsForNativeVariants(dispatch.rgvarg, dispatch.cArgs);
        Array.Reverse(values);
        return values;
    }
}
