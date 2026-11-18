using System.Diagnostics;
using System.Globalization;
using SwAgent.Spikes.Spike07;

// Spike 7's stand-in shim (SPEC/00 spike 7). Run from WSL by spikes/Spike07/spike07_wsl.py; see spikes/README.md.
// Logs to <root>\runs\spike07\shim-<tag>.jsonl (and stderr). Touches nothing but the scheduled task it is told to run,
// and only when told to: "info", "probe" and "stop-bridge" run nothing.

const string Usage = """
    Spike07.Shim info                    Log how this process was started (parent, token, stdio, job) and exit.
    Spike07.Shim probe                   Read the task through the Task Scheduler COM API (state, last run, XML);
                                         does not run it. With no task registered it fails at GetTask, logged.
    Spike07.Shim trigger --via com|schtasks [--then stdin|exit] [--wait-trigger-exit] [--max-minutes N]
                                         Start the task: (com) ITaskService.Connect, GetFolder, GetTask,
                                         IRegisteredTask.Run; (schtasks) schtasks /run, fully detached. Then
                                         live until stdin closes (stdin, the default) or exit at once (exit).
                                         --wait-trigger-exit (schtasks, with --then exit): before exiting, wait
                                         up to 10 s for schtasks to end and log its exit code (the real shim
                                         never waits; the spike wants the code on record).
    Spike07.Shim stop-bridge             Set the stand-in bridge's stop event.
    Spike07.Shim wait-exit --pid N [--timeout-seconds S]
                                         Wait (default 60 s) for process N to exit and log when, with its exit
                                         code: the spike's precise clock for "how fast the shim exits" when a
                                         shim is killed and cannot log its own end.

    Options for all: --task <name> (default SwAgentSpike07), --tag <word> (log file shim-<tag>.jsonl;
    default shim-<pid>.jsonl). Exit codes: 0 done, 1 failed, 2 bad arguments, 4 lifetime cap reached.
    """;

var started = Stopwatch.StartNew();
if (args.Length == 0 || args[0] is "--help" or "-h")
{
    Console.Error.WriteLine(Usage);
    return args.Length == 0 ? 2 : 0;
}

string command = args[0];
string task = Spike07Names.TaskName;
string? via = null, then = "stdin", tag = null;
bool waitTriggerExit = false;
int maxMinutes = 30, pid = 0, timeoutSeconds = 60;
for (int i = 1; i < args.Length; i++)
{
    string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
    try
    {
        switch (args[i])
        {
            case "--task": task = Next(); break;
            case "--via": via = Next(); break;
            case "--then": then = Next(); break;
            case "--wait-trigger-exit": waitTriggerExit = true; break;
            case "--tag": tag = Next(); break;
            case "--max-minutes": maxMinutes = int.Parse(Next(), NumberStyles.None, CultureInfo.InvariantCulture); break;
            case "--pid": pid = int.Parse(Next(), NumberStyles.None, CultureInfo.InvariantCulture); break;
            case "--timeout-seconds": timeoutSeconds = int.Parse(Next(), NumberStyles.None, CultureInfo.InvariantCulture); break;
            default: throw new ArgumentException($"Unknown option {args[i]}.");
        }
    }
    catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
    {
        Console.Error.WriteLine(ex.Message + "\n" + Usage);
        return 2;
    }
}
bool valid = command switch
{
    "info" or "probe" or "stop-bridge" => true,
    "trigger" => via is "com" or "schtasks" && then is "stdin" or "exit" && maxMinutes > 0
                 && (!waitTriggerExit || (via == "schtasks" && then == "exit")),
    "wait-exit" => pid > 0 && timeoutSeconds > 0,
    _ => false,
};
if (!valid || (tag is not null && tag.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
{
    Console.Error.WriteLine(Usage);
    return 2;
}

if (!Spike07Names.RootIsMarked)
{
    Console.Error.WriteLine($"The spikes root {Spike07Names.Root} is missing or has no {Spike07Names.MarkerFile}: run spikes\\Spike07\\spike07.ps1 -Action Build first (it prepares the root).");
    return 2;
}

using var log = new SpikeLog("shim", Path.Combine(Spike07Names.LogFolder, $"shim-{tag ?? Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}.jsonl"), Console.Error);
log.Event("shim.start",
    ("command", command), ("via", via), ("then", then), ("task", task), ("tag", tag),
    ("facts", ProcessFacts.Collect()));

switch (command)
{
    case "info":
        log.Event("shim.exit", ("reason", "info"), ("aliveSeconds", started.Elapsed.TotalSeconds));
        return 0;

    case "probe":
    {
        bool ok = TaskSchedulerCom.Probe(log, task);
        log.Event("shim.exit", ("reason", "probe"), ("ok", ok), ("aliveSeconds", started.Elapsed.TotalSeconds));
        return ok ? 0 : 1;
    }

    case "stop-bridge":
    {
        bool found = EventWaitHandle.TryOpenExisting(Spike07Names.StopEvent, out var stop);
        if (found)
        {
            using (stop) stop!.Set();
        }
        log.Event("shim.stopBridge", ("eventFound", found), ("meaning", found ? "set" : "no bridge is running in this session"));
        return found ? 0 : 1;
    }

    case "wait-exit":
        return ExitWatch.Wait(log, pid, TimeSpan.FromSeconds(timeoutSeconds));

    default:
    {
        var clock = Stopwatch.StartNew();
        Thread? schtasksWatcher = null;
        bool ok = via == "com"
            ? TaskSchedulerCom.Run(log, task)
            : SchtasksLauncher.Start(log, task, logExitCode: then == "stdin" || waitTriggerExit, out schtasksWatcher);
        log.Event("trigger.done", ("via", via), ("ok", ok), ("ms", clock.Elapsed.TotalMilliseconds), ("aliveSeconds", started.Elapsed.TotalSeconds));
        if (then == "exit")
        {
            if (waitTriggerExit && schtasksWatcher is not null && !schtasksWatcher.Join(TimeSpan.FromSeconds(10)))
                log.Event("schtasks.notExitedWithin10s");
            log.Event("shim.exit", ("reason", "then-exit"), ("aliveSeconds", started.Elapsed.TotalSeconds));
            return ok ? 0 : 1;
        }
        return ShimLife.Run(log, started, TimeSpan.FromMinutes(maxMinutes));
    }
}
