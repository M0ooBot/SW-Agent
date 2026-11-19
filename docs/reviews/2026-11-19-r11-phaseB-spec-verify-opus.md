# Review r11 — SPEC/02 Phase B, second round (opus, 2026-11-19)

Reviewed commit efeb268. The report as returned; the coordinator's decisions follow it.

**Verdict:** I edited no files. Round 1 is mostly fixed, but the spec is not ready for B1/B2 yet. The worst new problem is that the Debug allow list (and pins and slot exclusions) reach the worker only after it has already attached. That reopens the risk of tests touching your own SolidWorks. The shim-answered `initialize` also has three holes:
- a session can die on a protocol-version mismatch with a newer bridge;
- the built-in fallback has no product instructions;
- messages that arrive before `initialize`, or during the replay, have no defined handling.

Two build-order problems would also break batch B2.

**Round-1 findings not fully fixed:** #3 (the end-to-end tray-quit case, see 5), #7 (disabled-task trigger, see 7), #8 (marker when no SolidWorks is attached, see 8), #10 (requests before `initialize`, see 3), #11 (allow list arrives too late, see 1), #15 (heartbeat timing, see 9), #25 (file ownership, see 6). All others are fixed.

## Findings

**1. Blocker (safety) — §4.1 `selection`, §2, §3.3, §9.2, §16 Smoke.**
- **What's wrong:** `selection` is "sent after `ready`" (spec line 124). But the worker attaches, and replays, before it sends `ready`: `WorkerRecovery.RunAsync` runs at `src/SwAgent.Host/WorkerHost.cs:147`, `SendReady()` at :168. So the following all come too late:
  - **Allow list:** a Smoke bridge without `--sw-pid` ranks and attaches to your SolidWorks first.
  - **Pin:** a pin read from settings at bridge start causes an attach to the wrong instance, then a switch.
  - **Slot exclusions:** two slots both attach to the same instance at start.
- **Also:** an empty allow list cannot be expressed, because a missing `allowedOnly` means "no limit". The "closed and started" case needs "nothing allowed". The `allow` pipe command can only arrive after the bridge has already started its worker.
- **Fix:**
  - Give the worker its initial selection on its command line (`--selection <json>`), applied before its first ranking or bind. Later changes still go through `selection`.
  - Add a Debug bridge switch, set at start: `--test-allow <pid>@<start>` (repeatable) or `--test-allow-none`.
  - Define `allowedOnly: []` as "nothing allowed".
  - Refuse `--test-jobs` without `--sw-pid` or a `--test-allow*` switch.

**2. Major — §10.2 protocol version on replay.**
- **What's wrong:** the shim answers with its own `McpProtocolVersions.Negotiate` (`src/SwAgent.Shim/McpProtocolVersions.cs:17-26`), then replays the client's original line. The bridge's SDK negotiates again. Any difference ends the session for good in no-bridge mode. Cases:
  - a client version the shim doesn't know (the shim answered "newest");
  - a shim from a long-running session meeting a bridge updated to a newer SDK.
- **Also:** §10.4 has no text for this case.
- **Fix:** the shim rewrites `params.protocolVersion` in the replayed request to the version it answered (`Utf8JsonReader`/`Utf8JsonWriter`, AOT-safe). A Bridge.Tests case checks that the SDK accepts every version in `McpProtocolVersions.Supported` unchanged. Add a §10.4 text for "the bridge answered a different protocol version; restart the agent session".

**3. Major — §10.2/§10.3 lines before `initialize` and during the replay.**
- **(a) During the replay:** between the hello and the bridge's reply to the replayed `initialize`, the client keeps sending (`notifications/initialized`, `tools/list`, `tools/call`). No state says whether these lines are queued, relayed or answered by the shim. If they are relayed early they reach the SDK before its handshake ends. The SDK rejects an early `notifications/initialized`: "only valid after the initialize handshake" is a string in `ModelContextProtocol.Core.dll` 2.4.0.
- **(b) Before `initialize`:** SDK 2.4.0 also accepts 2026-07-28 requests that carry a protocol version in `_meta` and send no `initialize` (strings: "`_meta/io.modelcontextprotocol/protocolVersion` … selected initialize-handshake semantics"). Such a client may skip `server/discover` entirely. Then "a connect that comes first waits for it" waits forever, and every `tools/call` times out after 20 s.
- **Fix:**
  - Add an explicit **connecting** state in which client lines are buffered in order until the replay finishes. Send the cached `notifications/initialized` only if it has arrived, and never twice.
  - Before the client's `initialize`, answer every request except `ping` with `-32600` "send initialize first", and drop notifications.
  - Test both.

