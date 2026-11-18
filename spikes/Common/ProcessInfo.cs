using System.ComponentModel;
using System.Diagnostics;
using static SwAgent.Spikes.NativeMethods;

namespace SwAgent.Spikes;

/// <summary>A running SolidWorks process as seen from outside (no COM).</summary>
public sealed record SwProcess(int Pid, string? ImagePath, long? StartTimeUtcTicks, string? MainWindowTitle, bool StartedByHarness);

public static class ProcessInfo
{
    /// <summary>The full image path, or null if the process is gone or not readable (an elevated process).</summary>
    public static string? ImagePath(int pid)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var buffer = new char[1024];
            uint size = (uint)buffer.Length;
            return QueryFullProcessImageName(h, 0, buffer, ref size) ? new string(buffer, 0, (int)size) : null;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    /// <summary>The process start time in UTC ticks, or null if it cannot be read.</summary>
    public static long? StartTimeUtcTicks(Process process)
    {
        try { return process.StartTime.ToUniversalTime().Ticks; }
        catch (Win32Exception) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>Every SLDWORKS.exe running, of any version, whoever started it. Reads only.</summary>
    public static IReadOnlyList<SwProcess> SolidWorksProcesses()
    {
        var list = new List<SwProcess>();
        foreach (var p in Process.GetProcessesByName("SLDWORKS"))
        {
            using (p)
            {
                string? title = null;
                try { title = p.MainWindowTitle; }
                catch (InvalidOperationException) { }
                list.Add(new SwProcess(p.Id, ImagePath(p.Id), StartTimeUtcTicks(p), title, OwnedInstances.TryVerify(p.Id, out _)));
            }
        }
        return list;
    }
}
