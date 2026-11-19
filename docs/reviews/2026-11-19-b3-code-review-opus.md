# Code review — Phase B batch B3 (opus, 2026-11-19)

Branch phaseB-b3 at 6c89472.

**Verdict: merge after fixes.** Fix findings 1 and 2 before merging; 3 should go in too. I found no breach of the STA/COM rule: no SolidWorks COM in the bridge, and the Host recovery change stays on the STA. No test switch reaches a Release build. The only code that looks at one slot is the views the spec limits to `user` (tray, `sw_status`, `status.json`).

## Findings

1. **Major: the one-off 120 s timeout is caused by the fake worker, and I reproduced it.**
   - **Where:** `tests/SwAgent.Bridge.FakeWorker/Program.cs:195-196`, with `WorkerSupervisor.cs:1015-1034`.
   - **What:** after ready, the fake sends a `selectionResult(true)` nobody asked for. Its comment ("The bridge sends no selection yet (B3)") is out of date. The bridge pairs answers with sent selections only by order (`_sentVersions`, first in, first out). If that stray answer is read after the test's `pin` has gone out, it is taken as the pin's answer: "applied, attached to 4242". The `pin` command then waits in `UntilAsync(Attached == pin)` until its 120 s run out. The real refusal arrives later and is logged as a stray.
   - **Evidence:** I copied the tree, added a 300 ms sleep before that send, and ran the test alone. It failed with `'pin' did not finish within 120 s`, and the log showed `worker.selectionResult applied; attached to PID 4242` then `worker.selectionResultStray`. The real worker answers each `selection` exactly once, so the product is not affected today.
   - **Other tests at risk:** `The_allow_list_limits_...` (`SlotsTests.cs:167-169`) can flake the same way. Its `Assert.Equal(4343, Attached)` can run before the switch.
   - **Fix:** delete the stray send and its comment. Better still, put a sequence number on `selection` and echo it in `selectionResult`, so one extra or missing answer can never shift every later one. Add a test where a stray answer is ignored.

2. **Major: Smoke still expects the old `connection` value.**
   - **Where:** `src/SwAgent.Smoke/SmokeBridge.cs:83`.
   - **What:** `WaitUntilReadyAsync` checks `connection == "Attached"`, which the new snake_case values never match. Each call now spins its full minute and returns whatever status it last read.
   - **Effect:** `DeadlineKillThroughTheBridgeAsync` (QuerySmoke.cs:183, 195) gets 2 minutes slower, and its "ready again" check only passes because a minute has gone by. That affects §17 item 13, and B5 builds on this helper.
   - **Other readers:** none. I checked the shim, the E2E tests, the skill and `mcp-instructions.md`.
   - **Fix:** compare with `"attached"`. With that, I accept the wire change: §5.1 and §12.2 use these names, and the `mcp-tools.json` description was updated.

3. **Minor-to-major: quitting during a recycle starts a new worker.**
   - **Where:** `WorkerSupervisor.cs:473-479` and `713-718`.
   - **What:** a Stop that arrives while `RecycleWorkerAsync` waits up to 30 s for the old worker to exit stays in the queue. `RunAsync` then goes straight to `RunWorkerAsync`. Nothing at the top of the loop checks for Stop, so a fresh worker starts, attaches to SolidWorks, and only then reads Stop. That can also push `StopAsync` past its 35 s wait.
   - **Fix:** set a `_stopRequested` flag in `StopAsync` (or look for a queued Stop) and check it before every launch when no restart wait applies.

4. **Minor: a second Restart worker click recycles the new worker too.**
   - **Where:** `WorkerSupervisor.cs:317-330` with the read loop at `713-718`.
   - **What:** while a recycle is already requested, `RecycleAsync` still queues another Recycle command. If it arrives while the old worker is exiting, it stays queued. The next worker then reads it and recycles at once, because `_recycleRequested` was reset when it launched. That command's waiter was already answered at the first new worker's ready.
   - **Fix:** queue at most one Recycle at a time, or tag each command with the worker it was meant for and drop stale ones.

5. **Minor: a settings file that cannot be read gets overwritten.**
   - **Where:** `BridgeSettings.cs:87` and `110-124`.
   - **What:** `Read()` returns null for a missing file, but also for one that is corrupt or locked by another program. `SetPinned` then writes a new file holding only `slots`, and everything else in it (`worker.recycle` today, more later) is lost.
   - **Fix:** create a file only when it is missing; when it exists but cannot be read, log and do not write.