**4. Major — §10.2/§11.4 built-in fallback and `tools.json` contents.**
- **No instructions in the fallback:** the built-in list (`src/Shared/mcp-tools.json`) has no instructions. The product text is a constant in the bridge (`src/SwAgent.Bridge/Mcp/ToolCatalog.cs:28`). The shim currently answers with the no-bridge reason (`NoBridgeServer.cs` `Initialize`, `_why.Instructions`). Since the shim now answers `initialize` in every session, any session started before a Phase B bridge has written `tools.json` keeps the wrong instructions for its whole life.
- **No first `tools.json`:** D§6.3 and D§6.4 say the installer writes one; §15 doesn't.
- **Capabilities from `tools.json`:** taking capabilities from that file invites mismatches. As far as I know the SDK adds `logging` by itself, so the shim would advertise `logging/setLevel` while answering it with `-32601` when offline.
- **Fix:**
  - Move the instructions into `src/Shared` (a field in `mcp-tools.json`, or a sibling file) embedded in both programs.
  - The dev install writes `tools.json` (a `--write-tools-json` mode next to `--dump-tools`).
  - Make the capabilities a constant `{tools:{listChanged:true}}` in the shim, and drop them from `tools.json`.
  - A bridge test checks that the SDK's real `initialize` result has the same tools capability.

**5. Major (build order) — §16 end to end "tray quit", §18 B2/B3.**
- **Wrong batch:** this case uses a Debug pipe command, but pipe commands and `--test-jobs` are built in B3. B2 owns "the end-to-end shim tests of §16".
- **Refused anyway:** the end-to-end task arguments (`--test-headless --sw-pid … --test-sleep-job`) lack `--test-jobs`, so the bridge would refuse the command even after B3.
- **Fix:** move the case to B3 and add `--test-jobs` to its task arguments. Or put the pipe commands behind their own switch (`--test-commands`) built in B2 with the quit-by-user path.

**6. Major (build order) — §18 file ownership.** B1 and B2 run in parallel and both must edit existing files that the ownership list doesn't assign:
- `src/SwAgent.Core/DataRoot.cs`: B1 adds `JournalPath(SlotId)`; B2 adds the quit-by-user path.
- `src/SwAgent.Bridge/BridgeHost.cs` / `Program.cs`: B1's "journal merge done by the bridge at start" against B2's `tools.json` writer, quit event, session registry and `RegisterApplicationRestart`.
- `src/SwAgent.Bridge/BridgeOptions.cs`: B1's `--slot user` in `WorkerArguments()` against B2's `--test-crash-after` and stdin rule.

