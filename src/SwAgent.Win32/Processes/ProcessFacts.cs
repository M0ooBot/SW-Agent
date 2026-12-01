using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using static SwAgent.Win32.NativeMethods;

namespace SwAgent.Win32.Processes;

/// <summary>What a process's token says about its elevation, as far as it could be read.</summary>
public enum TokenElevation
{
    /// <summary>The token could not be read for another reason than access (the process is gone, a call failed).</summary>
    Unknown,

    /// <summary>The token says the process is not elevated.</summary>
    NotElevated,

    /// <summary>The token says the process is elevated (run as administrator).</summary>
    Elevated,

    /// <summary>Opening the process or its token was refused (`ERROR_ACCESS_DENIED`).</summary>
    AccessDenied,
}

/// <summary>
/// One process as read without touching it (SPEC/02 §9.1): every fact that cannot be read is null
/// (or <see cref="TokenElevation.Unknown"/>), never thrown.
/// </summary>
/// <param name="Pid">The process id.</param>
/// <param name="Start">Its start time (UTC), as .NET's <c>Process.StartTime</c> gives it, so it matches the journal's keys.</param>
/// <param name="ExePath">Its image path (`QueryFullProcessImageName` on a `PROCESS_QUERY_LIMITED_INFORMATION` handle).</param>
/// <param name="ExeVersion">That file's version (`major.minor.build.private`); the major is SolidWorks' revision major (34 for 2026).</param>
/// <param name="Elevation">Its token's elevation.</param>
public sealed record ProcessFacts(int Pid, DateTimeOffset? Start, string? ExePath, string? ExeVersion, TokenElevation Elevation)
{
    /// <summary>The major of <see cref="ExeVersion"/>, or null when it is unknown or unreadable.</summary>
    public int? ExeMajor =>
        ExeVersion is { } version && Version.TryParse(version, out var parsed) ? parsed.Major : null;
}

