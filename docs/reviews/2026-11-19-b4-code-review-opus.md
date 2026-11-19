# Code review — Phase B batch B4 (opus, 2026-11-19)

Branch phaseB-b4 at 6bf7a96.

**Verdict: merge after fixes.** Findings 1 and 2 must be fixed first. The rest are minor or nits.

I re-ran `check.cmd` on the branch: the build passed and all tests passed. EndToEnd skipped all 18, as expected while SolidWorks is running, so the `Program.cs` change is still unverified end to end.

Several things checked out with no finding:
- The watchdog thread sends SolidWorks no messages. Window listing, captions and `IsHungAppWindow` are all message-free; `WM_GETTEXT` and UI Automation run only on the reader thread.
- The held rule and the deadline arithmetic match §5.3.
- A dialog that holds no call delays a kill by at most the 3 s heartbeat wait (deadline path) and not at all on the supervisor's kill paths.
- Progress notifications cannot flood: the worker's only progress lines are the throttled "still opening" notes.
- The Debug `stop-now` command is inside `#if DEBUG`, and the `--fake-*` switches exist only in the test project.

## Findings

1. **Blocker: Quit with a held call does not keep the call alive. The real worker exits by itself about 30 s after `shutdown`.**
   - **Where:** `WorkerSupervisor.cs:951-968`; `SwAgent.Host/WorkerHost.cs:46, 569-588, 638-647`; `Sta/StaRunner.cs:53, 139`.
   - **What happens:** the bridge sends `shutdown` first. On `shutdown` the worker:
     - waits 20 s for the job (`ShutdownJobWait`), then logs "exiting without it";
     - gives up on `Detach` after 10 s;
     - returns from `Main`. The STA thread is a background thread and `StaRunner.Dispose` stops waiting for it, so the process exits while the STA is still blocked in the held call.
   - **Effect:** the bridge's `KillWhenNoHoldAsync` sees `worker.Exited` and gives up. The box is left answering nobody, which is exactly the P1-2 harm §6 and §11.3 exist to prevent.
   - **Why the tests miss it:** `HeldCallTests.cs:206` runs the fake worker with `--fake-ignore-shutdown`.
   - **Fix:** in the Stop path (and in `StopWorkerAsync`), while a call is held, don't send `shutdown`. Wait for the hold to end, telling the user at once. Then send `shutdown`, wait the 30 s, then kill. Add a fake-worker mode that exits on its own N s after `shutdown`, as the real worker does, and test Quit with it.

2. **Major: after the dialog closes, the Stop and "will not shut down" paths kill at once, even though the worker is mid-way through a clean exit.**
   - **Where:** `WorkerSupervisor.cs:961, 1074, 1093-1135`.
   - **What happens:** `due` is `() => true`. When the user answers, the result arrives and `_jobInFlight = null` turns `Held` false. The loop breaks and `worker.Kill()` runs while the worker is detaching and exiting.
   - **Effect:** every held Quit ends with `KilledAtStop = true`, a quit report ("may have been left with settings changed") and a recovering next start. The current test even asserts `KilledAtStop`.
   - **Fix:** when the wait ended because the hold ended, go back to `WaitForExitAsync(ShutdownWait)` before killing. The fix for finding 1 gives this naturally.

3. **Minor: during a Quit the user isn't told which dialog to answer for the first 30 s, and the dialog vanishes from the status.**
   - **Where:** `WorkerSupervisor.cs:951-961`; `SlotAnswer.cs:93`; the `SlotAnswerTests` case "1 with a held call".
   - **What happens:**
     - The notice and `KillWaitsFor` only appear after the shutdown wait. Until then the tray says "SW-Agent is shutting down".
     - Row 1 beats row 10, so `connection` and `status.json`'s `dialog` drop the dialog while the bridge waits. §6 says "The state is `ModalDialog` meanwhile".
   - **Fix:** announce at the start of Stop when a call is held. Take `dialog` from the hold state, not from the row, while stopping.

