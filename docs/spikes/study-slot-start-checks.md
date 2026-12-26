# Study slot start: checks on a real SolidWorks

Not run yet. They check [DESIGN, "Ending a disposable SolidWorks"](../DESIGN.md) against SolidWorks 2026; the automated
tests use a stand-in process.

**Never end a loading SolidWorks on purpose.** It leaves the add-in question (SOLIDWORKS CAM) for the next start in the
owner's profile. No check here provokes it.

## Setup

- Build Debug with `/p:EnableHoldOffProbe=true`.
- In a throwaway copy of `tools/`, make `input("Enter when done")` the first line of `stop()` in
  `e2-holdoff-probe.py`. **Without this the script terminates the bridge 15 s after asking it to quit, which kills a
  loading SolidWorks.**
- Start one empty disposable 2026, wait until it has finished loading, and run
  `e3-public-study-capture.py <app> <pid> <ticks> <evidence.json> --approval-helper <copy of approve-dev-write.ps1> --study-executable <2026 SLDWORKS.exe>`.
  Whether the script still runs as written has not been checked.
- The study's own SolidWorks starts at `study.executable` in the instance's `logs\bridge-*.log`
  (`%LOCALAPPDATA%\SwAgentData-<instance>\`; the evidence file names the instance).

## Checks

1. **Cancel a start.** Right after `study.executable`, choose tray **Stop study job**. Expect `study.stillLoading`, then
   `study.closed … idle timeout` about 11 minutes after loading ends. A normal start of 2026 afterwards asks nothing.
2. **Quit during a load.** Choose tray **Quit** right after `study.executable`. Expect `study.quitWaitsForLoading`, and
   the bridge gone once loading has ended and 15 quiet seconds have passed. A normal start of 2026 asks nothing. If
   loading takes over 2 minutes the quit ends it: cancel the start instead (check 1) on such a PC.
3. **Lock screen during a load.** Choose **Stop study job**, press Win+L, unlock after 3 minutes. Expect no
   `study.waitFailed`, the process still loading, loaded, or closed after its idle time, and no question at the next
   start.

**If an add-in question ever appears by itself** (nobody provoked it): before answering, read `StartupProcessCompleted`
of that process, with the `WINDOWS` block of `tools/s11-s2-acceptance.py` and
`[OwnSolidWorks]::Find('SolidWorks_PID_<pid>').StartupProcessCompleted`. `False` or no object is expected. `True` would
mean only the open dialog keeps such a SolidWorks from counting as settled. Then answer **Yes**.

## Tray looks

1. **Status line.** During check 1 open the tray menu: "Hidden SolidWorks still starting; quitting SW-Agent ends it",
   gone once it has settled.
2. **Quit notice.** During check 2: "SW-Agent is waiting for its hidden SolidWorks to finish starting before it quits."
3. **Notice at the next start.** No SolidWorks needed: with the test instance stopped, write any sentence to
   `study-notice.txt` in its data folder and start it with `--instance <name> --test-allow-none`. The balloon shows that
   sentence once, and the file is gone.
