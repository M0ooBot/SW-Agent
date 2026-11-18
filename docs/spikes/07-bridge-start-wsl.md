# Spike 7 — Bridge start and shim life from WSL

**Status: partial (2026-11-18).** Answered: the start through the scheduled task, by both triggers,
from a WSL-launched shim; and the shim's life when its WSL client dies. **Not answered: whether the
triggers work under Native AOT.** The AOT publish of the stand-in shim failed on this machine for
want of the MSVC linker (Visual Studio's "Desktop development with C++" workload, or the C++ build
tools, is not installed), so the runs used the **JIT build of the same shim**
(`"shimKind": "jit (does NOT answer the Native AOT question)"`).

## Answers

| Question | Answer |
|---|---|
| Does a shim launched through WSL interop start the bridge through the scheduled task, detached, with the user's interactive non-elevated token, without holding the interop call or its stdio? | **Yes, by both triggers, in all 8 starts (2 runs × 4).** The WSL command returned with exit 0 in **0.09–0.17 s**, its pipes reaching end-of-file at the same moment, with stdio as pipes or `/dev/null` alike. The bridge ran as the user, **not elevated** (limited token, medium integrity), in the interactive session (1), with **no stdin/stdout/stderr handles**, no console window, **working directory `C:\…\bridge`** (the task's; the shim's own was `\\wsl.localhost\Ubuntu\home\…`), no `WSLENV`, normal priority, its parent the Task Scheduler service. A second trigger while it ran started no second bridge (`IgnoreNew`). |
| Which trigger works under Native AOT? | **Not answered (no AOT build).** Under JIT both work: the Task Scheduler COM API (`ITaskService` → `GetFolder` → `GetTask` → `IRegisteredTask.Run`) through source-generated COM interop (`[GeneratedComInterface]`, `ComWrappers`: the code an AOT build would run, compiled with `PublishAot` on so the AOT and trimming analyzers ran) returned `S_OK` and a running task in **27–43 ms**; `schtasks /run` started by `CreateProcess` with no handle inheritance and `DETACHED_PROCESS \| CREATE_NO_WINDOW \| CREATE_BREAKAWAY_FROM_JOB` (`0x09000008`) started in 6–10 ms and exited 0 about 10 ms later. |
| Does the Windows shim exit when its WSL client dies? | **Yes, within 5–10 ms, in all five ways tried** (stdin closed, the shell killed, the shell hung up, the WSL process tree killed, the interop proxy killed), never orphaned, both runs. Twice it saw stdin end and exited by itself (exit 0); three times it was **ended from outside** (exit 1, no exit line of its own): WSL interop terminates the Windows process when its Linux-side proxy goes. |

## Decision

`DESIGN.md` edits made:
- **§6.3** (Lifetime): answered; **no parent-liveness check**: the shim exits (or is ended) within
  10 ms whichever way its WSL client dies, and its Windows parent is the shared, long-lived
  `wsl.exe` (started hours before the test, still alive after it), which a liveness check could not
  use anyway. Nothing may depend on the shim's own exit path running, since it is often killed.
- **§6.4** (On demand): both triggers proven from WSL under JIT; the COM trigger stays preferred
  and `schtasks /run` (fully detached) the proven fallback; the AOT half is open; the task's
  priority value (P7-2).
- **§19** Phase 0 status; **§20** question 3, with the AOT build as a question for the user.

**Decided by the coordinator (2026-11-18):**
- **P7-1. Finishing the AOT half: left to the user**, as an open question in §20: install the MSVC
  build tools (the C++ workload) on the development machine? With them, publish the stand-in shim
  with AOT and re-run `spikes/Spike07` (`spike07.ps1 -Action Build`, then `spike07_wsl.py`).
  Reason: installing software on the user's machine is the user's call; Phase A's AOT shim needs
  the same linker. Until then the COM trigger stays preferred and the detached `schtasks /run`,
  already proven here, is the fallback.
- **P7-2. Task priority: adopted.** The installer's task XML writes `<Priority>5</Priority>`
  explicitly (§6.4). Reason: 5 gives the normal priority class §6.4 asks for (the bridge ran at
  normal here); Task Scheduler's default, 7, is below normal.

## Evidence

- No SolidWorks involved. Windows with WSL 2 (distro Ubuntu), .NET 10.0.15.
- **2026-11-18**, automatic run by the coordinator with the user's consent, no manual steps. The
  on-demand task `\SwAgentSpike07` was registered from `spikes/Spike07/SwAgentSpike07.xml`
  (interactive token, not elevated, no time limit, runs on battery, `IgnoreNew`).
- Run used: `C:\SwAgentSpikes7\runs\spike07\wsl-20261118-141310-summary.json` (with
  `wsl-20261118-141310.jsonl`, `bridge-*.jsonl`, `shim-20261118-141310-*.jsonl`);
  corroborating: `wsl-20261118-141030-summary.json` (same results). Spike code:
  `spikes/Spike07`, `spikes/Spike07.Shim`, `spikes/Spike07.Bridge`, `spikes/Spike07.Shared`.

Excerpts (`wsl-20261118-141310-summary.json`; fields trimmed, values unchanged, the user and
machine names replaced by `<user>`):

Start, COM trigger, stdio `/dev/null` (the pipes variant: 0.095 s, same facts):