4. **Minor: `Program.cs` quit ordering can run `DisposeAsync` alongside a stop that is still in progress, and the tray has dead ends during a Quit.**
   - **Where:** `BridgeHost.cs:229-232`; `Program.cs:87-97, 110, 121`; `WorkerSupervisor.cs:683-686`.
   - **The race:** `BridgeHost.StopAsync`'s guard just returns for a second caller. If `app.Run` ends some other way while the Quit-started stop is waiting (the pipe-fault `Shutdown(1)`, session end), `DisposeAsync` goes ahead under it:
     - `_status` is disposed before `WriteStopped`;
     - the slots are disposed while still in use;
     - `_job.Dispose()` kills the worker the stop is waiting for.
   - **Fix:** cache the stop task (`_stopTask ??= StopCoreAsync()`) and await it from every caller.
   - **Tray dead ends during a Quit:**
     - Quit does nothing when clicked again, with no feedback.
     - Stop now stays enabled for the first 30 s. Its command is never read after the `Stopped` outcome, so its task never completes (the Debug `stop-now` would hang until its 120 s limit).
   - **Fix:** disable Stop now while stopping, and answer queued commands at the end.
   - With the tray alive, Quit cannot hang without UI; the remaining risk is headless Debug mode only.

5. **Minor: a deadline kill that has already been decided, and then finds the call held, skips the 30 s grace.**
   - **Where:** `JobScheduler.cs:385-388`; `WorkerSupervisor.cs:1022`.
   - **What happens:** once `DeadlinePassed` is true the scheduler stops tracking holds, so there is no `waiting-for-dialog` stage. The supervisor kills the moment the dialog closes. The race window is small (milliseconds between the decision and the command).
   - **Fix:** let the supervisor's Kill path apply `Job.HoldGrace` after a hold ends, or keep tracking holds in the scheduler until the worker ends.

6. **Minor: `CancelReason.Tray` is set but never read, and it can overwrite `Owner`.**
   - **Where:** `JobScheduler.cs:206-215`; `InstanceSlot.StopNowAsync`.
   - **What happens:** it is set before the supervisor can refuse. Refusal happens when the kill is switched off, or when the scheduler's `_running` and the supervisor's `_jobInFlight` are out of step. An earlier `sw_cancel` then loses its text at `JobResults.cs:113`. Since 6bf7a96 the worker's end kind alone decides "stopped from the tray".
   - **Fix:** delete `MarkStoppedFromTray` and `CancelReason.Tray`.

7. **Minor: empty dialog-text reads are retried every 1 s for as long as the dialog stays open, even for the user's own dialogs.**
   - **Where:** `DialogReader.cs:82-86, 151`; `SlotWatchdog.cs:176`.
   - **What happens:** each retry with no static text is a UI Automation `FindAll(Descendants)` call into SolidWorks' UI thread. For the user's own dialog nothing uses the text; only `userDialog {title}` is published.
   - **Fix:** read text only for row 4 or row 10 dialogs, or back off (1, 2, 4 s, with a cap) after a few empty reads.

8. **Minor (a deviation I'd accept, but it's cheap to fix): calls queued before a hold wait their 5 s instead of getting `sw_modal_dialog` at once.**
   - **Where:** `JobScheduler.cs:288`.
   - **Fix:** when availability turns into a `Dialog` row, answer every waiting job.

9. **Nit: the hung check uses the first visible, unowned window of the process in Z order.**
   - **Where:** `SlotWatchdog.cs:178`.
   - **Why it matters:** that may not be the main frame (a floating or helper window on another thread gives the wrong answer).
   - **Fix:** use the frame the dialog's owner chain names, or the frame's window class.

10. **Nit: UI Automation name de-duplication compares an untrimmed name against the trimmed list.**
    - **Where:** `DialogReader.cs:265-266`.
    - **Effect:** names differing only by surrounding whitespace come out twice, and `texts.Remove(title)` can miss the title.
    - **Fix:** trim first, then compare.

11. **Nit: hidden controls' text is included, and `IsWindow` is never used.**
    - **Where:** `DialogReader.cs:217-224`; `WindowSource.cs:73-75`.
    - **Fix:** skip hidden static controls (`IsWindowVisible`) and delete `IsWindow`.

12. **Nit (simplification):**
    - `HoldRule.IsHeld`'s `dialogSeen` argument is always `true` in the product (`WorkerSupervisor.cs:1148`).
    - `JobResults.ElevationMismatch` duplicates `ElevationClassifier.ElevationMismatch`.

13. **Minor: test gaps.**
    - The Quit test hides findings 1 and 2 because of `--fake-ignore-shutdown`.
    - There is no fake-clock supervisor test where heartbeats stop and the hold ends. `DeadlineHoldTests` inject a `HoldState` directly, so the stale-heartbeat path through `WorkerSupervisor.HoldLocked` is only unit-tested in `HoldRule`.
    - There is no test that a dialog holding no call doesn't delay Stop now or the shutdown kill.
    - The `Program.cs` ordering is still unverified: run EndToEnd with no SolidWorks open before merging.

