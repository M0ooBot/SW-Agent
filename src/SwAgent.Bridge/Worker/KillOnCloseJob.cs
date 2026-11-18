using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SwAgent.Bridge.Worker;

/// <summary>Where a started worker goes so it ends with the bridge (<see cref="KillOnCloseJob"/>; a failing fake in tests).</summary>
internal interface IProcessJob
{
    /// <summary>Puts a process in the job.</summary>
    /// <param name="process">A started process.</param>
    /// <exception cref="Win32Exception">The process could not be assigned.</exception>
    void Assign(Process process);
}

/// <summary>
/// A Win32 job object with <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c> (SPEC/01 §5.1, DESIGN.md §4.1):
/// every worker is assigned to it, so the workers end with the bridge however the bridge ends. The
/// handle is held for the bridge's lifetime; closing it ends every process still in the job.
/// </summary>
internal sealed partial class KillOnCloseJob : IProcessJob, IDisposable
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;

    private readonly SafeJobHandle _handle;

    /// <summary>Creates the job object.</summary>
    /// <exception cref="Win32Exception">The job object could not be created or configured.</exception>
    public KillOnCloseJob()
    {
        _handle = CreateJobObject(0, null);
        if (_handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateJobObject failed.");
        var limits = new ExtendedLimitInformation { BasicLimitInformation = new BasicLimitInformation { LimitFlags = JobObjectLimitKillOnJobClose } };
        if (!SetInformationJobObject(_handle, JobObjectExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
        {
            var error = Marshal.GetLastPInvokeError();
            _handle.Dispose();
            throw new Win32Exception(error, "SetInformationJobObject (kill on close) failed.");
        }
    }

    /// <summary>Puts a process in the job.</summary>
    /// <param name="process">A started process.</param>
    /// <exception cref="Win32Exception">The process could not be assigned (it may have exited already).</exception>
    public void Assign(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (!AssignProcessToJobObject(_handle, process.SafeHandle))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "AssignProcessToJobObject failed.");
    }

    /// <summary>Closes the job: every process still in it ends.</summary>
    public void Dispose() => _handle.Dispose();

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeJobHandle CreateJobObject(nint attributes, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(SafeJobHandle job, int infoClass, ref ExtendedLimitInformation info, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(SafeJobHandle job, SafeProcessHandle process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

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

    /// <summary>A job object handle.</summary>
    private sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeJobHandle()
            : base(ownsHandle: true)
        {
        }

        protected override bool ReleaseHandle() => CloseHandle(handle);
    }
}
