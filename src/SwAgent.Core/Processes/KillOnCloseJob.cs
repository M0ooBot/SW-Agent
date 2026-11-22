using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace SwAgent.Core.Processes;

/// <summary>
/// A Windows job object with <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c>: every process in it ends when
/// the job is closed, by <see cref="Dispose"/> or by its owner ending however it ends. The one helper
/// for the bridge's workers (SPEC/01 §5.1), the worker's compile server (§8.2, with a memory limit
/// and no crash dialog) and the end-to-end tests' bridges. A process started inside a job stays in
/// it, and one put in another job as well is in both (nested jobs), so closing either ends it.
/// </summary>
/// <remarks>
/// Here in Core, not in each process: LibraryImport is source-generated, so it keeps Core
/// AOT-compatible for the shim (which never uses it; trimming drops it).
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed partial class KillOnCloseJob : IDisposable
{
    private const uint LimitProcessMemory = 0x00000100;
    private const uint LimitDieOnUnhandledException = 0x00000400;
    private const uint LimitKillOnJobClose = 0x00002000;
    private const int ExtendedLimitInformationClass = 9;

    private readonly SafeJobHandle _handle;
    private readonly bool _dieOnUnhandledException;

    /// <summary>Creates the job.</summary>
    /// <param name="dieOnUnhandledException">
    /// Also <c>JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION</c>: a process that crashes ends at once,
    /// without Windows Error Reporting's dialog.
    /// </param>
    /// <param name="processMemoryLimitBytes">A committed-memory limit for each process in the job; null for none.</param>
    /// <exception cref="Win32Exception">The job could not be created or set up.</exception>
    public KillOnCloseJob(bool dieOnUnhandledException = false, long? processMemoryLimitBytes = null)
    {
        _dieOnUnhandledException = dieOnUnhandledException;
        _handle = CreateJobObjectW(IntPtr.Zero, null);
        if (_handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateJobObject failed.");
        try
        {
            SetLimits(processMemoryLimitBytes);
        }
        catch
        {
            _handle.Dispose();
            throw;
        }
    }

    /// <summary>The most memory any process in the job has committed; 0 when it cannot be read.</summary>
    public long PeakProcessMemoryUsed
    {
        get
        {
            var info = default(ExtendedLimitInformation);
            return QueryInformationJobObject(_handle, ExtendedLimitInformationClass, ref info, Marshal.SizeOf<ExtendedLimitInformation>(), out _)
                ? (long)info.PeakProcessMemoryUsed
                : 0;
        }
    }

    /// <summary>Sets the per-process committed-memory limit; kill-on-close (and die-on-unhandled-exception, if chosen) stay.</summary>
    /// <param name="processMemoryLimitBytes">The limit; null for none.</param>
    /// <exception cref="Win32Exception">The limit could not be set.</exception>
    public void SetLimits(long? processMemoryLimitBytes)
    {
        var flags = LimitKillOnJobClose
            | (_dieOnUnhandledException ? LimitDieOnUnhandledException : 0)
            | (processMemoryLimitBytes is null ? 0 : LimitProcessMemory);
        var info = new ExtendedLimitInformation
        {
            BasicLimitInformation = new BasicLimitInformation { LimitFlags = flags },
            ProcessMemoryLimit = (nuint)(processMemoryLimitBytes ?? 0),
        };
        if (!SetInformationJobObject(_handle, ExtendedLimitInformationClass, ref info, Marshal.SizeOf<ExtendedLimitInformation>()))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "SetInformationJobObject failed.");
    }

    /// <summary>Puts a process in the job.</summary>
    /// <param name="process">The process.</param>
    /// <exception cref="Win32Exception">It could not be assigned (it may have exited already).</exception>
    public void Assign(SafeProcessHandle process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (!AssignProcessToJobObject(_handle, process))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "AssignProcessToJobObject failed.");
    }

    /// <summary>Puts a started process in the job.</summary>
    /// <param name="process">The process.</param>
    /// <exception cref="Win32Exception">It could not be assigned (it may have exited already).</exception>
    public void Assign(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        Assign(process.SafeHandle);
    }

    /// <summary>Uses the job handle with CreateProcess' job-list attribute, before any process can run.</summary>
    /// <typeparam name="T">Result of the process launch.</typeparam>
    /// <param name="launch">The launch that borrows the handle. It does not own the handle.</param>
    /// <returns>The new process.</returns>
    public T UseLaunchHandle<T>(Func<SafeHandle, T> launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        return launch(_handle);
    }

    /// <summary>Ends every process in the job now, leaving the job open.</summary>
    public void Terminate() => _ = TerminateJobObject(_handle, 1);

    /// <summary>Closes the job: every process still in it ends.</summary>
    public void Dispose() => _handle.Dispose();

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeJobHandle CreateJobObjectW(IntPtr attributes, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(SafeJobHandle job, int infoClass, ref ExtendedLimitInformation info, int length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryInformationJobObject(SafeJobHandle job, int infoClass, ref ExtendedLimitInformation info, int length, out int returned);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(SafeJobHandle job, SafeProcessHandle process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(SafeJobHandle job, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    /// <summary>A job handle, closed with <c>CloseHandle</c>.</summary>
    private sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeJobHandle()
            : base(ownsHandle: true)
        {
        }

        protected override bool ReleaseHandle() => CloseHandle(handle);
    }
}