```json
{"via":"com","stdio":"devnull","exitCode":0,"wslReturnSeconds":0.115,"wslPipesEofSeconds":0.115,"comRun":{"hr":"0x00000000","ms":1.369},"comRunningTask":{"state":"running","enginePid":91720},"shimTrigger":{"ok":true,"ms":42.929}}
{"ev":"shim facts","workingDirectory":"\\\\wsl.localhost\\Ubuntu\\home\\m0obot","token":{"elevated":false,"elevationType":"limited","tokenSessionId":1,"integrity":"medium"},"parent":{"pid":57580,"alive":true,"image":"C:\\Program Files\\WSL\\wsl.exe","pidReused":false,"created":"2026-11-18T07:33:23.0881510Z"},"job":{"inJob":true,"limitFlags":"0x00000800","breakawayOk":true,"silentBreakawayOk":false,"killOnJobClose":false},"nativeAot":false}
{"t":"2026-11-18T19:13:12.5082445Z","src":"bridge","ev":"bridge.start","pid":91720,"facts":{"workingDirectory":"C:\\SwAgentSpikes7\\state\\spike07\\bridge","user":"<user>","sessionId":1,"token":{"elevated":false,"elevationType":"limited","tokenSessionId":1,"integrity":"medium"},"parent":{"pid":3852,"alive":null,"openError":5},"job":{"inJob":true,"limitFlags":"0x00000000","breakawayOk":false,"silentBreakawayOk":false,"killOnJobClose":false},"stdio":{"stdin":{"handle":0,"type":"none"},"stdout":{"handle":0,"type":"none"},"stderr":{"handle":0,"type":"none"}},"hasConsoleWindow":false,"priorityClass":"normal","wslEnv":null}}
{"secondTrigger":{"exitCode":0,"secondBridgeStarted":false,"comRun":{"hr":"0x00000000"}},"taskAfter":{"state":"ready","lastRunTime":"2026-11-18T19:13:12.0000000Z","lastTaskResult":"0x00000000"}}
```

Start, `schtasks` trigger (bridge facts identical to the above):

```json
{"via":"schtasks","stdio":"devnull","exitCode":0,"wslReturnSeconds":0.116,"schtasks":{"commandLine":"\"C:\\windows\\system32\\schtasks.exe\" /Run /TN \"SwAgentSpike07\"","flags":"0x09000008","inheritHandles":false,"ok":true,"ms":9.826},"schtasksExited":{"exitCode":0,"ms":9.818}}
```

Shim life (Windows shim watched from Windows by PID; each started from a WSL shell through
interop as a coprocess):

```json
{"scenario":"stdin-closed","windowsShimExitedSeconds":0.01,"orphaned":false,"shellAliveAfter":true,"proxyAliveAfter":false,"watch":{"exited":true,"exitCode":0},"shimExit":{"reason":"stdin-eof"},"parentWatch":{"parentPid":57580,"image":"C:\\Program Files\\WSL\\wsl.exe"}}
{"scenario":"shell-killed","windowsShimExitedSeconds":0.009,"orphaned":false,"shellAliveAfter":false,"proxyAliveAfter":false,"watch":{"exited":true,"exitCode":0},"shimExit":{"reason":"stdin-eof"},"parentWatch":{"parentPid":57580,"image":"C:\\Program Files\\WSL\\wsl.exe"}}
{"scenario":"shell-hup","windowsShimExitedSeconds":0.005,"orphaned":false,"shellAliveAfter":false,"proxyAliveAfter":false,"watch":{"exited":true,"exitCode":1},"shimExit":null,"parentWatch":{"parentPid":57580,"image":"C:\\Program Files\\WSL\\wsl.exe"}}
{"scenario":"tree-killed","windowsShimExitedSeconds":0.005,"orphaned":false,"shellAliveAfter":false,"proxyAliveAfter":false,"watch":{"exited":true,"exitCode":1},"shimExit":null,"parentWatch":{"parentPid":57580,"image":"C:\\Program Files\\WSL\\wsl.exe"}}
{"scenario":"proxy-killed","windowsShimExitedSeconds":0.006,"orphaned":false,"shellAliveAfter":true,"proxyAliveAfter":false,"watch":{"exited":true,"exitCode":1},"shimExit":null,"parentWatch":{"parentPid":57580,"image":"C:\\Program Files\\WSL\\wsl.exe"}}
```

Run 141030: shim exited after 0.005–0.009 s in all five, never orphaned; all four starts returned
in 0.085–0.165 s with a non-elevated bridge in `C:\…\bridge`.

## Surprises (for SW-Macro-Database gotchas; these are Windows/WSL, not SolidWorks)

1. **A Windows exe started from WSL gets the WSL working directory as a UNC path**
   (`\\wsl.localhost\<distro>\…`) and runs inside a job object (breakaway allowed); its parent is
   one long-lived `wsl.exe` shared by every interop launch, not a per-launch process.
2. **WSL interop terminates the Windows process** (exit code 1, no chance to clean up) when the
   Linux-side proxy dies by signal or hang-up; only a closed stdin lets it exit by itself.
3. **A task started by Task Scheduler runs inside a job without breakaway**, so anything it launches
   with `CreateProcess` stays in that job unless launched through the shell (§7.2's "Start
   SolidWorks" already does this).
4. **Native AOT publish on Windows needs the MSVC linker** (the C++ workload or build tools), even
   for a project with no native code.