6. **Minor: exclusions can end up out of date when two slots report at once.**
   - **Where:** `BridgeSlots.cs:131-132`.
   - **What:** `Exclude` is called outside the lock. Two `state` messages from different slots on different threads can apply their lists in the wrong order. A slot is then left with the older list, and since `_excluded` already holds the newer one, it is never corrected. Only Debug runs have exclusions, but this is the §3.3 rule.
   - **Fix:** apply the lists in order under one lock (`Exclude` only takes the slot's own lock and starts a background send).

7. **Minor: every worker ready logs a false error.**
   - **Where:** `InflightMarker.cs:50-60`.
   - **What:** `File.Delete` throws `DirectoryNotFoundException` when the `inflight\` folder does not exist. Each ready on a fresh data root then logs `inflight.notDeleted … Could not find a part of the path`; it showed up in my repro log.
   - **Fix:** treat a missing folder as "nothing to delete".

8. **Minor: a worker that starts above the memory threshold is recycled over and over.**
   - **Where:** `InstanceSlot.cs:235-241`.
   - **What:** if a fresh worker is already past `worker.recycle.privateBytes` (for example a low value in `settings.json`), it is recycled on every 5 s status. That loop never counts against the restart cap.
   - **Fix:** wait a minimum time after ready (for example `StableUptime`) before recycling by memory, or log and stop after one recycle that did not bring memory under the threshold.

9. **Minor: an exception while writing `status.json` can crash the bridge or hang Quit.**
   - **Where:** `StatusFile.cs:192-213` and `96-105`.
   - **What:** in `Write()`, only IO exceptions are caught. Anything else from `_view()` or `Build` escapes the timer callback, which ends the process. It also leaves `_writing = true`, so `WriteStopped` spins forever at Quit.
   - **Fix:** wrap the write in `try/finally` to reset `_writing`, and catch and log everything in the callback.

10. **Minor: pin changes can wait without limit.**
    - **Where:** `InstanceSlot.cs:103-145`, with `WorkerSupervisor.cs` around line 513 (start_failed).
    - **What:** `PinAsync` holds `_choosing` until the worker answers. In `start_failed` no answer ever comes until Retry or Quit, so every later pin click, exclusion and cleared pin silently queues behind it. The builder disclosed the 30-minute replay-hold case; start_failed makes it a wait with no end.
    - **Fix:** when the supervisor enters start_failed, answer the waiting selections, saying the choice applies at the next start. Consider showing a pending pin in the tray.

11. **Minor: tests missing for §8 and §16.**
    - Nothing tests the in-code "never two workers" check, which throws when the previous process handle has not signalled (`WorkerSupervisor.cs:541-543`).
    - Nothing tests that the in-flight marker is deleted at the next worker's ready after a deadline kill (§16 "written, deleted").
    - Nothing tests a stray or missing `selectionResult`.
    - `StatusFileTests.cs:86` reads the file with no retry, so an `IOException` while it is being replaced can flake the test.

12. **Spec decision needed (B5):** §5.1 row 6 gives queued calls `sw_busy` after 5 s, but Smoke's "queued queries complete" across a real recycle with Roslyn warm-up can take longer. Decide before B5 starts, and record the builder's §3 decisions in SPEC/02.

## The builder's deviations
I accept all of them:
- Row 4 kept as Phase A: B4 owns it.
- Rows 8 and 9 answered by the worker.
- 7a counts "not seen yet".
- The allow list goes to every slot.
- Exclusions win over a pin.
- In the journal merge, old entries come first and an entry id is added once. I found no data loss, and re-running after a crash before the rename is safe.
- Pin changes are serialised, with the limits in finding 10.
- "Ready means ready".
- The wire change, once Smoke is fixed.

Recycle ordering holds the "never two workers" rule: `StopWorkerAsync` waits for exit or kill before the launch, and the in-code check backs it up. The in-flight marker's write, delete-on-result, delete-at-ready and start-time recovery all match §4.1.

I deleted the repro copy (`C:\SwAgentBuild\review-phaseB-b3-repro`). I did not edit the worktree.

## Coordinator decisions

- 1–11 fixed before merge; 1 with a sequence number on `selection` echoed in `selectionResult` (SPEC/02 §4.1).
- 12: decided and written into SPEC/02 §16 (calls during a recycle may get `sw_busy` "restarting"; calls after ready succeed); B3 deviations recorded in §5.1.
