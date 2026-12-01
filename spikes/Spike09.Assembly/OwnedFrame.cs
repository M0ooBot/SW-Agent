using static SwAgent.Spikes.Spike06.Worker.NativeMethods;

namespace SwAgent.Spikes.Spike09;

internal static class OwnedFrame
{
    public static void Show(int pid, nint frame)
    {
        RequireOwner(pid, frame);
        _ = ShowWindow(frame, SW_SHOWNOACTIVATE);
        RequireVisible(pid, frame);
    }

    public static void RequireVisible(int pid, nint frame)
    {
        RequireOwner(pid, frame);
        if (!IsWindowVisible(frame) || IsIconic(frame))
            throw new InvalidOperationException($"The frame {frame} owned by PID {pid} is hidden or minimized.");
    }

    public static void RequireOverlay(int pid, nint frame, long overlay)
    {
        RequireVisible(pid, frame);
        var windows = Win32Windows.TopLevelOf(System.Environment.ProcessId, visibleOnly: true);
        if (!windows.Any(window => window.Hwnd == overlay && window.Owner == frame.ToInt64() &&
            window.Width > 0 && window.Height > 0 && window.Enabled && !window.Iconic))
            throw new InvalidOperationException("The hold-off overlay is not visible and owned by the SolidWorks frame.");
    }

    private static void RequireOwner(int pid, nint frame)
    {
        _ = OwnedInstances.Require(pid);
        if (frame == 0 || GetWindowThreadProcessId(frame, out uint owner) == 0 || owner != pid)
            throw new InvalidOperationException("The frame handle did not belong to the owned SolidWorks process.");
    }
}
