using System.ComponentModel;
using System.Diagnostics;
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
/// Reads processes without opening them for more than `PROCESS_QUERY_LIMITED_INFORMATION` (never
/// `Process.MainModule`, which needs `PROCESS_VM_READ` and fails on an elevated process). Any thread.
/// </summary>
public static class ProcessScan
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
