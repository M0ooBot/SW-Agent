using System.Reflection;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;

namespace SwAgent.Spikes.Spike14;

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

/// <summary>
/// A sink for every application event that handles none: it reports each call and answers S_OK with the result untouched, or
/// DISP_E_MEMBERNOTFOUND. Unlike a .NET event subscription, what arrives is visible.
/// </summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class RawSink(int reply, Action<int, string> received) : IRawDispatch, ICustomQueryInterface
{
    /// <summary>DISP_E_MEMBERNOTFOUND.</summary>
    public const int MemberNotFound = unchecked((int)0x80020003);

    private static readonly Guid Events = typeof(DSldWorksEvents).GUID;
    private static readonly Dictionary<int, string> Names = typeof(DSldWorksEvents).GetMethods()
        .ToDictionary(method => method.GetCustomAttribute<DispIdAttribute>()!.Value, method => method.Name);

    CustomQueryInterfaceResult ICustomQueryInterface.GetInterface(ref Guid iid, out nint ppv)
    {
        ppv = 0;
        if (iid != Events && iid != typeof(IRawDispatch).GUID)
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
        received(dispId, Names.GetValueOrDefault(dispId, "?"));
        return reply;
    }
}