14. **Nit: real-clock timing assertions could flake.**
    - **Where:** `HeldCallTests.cs:65` (`Elapsed < 3 s`); fixed sleeps at lines 185 and 219.
    - **Fix:** put the 3 s bound on a fake clock or loosen it.

## The builder's deviations

| Deviation | Verdict |
|---|---|
| `userDialog` worked out in the supervisor | Acceptable |
| Static-control text read on the reader thread | Acceptable (better than the spec) |
| 15 s progress keep-alive from a timer per call | Acceptable |
| `unresponsive` after a deadline kill | Acceptable |
| Stop now keeps the job's own result if it finished during the wait | Acceptable |
| Row 4 falls back to the worker's title until the watchdog sees the dialog | Acceptable |
| Queued calls during a hold answered at their 5 s wait | Acceptable, but cheap to fix (finding 8) |
| Quit with a held call waits 30 s first | Not acceptable as built (findings 1 to 3) |

## Coordinator decisions

All findings 1–14 fixed before merge, as the review proposes (1: no `shutdown` while a call is held; announce at once; then shutdown, 30 s, kill).

## Verification of the fix pass (a69a470)

**Verdict: fix first.** Findings 2 to 14 are fixed correctly, and each has a test that proves it. Finding 1 is fixed only for a dialog that is already up when the user quits. A dialog that appears after `shutdown` has gone out still leaves the box answering nobody.

I ran `check.cmd` on a69a470: the build and every test project passed. SolidWorks was not running, so EndToEnd ran in full.

**1. Major: the real worker still exits by itself if a dialog starts holding its call after `shutdown`**
- **Where:** `src/SwAgent.Host/WorkerHost.cs:569-588` (`StopJobAsync`, unchanged) and `src/SwAgent.Bridge/Worker/WorkerSupervisor.cs`, `StopWorkerAsync` (line 1111 on).
- **Problem:** the bridge now waits for a dialog only if it holds the call when the stop starts. Once the dialog closes, `shutdown` is sent while the job may still be inside a COM call. The worker then cancels the job, waits 20 s (`ShutdownJobWait`) and returns from `Main` with the STA still blocked. If SolidWorks shows a dialog in those 20 s, the worker leaves it answering nobody, which is the P1-2 harm. The same happens on a Quit with no dialog up, for example during an open that then shows "missing references".
- **Evidence:** the bridge waits again for a dialog that comes back (`KillWhenNoHoldAsync` with `afterHold = ShutdownWait`). The real worker is gone at 20 s, before that 30 s wait ends, so the extra wait only matters for a worker that ignores `shutdown`. The new Quit test opens the dialog before Quit, so it never covers this case.
- **Fix, either of:**
  - Bridge side: on Quit with a job in flight, send `cancel`, not `shutdown`. Wait for the job's result, waiting out any hold that starts (held time doesn't count), and kill after 30 s without a hold. Send `shutdown` only once no job is in flight, so the worker has nothing to leave behind.
  - Worker side: don't return from `Main` while the job's call is still in progress, and leave the kill to the bridge.
- **Test:** use `--fake-shutdown-job-wait` and open the dialog after the stop has started, or after `worker.shutdown` is logged. Assert that the worker does not exit while the dialog is up.

**2. Nit: the stop's time budget assumes the 30 s grace and the 30 s shutdown wait never run back to back**
- **Where:** `WorkerSupervisor.cs`, `StopCoreAsync`, around line 575 (`budget = Max(ShutdownWait, HoldGrace) + 5 s`, and the `_holdWaitEnded` test).
- **Problem:** take a deadline kill in its 30 s grace whose job finishes late in the grace. The queued Stop then sends `shutdown` and starts its own 30 s wait. That totals up to about 60 s after the hold ended, so `StopCoreAsync` can log `worker.stopTimedOut` and return while the loop is still in the shutdown wait. `DisposeAsync` then runs beside the loop: `_job.Dispose()` kills a worker that is exiting cleanly, and `_stop` is disposed while the loop still uses it.
- **Likelihood:** low. It needs a deadline kill plus a dialog plus a Quit, and the real worker usually exits fast once no job runs.
- **Fix:** have the loop say when it has taken the Stop command and is working on it. Wait for that with no limit, and keep the time limit only for a loop that has not picked up the Stop.

No other problems found:
- **Threading:**
  - The `_loopEnded` / `AnswerQueuedCommands` handoff can't lose a Stop now; both sides drain the queue, and that is idempotent.
  - The new scheduler call to `_port.Availability` under its own lock keeps the lock order it already used.
  - The new wait loops pulse on job results, so they wake when a job ends.
