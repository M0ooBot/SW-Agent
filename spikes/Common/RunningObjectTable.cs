using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using static SwAgent.Spikes.NativeMethods;

namespace SwAgent.Spikes;

/// <summary>
/// The Running Object Table, read for SolidWorks' per-process moniker <c>SolidWorks_PID_&lt;pid&gt;</c>. No ProgID
/// and no "first match" (DESIGN.md §7.2): only the exact moniker of one PID is ever bound. Call on an STA.
/// </summary>
public static class RunningObjectTable
{
    public const string MonikerPrefix = "SolidWorks_PID_";

    public static string MonikerName(int pid) => MonikerPrefix + pid.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Display names of every SolidWorks moniker in the table (nothing is bound).</summary>
    public static IReadOnlyList<string> SolidWorksMonikers()
    {
        var names = new List<string>();
        Walk(name =>
        {
            if (Normalise(name).StartsWith(MonikerPrefix, StringComparison.OrdinalIgnoreCase)) names.Add(name);
            return false;
        }, out _);
        return names;
    }

    /// <summary>Whether <c>SolidWorks_PID_&lt;pid&gt;</c> is in the table, by name only (nothing is bound).</summary>
    public static bool IsRegistered(int pid) =>
        SolidWorksMonikers().Any(n => string.Equals(Normalise(n), MonikerName(pid), StringComparison.OrdinalIgnoreCase));

    /// <summary>The object registered under exactly <c>SolidWorks_PID_&lt;pid&gt;</c>, or null. The caller owns it.</summary>
    public static object? TryGet(int pid)
    {
        string wanted = MonikerName(pid);
        Walk(name => string.Equals(Normalise(name), wanted, StringComparison.OrdinalIgnoreCase), out object? found);
        return found;
    }

    /// <summary>Item monikers display as "!name"; compare without the delimiter.</summary>
    private static string Normalise(string displayName) => displayName.TrimStart('!');

    /// <summary>Walks the table; binds (and returns) only the first entry <paramref name="bind"/> accepts.</summary>
    private static void Walk(Func<string, bool> bind, out object? found)
    {
        found = null;
        Marshal.ThrowExceptionForHR(GetRunningObjectTable(0, out var rot));
        Marshal.ThrowExceptionForHR(CreateBindCtx(0, out var ctx));
        rot.EnumRunning(out var monikers);
        var one = new IMoniker[1];
        try
        {
            while (monikers.Next(1, one, IntPtr.Zero) == 0)
            {
                var moniker = one[0];
                try
                {
                    string name;
                    try { moniker.GetDisplayName(ctx, null, out name); }
                    catch (COMException) { continue; }
                    if (!bind(name)) continue;
                    if (rot.GetObject(moniker, out object obj) == 0 && obj is not null)
                    {
                        found = obj;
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
            Marshal.ReleaseComObject(monikers);
            Marshal.ReleaseComObject(ctx);
            Marshal.ReleaseComObject(rot);
        }
    }
}
