using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SwAgent.Host.Query.Server;

/// <summary>
/// A Windows job object for the compile server: the server dies when the worker closes the job
/// (the worker exits, or kills it), an unhandled exception ends it without an error dialog, and
/// its committed memory is capped. The peak it reached tells a memory death from another.
/// </summary>
internal sealed partial class JobObject : IDisposable
{
    private const uint LimitProcessMemory = 0x00000100;
    private const uint LimitDieOnUnhandledException = 0x00000400;
    private const uint LimitKillOnJobClose = 0x00002000;
    private const int ExtendedLimitInformationClass = 9;

    private readonly SafeJobHandle _handle;

    private JobObject(SafeJobHandle handle) => _handle = handle;

    /// <summary>Creates a job that kills its processes when closed and caps each one's memory.</summary>
    /// <param name="processMemoryLimitBytes">The committed-memory limit of a process in the job.</param>
    /// <returns>The job.</returns>
    /// <exception cref="System.ComponentModel.Win32Exception">The job could not be created or set up.</exception>
    internal static JobObject Create(long processMemoryLimitBytes)
    {
        var handle = CreateJobObjectW(IntPtr.Zero, null);
        if (handle.IsInvalid)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "CreateJobObject failed.");
        var job = new JobObject(handle);
        try
        {
            job.SetMemoryLimit(processMemoryLimitBytes);
            return job;
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    /// <summary>Sets the per-process committed-memory limit (and keeps kill-on-close and die-on-unhandled-exception).</summary>
    /// <param name="processMemoryLimitBytes">The limit.</param>
    internal void SetMemoryLimit(long processMemoryLimitBytes)
    {
        var info = new ExtendedLimitInformation
        {
            BasicLimitInformation = new BasicLimitInformation
            {
                LimitFlags = LimitKillOnJobClose | LimitDieOnUnhandledException | LimitProcessMemory,
            },
            ProcessMemoryLimit = (nuint)processMemoryLimitBytes,
        };
        if (!SetInformationJobObject(_handle, ExtendedLimitInformationClass, ref info, Marshal.SizeOf<ExtendedLimitInformation>()))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "SetInformationJobObject failed.");
    }

    /// <summary>Puts a process in the job.</summary>
    /// <param name="processHandle">The process.</param>
    internal void Assign(SafeProcessHandle processHandle)
    {
        if (!AssignProcessToJobObject(_handle, processHandle))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "AssignProcessToJobObject failed.");
    }

    /// <summary>The most memory any process in the job has committed; 0 when it cannot be read.</summary>
    internal long PeakProcessMemoryUsed
    {
        get
        {
            var info = default(ExtendedLimitInformation);
            return QueryInformationJobObject(_handle, ExtendedLimitInformationClass, ref info, Marshal.SizeOf<ExtendedLimitInformation>(), out _)
                ? (long)info.PeakProcessMemoryUsed
                : 0;
        }
    }

    /// <summary>Ends every process in the job.</summary>
    internal void Terminate() => _ = TerminateJobObject(_handle, 1);

    /// <summary>Closes the job, which ends its processes.</summary>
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
