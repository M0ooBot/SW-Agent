using System.Diagnostics;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;

namespace SwAgent.Spikes;

/// <summary>
/// Thrown when a setting a spike changed in its SolidWorks could not be given back (the user has already been warned
/// loudly, with the PID). It ends the run: no further step, least of all a user step, runs in a SolidWorks left wrong.
/// Deliberately not an <see cref="InvalidOperationException"/>, so no handler meant for an ordinary failed call catches it.
/// </summary>
public sealed class RestoreFailedException(string message) : Exception(message);

/// <summary>
/// Giving back a setting a spike changed in its SolidWorks (DocumentVisible, CommandInProgress, a view's graphics
/// updates, the feature tree): the restore is retried while SolidWorks rejects the call or is busy behind a dialog,
/// returns whether it succeeded, and when it never does, warns the user loudly in the terminal, naming the PID and what
/// that SolidWorks will now do wrong. A spike never leaves a changed setting behind silently.
/// </summary>
public static class Restore
{
    /// <summary>
    /// Runs <paramref name="restore"/> on the session's STA until it returns without throwing, for up to
    /// <paramref name="budget"/> (ten minutes by default), one attempt a second. <paramref name="restore"/> sets the
    /// value and should read it back, throwing if it did not take. Logged as <c>restore.retry</c> / <c>restore.done</c>
    /// / <c>restore.failed</c>; on failure <see cref="WarnLoudly"/> is called with <paramref name="consequence"/>.
    /// </summary>
    public static async Task<bool> WithRetry(
        SwSession session, JsonLog log, string what, string consequence, Action<ISldWorks> restore, TimeSpan? budget = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(restore);
        var limit = budget ?? TimeSpan.FromMinutes(10);
        var clock = Stopwatch.StartNew();
        bool told = false;
        Exception? last = null;
        while (clock.Elapsed < limit && !session.HasExited)
        {
            try
            {
                await session.Run(restore).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                log.Event("restore.done", new { pid = session.Pid, what, seconds = Math.Round(clock.Elapsed.TotalSeconds, 2) });
                return true;
            }
            catch (Exception ex) when (ex is COMException or TimeoutException or InvalidComObjectException or InvalidOperationException)
            {
                last = ex;
                if (!told)
                {
                    told = true;
                    await Console.Error.WriteLineAsync(
                        $"SolidWorks (PID {session.Pid}) is busy (a dialog open?); the spike keeps trying to restore {what}.").ConfigureAwait(false);
                }
                log.Event("restore.retry", new { pid = session.Pid, what, error = ex.Message, seconds = Math.Round(clock.Elapsed.TotalSeconds, 1) });
                await Task.Delay(1000).ConfigureAwait(false);
            }
        }
        log.Event("restore.failed", new { pid = session.Pid, what, error = last?.Message, exited = session.HasExited });
        if (!session.HasExited) WarnLoudly(session.Pid, what, consequence);
        return session.HasExited; // a SolidWorks that is gone has nothing left to restore
    }

    /// <summary><see cref="WithRetry"/>, then <see cref="RestoreFailedException"/> if it failed: for callers whose run
    /// must stop there.</summary>
    public static async Task Require(
        SwSession session, JsonLog log, string what, string consequence, Action<ISldWorks> restore, TimeSpan? budget = null)
    {
        if (!await WithRetry(session, log, what, consequence, restore, budget).ConfigureAwait(false))
            throw new RestoreFailedException($"Could not restore {what} in SolidWorks PID {session?.Pid}; the run stops here.");
    }

    /// <summary>The loud warning: a restore did not happen, in which SolidWorks, and what that means for the user.</summary>
    public static void WarnLoudly(int pid, string what, string consequence)
    {
        Console.Error.WriteLine();
        Console.Error.WriteLine("*** WARNING ***");
        Console.Error.WriteLine($"The spike could NOT restore {what} in its SolidWorks (PID {pid}): {consequence} " +
                                "Save your work in that SolidWorks and close it.");
    }
}
