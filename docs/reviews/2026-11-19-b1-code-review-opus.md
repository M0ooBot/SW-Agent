# Code review — Phase B batch B1 (opus, 2026-11-19)

Branch phaseB-b1 at af1b6d3.

**Verdict: merge after fixes.** One fix is needed before merge (finding 1). Findings 2 to 7 are small and best done in the same pass. I ran `check.cmd` on a fresh copy of the branch at af1b6d3: the build is clean and every test project passes, including the 28 Win32 tests. `check.cmd` already runs Win32 now, so that item from the builder's report is done.

## Findings

1. **Major: a switch of instance replays the journal with no dialog hold.** `src/SwAgent.Host/WorkerHost.cs:692-701`
   - `ApplySelection` calls `_replayer.Replay(instance)` directly on the STA thread, so it skips `WorkerRecovery`.
   - That means no dialog hold, no limits on how long it waits or replays, and no `recovery` messages to the bridge. `JournalReplayer` never checks for dialogs itself; the only `FindModal` call is in `WorkerRecovery.ReplayAsync`.
   - So a pin or exclusion that arrives while a SolidWorks dialog is up can close hidden documents during that dialog. Phase A's replay hold exists to prevent exactly this race with a "save?" box. A later attach goes through `ReplayAttachedAsync` for the same reason.
   - Fix: run the replay through `WorkerRecovery.ReplayAttachedAsync` (as `_laterRecovery`) and decide the switch once it ends. At minimum, refuse the switch while `Dialogs.FindModal(instance.Pid)` finds a dialog. Add a test with `FakeDialogs` showing a dialog.

2. **Minor: race between a selection that arrives before ready and the start.** `WorkerHost.cs:674-682` against `709-716`
   - `ApplySelection` reads `_ready` in one lock and sets `_selectionSkipped` in a second lock.
   - If `SendReady` and `ApplySelectionSkippedBeforeReady` run between those two locks, the flag is set after it was read and the selection is never applied.
   - Fix: check `_ready` and set the flag inside one `lock (_gate)`.

3. **Minor: a selection is not strictly applied "between jobs" (§9.2).** `WorkerHost.cs:635-705`, `JobRunner.cs:154`
   - A query compiles on the thread pool before its STA work. During that time `ApplySelection`'s STA item can run, call `Leave`, then `TryAttach`.
   - The query then runs on the new instance, or on none at all (`sw_not_running`) while a pin waits for its instance.
   - Fix: when `_active` is set, defer the apply and run it from `RunJobAsync` after the slot is freed. Add a test where a selection arrives during a running job. The existing test "A_pin_switches_between_jobs…" has no job in it.

4. **Minor (safety): the exclusion check lets an instance through when its start time is unknown.** `src/SwAgent.Host/Connection/InstanceSelection.cs:49`
   - `Admits(pid, null)` returns true even when that pid is in `Excluded`. The test `InstanceSelectionTests.cs:51` locks this behaviour in.
   - §3.3 says another slot's instance is never bound, and the allow list already refuses an unknown start time.
   - Fix: refuse when the start time is null and the pid matches any excluded entry, and invert that test.

5. **Minor: the test job's set-back removes the entry without reading the value back.** `src/SwAgent.Host/Jobs/TestJobs.cs:86-87`
   - `SetPreference(old)` is followed straight by `journal.Restored(entry)`. If the value did not take, the entry, which is the only record of the user's value, is deleted.
   - §7.2 asks replay to read back and end `left_open` in that case. The `Before…`/`Restored` pattern here is the one `Kit.Prefs` will copy.
   - Fix: read back with `SameValue` and throw, keeping the entry, on a mismatch.

6. **Minor: CI never runs `SwAgent.Win32.Tests`.** `.github/workflows/ci.yml` (near line 46)
   - The project is built through `SwAgent.CI.slnf`, but there is no `dotnet test` step for it.
   - §16 puts the classifier and dialog-rule tests in CI.
   - Fix: add a "Win32 unit tests" step.

7. **Minor: the selection reaches the finder untested.** `src/SwAgent.Host/Connection/SolidWorksFinder.cs`
   - `WorkerHostTests` use a `FakeFinder` that ignores the selection, and the real finder's call to `ToBind` is not covered.
   - So removing `_selection` from `SolidWorksFinder.Find` would pass every test, which leaves "applied before the first bind" unproven.
   - Fix: give the finder a seam for reading the Running Object Table and binding, and test that `Find` respects the selection, both at start and after a change.

