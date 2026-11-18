using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SwAgent.Core.Processes;

namespace SwAgent.Host.Query.Server;

/// <summary>
/// Starts a process that inherits exactly the handles it is given, and nothing else: through
/// <c>CreateProcessW</c> with <c>PROC_THREAD_ATTRIBUTE_HANDLE_LIST</c>, so a handle the worker made
/// inheritable for one child (a compile server's pipe ends) never leaks into another one started
/// at the same time. The process is created suspended and put in its job object before it runs a
/// single instruction, then resumed. Each handle is inheritable only for the moment of the
/// <c>CreateProcessW</c> call (under one lock, so two starts never see each other's), and the
/// worker's copies of the child's ends are closed right after.
/// </summary>
internal sealed partial class ServerProcess : IDisposable
{
    private const uint HandleFlagInherit = 0x1;
    private const int StartfUseStdHandles = 0x100;
    private const uint CreateSuspended = 0x4;
    private const uint CreateUnicodeEnvironment = 0x400;
    private const uint ExtendedStartupInfoPresent = 0x80000;
    private const uint CreateNoWindow = 0x08000000;
    private const nint ProcThreadAttributeHandleList = 0x20002;
    private const uint StillActive = 259;
    private const uint WaitObject0 = 0;

    /// <summary>Serialises the moment handles are inheritable, so concurrent starts cannot inherit each other's.</summary>
    private static readonly Lock InheritGate = new();

    private readonly SafeProcessHandle _handle;
    private readonly Task _stderrReader;
    private string? _lastError;

    private ServerProcess(SafeProcessHandle handle, int id, AnonymousPipeServerStream stderr)
    {
        _handle = handle;
        Id = id;
        _stderrReader = Task.Run(() => ReadStandardError(stderr));
    }

    /// <summary>The process id.</summary>
    internal int Id { get; }

    /// <summary>The last line the process wrote on its standard error (the runtime's last words), up to 200 characters.</summary>
    internal string? LastError => Volatile.Read(ref _lastError);

    /// <summary>The process handle.</summary>
    internal SafeProcessHandle Handle => _handle;

    /// <summary>
    /// Starts <paramref name="executable"/> suspended, with its standard input and output on the null
    /// device, its standard error on a pipe this object reads, and <paramref name="inherited"/> as
    /// the only other handles it inherits; puts it in <paramref name="job"/>; then lets it run.
    /// </summary>
    /// <param name="executable">The program.</param>
    /// <param name="arguments">Its arguments (quoted as the C runtime parses them).</param>
    /// <param name="environment">Variables to set on top of this process's environment.</param>
    /// <param name="inherited">The handles the child inherits, beside its standard ones.</param>
    /// <param name="job">The job to start it in.</param>
    /// <returns>The running process.</returns>
    /// <exception cref="Win32Exception">It could not be started or put in the job.</exception>
    internal static ServerProcess Start(
        string executable,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environment,
        IReadOnlyList<SafeHandle> inherited,
        KillOnCloseJob job)
    {
        ArgumentNullException.ThrowIfNull(executable);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(inherited);
        ArgumentNullException.ThrowIfNull(job);

        var stderr = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
        SafeProcessHandle? process = null;
        try
        {
            using var nul = File.OpenHandle("NUL", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            SafeHandle[] handles = [.. inherited, nul, stderr.ClientSafePipeHandle];
            var commandLine = CommandLine(executable, arguments);
            var block = EnvironmentBlock(environment);

            ProcessInformation info;
            lock (InheritGate)
            {
                try
                {
                    foreach (var handle in handles)
                        SetInheritable(handle, true);
                    info = CreateWithHandleList(executable, commandLine, block, handles, nul, stderr.ClientSafePipeHandle);
                }
                finally
                {
                    // Best effort, and never throwing over the first failure: the child's ends are
                    // closed right after anyway.
                    foreach (var handle in handles)
                    {
                        if (!handle.IsClosed)
                            _ = SetHandleInformation(handle, HandleFlagInherit, 0);
                    }
                }
            }
            stderr.DisposeLocalCopyOfClientHandle();

            process = new SafeProcessHandle(info.Process, ownsHandle: true);
            using var thread = new SafeWaitHandle(info.Thread, ownsHandle: true);
            job.Assign(process);
            if (ResumeThread(thread) == uint.MaxValue)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "ResumeThread failed.");
            return new ServerProcess(process, info.ProcessId, stderr);
        }
        catch
        {
            if (process is not null)
            {
                _ = TerminateProcess(process, 1);
                process.Dispose();
            }
            stderr.DisposeLocalCopyOfClientHandle();
            stderr.Dispose();
            throw;
        }
    }

    /// <summary>Whether the process has ended.</summary>
    internal bool HasExited => WaitForExit(TimeSpan.Zero);

    /// <summary>Waits for the process to end.</summary>
    /// <param name="timeout">How long to wait.</param>
    /// <returns>Whether it ended.</returns>
    internal bool WaitForExit(TimeSpan timeout) =>
        WaitForSingleObject(_handle, (uint)Math.Clamp(timeout.TotalMilliseconds, 0, uint.MaxValue - 1)) == WaitObject0;

    /// <summary>The exit code, once the process has ended; null while it runs.</summary>
    internal int? ExitCode =>
        GetExitCodeProcess(_handle, out var code) && code != StillActive ? unchecked((int)code) : null;