**Fix:** move the bridge-side journal merge to B3. B1 then edits only Core messages, Win32, Host and the worker launchers. Give `DataRoot.cs` to B1 with every Phase B path (journal dir, `inflight\`, `quit-by-user.json`). Give `BridgeOptions.cs`, `Program.cs` and `BridgeHost.cs` to B2, and have B1 pass `--slot user` from `WorkerSupervisor` only. Also say which batch builds `--test-crash-after`; it is unassigned.

**7. Major — §15 + §11.2 disabled task during a dev install.**
- **Wrong path:** while the task is disabled, a shim's `Run` fails with "task disabled" (`SCHED_E_TASK_DISABLED`), not "missing". §11.2 then sends it to the `schtasks` fallback, which also fails. The next trigger can then be up to 30 s after re-enable, so calls get "did not answer within 20 s".
- **Stuck disabled:** an install that throws after `Disable-ScheduledTask` leaves the product task disabled for good. `-SkipTask` disables the task (spec line 643) but never re-enables it.
- **Fix:**
  - Classify "disabled" as "updating": no fallback, retry the trigger every 2 s, and use the text "SW-Agent is being updated".
  - Re-enable in a `finally`.
  - `-SkipTask` skips the disable too.
  - After the swap, if a bridge was running before, the install itself runs `Start-ScheduledTask`.

**8. Minor — §4.1 in-flight marker.**
- **What's wrong:** the fields `{jobId, swPid, swStart}` are undefined when the slot has no SolidWorks attached. The end-to-end `test_sleep` with a stand-in `--sw-pid` is exactly that case. A recovering worker without `--recovering-instance` falls back to "those the journal or the ROT shows" (A§5.4), which in the product means your SolidWorks.
- **Fix:** write the marker only while the slot is Attached. At read, ignore it unless that PID and start time still run.
- **Simpler alternative worth weighing:** drop the marker. Make every bridge's first worker a "patient" start (bind and probe waits excluded from the 60 s timeout, shown as `waiting_for_solidworks`). That covers the crash case with no per-job file write.

**9. Minor — §5.3 re-decision at a due kill (spike 1 finding P1-2 partly reopened).**
- **What's wrong:** `inComCallSince` appears only after a posted message has hit `MessagePending` (≤1 s) and a heartbeat has carried it (≤1 s more). A call that enters a dialog less than about 2 s before its deadline shows no `inComCallSince` yet, so it is killed.
- **Fix:** at a due kill with a dialog seen, wait up to 3 s for heartbeats, then decide with the 2 s rule.

**10. Minor — §5.1 table gaps and contradictions.**
- **Pinned instance:** while a pin waits for a still-starting instance (§9.2 "does not fall back"), the slot is `ready`/`NoSolidWorks`, so row 8 answers `sw_not_running` although SolidWorks runs. Add a row: `sw_busy {what: "waiting for the pinned SolidWorks (PID n) to finish starting"}`.
- **Row 5 text:** "waiting for SolidWorks to respond" differs from D§7.1's single Unresponsive text, "SolidWorks is not responding". Pick one and update D.
- **D§6.3 wording:** D§6.3 says in-flight requests at a drop get a JSON-RPC error. §10.3 gives `tools/call` a `CallToolResult` instead, which is better. Update D.

**11. Minor — §9.1 and §9.3 reading an elevated `SLDWORKS.exe`.** "The exe's file version (`FileVersionInfo`)" invites `Process.MainModule`, which needs `PROCESS_VM_READ` and throws on an elevated process: exactly the one §9.3 must report. Specify: path through `QueryFullProcessImageName` under `PROCESS_QUERY_LIMITED_INFORMATION`, never `MainModule`, with a failure there recorded as a fact rather than an exception.

**12. Minor — §11.3 `--test-headless` "started with a standard input".** Say how to tell:
- **Detection:** `GetStdHandle(STD_INPUT_HANDLE)` is 0 or `INVALID_HANDLE_VALUE` (spike 7: `stdin handle 0, type none`).
- **Why it matters:** in a WinExe, `Console.OpenStandardInput()` returns `Stream.Null` when there is no stdin. Today's reader (`src/SwAgent.Bridge/Program.cs:104-129`) therefore quits at once.

**13. Major (user disturbance) — §10.3/§11.2 a bridge that fails at start.**
- **What's wrong:** each open session triggers the task at most every 30 s, without end, while the pipe is absent. A bridge that fails at start shows a message box (`src/SwAgent.Bridge/Program.cs:70`, and :85 for a pipe that is taken), so you get a fresh box after every dismissal. A crash before 60 s gets no `RegisterApplicationRestart`, but the shims restart it anyway, each time attaching to SolidWorks.
- **Fix:**
  - A bridge that fails to start writes `start-failed.json {at, reason}`.
  - Shims back off: no trigger while that file is under 10 minutes old, and they show its reason in `bridge_unavailable`.
  - The trigger interval doubles from 30 s to 10 min when a trigger brought no pipe within 20 s.
  - A task-started bridge shows no message box: add a `--started-by-task` argument in the task XML; it logs and writes the marker instead.

**14. Minor — §10.3 quit-by-user.** After a tray Quit the shim is "reconnecting after a drop", so calls wait 20 s before the quit text. Calls in flight at the Quit get "SW-Agent restarted while this call ran; retry it". **Fix:** check the marker before applying the 20 s wait, and answer in-flight calls with the quit text when the marker is present.

**15. Minor — §16 Debug pipe commands under-specified.** Missing:
- the reply format (one line `{ok, error?}`, then close);
- whether `restart-worker` and `pin` answer once the action has finished or at once (Smoke's "switches between jobs" and "never two workers" assertions need to know);
- how an empty `allow` behaves (see 1).

**16. Minor (safety) — §16 `claude -p`, §15 `-TaskArguments`.** §2 requires `--sw-pid` on test tasks, but `-TaskArguments` is free-form and the `claude -p` case names no PID. A test-instance bridge without it ranks your SolidWorks. **Fix:** the dev install refuses `-Instance` task registration unless the arguments contain `--sw-pid` or `--test-allow-none`. Name what the `claude -p` case pins to: a long-lived stand-in process.

**17. Minor — §16 end-to-end task leftovers.** A crashed test runner leaves `SwAgent-Bridge-<SID>-e2e-<hex>` tasks at the root folder. Task names are machine-wide, so these pile up. **Fix:** the fixture removes stale `…-e2e-*` tasks whose bridge mutex is free at start.

**18. Minor (simplification) — §10.2 "a connect that comes first waits for it".** Holding a bridge session open before the client's `initialize` opens a session the bridge counts (`session.open`, the session count in `status.json`) for a client that may never initialize. The handshake also stays exposed to any SDK initialization timeout. **Fix:** do the pipe check and trigger at start, but connect only after the client's `initialize`.

**19. Minor (flaky test) — §16 Smoke "recycle".** Sampling child processes every 50 ms can miss a short overlap. **Fix:** keep both workers' process handles and assert that the new worker's creation time (`GetProcessTimes`) is later than the old one's exit time. Keep sampling only as a secondary check.

**20. Nit — §10.3 `tools/call` waiting for a start.** A call that waits and is then relayed must skip the shim's catalog name check (`src/SwAgent.Shim/NoBridgeServer.cs:284`). Debug tools (`test_sleep`, `test_job`) are never in `tools.json`, so they would otherwise get `-32602` at once.

**21. Nit — §10.3 `WaitNamedPipe(name, 0)`.** A timeout of 0 means `NMPWAIT_USE_DEFAULT_WAIT` (the server's default, 50 ms), not "no wait". That is harmless, but say so or pass 1.

**22. Nit — §12.2.** "Readers check that `bridge.pid` is alive" can be fooled by a reused PID. Add `bridge.start` (the process start time) and compare both.


## Coordinator decisions (2026-11-19)

All 22 findings adopted as proposed, with these choices:
- #1 the worker gets its selection on its command line (`--selection`), applied before any ranking; Debug `--test-allow` / `--test-allow-none`; `allowedOnly: []` means nothing; `--test-jobs`/`--test-commands` refused without a limit.
- #3 and #18 together: no connect before the client's `initialize`; pre-`initialize` requests get -32600 (ping and `server/discover` excepted); a *connecting* state buffers client lines.
- #4 instructions moved to `src/Shared/mcp-instructions.md`; shim capabilities a constant; `--write-tools-json` for the dev install.
- #5 the Debug pipe commands get their own switch, `--test-commands`, built in B2 with `quit-by-user`.
- #8 the marker is kept (precise about which SolidWorks) with the fix; the "patient first start" alternative is not taken, since D§7.4 keeps normal starts on the 60 s timeout.
- #10 recovery's waiting text stays A's ("waiting for SolidWorks to respond"); D§7.1 notes it.
- #13 `start-failed.json` back-off, doubling trigger interval, `--started-by-task` with no message box.
