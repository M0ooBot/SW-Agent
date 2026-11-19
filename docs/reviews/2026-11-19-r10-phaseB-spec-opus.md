# Review r10 — SPEC/02 Phase B, first draft (opus, 2026-11-19)

Reviewed commit c5260fb. The report as returned; the coordinator's decisions follow it.

**Verdict:** SPEC/02 is not ready to build. Three things would fail on the first real run:

- The test jobs never pass through the bridge, so Smoke cannot check the dialog, unresponsive or journal acceptance items.
- The scheduled task sits in a `\SwAgent\` folder that a non-elevated user probably cannot create; spike 7 only proved a task at the root.
- A test bridge started by Task Scheduler would quit at once (its quit signal is stdin closing, and a task gives it no stdin). It would also attach to your own SolidWorks, because the task gives it no `--sw-pid`.

There are also around ten major gaps. The worst for daily use: the reconnecting shim restarts the bridge seconds after you Quit it, and also during a dev install. Everything else is fixable inside the spec. I checked the claims against the current code and spikes and edited no files.

## Findings

**1. Blocker — §7.2 test jobs, §4.1 `test`, §16 Smoke, §17 items 2, 4, 5.** Test jobs reach the worker only through a separate `test` message, and "the Debug bridge exposes them to Smoke only through the worker driver". `src/SwAgent.Smoke/WorkerDriver.cs` stands in for the bridge entirely. So no test job meets the bridge's scheduler, deadlines, watchdog, `sw_modal_dialog` or recovery, which are exactly what Smoke's "dialog", "unresponsive" and "journal" cases check.
*Fix:* Do it as Phase A did `test_sleep` (`src/SwAgent.Bridge/Mcp/ToolCatalog.cs:57-63`). Add a Debug-only MCP tool, say `test_job {what, args, timeoutSeconds}`, behind a Debug switch such as `--test-jobs`. Queue it as a normal `run` with `kind: "test"` so deadlines, suspension and kills apply. Keep it out of the shared list, `--dump-tools` and `tools.json`. Drop the separate `test` message.

**2. Blocker (unverified, one quick check) — §1, §11.1, §2, §16 end to end.** The task goes in the folder `\SwAgent\`, and §1 says "spike 7 did" this. Spike 7 registered `\SwAgentSpike07` at the root (`spikes/Spike07/spike07.ps1:128`, `-TaskPath '\'`), and its shim used `GetFolder("\")`. As far as I know, creating a Task Scheduler folder needs administrator rights, and the dev install runs non-elevated. Separately, task names are global to the machine: a second Windows user's `\SwAgent\Bridge` would collide with the first.
*Fix:* Register at the root as `SwAgent-Bridge-<SID>[-<instance>]` (`Endpoints.BridgeTaskPath(sid, instance)`), with `UserId` set to the SID in the XML as spike 7's template has it. Alternatively, prove a non-elevated folder registration before B2 starts.

**3. Blocker plus safety — §11.1 test-instance action, §16 end to end.**
- **No stdin:** the test task's action is the bridge with only `--instance`. A task-started bridge has no stdin (spike 7: `stdin: none`), and Phase A's `--test-headless` quits as soon as stdin closes (`src/SwAgent.Bridge/Program.cs:104-129`). Without `--test-headless` it shows a tray icon and message boxes.
- **Your SolidWorks:** without `--sw-pid` (which `tests/SwAgent.EndToEnd.Tests/Support/RealBridge.cs:78` always passes) its worker ranks and attaches to your own SolidWorks.
- **No long job:** without `--test-sleep-job` there is no long job for the "`sw_change` long poll gets `bridge_restarted`" case.

*Fix:* The test-task template takes extra Debug arguments (`--sw-pid <test pid>`, `--test-sleep-job`). In Phase B, `--test-headless` quits on the quit event (§11.3) rather than on stdin. Test bridges also skip `RegisterApplicationRestart` unless `--test-crash-after` is given (see 21).

**4. Major — §10.3 and §10.4, `list_changed`.** Neither the bridge nor the shim advertises `tools.listChanged: true`:
- `src/SwAgent.Bridge/Mcp/McpSessionHost.cs:34` uses `new ToolsCapability()`.
- `src/SwAgent.Shim/NoBridgeServer.cs:263-265` writes `{"tools":{}}`.
- A§11 line 841 says `{"tools":{}}` only.

The client keeps the first `initialize` result, and MCP ties that notification to the capability, so a client may ignore the shim's `list_changed`.
*Fix:* Advertise `tools: {listChanged: true}` in the bridge, the built-in list and `tools.json`, and add a test for it.

