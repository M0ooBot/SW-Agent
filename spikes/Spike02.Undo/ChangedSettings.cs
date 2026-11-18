namespace SwAgent.Spikes.Spike02;

/// <summary>
/// Whether a recording scenario has SolidWorks settings changed right now (a view's graphics updates, the feature tree,
/// CommandInProgress). They are changed and given back inside one STA work item, so the only way to leave them changed
/// is to end the process while that item runs: the second Ctrl+C and process exit wait a little for the item to finish
/// (it restores them itself) and otherwise warn loudly, with the PID.
/// </summary>
internal static class ChangedSettings
{
    private static int _pid;

    /// <summary>Called on the STA before the first setting is changed.</summary>
    public static void Changing(int pid) => Volatile.Write(ref _pid, pid);

    /// <summary>Called on the STA once every setting is back (or its retry has been handed on).</summary>
    public static void Restored() => Volatile.Write(ref _pid, 0);

    /// <summary>Waits up to <paramref name="limit"/> for the settings to be given back; warns loudly if they were not.</summary>
    public static void WaitOrWarn(TimeSpan limit)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref _pid) != 0 && clock.Elapsed < limit) Thread.Sleep(100);
        int pid = Volatile.Read(ref _pid);
        if (pid != 0)
        {
            Restore.WarnLoudly(pid, "graphics updates, the feature tree and CommandInProgress",
                "its views may stop redrawing, its feature tree may stop updating, and it may skip rebuilds.");
        }
    }
}
