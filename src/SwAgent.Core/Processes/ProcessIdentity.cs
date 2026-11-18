using System.ComponentModel;
using System.Diagnostics;

namespace SwAgent.Core.Processes;

/// <summary>A process named by its id and start time, so a reused id is never taken for it (the journal's key, DESIGN.md §7.5).</summary>
public static class ProcessIdentity
{
    /// <summary>
    /// Whether the process with that id and start time runs: false for "no such process" or a
    /// different start time; null when a process with that id runs but its start time cannot be read
    /// (elevated), which may be it.
    /// </summary>
    /// <param name="pid">The process id.</param>
    /// <param name="start">The process start time.</param>
    /// <returns>True, false, or null for "cannot tell".</returns>
    public static bool? IsRunning(int pid, DateTimeOffset start)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return false;
        }
        using (process)
        {
            try
            {
                return new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero) == start;
            }
            catch (InvalidOperationException)
            {
                return false; // exited meanwhile
            }
            catch (Win32Exception)
            {
                return null; // not readable: unknown
            }
        }
    }
}