**5. Major — §4.2 heartbeat.** The spec says `MessagePending` "clears the posted flag" and the window procedure "only clears the flag". Spike 1's working version also removes the message: `TakeHeartbeatFromQueue` calls `PeekMessage(..., PM_REMOVE)` (`spikes/Common/Sta.cs:225-232`). The spike's "once per posted message" result was measured with that removal. Without it, the `WM_APP` posts stay queued during a dialog hold that can last hours (the queue holds 10,000 messages), and `MessagePending` may fire repeatedly on the same message.
*Fix:* State that `MessagePending` removes the heartbeat message from that window (`PM_REMOVE`, that message only) and then clears the flag, exactly as the spike does.

**6. Major — §5.2 UI Automation.**
- **No timeout possible:** a synchronous UI Automation read cannot honour a 1 s budget; `System.Windows.Automation` has no per-call timeout.
- **It messages SolidWorks:** it sends `WM_GETOBJECT` to SolidWorks' UI thread, which contradicts the section's own rule (only `SendMessageTimeout` ≤ 100 ms).
- **It can stall the watchdog:** run on the per-slot watchdog thread, a slow read delays dialog and hold detection, and with it deadline decisions.
- **Empty text:** "read once per handle" can cache empty text; `spikes/Common/UiaText.cs` re-reads after 1 s because a box still being created exposes no text.

*Fix:* Read on one dedicated MTA thread, one read at a time. The watchdog publishes the dialog at once with `text` pending and never waits. A read still running after 1 s is abandoned for that poll. An empty or failed read is retried after 1 s while the handle lives.

**7. Major — §10.3 step 2, §15, D§6.4: Quit and dev install against the auto-start.** After tray **Quit**, or after the dev install sets the quit event, any open agent session sees the pipe absent and triggers the task within about 100 ms to 1 s. Quit is undone. During a dev install, a new bridge starts from the folder being swapped and locks its files, so the swap fails.
*Fix:*
- The dev install runs `Disable-ScheduledTask` before quitting the bridge and re-enables or re-registers after the swap.
- Tray Quit needs a decision. One option: the bridge writes a "quit by user" marker, the shim does not trigger while it exists and tells the agent "SW-Agent was quit from the tray", and the next bridge start clears it. The other: document "restarts on next use" and say so in the tray.

**8. Major — §6, D§7.4 (lists "the bridge restarts after a crash"), D§19 "full recovery order".** A bridge killed or crashed mid-job takes its worker with it, and the SolidWorks call runs on. The new bridge has no memory of that job, so its first worker is not started with `--recovering`. It then uses the normal 60 s start timeout and counts as a failed start, which is the case D§7.4 step 3 exists for.
*Fix:* Persist a per-slot in-flight marker: job id plus SolidWorks PID and start time. It could be an `inFlight` entry in `journal\<slot>.json`, written by the worker at job start, or `running` in `status.json` read at bridge start. A bridge that finds one starts that slot's first worker with `--recovering --recovering-instance`.

**9. Major — §10.1 and §10.3, line relay at a drop.**
- **Truncated line:** `LineReader` returns a final unterminated line at end of stream (`src/SwAgent.Shim/LineReader.cs:59-63`). A bridge that dies mid-write would have a truncated JSON line relayed to the client.
- **Wrong side:** an overlong line from stdin "ends that pipe connection", but the fault is the client's, not the bridge's.
- **Two limits:** 64 MiB here against 16 MiB in `NoBridgeServer.MaxLineBytes`.

