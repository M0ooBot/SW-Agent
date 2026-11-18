using SolidWorks.Interop.sldworks;

namespace SwAgent.Spikes.Spike06;

/// <summary>
/// CommandInProgress set to true in the spike's SolidWorks across user steps (part C), and always given back: by the
/// run (<see cref="Clear"/>, which ends the run with a loud warning if it cannot), and, from the second Ctrl+C and at
/// process exit, by <see cref="ClearBlocking"/>; whatever is still not back is warned about through
/// <see cref="PendingRestore"/>.
/// </summary>
internal static class CommandInProgressGuard
{
    public const string What = "CommandInProgress";
    public const string Consequence = "it may skip rebuilds while it stays set.";

    private static SwSession? _session;

    /// <summary>Records that CommandInProgress may be true from now on (call before it is set, by anyone).</summary>
    public static void Arm(SwSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        Volatile.Write(ref _session, session);
        PendingRestore.Begin(session.Pid, What, Consequence);
    }

    /// <summary>Sets it back to false and reads it back, retrying while SolidWorks is busy; on failure the user is
    /// warned loudly and <see cref="RestoreFailedException"/> ends the run. Disarmed either way.</summary>
    public static async Task Clear(JsonLog log)
    {
        var session = Volatile.Read(ref _session);
        if (session is null) return;
        try
        {
            await Restore.Require(session, log, What, Consequence, Set).ConfigureAwait(false);
        }
        finally
        {
            // Back, or warned about loudly by Require (whose exception ends the run): either way not tried again.
            Disarm();
        }
    }

    /// <summary>For the second Ctrl+C and process exit: one bounded attempt; true if nothing is left set.</summary>
    public static bool ClearBlocking(TimeSpan limit)
    {
        var session = Volatile.Read(ref _session);
        if (session is null) return true;
        try
        {
            if (!session.Run(Set).Wait(limit)) return false;
            Disarm();
            return true;
        }
        // The STA may be gone at process exit; this must never throw, so PendingRestore's warning still runs.
        catch (Exception ex) when (ex is AggregateException or ObjectDisposedException or InvalidOperationException) { return false; }
    }

    private static void Set(ISldWorks app)
    {
        app.CommandInProgress = false;
        if (app.CommandInProgress) throw new InvalidOperationException("CommandInProgress still reads true.");
    }

    private static void Disarm()
    {
        var session = Interlocked.Exchange(ref _session, null);
        if (session is not null) PendingRestore.End(What);
    }
}
