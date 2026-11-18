using System.Diagnostics;
using System.Runtime.InteropServices;
using static SwAgent.Spikes.NativeMethods;

namespace SwAgent.Spikes;

/// <summary>
/// The job object every worker child is put in, with <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c>: its handle is held
/// for the life of this process and never closed, so when the parent dies however it dies, Windows closes the
/// handle and kills the workers. A worker blocked inside a SolidWorks call (behind a <c>SendMsgToUser2</c> box, say)
/// is then not left attached to the instance. SolidWorks itself is never put in the job.
/// </summary>
internal static class WorkerJob
{
    private static readonly Lazy<IntPtr> Handle = new(Create);

    public static void Assign(Process child)
    {
        if (!AssignProcessToJobObject(Handle.Value, child.Handle))
            throw new InvalidOperationException($"Could not put worker PID {child.Id} in the kill-on-close job (Win32 error {Marshal.GetLastWin32Error()}).");
    }

    private static IntPtr Create()
    {
        IntPtr job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) throw new InvalidOperationException($"CreateJobObject failed (Win32 error {Marshal.GetLastWin32Error()}).");
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION { LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE },
        };
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
            throw new InvalidOperationException($"SetInformationJobObject failed (Win32 error {Marshal.GetLastWin32Error()}).");
        return job;
    }
}
