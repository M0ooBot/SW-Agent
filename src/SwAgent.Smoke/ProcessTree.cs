using System.Runtime.InteropServices;

namespace SwAgent.Smoke;

/// <summary>Who started whom, from a Toolhelp snapshot of the running processes (cheap enough to sample every 50 ms, as WMI is not).</summary>
internal static partial class ProcessTree
{
    private const uint SnapProcess = 0x00000002;

    /// <summary>The processes <paramref name="pid"/> started that still run and have this executable name.</summary>
    /// <param name="pid">The parent.</param>
    /// <param name="exeName">The executable's file name, such as <c>SwAgent.Host.exe</c>.</param>
    /// <returns>Their process ids.</returns>
    public static IReadOnlyList<int> Children(int pid, string exeName) =>
        [.. Snapshot().Where(p => p.Parent == pid && p.Pid != pid && string.Equals(p.Exe, exeName, StringComparison.OrdinalIgnoreCase)).Select(p => p.Pid)];

    private static unsafe List<(int Pid, int Parent, string Exe)> Snapshot()
    {
        var processes = new List<(int, int, string)>();
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == -1)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "CreateToolhelp32Snapshot failed.");
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
                processes.Add(((int)entry.ProcessId, (int)entry.ParentProcessId, new string(entry.ExeFile)));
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