*Fix:* In relay mode, drop any partial line when the pipe ends or breaks. Answer an overlong stdin line with -32600 and a null id, keeping the pipe. Use one limit throughout. Also say that all stdout writes (relayed lines, the shim's own answers, `list_changed`) go through one writer, a whole line at a time.

**10. Major — §10, protocol revision 2026-07-28.** SDK 2.4.0, which the bridge uses, also speaks 2026-07-28, which has no `initialize` and uses `server/discover` (`src/SwAgent.Shim/McpProtocolVersions.cs:10-12`). A client on that revision, relayed to the bridge, never sends `initialize`, so there is nothing to cache or replay and the reconnect is undefined.
*Fix:* The shim answers `server/discover` with -32601 itself in every mode and never relays it, so every session uses `initialize`. Add a test for it.

**11. Major, safety — §16 Smoke "pin", "SolidWorks closed and started", "two slots".** "Pin" runs the worker without `--sw-pid` and has no "no other SolidWorks" guard, so it can rank and attach to your SolidWorks (against §2 and A§2). The guard on "closed and started" is racy: you can start SolidWorks mid-case.
*Fix:* A Debug-only allowlist through `selection` (`allowedOnly: [{pid, start}]`), set by Smoke after each SolidWorks it starts. Ranking and the `instances` scan see only those. This covers every multi-instance case, the closed-and-started one included. Also specify the per-slot `--sw-pid` command line that "two slots" needs.

**12. Major — §10.3 step 2, telling "absent" from "busy".** `NamedPipeClientStream.ConnectAsync(timeout)` retries an absent pipe until the timeout and throws `TimeoutException` for absent and busy alike. `File.Exists(@"\\.\pipe\…")` opens a pipe instance, which the bridge would log as `session.noHello`.
*Fix:* Use `WaitNamedPipe(name, 0)`: `ERROR_FILE_NOT_FOUND` means absent, `ERROR_SEM_TIMEOUT` means busy. Or enumerate `\\.\pipe\`. Then connect.

**13. Major, contradiction — §5.1 against §13 and A§5.4.**
- **Recovery hold:** §5.1 makes a recovery hold for a dialog `ModalDialog` and returns `sw_modal_dialog`. §13 keeps "A§5.4's states unchanged", which return `sw_busy "a SolidWorks dialog is waiting: <title>"` (`SupervisorSnapshot.WhatOf`, `src/SwAgent.Bridge/Worker/WorkerSupervisor.cs:88`).
- **Unresponsive text:** `Unresponsive` says "SolidWorks is not responding", while `waiting_for_solidworks` says "waiting for SolidWorks to respond". Nothing says which wins.

*Fix:* One table from (lifecycle state, connection) to error code and `what`, applied in one place. Pin it with the unit test of §13.

**14. Major — §8 recycle against D§4.1 and D§20 item 4.**
- **Thresholds:** DESIGN says 200 compiled scripts or 1.5 GB; the spec says 2,000 assemblies loaded. Queries load into collectible contexts, so a count of "assemblies loaded" says little about leaks.
- **Unworkable trigger:** "a newer worker build on disk" cannot happen. A running worker's files are locked, and every install path stops the bridge first.

*Fix:* Use D's thresholds (compiled assemblies loaded, queries and scripts, 200) or change D§4.1 and §20 together. Drop the on-disk trigger. Assign `privateBytes` and the load count in `status` to batch B1.

**15. Minor — §5.3 and §6, deadline versus the 2 s rule.**
- **Kill on entering a dialog:** a call that enters a dialog less than 2 s before its deadline is "not held" at the check, so it is killed. That is the outcome P1-2 avoids.
- **Stale heartbeat:** nothing says what happens when heartbeats stop arriving. A stale `inComCallSince` would keep a deadline suspended for as long as a dialog is up.

*Fix:* At a due kill, if a dialog is seen and `inComCallSince` is present, decide again once the call is 2 s old. A hold also requires a heartbeat received within the last 3 s.

**16. Minor — §9.3 elevation classifier.** It only covers SolidWorks elevated with SW-Agent not. An elevated worker can open a normal SolidWorks' token, reads "not elevated", and calls it `not-registered`.
*Fix:* Compare against the worker's own elevation and use `reason: "elevation-mismatch"` either way round.

**17. Minor, contradiction — §11.4.** "The `sw_query` description from the installed `SwAgent.Kit.xml`" contradicts A§11 lines 855-857 and the code, where the catalog is only the embedded `src/Shared/mcp-tools.json`.
*Fix:* `tools.json` holds the catalog the bridge serves.

**18. Minor — §10.4 texts.** "A§11's texts" tell the user to "/mcp → reconnect" (`src/SwAgent.Shim/BridgeUnavailable.cs:12,18`). That is wrong once the shim reconnects by itself.
*Fix:* Write Phase B texts for each case: starting, task missing, refused, other elevation. Also say the shim keeps trying the pipe even when the task is missing, since the Run entry or a manual start can still bring the bridge up.

**19. Minor, simplification — §3.3 slot conflicts.** The bridge's "refuse ready and detach" has no tie-break, so two slots can detach each other forever. There is also no defined "detach" behaviour for a `selection` that excludes the attached instance. In Phase B, conflicts only exist in tests.
*Fix:* Keep the exclusions in ranking. The bridge check only logs `slot.conflict`, or the first slot to attach keeps the instance. Define that a worker whose attached instance is excluded detaches between jobs.

**20. Minor, simplification — §7.1 and §9.2 journal.**
- **Migration:** the "both exist" branch (replay two files, then rename to `.old`) is over-built. Entries are keyed per instance, so the bridge can merge `journal.json` into `user.json` before any worker starts, then rename it.
- **Pin switch:** switching instances leaves the old instance's outstanding entries unreplayed. Replay first, or refuse the switch while entries are outstanding or the slot is `left_open`.

**21. Minor — §11.5 `RegisterApplicationRestart`.**
- **"Or a hang":** this only applies when a user closes a hung window through Windows' "not responding" prompt, so for a tray app it is in effect crash-only.
- **Test bridges:** a crashed Debug test bridge would be restarted by Windows after its test has cleaned up.

*Fix:* Say crash-only. Debug test instances register only with `--test-crash-after`.

**22. Minor — §12.2 `status.json`.**
- **No retry:** if all 5 retries fail and no further event comes, the file stays stale.
- **No final write:** nothing is written at Quit, so readers see `ready` from a dead bridge.
- **`File.Replace` quirks:** it needs the target to exist and keeps the old file's attributes.

*Fix:* `File.Move(temp, path, overwrite: true)` retried on a timer until it succeeds. Write a final `solidWorks.state: "stopped"` at Quit. Readers also check `bridge.pid`.

**23. Minor — §7.2 `graphics` entry.** One `featureTree` kind covers two separate settings, `EnableFeatureTree` and `EnableFeatureTreeWindow`. `EnableGraphicsUpdate` is set per model view, but the entry is per document.
*Fix:* Kinds `view` (per view, or all views of the document stated), `featureTree` and `featureTreeWindow`.

**24. Minor — §16 tests.**
- **Unknown argument:** the Debug `slot` argument is rejected as unknown (`src/SwAgent.Bridge/Mcp/ToolArguments.cs:55`). Add it the way `test_sleep` is added, under `--test-slots`, never in dumps or `tools.json`.
- **First call:** the end-to-end first call `db_search` runs on a fresh test data root with no knowledge package. Use `sw_status`, and define "succeeds" as "answered by the bridge".
- **Finding the bridge to kill:** the task-started bridge is not a `Process.Start` child. Find its PID through the task's `EnginePID` or its instance command line.
- **"Unresponsive" timing:** before the kill it lasts milliseconds. Assert it during the recovery wait, with the fixture's rebuild time well above the deadline.
- **Quit with a held call:** waits for the dialog without limit (§6). Say so, and give the dev install's 60 s timeout a clear message.

**25. Minor, build order — §18.**
- **`--slot`:** B1 makes `--slot` a required worker argument, but the bridge's launch arguments, `WorkerDriver` and the fake worker only change in B3. Main breaks between the two merges, so B1 must pass `--slot user` everywhere it launches a worker.
- **`status.json` check:** the end-to-end `status.json` check is listed in B2, but `status.json` is built in B3. Move it.
- **Shared files:** B1 and B2 run in parallel and both edit `src/SwAgent.Core` (Ipc and Hello), `SwAgent.sln` and `SwAgent.CI.slnf`. B1 must add `SwAgent.Win32` and its tests to the CI filter. Give B1 sole ownership of solution and filter edits.
- **Optional simplification (§10.2-10.4):** the shim could always answer `initialize` itself and always replay it to the bridge. That removes the race of a client's `initialize` arriving mid-connect, and runs the replay path at every session start instead of only after drops.


## Coordinator decisions (2026-11-19)

All 25 findings adopted, as proposed unless noted:

- #1 test jobs as a Debug MCP tool `test_job` (`--test-jobs`), queued as `run.kind: "test"` (§7.3); the `test` message dropped.
- #2 task `SwAgent-Bridge-<SID>[-<instance>]` at the root folder (§11.1).
- #3 test task arguments; `--test-headless` quits on the quit event, and on stdin end only when it had a stdin (§11.1, §11.3); test bridges register `RegisterApplicationRestart` only with `--test-crash-after`.
- #4 `listChanged: true` everywhere.
- #5 `PM_REMOVE` of the heartbeat message in `MessagePending`, as spike 1.
- #6 dialog text on a dedicated reader thread, never waited for.
- #7 the dev install disables the task before quitting; **tray Quit is kept** through a quit-by-user marker (a decision to confirm with the user).
- #8 a bridge-side in-flight marker per slot → the next bridge's first worker starts recovering.
- #9, #10, #12, #18 adopted (line handling, `server/discover` → -32601, `WaitNamedPipe`, Phase B texts).
- #11 a Debug allow list in `selection`.
- #13 one table (§5.1) for state → code and `what`.
- #14 D§4.1's thresholds (1.5 GB, 200 scripts or snippets; queries not counted); the on-disk trigger dropped.
- #15 to #17, #19 to #24 adopted; #20: the migration is a merge, and a pin switch is refused while entries are outstanding.
- #25 file ownership for the parallel batches, `--slot user` passed everywhere in B1, `status.json` checks moved to B3; **the optional simplification adopted**: the shim always answers `initialize` itself and replays it at each connect (§10.2, D§6.3).
