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
