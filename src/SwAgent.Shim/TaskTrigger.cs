using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SwAgent.Shim;

/// <summary>What a trigger of the bridge's scheduled task did.</summary>
internal enum TriggerOutcome
{
    /// <summary>The task was asked to run (by COM, or the detached <c>schtasks /run</c> was started).</summary>
    Started,

    /// <summary>There is no such task (a Phase A dev install, or none): no start is possible.</summary>
    Missing,

    /// <summary>The task is disabled: a dev install or an update is swapping files.</summary>
    Disabled,

    /// <summary>The task runs already (a bridge coming up, or a killed one not yet seen to end): nothing was run; look again soon.</summary>
    Running,

    /// <summary>Neither COM nor <c>schtasks</c> could be started.</summary>
    Failed,
}

/// <summary>Starts the bridge through its scheduled task (SPEC/02 §11.2); never as the shim's child.</summary>
internal interface ITaskTrigger
{
    /// <summary>Triggers the task once.</summary>
    /// <returns>What happened, and a detail for the log.</returns>
    (TriggerOutcome Outcome, string Detail) Run();
}

/// <summary>
/// The product trigger (SPEC/02 §11.2): the Task Scheduler COM API first; when that fails for another reason than
/// a missing or disabled task, <c>schtasks /run /tn &lt;name&gt;</c> started fully detached (<c>CreateProcess</c>, no
/// inherited handles, <c>DETACHED_PROCESS | CREATE_NO_WINDOW | CREATE_BREAKAWAY_FROM_JOB</c>, System32 as its working
/// directory, never waited on), as spike 7 proved from a WSL-launched AOT shim.
/// </summary>
/// <param name="taskName">The task's name (<see cref="Core.Ipc.Endpoints.BridgeTaskName"/>).</param>
internal sealed class ScheduledTaskTrigger(string taskName) : ITaskTrigger
{
    /// <inheritdoc/>
    public (TriggerOutcome Outcome, string Detail) Run()
    {
        var (com, detail) = TaskSchedulerCom.Run(taskName);
        switch (com)
        {
            case ComRunOutcome.Started:
                return (TriggerOutcome.Started, "COM: " + detail);
            case ComRunOutcome.Missing:
                return (TriggerOutcome.Missing, "COM: " + detail);
            case ComRunOutcome.Disabled:
                return (TriggerOutcome.Disabled, "COM: " + detail);
            case ComRunOutcome.Running:
                return (TriggerOutcome.Running, "COM: " + detail);
            default:
                var started = StartSchtasks(taskName, out var why);
                return started
                    ? (TriggerOutcome.Started, $"COM failed ({detail}); schtasks /run started detached")
                    : (TriggerOutcome.Failed, $"COM failed ({detail}); schtasks could not be started ({why})");
        }
    }

    private static bool StartSchtasks(string taskName, out string why)
    {
        var system = Environment.SystemDirectory;
        var exe = Path.Combine(system, "schtasks.exe");
        var commandLine = $"\"{exe}\" /Run /TN \"{taskName}\"";
        var flags = ShimNative.DetachedProcess | ShimNative.CreateNoWindow | ShimNative.CreateBreakawayFromJob;
        if (!TryCreate(exe, commandLine, flags, system, out var info, out var error) && error == ShimNative.ErrorAccessDenied)
        {
            // The shim's job does not allow breakaway: start it inside the job; it ends at once anyway.
            flags &= ~ShimNative.CreateBreakawayFromJob;
            TryCreate(exe, commandLine, flags, system, out info, out error);
        }
        if (info.Process == 0)
        {
            why = "CreateProcess error " + error.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return false;
        }
        ShimNative.CloseHandle(info.Thread);
        ShimNative.CloseHandle(info.Process);
        why = "";
        return true;
    }

    private static bool TryCreate(string exe, string commandLine, uint flags, string directory, out ShimNative.ProcessInformation info, out int error)
    {
        var startup = new ShimNative.StartupInfo { Cb = Unsafe.SizeOf<ShimNative.StartupInfo>() };
        var buffer = Marshal.StringToHGlobalUni(commandLine);
        try
        {
            var ok = ShimNative.CreateProcess(exe, buffer, 0, 0, inheritHandles: false, flags, 0, directory, in startup, out info);
            error = ok ? 0 : Marshal.GetLastPInvokeError();
            if (!ok)
                info = default;
            return ok;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
