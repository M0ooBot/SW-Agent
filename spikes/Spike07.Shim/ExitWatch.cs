using System.Diagnostics;
using System.Runtime.InteropServices;
using static SwAgent.Spikes.Spike07.ShimNative;

namespace SwAgent.Spikes.Spike07;

/// <summary>
/// <c>wait-exit</c>: waits on another process's handle and logs the moment it exits, with its exit code. The WSL-side
/// script starts it before it kills the WSL side of a shim, because a shim that is terminated (rather than exiting on
/// its own) cannot log its end, and polling tasklist from WSL is too coarse. Reads only; it never touches the
/// process it watches.
/// </summary>
internal static class ExitWatch
{
    public static int Wait(SpikeLog log, int pid, TimeSpan timeout)
    {
        nint process = OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process == 0)
        {
            log.Event("waitExit.notFound", ("watchedPid", pid), ("win32Error", Marshal.GetLastPInvokeError()));
            return 1;
        }
        try
        {
            log.Event("waitExit.watching", ("watchedPid", pid), ("timeoutSeconds", timeout.TotalSeconds));
            var clock = Stopwatch.StartNew();
            uint wait = WaitForSingleObject(process, (uint)timeout.TotalMilliseconds);
            bool exited = wait == WAIT_OBJECT_0;
            uint code = 0;
            bool read = exited && GetExitCodeProcess(process, out code);
            log.Event("waitExit.done",
                ("watchedPid", pid), ("exited", exited), ("exitCode", read ? (object)code : null),
                ("waitedSeconds", clock.Elapsed.TotalSeconds), ("waitResult", $"0x{wait:X}"));
            return exited ? 0 : 1;
        }
        finally
        {
            CloseHandle(process);
        }
    }
}
