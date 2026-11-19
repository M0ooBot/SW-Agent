using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using static SwAgent.Host.Interop.NativeMethods;

namespace SwAgent.Host.Connection;

/// <summary>
/// The Running Object Table, read for SolidWorks' monikers only (DESIGN.md §7.2): no ProgID, no
/// "first match", no launch. Ported from SW File Manager's <c>ComActivation</c>, with an
/// enumerate-all read (ranking needs every instance) and a bind of exactly one process's moniker.
/// Only matching monikers are ever bound, so unrelated entries are never materialised.
/// <see cref="SolidWorksEntries"/> reads display names only and may be called on any thread (the
/// instances scan calls it on its own MTA thread); <see cref="TryBind"/> is called on the STA thread
/// only, since the object it binds belongs to the calling apartment.
/// </summary>
internal static class RunningObjectTable
{
    /// <summary>One SolidWorks moniker in the table.</summary>
    /// <param name="Pid">The process id it names.</param>
    /// <param name="DisplayName">Its display name as the table gave it (logged: with or without <c>!</c>).</param>
    internal readonly record struct Entry(int Pid, string DisplayName);

    /// <summary>Every SolidWorks moniker in the table, by name only: nothing is bound.</summary>
    /// <returns>The entries, in table order, one per process id.</returns>
    public static IReadOnlyList<Entry> SolidWorksEntries()
    {
        var entries = new List<Entry>();
        Walk(name =>
        {
            if (RotMonikers.TryParsePid(name, out var pid) && entries.TrueForAll(e => e.Pid != pid))
                entries.Add(new Entry(pid, name));
            return false;
        }, out _);
        return entries;
    }

    /// <summary>The object registered as exactly <c>SolidWorks_PID_&lt;pid&gt;</c>, or null. The caller owns it and must release it.</summary>
    /// <param name="pid">The process id.</param>
    /// <returns>The bound object, or null when that moniker is not in the table.</returns>
    public static object? TryBind(int pid)
    {
        Walk(name => RotMonikers.TryParsePid(name, out var found) && found == pid, out var bound);
        return bound;
    }

    /// <summary>Walks the table; binds and returns only the first entry <paramref name="bind"/> accepts.</summary>
    private static void Walk(Func<string, bool> bind, out object? found)
    {
        found = null;
        Marshal.ThrowExceptionForHR(GetRunningObjectTable(0, out var table));
        IBindCtx? context = null;
        IEnumMoniker? monikers = null;
        try
        {
            Marshal.ThrowExceptionForHR(CreateBindCtx(0, out context));
            table.EnumRunning(out monikers);
            var one = new IMoniker[1];
            while (monikers.Next(1, one, 0) == 0)
            {
                var moniker = one[0];
                try
                {
                    string name;
                    try
                    {
                        moniker.GetDisplayName(context, null, out name);
                    }
                    catch (COMException)
                    {
                        continue; // an entry that will not name itself is not ours
                    }
                    if (!bind(name))
                        continue;
                    if (table.GetObject(moniker, out var bound) == 0 && bound is not null)
                    {
                        found = bound;
                        return;
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(moniker);
                }
            }
        }
        finally
        {
            if (monikers is not null)
                Marshal.ReleaseComObject(monikers);
            if (context is not null)
                Marshal.ReleaseComObject(context);
            Marshal.ReleaseComObject(table);
        }
    }
}