8. **Minor: a dev install from `main` between B1 and B3 leaves Phase A journal entries unreplayed.** `src/SwAgent.Core/DataRoot.cs:53`
   - The worker and the quit report read only `journal\user.json`. Hidden documents and `DocumentVisible`-off entries in an existing `journal.json` are neither replayed nor reported until B3's merge lands.
   - Fix: do not deploy `main` between the B1 and B3 merges, or check that no `journal.json` exists on the machine before deploying.

9. **Minor (question for the spec): preference entries are dropped together with their SolidWorks.** `src/SwAgent.Host/Journal/WorkerJournal.cs:111`
   - Preferences are per Windows user (§2). If the worker and SolidWorks both die after the change was written to the registry, the user's setting stays changed and nothing records it.
   - Fix: decide in SPEC/02 §7.2 whether preference entries outlive their instance and are replayed on the slot's next attach.

10. **Minor: a refused switch is only logged.** `WorkerHost.cs:698-701`
    - §9.2 says "The tray says why and keeps the old choice", and B3's `pin` command waits for the attach, so it would hang for 120 s.
    - Fix: B3 needs a worker message or state reason for this. Put it in B3's handoff now.

11. **Nit: the Smoke heartbeat check is loose.** `src/SwAgent.Smoke/WorkerSmoke.cs:308`
    - It needs only 2 of 3 or more heartbeats to be held, and it counts heartbeats queued before the box was seen. The builder's "4 of 5" is likely one such early heartbeat.
    - Fix: skip heartbeats until the first one sent after the dialog is seen, then require every one to be held.

12. **Nit: clearing the pin always detaches and reattaches.** `WorkerHost.cs:704`
    - It does this even when ranking would pick the same instance, so the bridge briefly sees `NoSolidWorks` then `Attached`.
    - Fix: accept the blip and note it, or keep the instance when it would rank first anyway.

13. **Nit: a stale doc comment.** `src/SwAgent.Host/Connection/RunningObjectTable.cs:11` says "Call on the STA thread", but the scan now calls it from its own MTA thread.

14. **Nit: the spec text lags the deviations.** Update SPEC/02 §7.2 and §4.1 to match:
    - `graphics.target` instead of `kind`;
    - `preference {valueType, preference}` instead of `{kind, id}`;
    - `instances[].certain`;
    - the test job's shape `run {kind: "test", tool: null, payload: {what, args}}`.

## The builder's deviations
- **Acceptable:** the JSON renames (`kind` is already the type name), journal version staying 2 (only Phase B files hold the new entries), the optional field order, `certain`, the test-job shape with its Release refusal, ignoring a pin that has gone or is outside the allow list, applying a selection that came before ready, and the Smoke additions.
- **Not acceptable as they stand:**
  - The refused switch needs both finding 1 (replay through recovery) and finding 10 (a message the bridge can see).
  - The late-selection handling has the race in finding 2.

## Checked and fine
- **Threading:** all SolidWorks COM stays on the STA thread, and the bridge has none. The instances scan never binds and makes no SolidWorks COM call.
- **Heartbeat:** the post with at most one outstanding, the removal in `MessagePending`, and the message-only window's lifetime match spike 1. There is no lock-order deadlock between `JobHeartbeat` and `WorkerHost`. No heartbeat follows a result, because `Stop` runs before the result is sent.
- **Release builds:** they refuse test slots, the allow list (on the command line and in messages) and `kind: "test"`.
- **The `WorkerRecovery` flaky-test fix:** its compare-exchange logic is correct.
- **Win32 handles:** `ProcessScan` closes every handle it opens.

## Coordinator decisions

- Fixes 1–7, 10, 11, 13 applied on the branch before merge; 12: the blip is accepted only when ranking would pick another instance (keep the instance when it ranks first anyway).
- 9: decided: `preference` entries are per Windows user, so they outlive their SolidWorks instance and are replayed at the slot's next attach, on any instance (SPEC/02 §7.2).
- 8: no dev install from main between the B1 and B3 merges (HANDOFF).
- 14: SPEC/02 updated to the as-built names.

## Verification of the fix pass (4713af6)

