using System.Globalization;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike01.Worker;

// Spike 1's worker: Spike01.Worker --pid <SolidWorks PID> --role <name> [--retry-window-ms <ms>]
// Attaches to the SolidWorks the parent started (and nothing else), then runs JSON commands from stdin
// one at a time, printing JSON events on stdout (SPEC/00 "Harness": ChildProcess).

int swPid = 0;
string role = "worker";
var retryWindow = TimeSpan.FromSeconds(10);
for (int i = 0; i + 1 < args.Length; i += 2)
{
    switch (args[i])
    {
        case "--pid": swPid = int.Parse(args[i + 1], CultureInfo.InvariantCulture); break;
        case "--role": role = args[i + 1]; break;
        case "--retry-window-ms": retryWindow = TimeSpan.FromMilliseconds(int.Parse(args[i + 1], CultureInfo.InvariantCulture)); break;
        default:
            await Console.Error.WriteLineAsync($"unknown argument {args[i]}");
            return 2;
    }
}
if (swPid == 0)
{
    await Console.Error.WriteLineAsync("usage: Spike01.Worker --pid <SolidWorks PID> --role <name> [--retry-window-ms <ms>]");
    return 2;
}

using var output = ChildProtocol.OpenOutput();
using var log = new JsonLog($"worker:{role}#{Environment.ProcessId}").To(output);
log.Event("worker.started", new { role, swPid, retryWindowMs = retryWindow.TotalMilliseconds });

// The root-wide claims (OwnedInstances, OwnDocuments) hold only for a root that is provably the spikes' own.
try { _ = SpikePaths.Root; }
catch (InvalidOperationException ex)
{
    log.Event("worker.attachFailed", new { error = ex.Message, type = "SpikesRootRefused" });
    return 1;
}

using var sta = new Sta($"worker-{role}-sta", log, retryWindow);
SwSession session;
try
{
    session = await SwSession.Attach(sta, log, swPid);
}
catch (Exception ex)
{
    log.Event("worker.attachFailed", new { error = ex.Message, type = ex.GetType().Name, hresult = ComErrors.Hex(ex.HResult) });
    return 1;
}

var commands = new Commands(session, log);
await ChildProtocol.Run(log, commands.Handle);
await commands.ReleaseAll();
await session.Detach();
log.Event("worker.exiting");
return 0;
