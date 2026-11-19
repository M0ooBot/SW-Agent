# Code review — Phase B batch B6 (opus, 2026-11-19)

Branch phaseB-b6 at 9a3b02c.

**Verdict: merge after fixes.** I found no correctness or safety bugs in the B6 product code. One product fix has no working test (finding 1), and a few small items are listed after it.

I ran `check.cmd` on the branch head (`9a3b02c`) on Windows: the build and all six test projects passed. I did not run Smoke or touch SolidWorks.

What I checked and found sound:
- **Status under the worker's lock** (`WorkerHost.cs:620-637`): the lock order is always worker lock, then connection lock. `SolidWorksConnection` raises state changes outside its own lock, so the new nesting cannot deadlock. `Post` is a non-blocking write, so nothing blocks while the lock is held.
- **Send/cancel ordering** (`WorkerSupervisor.cs:640-716`, `:1239`): the "sent" signal is completed in a `finally`, and nothing between registering it and the `try` can throw. The waits end on "sent" or on the worker exiting, so a cancel cannot wait forever on a dead worker. A cancel for a run that was never written is skipped. The stop's 30 s job wait starts only after the cancel goes out.
- **Ready taken with its state**: the real worker posts `ready` and `state` back to back under the same lock (`WorkerHost.SendReady`), including for `Lost`. Left-open handling still works with the new order, because the outside state keeps showing `left_open` over a ready worker.
- **`BeforeRunSent`**: nothing in `src` sets it, it lives on an internal record next to `KillEnabled`, and no command line or config reaches it.
- **`cause` on the wire**: validation is right (cause only with `left_open`, and a dialog only with `waiting` or `dialog_stayed_up`). A message without `cause` reads as `unfinished`, so older workers still work.
- **Scanner thread safety**: the new scanner state is only touched from the scanner's own thread.

## Findings

1. **Major: the "drop documents on an instance change" test tests nothing, and the worker fix that solved the pin bug has no unit test.**
   - **Where:** `tests/SwAgent.Bridge.Tests/Worker/WorkerSupervisorTests.cs` (`A_switch_to_another_instance_drops_the_documents_of_the_one_before`), `src/SwAgent.Bridge/Worker/WorkerSupervisor.cs:1513-1514`, `src/SwAgent.Host/WorkerHost.cs:620-637`.
   - **Why the test is empty:** the fake worker sends a `NoSolidWorks` state before the new `Attached` one (`FakeWorker/Program.cs:366-371`). The old rule (clear documents when not attached) already clears them on that state.
   - **Verified:** I reverted the bridge condition to `if (state.State != ConnectionState.Attached)` in the review copy, and the test still passed.
   - **Why the bridge change can't be what fixed run 2:** the real worker's switch also posts `NoSolidWorks` in between (`SolidWorksConnection.Reattach` calls `Leave` and then `Adopt`). The observed bug was an old status posted after the new `Attached` state. A check run when a state arrives cannot catch a status that comes later; only the worker-side lock prevents it, and nothing outside Smoke tests that.
   - **Fix:**
     - Add a `WorkerHostTests` case that holds the status read on the STA, queues a switch behind it, and asserts that no status follows the new instance's `state`.
     - Either give the fake worker a mode that switches Attached to Attached with no `NoSolidWorks` in between (so the bridge test has something to test), or drop the bridge-side condition and its test.

2. **Minor: taking `ready` with its state depends on a rule that isn't enforced or reported.**
   - **Where:** `WorkerSupervisor.cs:1492-1501`.
   - **What:** the bridge assumes every `ready` that isn't "no SolidWorks" is followed by a `state`. If one never came, the start would time out after 60 s with "the worker did not send ready", which is misleading because `ready` did arrive.
   - **Fix:** say so in the ready-timeout message when a ready is waiting for its state. The simpler option is to have the worker post `state` before `ready` in `SendReady`: the bridge already accepts a state before ready, and the bridge-side waiting field could go. That changes the A§5.4 message order, so record it in the spec.

3. **Minor: the "closing" memory only covers the scanner's own lifetime, and the status text after it is wrong.**
   - **Where:** `InstanceScanner.cs:219-239` and `StatusTool.cs:173-175`.
   - **Memory:** a worker whose scanner starts while a SolidWorks is exiting (any restart or recycle at that moment) has no record that it was registered, so it still reports `not-registered`.
   - **Text:** an instance that revoked its moniker and is still running after 10 s gets "runs but never registered for automation (still starting, or broken)". The scanner knows that is untrue for it.
   - **Fix:** accept the first as a documented limit in §9.3. For the second, pass "was registered" through (or use a separate reason) so the text says it is "no longer registered".

4. **Minor: three copies of the tolerant `status.json` reader, all catching only `IOException`.**
   - **Where:** `HeldCallTests.cs:474-485`, `SlotsTests.cs:477-487`, `ShimAndTaskTests.cs:192-202`.
   - **Why:** the bridge replaces the file with `File.Move(..., overwrite: true)`. A read racing that replace on Windows can fail with access denied, which .NET raises as `UnauthorizedAccessException`, not `IOException`. The product's own writer already catches both (`StatusFile.cs:267`).
   - **Fix:** one shared helper in the test support code that catches both. This closes the remaining flake path the builder's HeldCall fix left open.

