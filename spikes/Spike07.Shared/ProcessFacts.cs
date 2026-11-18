using System.Runtime.InteropServices;
using static SwAgent.Spikes.Spike07.Native;

namespace SwAgent.Spikes.Spike07;

/// <summary>
/// What a process can see about how it was started, logged by both stand-ins at start (SPEC/00 spike 7: "logs its
/// parent, token elevation, session id and working directory", and whether its stdio is clean). Every read is
/// best-effort: a failure becomes an <c>error</c> field, never an exception.
/// </summary>
public static class ProcessFacts
{
    /// <summary>All facts, as a nested JSON object for <see cref="SpikeLog"/>.</summary>
    public static List<(string Key, object? Value)> Collect()
    {
        string cwd = Environment.CurrentDirectory;
        return
        [
            ("exe", Environment.ProcessPath),
            ("commandLine", Environment.CommandLine),
            ("workingDirectory", cwd),
            ("workingDirectoryIsUnc", cwd.StartsWith(@"\\", StringComparison.Ordinal)),
            ("user", Environment.UserDomainName + "\\" + Environment.UserName),
            ("sessionId", SessionId()),
            ("token", Token()),
            ("parent", Parent()),
            ("job", Job()),
            ("stdio", Stdio()),
            ("startupInfo", StartupInfo()),
            ("hasConsoleWindow", GetConsoleWindow() != 0),
            ("priorityClass", PriorityClass()),
            // Not RuntimeFeature.IsDynamicCodeSupported: PublishAot=true switches that off for the JIT build too.
            ("nativeAot", GetModuleHandle("coreclr.dll") == 0),
            ("runtime", RuntimeInformation.FrameworkDescription),
            ("is64Bit", Environment.Is64BitProcess),
            ("wslEnv", Environment.GetEnvironmentVariable("WSLENV")),
        ];
    }

    /// <summary>The parent's PID, or null. Read from the process's own basic information (the PID it was created
    /// from; that process may since have exited, and the PID been reused: see <see cref="ParentWatch"/>).</summary>
    public static int? ParentPid()
    {
        int status = NtQueryInformationProcess(GetCurrentProcess(), 0, out var info, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _);
        return status == 0 ? (int)info.InheritedFromUniqueProcessId : null;
    }

    /// <summary>Creation time (FILETIME ticks) of a process handle, or null.</summary>
    internal static long? CreationTime(nint process) =>
        GetProcessTimes(process, out long creation, out _, out _, out _) ? creation : null;

    internal static unsafe string? ImagePath(nint process)
    {
        char* buffer = stackalloc char[1024];
        uint size = 1024;
        return QueryFullProcessImageName(process, 0, buffer, ref size) ? new string(buffer, 0, (int)size) : null;
    }

    private static object SessionId() =>
        ProcessIdToSessionId((uint)Environment.ProcessId, out uint session) ? session : (object)Error("ProcessIdToSessionId");