/// <summary>
/// Reads process facts without modifying another process. Generation and image queries use limited
/// access. Explicit loaded-module inspection also requires memory-read access. Any thread.
/// </summary>
public static partial class ProcessScan
{
    /// <summary>The processes of an executable that run in this process's Windows session, with their facts.</summary>
    /// <param name="processName">The name without `.exe`, for example `SLDWORKS`.</param>
    /// <returns>The processes, by process id.</returns>
    public static IReadOnlyList<ProcessFacts> InSession(string processName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(processName);
        var ownSession = SessionOf(Environment.ProcessId);
        var found = new List<ProcessFacts>();
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(processName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return found;
        }
        try
        {
            foreach (var process in processes)
            {
                var pid = process.Id;
                if (ownSession is { } session && SessionOf(pid) is { } theirs && theirs != session)
                    continue;
                found.Add(Read(pid));
            }
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
        found.Sort((a, b) => a.Pid.CompareTo(b.Pid));
        return found;
    }

    /// <summary>Reads one process's facts.</summary>
    /// <param name="pid">The process id.</param>
    /// <returns>Its facts; what could not be read is null or unknown.</returns>
    public static ProcessFacts Read(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == 0)
        {
            var denied = System.Runtime.InteropServices.Marshal.GetLastPInvokeError() == ErrorAccessDenied;
            return new ProcessFacts(pid, null, null, null, denied ? TokenElevation.AccessDenied : TokenElevation.Unknown);
        }
        try
        {
            var path = ImagePath(handle);
            return new ProcessFacts(pid, StartTime(handle), path, FileVersion(path), ElevationOf(handle));
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>A process's start time, as .NET's `Process.StartTime` (converted to UTC) gives it, or null when it is gone or unreadable.</summary>
    /// <param name="pid">The process id.</param>
    /// <returns>The start time, or null.</returns>
    public static DateTimeOffset? StartTimeOf(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == 0)
            return null;
        try
        {
            return StartTime(handle);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>Reads module paths on the same read-only handle used to check the exact process generation.</summary>
    public static unsafe IReadOnlyList<string> LoadedModulePaths(int pid, DateTimeOffset expectedStart)
    {
        const uint queryInformation = 0x0400;
        const uint vmRead = 0x0010;
        const uint synchronize = 0x00100000;
        const uint stillRunning = 0x00000102;
        const int maxModules = 4096;

        var process = OpenProcess(queryInformation | vmRead | synchronize, false, pid);
        if (process == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            if (StartTime(process) != expectedStart || WaitForProcess(process, 0) != stillRunning)
                throw new IOException("The requested process generation is not running.");

            var modules = new nint[maxModules];
            uint capacity = (uint)(modules.Length * sizeof(nint));
            uint needed;
            fixed (nint* addresses = modules)
                if (!EnumProcessModules(process, addresses, capacity, out needed))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (needed == 0 || needed > capacity || needed % (uint)sizeof(nint) != 0)
                throw new IOException("The loaded module inventory is incomplete.");

            string[] paths = new string[needed / (uint)sizeof(nint)];
            var pathBuffer = new char[32_768];
            fixed (char* path = pathBuffer)
            {
                for (int index = 0; index < paths.Length; index++)
                {
                    var length = GetModuleFileName(process, modules[index], path, (uint)pathBuffer.Length);
                    if (length == 0)
                        throw new Win32Exception(Marshal.GetLastPInvokeError());
                    if (length >= pathBuffer.Length)
                        throw new IOException("A loaded module path exceeds the Windows path bound.");
                    paths[index] = new string(pathBuffer, 0, (int)length);
                }
            }

            if (WaitForProcess(process, 0) != stillRunning)
                throw new IOException("The requested process exited during module enumeration.");
            return paths;
        }
        finally { CloseHandle(process); }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "K32EnumProcessModules", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EnumProcessModules(nint process, nint* modules, uint capacity, out uint needed);

    [LibraryImport("kernel32.dll", EntryPoint = "K32GetModuleFileNameExW", SetLastError = true)]
    private static unsafe partial uint GetModuleFileName(nint process, nint module, char* path, uint capacity);

    [LibraryImport("kernel32.dll", EntryPoint = "WaitForSingleObject", SetLastError = true)]
    private static partial uint WaitForProcess(nint process, uint milliseconds);

    /// <summary>This process's own elevation.</summary>
    /// <returns>True when it runs elevated; false when not, or when it cannot tell.</returns>
    public static bool SelfElevated() => ElevationOf(GetCurrentProcess()) == TokenElevation.Elevated;

    private static DateTimeOffset? StartTime(nint handle)
    {
        if (!GetProcessTimes(handle, out var creation, out _, out _, out _) || creation <= 0)
            return null;
        // As Process.StartTime (DateTime.FromFileTime, local) then ToUniversalTime, everywhere else in
        // SW-Agent: the journal and the instance choice compare start times for equality.
        return new DateTimeOffset(DateTime.FromFileTime(creation).ToUniversalTime(), TimeSpan.Zero);
    }

    private static string? ImagePath(nint handle)
    {
        var buffer = new char[1024];
        var size = (uint)buffer.Length;
        return QueryFullProcessImageName(handle, 0, buffer, ref size) && size > 0 ? new string(buffer, 0, (int)size) : null;
    }

    private static string? FileVersion(string? path)
    {
        if (path is null)
            return null;
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return info.FileMajorPart == 0 && info.FileMinorPart == 0 && info.FileBuildPart == 0 && info.FilePrivatePart == 0
                ? null
                : $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}";
        }
        catch (Exception ex) when (ex is FileNotFoundException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static unsafe TokenElevation ElevationOf(nint process)
    {
        if (!OpenProcessToken(process, TokenQuery, out var token))
            return System.Runtime.InteropServices.Marshal.GetLastPInvokeError() == ErrorAccessDenied ? TokenElevation.AccessDenied : TokenElevation.Unknown;
        try
        {
            int elevated;
            if (!GetTokenInformation(token, TokenElevationClass, &elevated, sizeof(int), out _))
                return System.Runtime.InteropServices.Marshal.GetLastPInvokeError() == ErrorAccessDenied ? TokenElevation.AccessDenied : TokenElevation.Unknown;
            return elevated != 0 ? TokenElevation.Elevated : TokenElevation.NotElevated;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    private static int? SessionOf(int pid) => ProcessIdToSessionId(pid, out var session) ? session : null;
}
