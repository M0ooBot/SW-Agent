using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SwAgent.Win32.Processes;

/// <summary>A new process with an explicit startup desktop, held suspended until its caller installs ownership.</summary>
public sealed class SuspendedDesktopProcess : IDisposable
{
    private const uint CreateSuspended = 0x00000004;
    private const uint CreateNoWindow = 0x08000000;
    private const uint UseShowWindow = 0x00000001;
    private const uint ExtendedStartupInfo = 0x00080000;
    private const nuint JobListAttribute = 0x0002000D;
    private readonly SafeProcessHandle _handle;
    private readonly SafeWaitHandle _thread;
    private bool _resumed;

    private SuspendedDesktopProcess(Process process, SafeProcessHandle handle, SafeWaitHandle thread)
    {
        Process = process;
        _handle = handle;
        _thread = thread;
    }

    /// <summary>The process identity. Its caller owns this object after <see cref="Resume"/>.</summary>
    public Process Process { get; }

    /// <summary>Creates an owned suspended process. No handles are inherited.</summary>
    public static SuspendedDesktopProcess Create(string path, string commandLine, string directory, string desktop, SafeHandle? job = null)
    {
        var created = Launch(path, commandLine, directory, desktop, job);
        var handle = new SafeProcessHandle(created.Process, ownsHandle: true);
        var thread = new SafeWaitHandle(created.Thread, ownsHandle: true);
        try
        {
            var process = Process.GetProcessById(created.ProcessId);
            try
            {
                _ = process.Handle; // claim the managed process handle before releasing the native launch handles
                return new SuspendedDesktopProcess(process, handle, thread);
            }
            catch
            {
                process.Dispose();
                throw;
            }
        }
        catch
        {
            TerminateProcess(handle, 1);
            handle.Dispose();
            thread.Dispose();
            throw;
        }
    }

    private static unsafe ProcessInformation Launch(string path, string commandLine, string directory, string desktop, SafeHandle? job)
    {
        var startup = new StartupInfoEx
        {
            Startup = new StartupInfo
            {
                Size = job is null ? Marshal.SizeOf<StartupInfo>() : Marshal.SizeOf<StartupInfoEx>(),
                Desktop = desktop,
                Flags = UseShowWindow, // SW_HIDE
            },
        };
        var flags = CreateSuspended | CreateNoWindow;
        var referenced = false;
        nint attributes = 0;
        try
        {
            if (job is not null)
            {
                job.DangerousAddRef(ref referenced);
                nuint bytes = 0;
                _ = InitializeProcThreadAttributeList(0, 1, 0, ref bytes);
                attributes = (nint)NativeMemory.Alloc(bytes);
                if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref bytes))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not initialize the study process job list.");
                startup.Attributes = attributes;
                var jobHandle = job.DangerousGetHandle();
                if (!UpdateProcThreadAttribute(attributes, 0, JobListAttribute, &jobHandle, (nuint)sizeof(nint), 0, 0))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not set the study process job list.");
                // The attribute stores a pointer to jobHandle, which must stay live until CreateProcessW returns.
                flags |= ExtendedStartupInfo;
                return Create(startup, flags);
            }
            return Create(startup, flags);
        }
        finally
        {
            if (startup.Attributes != 0)
                DeleteProcThreadAttributeList(startup.Attributes);
            NativeMemory.Free((void*)attributes);
            if (referenced)
                job!.DangerousRelease();
        }

        ProcessInformation Create(StartupInfoEx settings, uint creationFlags)
        {
            var command = (commandLine + '\0').ToCharArray();
            if (!CreateProcessW(path, command, 0, 0, false, creationFlags, 0, directory, ref settings, out var result))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not start a process on the private study desktop.");
            return result;
        }
    }

    /// <summary>Starts running the process. Its caller thereafter owns the managed process object.</summary>
    public void Resume()
    {
        if (ResumeThread(_thread) != 1)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not resume the private study process.");
        _resumed = true;
    }

    /// <summary>Releases the launch handles. A process that was never resumed is terminated.</summary>
    public void Dispose()
    {
        if (!_resumed)
        {
            TerminateProcess(_handle, 1);
            Process.Dispose();
        }
        _thread.Dispose();
        _handle.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute;
        public uint Flags;
        public short ShowWindow, Reserved2Count;
        public nint Reserved2, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo Startup;
        public nint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string application, [In, Out] char[] command, nint processAttributes,
        nint threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, nint environment,
        string directory, ref StartupInfoEx startup, out ProcessInformation process);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(nint attributes, int count, uint flags, ref nuint bytes);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool UpdateProcThreadAttribute(nint attributes, uint flags, nuint attribute,
        nint* value, nuint bytes, nint previous, nint returned);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern void DeleteProcThreadAttributeList(nint attributes);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint ResumeThread(SafeWaitHandle thread);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);
}
