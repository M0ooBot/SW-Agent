using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SwAgent.Win32.Processes;

/// <summary>A new process with an explicit startup desktop, held suspended until its caller installs ownership.</summary>
public sealed class SuspendedDesktopProcess : IDisposable
{
    private const uint CreateSuspended = 0x00000004;
    private const uint CreateNoWindow = 0x08000000;
    private const uint UseShowWindow = 0x00000001;
    private const uint UseStdHandles = 0x00000100;
    private const uint UnicodeEnvironment = 0x00000400;
    private const uint ExtendedStartupInfo = 0x00080000;
    private const nuint JobListAttribute = 0x0002000D;
    private const nuint HandleListAttribute = 0x00020002;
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
        => Create(Launch(path, commandLine, directory, desktop, job, null, null));

#if DEBUG
    /// <summary>Creates a suspended process with SW_SHOWNORMAL on the caller's private desktop.</summary>
    public static SuspendedDesktopProcess CreateVisible(string path, string commandLine, string directory, string desktop, SafeHandle job)
        => Create(Launch(path, commandLine, directory, desktop, job, null, null, showWindow: 1));
#endif

    /// <summary>Starts suspended with only the three supplied child pipe ends inherited and with job ownership installed at creation.</summary>
    public static SuspendedDesktopProcess CreateRedirected(string path, string commandLine, string directory, SafeHandle job,
        IDictionary<string, string?> environment, AnonymousPipeServerStream input, AnonymousPipeServerStream output,
        AnonymousPipeServerStream error)
    {
        var handles = new[] { input.ClientSafePipeHandle.DangerousGetHandle(), output.ClientSafePipeHandle.DangerousGetHandle(),
            error.ClientSafePipeHandle.DangerousGetHandle() };
        var block = string.Concat(environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => pair.Key + "=" + pair.Value + '\0')) + '\0';
        return Create(Launch(path, commandLine, directory, null, job, handles, block));
    }

    private static SuspendedDesktopProcess Create(ProcessInformation created)
    {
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

    private static unsafe ProcessInformation Launch(string path, string commandLine, string directory, string? desktop,
        SafeHandle? job, nint[]? stdio, string? environment, short showWindow = 0)
    {
        var startup = new StartupInfoEx
        {
            Startup = new StartupInfo
            {
                Size = job is null ? Marshal.SizeOf<StartupInfo>() : Marshal.SizeOf<StartupInfoEx>(),
                Desktop = desktop,
                Flags = UseShowWindow | (stdio is null ? 0 : UseStdHandles),
                ShowWindow = showWindow,
                StandardInput = stdio?[0] ?? 0,
                StandardOutput = stdio?[1] ?? 0,
                StandardError = stdio?[2] ?? 0,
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
                var count = stdio is null ? 1 : 2;
                _ = InitializeProcThreadAttributeList(0, count, 0, ref bytes);
                attributes = (nint)NativeMemory.Alloc(bytes);
                if (!InitializeProcThreadAttributeList(attributes, count, 0, ref bytes))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not initialize the child process attribute list.");
                startup.Attributes = attributes;
                var jobHandle = job.DangerousGetHandle();
                if (!UpdateProcThreadAttribute(attributes, 0, JobListAttribute, &jobHandle, (nuint)sizeof(nint), 0, 0))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not set the child process job list.");
                // The attribute stores a pointer to jobHandle, which must stay live until CreateProcessW returns.
                flags |= ExtendedStartupInfo;
                fixed (nint* handles = stdio)
                {
                    if (stdio is not null && !UpdateProcThreadAttribute(attributes, 0, HandleListAttribute, handles,
                        3 * (nuint)sizeof(nint), 0, 0))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not set the child process pipe handle list.");
                    return Create(startup, flags);
                }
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
            fixed (char* block = environment)
            {
                if (!CreateProcessW(path, command, 0, 0, stdio is not null,
                    creationFlags | (environment is null ? 0 : UnicodeEnvironment), (nint)block, directory, ref settings, out var result))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not start the child process.");
                return result;
            }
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
