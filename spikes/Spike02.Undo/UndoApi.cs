using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Runtime.InteropServices.ComTypes;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;

namespace SwAgent.Spikes.Spike02;

/// <summary>
/// Every route the API offers to the undo list (SPEC/00 spike 2: "needs verification"), found three ways and logged:
/// the interop assembly the spike is built against (2024), by reflection (no SolidWorks needed); the interop of a newer
/// install (2026's <c>api\redist</c>), reflected in an isolated load context, since the running 2026's type information
/// could not be read in the first run; and the running SolidWorks' own type information (<c>IDispatch.GetTypeInfo</c>)
/// for the application, a part, and its extension. Each lists the members whose names mention undo, redo or history.
/// </summary>
internal static partial class UndoApi
{
    [GeneratedRegex("undo|redo|history", RegexOptions.IgnoreCase)]
    private static partial Regex Pattern();

    /// <summary>The interfaces whose new members (against the build target's interop) are listed in full: where an
    /// undo-list reader would live.</summary>
    private static readonly string[] Watched = ["ISldWorks", "IModelDoc2", "IModelDocExtension", "IFeatureManager"];

    /// <summary>Interface members and delegate types of the referenced interop assembly whose names match.</summary>
    public static object Interop() => Describe(typeof(ISldWorks).Assembly).Report;

    /// <summary>SolidWorks 2026's redist folder (the test target's own interop).</summary>
    public static string Redist2026 => Path.Combine(SwInstalls.InstallDir(SwVersion.Sw2026), "api", "redist");

    /// <summary>
    /// The same search over the interop in another install's <c>api\redist</c> folder (SolidWorks 2026's, say), loaded
    /// into its own collectible load context so it never meets the 2024 interop the spike runs on; plus every member of
    /// the <see cref="Watched"/> interfaces that it has and the referenced interop has not. No SolidWorks needed.
    /// </summary>
    public static object InteropAt(string redistFolder)
    {
        string path = Path.Combine(redistFolder, "SolidWorks.Interop.sldworks.dll");
        if (!File.Exists(path)) return new { path, error = "not found" };
        var context = new RedistLoadContext(redistFolder);
        try
        {
            var newer = Describe(context.LoadFromAssemblyPath(path));
            var older = Describe(typeof(ISldWorks).Assembly);
            return new
            {
                interop = newer.Report,
                comparedWith = typeof(ISldWorks).Assembly.FullName,
                matchingNotInComparedWith = newer.Matching.Except(older.Matching, StringComparer.Ordinal).ToList(),
                watchedMembersNotInComparedWith = Watched.ToDictionary(
                    name => name,
                    name => newer.Watched.GetValueOrDefault(name, []).Except(older.Watched.GetValueOrDefault(name, []), StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList()),
            };
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or ReflectionTypeLoadException)
        {
            return new { path, error = $"{ex.GetType().Name}: {ex.Message}" };
        }
        finally
        {
            context.Unload();
        }
    }

    private sealed record Described(object Report, IReadOnlyList<string> Matching, IReadOnlyDictionary<string, List<string>> Watched);

    private static Described Describe(Assembly assembly)
    {
        var members = new List<string>();
        var types = new List<string>();
        var unreadable = new List<string>();
        var watched = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        int interfaceMembers = 0;
        Type[] all;
        try { all = assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex)
        {
            // A type whose dependency cannot be loaded is skipped and named; the rest are still searched.
            all = ex.Types.OfType<Type>().ToArray();
            unreadable.AddRange(ex.LoaderExceptions.OfType<Exception>().Select(e => e.Message).Distinct(StringComparer.Ordinal));
        }
        foreach (var type in all.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            if (Pattern().IsMatch(type.Name)) types.Add(type.FullName ?? type.Name);
            if (!type.IsInterface) continue;
            List<string>? watchedList = null;
            if (Watched.Contains(type.Name, StringComparer.Ordinal)) watched[type.Name] = watchedList = [];
            foreach (var m in type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (m is MethodInfo { IsSpecialName: true }) continue;
                interfaceMembers++;
                string text = Signature(type, m);
                watchedList?.Add(text);
                if (Pattern().IsMatch(m.Name)) members.Add(text);
            }
        }
        var report = new { assembly = assembly.FullName, location = assembly.Location, interfaceMembers, unreadable, types, members };
        return new Described(report, members, watched);
    }

    /// <summary>"Type.Member(ParamType name, ...) : Return"; a member whose types cannot be resolved keeps its name.</summary>
    private static string Signature(Type type, MemberInfo m)
    {
        if (m is not MethodInfo mi) return $"{type.Name}.{m.Name} [{m.MemberType}]";
        try
        {
            return $"{type.Name}.{mi.Name}({string.Join(", ", mi.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"))}) : {mi.ReturnType.Name}";
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or TypeLoadException)
        {
            return $"{type.Name}.{mi.Name}(?)";
        }
    }

    /// <summary>Resolves an interop's references (swconst, ...) from its own redist folder first, so the newer interop
    /// is read against its own enums, not the 2024 ones the spike runs on.</summary>
    private sealed class RedistLoadContext(string folder) : AssemblyLoadContext($"interop {folder}", isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            string candidate = Path.Combine(folder, assemblyName.Name + ".dll");
            return File.Exists(candidate) ? LoadFromAssemblyPath(candidate) : null;
        }
    }

    /// <summary>The members of a live COM object's type information (and the interfaces it inherits) whose names
    /// match, with the total count so an empty match is visibly not an empty read. Call on the session's STA.</summary>
    public static object Runtime(object com, string label)
    {
        ArgumentNullException.ThrowIfNull(com);
        if (com is not IDispatchInfo dispatch) return new { label, error = "the object does not expose IDispatch" };
        int countHr = dispatch.GetTypeInfoCount(out uint count);
        // Locale neutral first, then US English, the user's and the system's default: an implementation may refuse
        // some of them (the first real run saw 0x8002802B and 0x8002000B with locale 0 alone).
        var tries = new List<string>();
        ITypeInfo? info = null;
        foreach (uint lcid in new uint[] { 0, 0x0409, 0x0400, 0x0800 })
        {
            int hr = dispatch.GetTypeInfo(0, lcid, out info);
            tries.Add($"lcid 0x{lcid:X4}: 0x{hr:X8}");
            if (hr == 0 && info is not null) break;
            Snap.Release(info);
            info = null;
        }
        if (info is null)
            return new { label, error = $"GetTypeInfoCount returned 0x{countHr:X8} (count {count}); GetTypeInfo: {string.Join("; ", tries)}" };
        var members = new List<string>();
        var interfaces = new List<string>();
        try { Walk(info, members, interfaces); }
        finally { Snap.Release(info); }
        var distinct = members.Distinct(StringComparer.Ordinal).ToList();
        return new { label, typeInfoCount = count, tries, interfaces, memberCount = distinct.Count, matching = distinct.Where(m => Pattern().IsMatch(m)).ToList() };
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
