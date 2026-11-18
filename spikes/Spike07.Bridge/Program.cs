using System.Diagnostics;
using System.Globalization;
using SwAgent.Spikes.Spike07;

// Spike 7's stand-in bridge (SPEC/00 spike 7). Started by the scheduled task SwAgentSpike07 (never by the shim
// directly). Logs how it was started to <root>\runs\spike07\bridge-<pid>.jsonl, then waits until
// "Spike07.Shim stop-bridge" sets the stop event, or --minutes (default 10) pass, and exits. No window, no
// SolidWorks, nothing else.
//
//   Spike07.Bridge [--minutes N]

int minutes = 10;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--minutes" && i + 1 < args.Length && int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out int m) && m > 0)
        minutes = m;
}

// Without a marked spikes root there is nowhere to log (see Spike07Names.RootIsMarked): nothing to do.
if (!Spike07Names.RootIsMarked) return 2;

var clock = Stopwatch.StartNew();
using var log = new SpikeLog("bridge", Path.Combine(Spike07Names.LogFolder, $"bridge-{Environment.ProcessId}.jsonl"), echo: null);

// Every bridge holds the instance mutex. One that did not create it is a second instance: the task's IgnoreNew
// setting did not hold (or the bridge was started some other way).
using var instance = new Mutex(initiallyOwned: true, Spike07Names.InstanceMutex, out bool firstInstance);
using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, Spike07Names.StopEvent, out bool stopEventCreated);
if (firstInstance) stop.Reset(); // a stop left set by an earlier run must not end this one at once

log.Event("bridge.start",
    ("firstInstance", firstInstance),
    ("stopEventCreated", stopEventCreated),
    ("waitMinutes", minutes),
    ("facts", ProcessFacts.Collect()));

bool stopped;
try
{
    stopped = stop.WaitOne(TimeSpan.FromMinutes(minutes));
}
finally
{
    if (firstInstance) instance.ReleaseMutex();
}

log.Event("bridge.exit", ("reason", stopped ? "stop-event" : "timeout"), ("aliveSeconds", clock.Elapsed.TotalSeconds));
return 0;
