using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static SwAgent.Spikes.Spike07.ShimNative;

namespace SwAgent.Spikes.Spike07;

/// <summary>
/// Trigger (b): <c>schtasks /run /tn &lt;task&gt;</c> started with <c>CreateProcessW</c>, handle inheritance off,
/// <c>DETACHED_PROCESS | CREATE_NO_WINDOW | CREATE_BREAKAWAY_FROM_JOB</c>, no standard handles, and System32 as its
/// working directory (never the shim's, which from WSL is a <c>\\wsl.localhost\...</c> path). <c>Process.Start</c>
/// cannot promise that no handle is inherited, hence the P/Invoke (SPEC/00 spike 7, DESIGN.md §6.4).
/// </summary>
/// <remarks>
/// Windows ignores <c>CREATE_NO_WINDOW</c> together with <c>DETACHED_PROCESS</c>; both are passed as the spec names them.
/// <c>CREATE_BREAKAWAY_FROM_JOB</c> fails with access denied when the shim is in a job that does not allow breakaway;
/// then the start is retried once without it, and the log says so (the job's limits are in <c>shim.start</c>'s facts).
/// </remarks>
internal static class SchtasksLauncher
{
    /// <summary>Starts schtasks and never waits on it in the calling thread. With
    /// <paramref name="logExitCode"/> a background thread (<paramref name="exitWatcher"/>) logs its exit code, waiting
    /// up to a minute, for the spike's evidence; otherwise its handles are closed at once.</summary>
    public static bool Start(SpikeLog log, string taskName, bool logExitCode, out Thread? exitWatcher)
    {
        exitWatcher = null;
        string system = Environment.SystemDirectory;
        string exe = Path.Combine(system, "schtasks.exe");
        string commandLine = $"\"{exe}\" /Run /TN \"{taskName}\"";
        uint flags = DETACHED_PROCESS | CREATE_NO_WINDOW | CREATE_BREAKAWAY_FROM_JOB;

        var clock = Stopwatch.StartNew();
        bool ok = TryCreate(exe, commandLine, flags, system, out var pi, out int error);
        log.Event("schtasks.createProcess",
            ("commandLine", commandLine), ("flags", $"0x{flags:X8}"), ("inheritHandles", false), ("workingDirectory", system),
            ("ok", ok), ("win32Error", ok ? null : (object)error), ("ms", clock.Elapsed.TotalMilliseconds));

        if (!ok && error == ERROR_ACCESS_DENIED)
        {
            flags &= ~CREATE_BREAKAWAY_FROM_JOB;
            clock.Restart();
            ok = TryCreate(exe, commandLine, flags, system, out pi, out error);
            log.Event("schtasks.createProcess.withoutBreakaway",
                ("reason", "CREATE_BREAKAWAY_FROM_JOB was refused: the shim's job does not allow breakaway"),
                ("flags", $"0x{flags:X8}"), ("ok", ok), ("win32Error", ok ? null : (object)error), ("ms", clock.Elapsed.TotalMilliseconds));
        }
        if (!ok) return false;

        CloseHandle(pi.hThread);
        log.Event("schtasks.started", ("schtasksPid", pi.dwProcessId));
        if (!logExitCode)
        {
            CloseHandle(pi.hProcess);
            return true;
        }

        nint process = pi.hProcess;
        var started = Stopwatch.StartNew();
        var watcher = new Thread(() =>
        {
            try
            {
                bool exited = WaitForSingleObject(process, 60_000) == WAIT_OBJECT_0;
                uint code = 0;
                bool read = exited && GetExitCodeProcess(process, out code);
                log.Event("schtasks.exited", ("exited", exited), ("exitCode", read ? (object)code : null), ("ms", started.Elapsed.TotalMilliseconds));
            }
            finally
            {
                CloseHandle(process);
            }
        })
        {
            IsBackground = true,
            Name = "schtasks-exit",
        };
        watcher.Start();
        exitWatcher = watcher;
        return true;
    }

    private static bool TryCreate(string exe, string commandLine, uint flags, string directory, out PROCESS_INFORMATION pi, out int error)
    {
        var si = new STARTUPINFOW { cb = Unsafe.SizeOf<STARTUPINFOW>() };
        nint buffer = Marshal.StringToHGlobalUni(commandLine);
        try
        {
            bool ok = CreateProcess(exe, buffer, 0, 0, inheritHandles: false, flags, 0, directory, in si, out pi);
            error = ok ? 0 : Marshal.GetLastPInvokeError();
            return ok;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
