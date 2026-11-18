using System.Runtime.InteropServices;
using static SwAgent.Spikes.Spike07.Native;

namespace SwAgent.Spikes.Spike07;

/// <summary>
/// Watches the process this one was started from and reports when it exits: the evidence for SPEC/00 spike 7's
/// "whether the shim needs a parent-liveness check". The parent is opened at once and its creation time compared with
/// this process's, so a parent that had already exited (and whose PID was reused) is reported, not watched. The
/// parent's handle is kept for the life of this process (a wait may be on it), and Windows closes it at exit.
/// </summary>
public sealed class ParentWatch
{
    private readonly nint _handle;

    private ParentWatch(int pid, string? image, nint handle)
    {
        Pid = pid;
        Image = image;
        _handle = handle;
    }

    public int Pid { get; }

    public string? Image { get; }

    /// <summary>Opens the parent, or returns null and why not (gone already, PID reused, access denied).</summary>
    public static ParentWatch? Open(out string why)
    {
        int? pid = ProcessFacts.ParentPid();
        if (pid is null)
        {
            why = "the parent PID could not be read";
            return null;
        }
        nint h = OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, false, pid.Value);
        if (h == 0)
        {
            why = $"OpenProcess({pid}) failed (Win32 error {Marshal.GetLastPInvokeError()}): exited already, or not accessible";
            return null;
        }
        long? parentCreated = ProcessFacts.CreationTime(h);
        long? selfCreated = ProcessFacts.CreationTime(GetCurrentProcess());
        if (parentCreated is null || selfCreated is null || parentCreated > selfCreated)
        {
            CloseHandle(h);
            why = $"PID {pid} now belongs to a process created after this one: the parent had exited already";
            return null;
        }
        why = "";
        return new ParentWatch(pid.Value, ProcessFacts.ImagePath(h), h);
    }

    /// <summary>Calls <paramref name="exited"/> (on a background thread) when the parent exits.</summary>
    public void OnExit(Action exited)
    {
        ArgumentNullException.ThrowIfNull(exited);
        nint h = _handle;
        var thread = new Thread(() =>
        {
            if (WaitForSingleObject(h, INFINITE) == WAIT_OBJECT_0) exited();
        })
        {
            IsBackground = true,
            Name = "parent-watch",
        };
        thread.Start();
    }
}
