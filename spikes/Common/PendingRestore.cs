using System.Collections.Concurrent;

namespace SwAgent.Spikes;

/// <summary>
/// Settings a spike has changed in its SolidWorks right now and will give back (DocumentVisible during a hidden open,
/// CommandInProgress, a view's graphics updates, an input hold-off). Most are changed and given back inside one STA
/// work item, so the only way to leave one changed is to end the process meanwhile: the second Ctrl+C and process exit
/// call <see cref="WaitOrWarn"/>, which gives the work a moment to finish (it restores them itself) and otherwise warns
/// loudly, with the PID and what that SolidWorks will now do wrong (<see cref="Restore.WarnLoudly"/>).
/// </summary>
public static class PendingRestore
{
    private static readonly ConcurrentDictionary<string, (int Pid, string Consequence)> Pending = new(StringComparer.Ordinal);

    /// <summary>Called before <paramref name="what"/> is changed in SolidWorks <paramref name="pid"/>.</summary>
    public static void Begin(int pid, string what, string consequence) => Pending[what] = (pid, consequence);

    /// <summary>Called once <paramref name="what"/> is back, or once its failed restore has been retried and, if it
    /// still failed, warned about.</summary>
    public static void End(string what) => Pending.TryRemove(what, out _);

    /// <summary>Waits up to <paramref name="limit"/> for every pending restore to end; warns loudly about each that did not.
    /// Returns true when nothing was left changed.</summary>
    public static bool WaitOrWarn(TimeSpan limit)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!Pending.IsEmpty && clock.Elapsed < limit) Thread.Sleep(100);
        foreach (var (what, (pid, consequence)) in Pending) Restore.WarnLoudly(pid, what, consequence);
        return Pending.IsEmpty;
    }
}