- **Rows:** row 1 carries the dialog but its call answer stays `Busy`. So `RefuseWaitingForDialog` does not fire during a stop, and new calls still get `sw_busy` "shutting down".
- **Debug-only code:** the new fake switches are only in `tests/SwAgent.Bridge.FakeWorker`, and `stop-now` is still inside `#if DEBUG`. `EmptyReadsOf` is an internal test hook.

Coordinator: both fixed before merge, 1 bridge-side (cancel first, wait out holds, shutdown only with no job in flight).

## Second verification (dea4d2c)

**Verdict: merge.** Both findings are fixed correctly. I found one minor race that the fix introduced; it can go in a follow-up.

I ran `check.cmd` on dea4d2c (the code at the head of the branch): the build and all six test projects exited 0. SolidWorks was not running, and I never touched it. `check.cmd` shows only exit codes, so I couldn't see how many tests were skipped.

**Fix 1 (Quit with a job in flight).** Correct and complete. `EndJobBeforeShutdownAsync` sends `cancel`, and `shutdown` goes out only once no job is in flight.
- **Old dialog wait.** It no longer runs on every stop, but nothing is lost. `HoldLocked` only counts a hold while a job is in flight, so with no job there was never anything to wait for.
- **Results.** The pipe reader runs beside the command loop, so the cancelled job's result still arrives while the stop waits.
- **Wake-up.** The wait wakes when the result comes in, because the result handler pulses the hold signal.
- **No new job.** `Stopping` is set before the stop starts, so no new job can be sent behind the cancelled one.
- **Recycle.** It only proceeds once no job is in flight, so it is unaffected.
- **Test.** The new HeldCall test opens the dialog after `worker.stopCancelsJob` and checks the worker is still alive with no `shutdown` sent. On the old code it fails.

**Fix 2 (a Stop the loop has taken).** Correct.
- **Unlimited wait.** `_stopTaken` is set before `SetState(Stopping)`. After that, `StopCoreAsync` awaits the loop with no limit.
- **No deadlock.** On a Quit, the only wait that needs `_stop.Token` to be cancelled is skipped, so nothing waits on a cancellation that never comes.
- **Other pickups.** A Stop picked up by `WaitAsync` or `WaitForRetryAsync` doesn't set `_stopTaken`, but the loop then ends at once, and `WhenAny(loop, …)` covers that.
- **Dispose.** `DisposeAsync` returning early when the loop is still running is safe.
- **Limit.** The default pickup limit covers the longest step the loop might be finishing first.

**Finding**

1. **Minor: a Quit right as a job is sent can cancel before the run goes out, and the job then runs uncancelled until it is killed.**
   - **Where:** `src/SwAgent.Bridge/Worker/WorkerSupervisor.cs:634-651` (`TrySendAsync`) against `:1186-1192` (`EndJobBeforeShutdownAsync`).
   - **Problem:** `TrySendAsync` sets `_jobInFlight` under the lock and lets go of it. It then writes the in-flight marker file and raises `WatchTargetChanged` (both synchronous), and only then calls `worker.SendAsync(run)`. If the loop takes the Stop in that window, it reads the job, logs `worker.stopCancelsJob` and can write `cancel` before the run is written.
   - **Effect:** the worker ignores a cancel for a job it doesn't know (`WorkerHost.cs:427`, `CancelJob`). The run then arrives and the job runs to its end. The bridge waits `StopJobWait` (30 s, with dialog time not counted) and then kills the worker mid-call, so `KilledAtStop` is set and recovery runs at the next start.
   - **Why it's new:** before the fix, `shutdown` went out in that window, and a `shutdown` ahead of the run made the worker exit without starting the job. So this race is new, but the window is only milliseconds.
   - **Fix, either of:**
     - Bridge side: have `TrySendAsync` mark the job as sent once `SendAsync` returns, for example with a per-job TaskCompletionSource, and have `EndJobBeforeShutdownAsync` await that before it sends `cancel`.
     - Worker side: have the worker remember a cancel for a job ID it hasn't seen yet and apply it when the run arrives.
   - **Test:** hold `TrySendAsync` between the lock and the send (for example, a test hook on the marker write), start the stop, then let the send go. Assert the job's result comes back `Cancelled` and nothing is killed.

No other problems found:
- **Threading:** no new lock-order changes, lost messages or deadlocks.
- **Debug-only code:** `StopJobWait` and `StopPickupWait` are ordinary options, and the fake switches stay in the FakeWorker test project, so nothing Debug-only reaches Release.
- **Flaky test:** the SlotsTests fix (waiting for the attach before the pin) is right.

Coordinator: merged; the minor send/cancel race goes to the follow-up batch.