    /// <summary>Closes the process handle (the job, not this, ends the process).</summary>
    public void Dispose() => _handle.Dispose();

    private void ReadStandardError(AnonymousPipeServerStream stderr)
    {
        using (stderr)
        using (var reader = new StreamReader(stderr, Encoding.UTF8))
        {
            try
            {
                while (reader.ReadLine() is { } line)
                {
                    if (!string.IsNullOrWhiteSpace(line))
                        Volatile.Write(ref _lastError, line.Length > 200 ? line[..200] : line);
                }
            }
            catch (IOException)
            {
                // the process ended
            }
        }
    }

    private static unsafe ProcessInformation CreateWithHandleList(
        string executable, string commandLine, string environment, SafeHandle[] handles, SafeHandle nul, SafeHandle stderr)
    {
        var added = new bool[handles.Length];
        try
        {
            for (var i = 0; i < handles.Length; i++)
                handles[i].DangerousAddRef(ref added[i]);
            var values = new IntPtr[handles.Length];
            for (var i = 0; i < handles.Length; i++)
                values[i] = handles[i].DangerousGetHandle();

            nuint size = 0;
            _ = InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            var attributes = Marshal.AllocHGlobal((nint)size);
            try
            {
                if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "InitializeProcThreadAttributeList failed.");
                try
                {
                    // CreateProcessW may write to the command line: a buffer of our own, not a string.
                    var commandBuffer = (commandLine + "\0").ToCharArray();
                    var environmentBuffer = environment.ToCharArray();
                    fixed (IntPtr* list = values)
                    fixed (char* command = commandBuffer)
                    fixed (char* block = environmentBuffer)
                    {
                        if (!UpdateProcThreadAttribute(attributes, 0, ProcThreadAttributeHandleList, (IntPtr)list, (nuint)(values.Length * IntPtr.Size), IntPtr.Zero, IntPtr.Zero))
                            throw new Win32Exception(Marshal.GetLastPInvokeError(), "UpdateProcThreadAttribute failed.");
                        var startup = new StartupInfoEx
                        {
                            StartupInfo = new StartupInfo
                            {
                                Size = sizeof(StartupInfoEx),
                                Flags = StartfUseStdHandles,
                                StdInput = nul.DangerousGetHandle(),
                                StdOutput = nul.DangerousGetHandle(),
                                StdError = stderr.DangerousGetHandle(),
                            },
                            AttributeList = attributes,
                        };
                        if (!CreateProcessW(
                            executable, command, IntPtr.Zero, IntPtr.Zero, inheritHandles: true,
                            CreateSuspended | CreateNoWindow | CreateUnicodeEnvironment | ExtendedStartupInfoPresent,
                            block, null, ref startup, out var info))
                        {
                            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"CreateProcess of {executable} failed.");
                        }
                        return info;
                    }
                }
                finally
                {
                    DeleteProcThreadAttributeList(attributes);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(attributes);
            }
        }
        finally
        {
            for (var i = 0; i < handles.Length; i++)
            {
                if (added[i])
                    handles[i].DangerousRelease();
            }
        }
    }

    private static void SetInheritable(SafeHandle handle, bool inheritable)
    {
        if (!SetHandleInformation(handle, HandleFlagInherit, inheritable ? HandleFlagInherit : 0))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "SetHandleInformation failed.");
    }

    /// <summary>The command line, each argument quoted as the C runtime parses it.</summary>
    internal static string CommandLine(string executable, IReadOnlyList<string> arguments)
    {
        var line = new StringBuilder();
        Quote(line, executable);
        foreach (var argument in arguments)
        {
            line.Append(' ');
            Quote(line, argument);
        }
        return line.ToString();

        static void Quote(StringBuilder line, string argument)
        {
            if (argument.Length > 0 && !argument.Any(c => c is ' ' or '\t' or '"'))
            {
                line.Append(argument);
                return;
            }
            line.Append('"');
            var backslashes = 0;
            foreach (var c in argument)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }
                line.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes);
                backslashes = 0;
                line.Append(c);
            }
            line.Append('\\', backslashes * 2).Append('"');
        }
    }

    /// <summary>This process's environment with <paramref name="overrides"/> set, as a sorted Unicode environment block.</summary>
    private static string EnvironmentBlock(IReadOnlyDictionary<string, string> overrides)
    {
        var variables = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            variables[(string)entry.Key] = (string?)entry.Value ?? "";
        foreach (var (name, value) in overrides)
            variables[name] = value;
        var block = new StringBuilder();
        foreach (var (name, value) in variables)
            block.Append(name).Append('=').Append(value).Append('\0');
        return block.Append('\0').ToString();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved;
        public IntPtr Desktop;
        public IntPtr Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2Size;
        public IntPtr Reserved2;
        public IntPtr StdInput;
        public IntPtr StdOutput;
        public IntPtr StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CreateProcessW(
        string applicationName,
        char* commandLine,
        IntPtr processAttributes,
        IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint creationFlags,
        char* environment,
        string? currentDirectory,
        ref StartupInfoEx startupInfo,
        out ProcessInformation processInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref nuint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateProcThreadAttribute(IntPtr list, uint flags, nint attribute, IntPtr value, nuint size, IntPtr previousValue, IntPtr returnSize);

    [LibraryImport("kernel32.dll")]
    private static partial void DeleteProcThreadAttributeList(IntPtr list);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetHandleInformation(SafeHandle handle, uint mask, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint ResumeThread(SafeHandle thread);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);
}
