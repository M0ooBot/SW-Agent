# Spike 7 — Bridge start and shim life from WSL

**Status: finished (2026-11-18).** All three questions are answered. The first two runs used
the **JIT build** of the stand-in shim, because the Native AOT publish needed the MSVC linker,
which was not installed. Once the C++ build tools were installed, a third run later the same day
used the **Native AOT** shim (`"shimKind": "native-aot"`, `"nativeAot": true` in
the shim's own facts; a 2.4 MB self-contained exe). Every result held under AOT.

## Answers

| Question | Answer |
|---|---|
| Does a shim launched through WSL interop start the bridge through the scheduled task, detached, with the user's interactive non-elevated token, without holding the interop call or its stdio? | **Yes, by both triggers, in all 12 starts (3 runs × 4; 4 of them by the Native AOT shim).** The WSL command returned with exit 0 in **0.05–0.17 s**, its pipes reaching end-of-file at the same moment, with stdio as pipes or `/dev/null` alike. The bridge ran as the user, **not elevated** (limited token, medium integrity), in the interactive session (1), with **no stdin/stdout/stderr handles**, no console window, **working directory `C:\…\bridge`** (the task's; the shim's own was `\\wsl.localhost\Ubuntu\home\…`), no `WSLENV`, normal priority, its parent the Task Scheduler service. A second trigger while it ran started no second bridge (`IgnoreNew`). |
| Which trigger works under Native AOT? | **Both.** The Task Scheduler COM API (`ITaskService` → `GetFolder` → `GetTask` → `IRegisteredTask.Run`, through source-generated COM interop: `[GeneratedComInterface]`, `ComWrappers`) returned `S_OK` and a running task whose `EnginePID` was the bridge's, and the detached `schtasks /run` (`CreateProcess`, no handle inheritance, `DETACHED_PROCESS \| CREATE_NO_WINDOW \| CREATE_BREAKAWAY_FROM_JOB`, `0x09000008`) started and exited 0, in both stdio wirings. AOT against JIT (same code; the table below) is faster in everything the shim itself does, and nothing else differs. |
| Does the Windows shim exit when its WSL client dies? | **Yes, within 3–10 ms, in all five ways tried** (stdin closed, the shell killed, the shell hung up, the WSL process tree killed, the interop proxy killed), never orphaned, in all three runs (AOT: 3–8 ms). When stdin closed or the shell was killed, it saw stdin end and exited by itself (exit 0). In the other three ways it was **ended from outside** (exit 1): WSL interop terminates the Windows process when its Linux-side proxy goes. Under JIT the shim never got to log its own exit in those three. The faster AOT shim saw stdin end and logged its exit in two of them (tree killed, proxy killed), and was still terminated (exit 1). So whether the shim's own exit path runs is a race. |

Native AOT against JIT (runs 232132 against 141310 and 141030; the same code and machine):

| Measure | Native AOT | JIT |
|---|---|---|
| WSL command returns (process start → exit, through interop) | 0.052–0.116 s | 0.085–0.165 s |
| Shim's own time, `Main` → exit, trigger then exit | 16–39 ms | 38–71 ms |
| COM trigger, connect → `Run` → running task read | 14–37 ms (`Run` itself 0.7–1.2 ms) | 24–48 ms (`Run` 1.4–1.8 ms) |
| `schtasks /run`: `CreateProcess` / schtasks' exit after it | 5.5–5.9 ms / 12–15 ms | 6.0–9.8 ms / 10–14 ms |
| Windows shim gone after its WSL client dies | 3–8 ms | 5–10 ms |
| Shim's first stdin line after `Main` (life part; includes the COM trigger, and depends on when the script writes its line) | 16–45 ms | 44–79 ms |

The WSL interop launch dominates the start. With stdio on `/dev/null` both builds returned in about
0.115 s (one JIT start 0.165 s); with pipes, AOT returned in 0.05 s and JIT in 0.09 s.

## Decision

`DESIGN.md` edits made on 2026-11-18:
- **§6.3** (Lifetime): answered; **no parent-liveness check**: the shim exits (or is ended) within
  10 ms whichever way its WSL client dies, and its Windows parent is the shared, long-lived
  `wsl.exe` (started hours before the test, still alive after it), which a liveness check could not
  use anyway. Nothing may depend on the shim's own exit path running, since it is often killed.
- **§6.4** (On demand): both triggers proven from WSL under JIT; the COM trigger stays preferred
  and `schtasks /run` (fully detached) the proven fallback; the AOT half is open; the task's
  priority value (P7-2).
- **§19** Phase 0 status; **§20** question 3, with the AOT build as a question for the user.

`DESIGN.md` edits made later on 2026-11-18, after the Native AOT run:
- **§6.3**: the AOT timings, and the race: even a shim that has seen stdin end can be terminated
  before its own exit finishes.
- **§6.4**: both triggers proven under Native AOT. The COM trigger is the shim's trigger, and the
  detached `schtasks /run` stays the proven fallback (equally proven under AOT).
- **§19**: spike 7 finished; **§20** question 3: spike 7 fully settled, and the MSVC linker
  question removed (the build tools are installed).

**Decided by the coordinator (2026-11-18):**
- **P7-1. Finishing the AOT half: left to the user**, as an open question in §20: install the MSVC
  build tools (the C++ workload) on the development machine? **Resolved the same day:** the user
  installed them. The AOT shim was published and the spike re-run (run 232132); both triggers work
  under Native AOT.
- **P7-2. Task priority: adopted.** The installer's task XML writes `<Priority>5</Priority>`
  explicitly (§6.4). Reason: 5 gives the normal priority class §6.4 asks for (the bridge ran at
  normal here); Task Scheduler's default, 7, is below normal.

## Evidence

- No SolidWorks involved. Windows with WSL 2 (distro Ubuntu), .NET 10.0.15.
- **2026-11-18, JIT runs**, automatic, by the coordinator with the user's consent, no manual steps. The
  on-demand task `\SwAgentSpike07` was registered from `spikes/Spike07/SwAgentSpike07.xml`
  (interactive token, not elevated, no time limit, runs on battery, `IgnoreNew`).
- JIT run used: `C:\SwAgentSpikes7\runs\spike07\wsl-20261118-141310-summary.json` (with
  `wsl-20261118-141310.jsonl`, `bridge-*.jsonl`, `shim-20261118-141310-*.jsonl`);
  corroborating: `wsl-20261118-141030-summary.json` (same results). Spike code:
  `spikes/Spike07`, `spikes/Spike07.Shim`, `spikes/Spike07.Bridge`, `spikes/Spike07.Shared`.

JIT excerpts (`wsl-20261118-141310-summary.json`; fields trimmed, values unchanged, the user and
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

**2026-11-18, Native AOT run**, automatic, by a builder agent with the user's consent, no manual
steps, the same task XML registered the same way (with the bridge's `--root`). The run:
`C:\SwAgentSpikes7\runs\spike07\wsl-20261118-232132-summary.json` (with
`wsl-20261118-232132.jsonl`, `bridge-*.jsonl`, `shim-20261118-232132-*.jsonl`; the stamp is
local time, 2026-11-18 23:21; the logs' UTC times read 2026-11-19 04:21). The task was removed afterwards
(`-Action Status`: "No task \SwAgentSpike07 is registered"), and no stand-in process was left.

Excerpts (`wsl-20261118-232132-summary.json`; fields trimmed, values unchanged):

Start, COM trigger, stdio `/dev/null`, by the AOT shim:

```json
{"via":"com","stdio":"devnull","exitCode":0,"wslReturnSeconds":0.116,"wslPipesEofSeconds":0.116,"comRun":{"hr":"0x00000000","ms":0.7},"comRunningTask":{"state":"running","enginePid":68452},"shimTrigger":{"ok":true,"ms":37.366},"shimExit":{"reason":"then-exit","aliveSeconds":0.039},"bridgeStarted":true}
{"ev":"shim facts","exe":"C:\\SwAgentSpikes7\\state\\spike07\\shim-aot\\Spike07.Shim.exe","commandLine":"Spike07.Shim.exe trigger --via com --then exit --tag 20261118-232132-start-com-devnull","nativeAot":true,"runtime":".NET 10.0.15","job":{"inJob":true,"limitFlags":"0x00000800","breakawayOk":true,"silentBreakawayOk":false,"killOnJobClose":false}}
{"t":"2026-11-19T04:21:34.1233542Z","src":"bridge","ev":"bridge.start","pid":68452,"root":"C:\\SwAgentSpikes7","rootFrom":"--root","facts":{"workingDirectory":"C:\\SwAgentSpikes7\\state\\spike07\\bridge","sessionId":1,"token":{"elevated":false,"elevationType":"limited","tokenSessionId":1,"integrity":"medium"},"parent":{"pid":3852,"alive":null,"openError":5},"stdio":{"stdin":{"handle":0,"type":"none"},"stdout":{"handle":0,"type":"none"},"stderr":{"handle":0,"type":"none"}},"hasConsoleWindow":false,"priorityClass":"normal","wslEnv":null}}
{"secondTrigger":{"exitCode":0,"secondBridgeStarted":false,"comRun":{"hr":"0x00000000"}},"taskAfter":{"state":"ready","lastRunTime":"2026-11-19T04:21:34.0000000Z","lastTaskResult":"0x00000000"}}
{"via":"schtasks","stdio":"pipes","exitCode":0,"wslReturnSeconds":0.055,"schtasks":{"flags":"0x09000008","inheritHandles":false,"ok":true,"ms":5.537},"schtasksExited":{"exitCode":0,"ms":11.856},"shimExit":{"aliveSeconds":0.019},"bridgeStarted":true,"secondTrigger":{"secondBridgeStarted":false}}
```

Shim life, AOT (`shimExit` is the shim's own last log line; `watch` is the Windows-side watcher):

```json
{"scenario":"stdin-closed","windowsShimExitedSeconds":0.003,"orphaned":false,"shellAliveAfter":true,"proxyAliveAfter":false,"watch":{"exited":true,"exitCode":0},"shimExit":{"t":"2026-11-19T04:22:11.7666789Z","reason":"stdin-eof"},"endedAt":"2026-11-19T04:22:11.766180Z"}
{"scenario":"shell-killed","windowsShimExitedSeconds":0.004,"orphaned":false,"shellAliveAfter":false,"proxyAliveAfter":false,"watch":{"exited":true,"exitCode":0},"shimExit":{"t":"2026-11-19T04:22:13.9298507Z","reason":"stdin-eof"},"endedAt":"2026-11-19T04:22:13.929430Z"}
{"scenario":"shell-hup","windowsShimExitedSeconds":0.003,"orphaned":false,"shellAliveAfter":false,"proxyAliveAfter":false,"watch":{"exited":true,"exitCode":1},"shimExit":null,"endedAt":"2026-11-19T04:22:15.334436Z"}
{"scenario":"tree-killed","windowsShimExitedSeconds":0.008,"orphaned":false,"shellAliveAfter":false,"proxyAliveAfter":false,"watch":{"exited":true,"exitCode":1},"shimExit":{"t":"2026-11-19T04:22:16.7328321Z","reason":"stdin-eof"},"endedAt":"2026-11-19T04:22:16.732514Z"}
{"scenario":"proxy-killed","windowsShimExitedSeconds":0.003,"orphaned":false,"shellAliveAfter":true,"proxyAliveAfter":false,"watch":{"exited":true,"exitCode":1},"shimExit":{"t":"2026-11-19T04:22:18.1435064Z","reason":"stdin-eof"},"endedAt":"2026-11-19T04:22:18.143125Z"}
```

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
5. **A process that has already seen its stdin end can still be terminated by WSL interop** before
   its own exit finishes (the AOT shim's log said "stdin-eof", and its exit code was still 1).
   Cleanup must never rely on the shim's exit path running.
