using System.Globalization;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike06.Worker;
using static SwAgent.Spikes.Spike06.Worker.NativeMethods;

// Spike 6's worker: Spike06.Worker --pid <SolidWorks PID> --role <name>
// Holds input off the SolidWorks the parent started (and no other) on command; see Commands. Killed by the parent to
// see the hold-off vanish with it, and in the parent's kill-on-close job, so it never outlives the parent.

int swPid = 0;
string role = "holdoff";
for (int i = 0; i + 1 < args.Length; i += 2)
{
    switch (args[i])
    {
        case "--pid": swPid = int.Parse(args[i + 1], CultureInfo.InvariantCulture); break;
        case "--role": role = args[i + 1]; break;
        default:
            await Console.Error.WriteLineAsync($"unknown argument {args[i]}");
            return 2;
    }
}
if (swPid == 0)
{
    await Console.Error.WriteLineAsync("usage: Spike06.Worker --pid <SolidWorks PID> --role <name>");
    return 2;
}

using var output = ChildProtocol.OpenOutput();
using var log = new JsonLog($"worker:{role}#{Environment.ProcessId}").To(output);
// Window positions and the hook's points in physical pixels, as SolidWorks' own (it is DPI-aware).
bool dpiSet = SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
// Set already (by a manifest, say) also counts, if it is per-monitor; anything else refuses every hold-off mechanism.
bool dpiAware = GetAwarenessFromDpiAwarenessContext(GetThreadDpiAwarenessContext()) == DPI_AWARENESS_PER_MONITOR_AWARE;
log.Event("worker.started", new { role, swPid, dpiSet, dpiAware });

IntPtr frame;
try
{
    _ = SpikePaths.Root; // the owned-instance records hold only for a root that is provably the spikes' own
    var owned = OwnedInstances.Require(swPid); // refuses a SolidWorks the harness did not start, or a reused PID
    frame = new IntPtr(owned.FrameHwnd);
    _ = GetWindowThreadProcessId(frame, out uint framePid);
    if (owned.FrameHwnd == 0 || !IsWindow(frame) || framePid != (uint)swPid)
        throw new InvalidOperationException($"The recorded frame window {owned.FrameHwnd} is not a window of SolidWorks PID {swPid}.");
}
catch (Exception ex) when (ex is InvalidOperationException)
{
    log.Event("worker.refused", new { error = ex.Message, type = ex.GetType().Name });
    return 1;
}
log.Event("worker.ready", new { swPid, frame = frame.ToInt64() });

var commands = new Commands(log, swPid, frame, dpiAware);
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    commands.ReleaseNow("ctrlC");
};
AppDomain.CurrentDomain.ProcessExit += (_, _) => commands.ReleaseNow("processExit");

await ChildProtocol.Run(log, commands.Handle);
await commands.Shutdown("stdinClosedOrExit");
log.Event("worker.exiting");
return 0;
