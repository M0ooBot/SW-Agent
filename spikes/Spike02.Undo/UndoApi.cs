using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;

namespace SwAgent.Spikes.Spike02;

/// <summary>
/// Every route the API offers to the undo list (SPEC/00 spike 2: "needs verification"), found two ways and logged:
/// the interop assembly the spike is built against, by reflection (no SolidWorks needed), and the running SolidWorks'
/// own type information (<c>IDispatch.GetTypeInfo</c>) for the application, a part, and its extension, so members the
/// 2024 interop does not know are found too. Each lists the members whose names mention undo, redo or history.
/// </summary>
internal static partial class UndoApi
{
    [GeneratedRegex("undo|redo|history", RegexOptions.IgnoreCase)]
    private static partial Regex Pattern();

    /// <summary>Interface members and delegate types of the referenced interop assembly whose names match.</summary>
    public static object Interop()
    {
        var assembly = typeof(ISldWorks).Assembly;
        var members = new List<string>();
        var types = new List<string>();
        foreach (var type in assembly.GetTypes().OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            if (Pattern().IsMatch(type.Name)) types.Add(type.FullName ?? type.Name);
            if (!type.IsInterface) continue;
            foreach (var m in type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (!Pattern().IsMatch(m.Name) || m is MethodInfo { IsSpecialName: true }) continue;
                members.Add(m is MethodInfo mi
                    ? $"{type.Name}.{mi.Name}({string.Join(", ", mi.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"))}) : {mi.ReturnType.Name}"
                    : $"{type.Name}.{m.Name} [{m.MemberType}]");
            }
        }
        return new { assembly = assembly.FullName, location = assembly.Location, types, members };
    }

    /// <summary>The members of a live COM object's type information (and the interfaces it inherits) whose names
    /// match, with the total count so an empty match is visibly not an empty read. Call on the session's STA.</summary>
    public static object Runtime(object com, string label)
    {
        ArgumentNullException.ThrowIfNull(com);
        if (com is not IDispatchInfo dispatch) return new { label, error = "the object does not expose IDispatch" };
        int hr = dispatch.GetTypeInfo(0, 0, out var info);
        if (hr != 0 || info is null) return new { label, error = $"GetTypeInfo returned 0x{hr:X8}" };
        var members = new List<string>();
        var interfaces = new List<string>();
        try { Walk(info, members, interfaces); }
        finally { Snap.Release(info); }
        var distinct = members.Distinct(StringComparer.Ordinal).ToList();
        return new { label, interfaces, memberCount = distinct.Count, matching = distinct.Where(m => Pattern().IsMatch(m)).ToList() };
    }

    private static void Walk(ITypeInfo info, List<string> members, List<string> interfaces)
    {
        info.GetDocumentation(-1, out string name, out _, out _, out _);
        if (interfaces.Contains(name, StringComparer.Ordinal)) return;
        interfaces.Add(name);
        info.GetTypeAttr(out IntPtr pAttr);
        try
        {
            var attr = Marshal.PtrToStructure<TYPEATTR>(pAttr);
            for (int i = 0; i < attr.cFuncs; i++)
            {
                info.GetFuncDesc(i, out IntPtr pFunc);
                try
                {
                    var func = Marshal.PtrToStructure<FUNCDESC>(pFunc);
                    info.GetDocumentation(func.memid, out string member, out _, out _, out _);
                    string kind = func.invkind switch
                    {
                        INVOKEKIND.INVOKE_PROPERTYGET => " [get]",
                        INVOKEKIND.INVOKE_PROPERTYPUT or INVOKEKIND.INVOKE_PROPERTYPUTREF => " [put]",
                        _ => "()",
                    };
                    members.Add($"{name}.{member}{kind}");
                }
                finally { info.ReleaseFuncDesc(pFunc); }
            }
            for (int j = 0; j < attr.cImplTypes; j++)
            {
                info.GetRefTypeOfImplType(j, out int href);
                info.GetRefTypeInfo(href, out ITypeInfo inherited);
                try { Walk(inherited, members, interfaces); }
                finally { Snap.Release(inherited); }
            }
        }
        finally { info.ReleaseTypeAttr(pAttr); }
    }

    /// <summary>IDispatch's first two methods, enough to reach a live object's type information.</summary>
    [ComImport]
    [Guid("00020400-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDispatchInfo
    {
        [PreserveSig]
        int GetTypeInfoCount(out uint count);

        [PreserveSig]
        int GetTypeInfo(uint index, uint lcid, out ITypeInfo? info);
    }
}
