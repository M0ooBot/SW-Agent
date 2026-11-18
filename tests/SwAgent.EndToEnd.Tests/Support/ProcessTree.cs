using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SwAgent.EndToEnd.Tests.Support;

/// <summary>Who started whom, from a Toolhelp snapshot of the running processes.</summary>
internal static partial class ProcessTree
{
    private const uint SnapProcess = 0x00000002;

    /// <summary>The processes <paramref name="pid"/> started that still run.</summary>
    /// <param name="pid">The parent.</param>
    /// <returns>Their process ids.</returns>
    public static IReadOnlyList<int> Children(int pid) =>
        [.. Snapshot().Where(p => p.Parent == pid && p.Pid != pid).Select(p => p.Pid)];

    /// <summary>Every process below <paramref name="pid"/> that still runs: children, theirs, and so on.</summary>
    /// <param name="pid">The root.</param>
    /// <returns>Their process ids.</returns>
    public static IReadOnlyList<int> Descendants(int pid)
    {
        var all = Snapshot();
        var found = new List<int>();
        var next = new Queue<int>([pid]);
        while (next.TryDequeue(out var parent))
        {
            foreach (var child in all.Where(p => p.Parent == parent && p.Pid != parent && !found.Contains(p.Pid)))
            {
                found.Add(child.Pid);
                next.Enqueue(child.Pid);
            }
        }
        return found;
    }

    /// <summary>Whether a process with this id runs and is <c>SwAgent.Host</c>.</summary>
    /// <param name="pid">The process id.</param>
    /// <returns>True while it runs.</returns>
    public static bool IsWorkerProcess(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && process.ProcessName.Equals("SwAgent.Host", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Waits for a process to end; a test's own leftover still running then is killed.</summary>
    /// <param name="pid">The process id.</param>
    /// <param name="wait">How long to wait first.</param>
    /// <returns>Whether it had ended by itself.</returns>
    public static bool EndIfRunning(int pid, TimeSpan wait)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return true;
        }
        using (process)
        {
            if (process.WaitForExit(wait))
                return true;
            process.Kill(entireProcessTree: true);
            return false;
        }
    }

    private static List<(int Pid, int Parent)> Snapshot()
    {
        var processes = new List<(int, int)>();
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == -1)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "CreateToolhelp32Snapshot failed.");
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
                processes.Add(((int)entry.ProcessId, (int)entry.ParentProcessId));
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return processes;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32FirstW(nint snapshot, ref ProcessEntry entry);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32NextW(nint snapshot, ref ProcessEntry entry);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    /// <summary>PROCESSENTRY32W.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nuint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        public fixed char ExeFile[260];
    }
}