**Verdict: fix first.** One problem the fix introduced needs fixing before merge (finding 1). Findings 2 and 3 are small.

I ran `check.cmd` on a fresh copy at 4713af6. The build is clean and every project passes: Core, Win32, Host, Bridge, Shim and EndToEnd.

Findings 2 to 7, 10 to 13 and the finding-9 decision are each correct and proven by their test, apart from the gaps below. I found no problems with threading, lock order, lost answers or Release exposure in the new code. `SelectionResultMessage` is product code. Allow lists and test jobs stay refused in Release.

## Findings

1. **Major: a job sent just after a selection's apply starts can wait behind a replay that holds for a dialog, with no way to cancel it, and then run even when the slot is `left_open`.** `src/SwAgent.Host/WorkerHost.cs:464-471` and `:478`
   - **The window:** `StartJob` refuses jobs only while `_laterRecovery` runs. The selection's replay is set at `:747`, after a thread-pool start, `later.WaitAsync` and a hop to the STA for `DecideSelection`. A job that arrives in that window is accepted and waits on `selecting`.
   - **This is the normal order, not a rare race:**
     - A selection arrives during job A.
     - Job A's result is posted, and then `:511` starts the apply.
     - The bridge sends its next queued job as soon as it reads the result, which lands in exactly that window.
   - **What follows:**
     - If the instance has entries and a SolidWorks dialog is up, the job waits up to `WaitLimit` (30 min) plus 60 s.
     - `job.Cancel` is not checked during `await selecting`. So the bridge's deadline cancel does nothing, and the bridge then kills the worker for the deadline (`WorkerSupervisor.cs:583`) in the middle of the hold.
     - If the replay ends `left_open`, the waiting job then runs anyway. `JobRunner`'s `ReplayRunning` check is false by then, and only the bridge enforces `left_open`. So the job runs against the instance and dialog that the hold exists to protect.
   - **No test covers it:** the fix report says "a job sent while a selection is being applied waits for it", but no test sends a job during an apply.
   - **Fix:** let the job wait only for the decide step. If the apply turns into a replay, fail the waiting job with `SwBusy` and `JobRunner.ReplayRunningMessage`, as `StartJob:451-456` already does. In any case, honour `job.Cancel` while waiting. Add a test: a selection arrives during job A, the instance has entries and `FakeDialogs` shows a dialog, and job B is sent right after A's result. B must be refused, or cancellable, and must not run after `left_open`.

2. **Minor (spec and code): preference entries are moved across SolidWorks major versions.** `src/SwAgent.Host/Journal/WorkerJournal.cs:116`, `:131`, `:213`; SPEC/02 §7.2
   - A journal section is identified only by pid and start time, so it has no revision. `WithAdopted` gives a dead instance's preference entries to whatever instance opens the journal next.
   - SolidWorks keeps user preferences per Windows user **and per major version** (a separate `HKCU\Software\SolidWorks\SOLIDWORKS <year>` tree for each).
   - So an entry left by a SW2024 instance would be replayed on SW2026. That overwrites the user's 2026 value with their 2024 one and leaves the changed 2024 value in place. This machine has both versions (dev and tests on 2026, build target 2024).
   - Nothing in the product writes preference entries yet (only the Debug test job does), but `Kit.Prefs` will rely on this rule.
   - **Fix:** record the major revision in the instance section (or in the entry). Move entries only to an instance of the same major version, and otherwise keep them until one attaches. Amend the §7.2 "on whichever instance that is" wording.

3. **Minor: a refused switch puts back the whole previous selection, which drops any exclusions the new one added.** `src/SwAgent.Host/WorkerHost.cs:798-800`, via `SelectionState.Restore`
   - Exclusions are other slots' instances (§3.3), not a choice the tray makes.
   - After a refused pin, if the attached instance later exits, the next ranking runs on the old exclusion list. It can then bind an instance another slot now owns, which §3.3 forbids.
   - In Phase B the product's exclusion set is empty, so only test slots reach this.
   - **Fix:** on refusal, roll back only `pinned` (and `allowedOnly`) and keep `next.Excluded`. At minimum, note it in B3's handoff.