    private static List<(string, object?)> Parent()
    {
        int? pid = ParentPid();
        if (pid is null) return [("error", "NtQueryInformationProcess failed")];
        var result = new List<(string, object?)> { ("pid", pid.Value) };
        nint h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid.Value);
        if (h == 0)
        {
            // Only ERROR_INVALID_PARAMETER means there is no such process. Anything else (ERROR_ACCESS_DENIED for the
            // Task Scheduler service that starts the bridge) says nothing about whether the parent is alive.
            int error = Marshal.GetLastPInvokeError();
            result.Add(("alive", error == ERROR_INVALID_PARAMETER ? false : null));
            result.Add(("openError", error));
            return result;
        }
        try
        {
            long? parentCreated = CreationTime(h);
            long? selfCreated = CreationTime(GetCurrentProcess());
            result.Add(("alive", true));
            result.Add(("image", ImagePath(h)));
            // A parent created after this process cannot be its parent: the PID was reused.
            result.Add(("pidReused", parentCreated is not null && selfCreated is not null && parentCreated > selfCreated));
            if (parentCreated is long c) result.Add(("created", DateTime.FromFileTimeUtc(c)));
        }
        finally
        {
            CloseHandle(h);
        }
        return result;
    }

    private static unsafe List<(string, object?)> Token()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out nint token)) return [("error", Error("OpenProcessToken"))];
        try
        {
            int elevated = 0, elevationType = 0;
            uint session = 0;
            var result = new List<(string, object?)>
            {
                ("elevated", GetTokenInformation(token, TokenElevation, &elevated, 4, out _) ? elevated != 0 : (object)Error("TokenElevation")),
                ("elevationType", GetTokenInformation(token, TokenElevationType, &elevationType, 4, out _)
                    ? elevationType switch { 1 => "default", 2 => "full", 3 => "limited", _ => elevationType.ToString(System.Globalization.CultureInfo.InvariantCulture) }
                    : Error("TokenElevationType")),
                ("tokenSessionId", GetTokenInformation(token, TokenSessionId, &session, 4, out _) ? session : (object)Error("TokenSessionId")),
            };

            byte* label = stackalloc byte[256];
            if (GetTokenInformation(token, TokenIntegrityLevel, label, 256, out _))
            {
                nint sid = *(nint*)label; // TOKEN_MANDATORY_LABEL.Label.Sid
                uint rid = *GetSidSubAuthority(sid, (uint)(*GetSidSubAuthorityCount(sid) - 1));
                result.Add(("integrity", rid switch
                {
                    0x0000 => "untrusted",
                    0x1000 => "low",
                    0x2000 => "medium",
                    0x2100 => "medium-plus",
                    0x3000 => "high",
                    0x4000 => "system",
                    _ => $"0x{rid:X4}",
                }));
            }
            else
            {
                result.Add(("integrity", Error("TokenIntegrityLevel")));
            }
            return result;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    private static List<(string, object?)> Job()
    {
        if (!IsProcessInJob(GetCurrentProcess(), 0, out bool inJob)) return [("error", Error("IsProcessInJob"))];
        if (!inJob) return [("inJob", false)];
        if (!QueryInformationJobObject(0, JobObjectExtendedLimitInformation, out var info, (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>(), out _))
            return [("inJob", true), ("limitsError", Error("QueryInformationJobObject"))];
        uint flags = info.BasicLimitInformation.LimitFlags;
        return
        [
            ("inJob", true),
            ("limitFlags", $"0x{flags:X8}"),
            ("breakawayOk", (flags & JOB_OBJECT_LIMIT_BREAKAWAY_OK) != 0),
            ("silentBreakawayOk", (flags & JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK) != 0),
            ("killOnJobClose", (flags & JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE) != 0),
        ];
    }

    private static List<(string, object?)> Stdio() =>
    [
        ("stdin", Describe(STD_INPUT_HANDLE)),
        ("stdout", Describe(STD_OUTPUT_HANDLE)),
        ("stderr", Describe(STD_ERROR_HANDLE)),
    ];

    /// <summary>One standard handle: its value, its file type, and its name where Windows gives one (a disk file's
    /// path, a named pipe's name; an anonymous pipe has none). Read before any thread reads from the handle: a name
    /// query on a synchronous pipe handle with a read pending would block.</summary>
    private static unsafe List<(string, object?)> Describe(int which)
    {
        nint h = GetStdHandle(which);
        if (h == 0 || h == -1) return [("handle", (long)h), ("type", "none")];
        uint type = GetFileType(h);
        int typeError = type == FILE_TYPE_UNKNOWN ? Marshal.GetLastPInvokeError() : 0;
        var result = new List<(string, object?)>
        {
            ("handle", (long)h),
            ("type", (type & 0x7FFF) switch
            {
                FILE_TYPE_DISK => "disk",
                FILE_TYPE_CHAR => GetConsoleMode(h, out _) ? "console" : "char",
                FILE_TYPE_PIPE => "pipe",
                _ => typeError == 0 ? "unknown" : $"unknown (error {typeError})",
            }),
            ("remote", (type & 0x8000) != 0),
        };
        if (type is FILE_TYPE_DISK or FILE_TYPE_PIPE)
        {
            const int size = 2048;
            byte* buffer = stackalloc byte[size];
            if (GetFileInformationByHandleEx(h, FileNameInfo, buffer, size))
            {
                int bytes = Math.Min(*(int*)buffer, size - 4);
                result.Add(("name", new string((char*)(buffer + 4), 0, bytes / 2)));
            }
            else
            {
                result.Add(("nameError", Marshal.GetLastPInvokeError()));
            }
        }
        return result;
    }

    private static List<(string, object?)> StartupInfo()
    {
        GetStartupInfo(out var si);
        return
        [
            ("flags", $"0x{si.dwFlags:X8}"),
            ("usesStdHandles", (si.dwFlags & STARTF_USESTDHANDLES) != 0),
            ("showWindow", (si.dwFlags & STARTF_USESHOWWINDOW) != 0 ? (object)si.wShowWindow : null),
            ("desktop", si.lpDesktop == 0 ? null : Marshal.PtrToStringUni(si.lpDesktop)),
            ("title", si.lpTitle == 0 ? null : Marshal.PtrToStringUni(si.lpTitle)),
        ];
    }

    private static string PriorityClass() => GetPriorityClass(GetCurrentProcess()) switch
    {
        0 => Error("GetPriorityClass"),
        0x40 => "idle",
        0x4000 => "below-normal",
        0x20 => "normal",
        0x8000 => "above-normal",
        0x80 => "high",
        0x100 => "realtime",
        var other => $"0x{other:X}",
    };

    private static string Error(string what) => $"{what} failed (Win32 error {Marshal.GetLastPInvokeError()})";
}