5. **Minor: `CallsFor` was split out to be testable but has no test.**
   - **Where:** `src/SwAgent.Smoke/PhaseBSmoke.cs:973-980`.
   - **What:** the B5 deviation (no Smoke test project) is acceptable. But this is now pure arithmetic: the cap, the 2 ms minimum, and the 100-call floor, which wins over the cap when the cap is under 100.
   - **Fix:** add a small test project or a linked-source test, or keep it inline and drop the separate method.

6. **Nit: a field comment landed on the wrong line.**
   - **Where:** `WorkerSupervisor.cs:213-214`.
   - **What:** `_leftOpenBy`'s comment ("the worker's left_open message: why …") is tacked onto the end of `_readyAwaitingState`'s line, and `_leftOpenBy` has no comment.
   - **Fix:** move it to its own line.

7. **Nit: `BeforeRunSent` could be Debug-only.**
   - **Where:** `WorkerSupervisor.cs:72-76`.
   - **What:** it is acceptable as it stands. Since `check.cmd` builds Debug only, wrapping the property and its one use in `#if DEBUG` would remove it from Release builds at no cost.

## The deviations the builder lists
All four are acceptable:
- **The new `cause` field:** it is in SPEC/02 §4.1, it is optional, and older workers default to `unfinished`.
- **The new `closing` reason:** it is in §9.3 and doesn't appear in `sw_status`'s unreachable list, which filters by reason. See finding 3.
- **The two extra product fixes:** both were found by the acceptance runs, and finding 1 covers the test gap.
- **The test-only hook:** see finding 7.

## Coordinator decisions

All 7 fixed before merge; 2: the worker posts `state` before `ready` (recorded in SPEC/02); 3: the limit documented in §9.3 and the "no longer registered" text.

## Verification of the fix pass (72ebc43)

**Verdict: merge.** All seven fixes are correct and complete, and the new code has no threading, ordering or Release-build problems. There is one stale comment, and the Windows build drive is almost out of space.

**What I ran**
- **Full check:** `check.cmd` on 72ebc43 in `C:\SwAgentBuild\review-phaseB-b6`. The build and all six test projects passed.
- **The new worker test against the old code:** I put back the old status post (check, then `Post(status with { PrivateBytes = … })`, no lock) in the review copy. `A_status_read_from_the_instance_before_a_switch_never_follows_the_new_instances_state` failed as it should: the old instance's status (1 document) arrived after `State Attached 4343`. With the branch code it passes. Fix 1's worker side is proven.
- **The bridge test:** `--fake-direct-switch` now drops the `NoSolidWorks` state between the two instances. So `A_switch_to_another_instance_drops_the_documents_of_the_one_before` can only pass through the bridge's own "another instance attached" check, and it now tests something.

**Fix by fix**
- **State before ready (fix 2):** the worker posts the state and then ready inside one lock. A state change that comes from the connection meanwhile is either dropped (the worker isn't ready yet) or posted after ready, so nothing is lost.
  - On the bridge, a state that arrives before ready is handled cleanly. The left-open handling only moves the slot to Ready once ready has arrived, and ready itself does that anyway.
  - The other place that reacts to a state, the slots' exclusion bookkeeping, doesn't need the worker to be ready.
  - The bridge's start reset (`WorkerSupervisor.cs:912-914`) runs before the pipe reader starts, so it cannot wipe a state that arrives early.
  - Removing the deferred-ready path left no leftovers, and the spec records the new order.
- **Debug-only hook (fix 7):** `BeforeRunSent` and its one use are inside `#if DEBUG`, and so are both tests that set it. Nothing else refers to it, so Release compiles by inspection. I could not confirm that with a build (see below).
- **`wasRegistered` (fix 3):** the scanner sets it only when an instance has no moniker, has a recorded revoke time and is unusable. Message validation enforces the same, and `StatusTool` splits the "never" and "no longer" texts correctly. The limit is written up in §9.3.
- **Fixes 4, 5 and 6:** the shared reader catches both `IOException` and `UnauthorizedAccessException`, and all three old copies plus `StatusFileTests` now use it. The `QuerySizing` arithmetic is unchanged, and its 4 tests cover the cap, the 2 ms minimum and the 100-call floor. The comment is fixed.

## Findings

1. **Nit: stale comment.**
   - **Where:** `tests/SwAgent.Bridge.Tests/Slots/SlotsTests.cs:128`.
   - **What:** it still reads `// its state follows its ready`. Since fix 2 the state comes before ready.
   - **Fix:** change it to say the state comes before ready, or delete it.

2. **The Windows build drive is full. This is not a code problem, but it can break other builds.**
   - **Where:** `C:`, which `/mnt/c` mounts.
   - **What:** my extra Release build of the solution failed with "There is not enough space on the disk" (MSB3026). I deleted that build's Release output straight away, but C: is still at 100% with about 1.3 GB free.
   - **Why it matters:** the tray-investigation builder's `check.cmd` runs share this drive and may fail the same way.
   - **Fix:** `C:\SwAgentBuild` holds about 17 old build copies of 320–725 MB each (`phaseA-*`, `phaseB-b1` to `b5`, `review-phaseB-b2`, `merge-check`, `main-b` and others). They can probably be deleted, but they aren't mine, so I left them for the user to clear.

I edited nothing in the worktree and pushed nothing. The review copy is synced back to the branch head. I did not touch SolidWorks or run Smoke.

Coordinator: merged; the stale comment goes to the follow-up list; the disk was cleared.