## Checked and fine
- **Finding 2 (race with ready):** fixed. `_ready` is set and the pending selection started inside one lock, in both `SendReady` and `OnSelection`.
- **Finding 3 (between jobs):** no apply starts while `_active` is set, and `RunJobAsync` starts it after the result is posted. The new test checks that the result comes before the switch's state messages.
- **Finding 12 (keep the instance):** `Reattach` and `Find(…, current)` handle the attached instance without binding or releasing it again, and these tests prove it: `The_attached_instance_*` and `Clearing_the_pin_keeps_*`.
- **Findings 4 and 5:** the new tests invert or cover them correctly.
- **Findings 6 and 11:** the CI step and the Smoke heartbeat check are correct.

Coordinator: all three fixed before merge; 2 decided: preference entries move only to an instance of the same major version (SPEC/02 §7.2).

## Second verification (4745fa3)

**Verdict: merge.** All three fixes are correct, and their tests prove them. I found one minor gap that the fix for review finding 1 introduced. It can go in as a follow-up.

I ran `check.cmd` on a fresh copy at 4745fa3. The build is clean and all six projects pass: Core, Win32, Host, Bridge, Shim and EndToEnd.

## Finding

1. **Minor: after the selection's replay ends, a new job is no longer held back while the switch finishes.** `src/SwAgent.Host/WorkerHost.cs:798`, `:785-786`, `:468`, `:529`
   - **The gap:** the round's "decided" signal fires when the replay *starts*, and it stays fired. So a job B that arrives after the replay ends but before the switch is applied gets a finished `selecting` task, and `ReplayRunning()` is false by then. B is accepted and runs alongside the rest of the switch. That means `:802` (`SwitchAfterReplay`, then `Reattach`) on the replay path, and `DecideSelection` on the path at `:785` that waits for a replay an attach started.
   - **Why a job lands there:** the bridge sends its next job as soon as it reads `Done` (`WorkerSupervisor.cs:774-784`). The worker posts `Done` (`WorkerRecovery.cs:150`) before `_laterRecovery` completes. A job arriving right after that point lands in this window.
   - **Effect:** B can run on the old instance after the slot's choice has already let it go (a new pin, or later an exclusion), and its result arrives before the switch's `selectionResult`. On the attach-replay path, `DecideSelection` could also start the selection's replay (`:797`) while B is running. `JobRunner`'s `ReplayRunning` check only runs once at B's start (`JobRunner.cs:318`), so it doesn't catch that.
   - **How likely:** it's a regression, because before the fix B awaited the whole `_selectionApply`. In practice the switch's step is usually queued to the STA before B's job is, so B ends up running after the switch. The window is a thread-pool hop, which is why this is minor. No test covers it.
   - **Fix:** under `_gate`, mark the round as "past a replay" when the signal fires early (`:786`, `:798`). In `StartJob`, while that mark is set and `_laterRecovery` is done, either wait on `_selectionApply` (the rest of the switch is short STA work) or refuse with `SwBusy` / `ReplayRunningMessage`. Clear the mark when the round is answered.

## Checked and fine
- **Fix 1, otherwise:** the new tests show that a job waiting for the decision is refused when the apply turns into a replay, before `left_open`. They also show that cancelling it works and the tool never runs. The decided signal fires on every way out: the answer, a stop (OCE), an unexpected exception (refused, then fired after `Post`), and leaving the loop. `RunContinuationsAsynchronously` means no continuation runs inside `_gate`. I found no deadlock and no lost result.
- **Fix 2:** a section's major is recorded on its first entry, and filled in on an older section that had none. Preference entries move only when both majors are known and equal. Entries of another major are kept as preference-only sections and are not logged as `otherInstance`. The replay test shows a 2024 entry is never replayed on 2026. Instances of the same major are told apart by pid and start time, as before.
- **Fix 3:** `Restore` keeps the refused selection's exclusions and puts back only the pin and allow list, and it still does nothing when a newer choice has arrived.
  - The restored pin can end up in the exclusion list (the tray moves the attached instance to another slot, and the switch is refused).
  - That case is handled: `InstanceRanking.ToBind:81` ranks as usual when the pin is excluded. It also needs exclusions, which Phase B's product doesn't send.
- **Release exposure:** none. The new code adds no Debug-only paths, and the test helpers (`OnHasEntries`, `count`, `LoggedAsync`) live only in the test project.

Coordinator: merged; the minor gap goes to the Phase B follow-up list (fixed with B3, which owns the bridge side of selection).
