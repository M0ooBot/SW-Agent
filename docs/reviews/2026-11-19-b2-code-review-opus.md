# Code review — Phase B batch B2 (opus, 2026-11-19)

Branch phaseB-b2 at a8141f0.

**Verdict: merge after fixes.** One major bug in the shim's 20 s call wait, which I reproduced. The rest are minor. Nothing touches a SolidWorks it did not choose, and the test-only pieces are not reachable in Release:
- `--test-commands` and `--test-crash-after` are refused by `BridgeOptions.Parse` in Release.
- The `test` role is refused because `TestCommands` is null unless that switch is given.
- The dev install never kills a process; it only sets this instance's quit event.

I found no problem with the COM vtables, `ComVariant`, the reference releases, `WaitNamedPipe`, `StartupInfo` or `RegisterApplicationRestart`. Ordering of the replayed `initialize`, the `notifications/initialized` line, the buffered lines and `list_changed` is correct, and nothing is duplicated at a drop.

**Findings**

1. **Major: a tool call can wait far past 20 s, without limit, while connects keep failing.** `ShimSession.cs:359-361` and `:246`.
   - **What happens:** when a waiting call's deadline passes while the shim is connecting, the call is put in the connecting buffer. If that connect fails, `FailConnectingAsync` (`:614`) handles it again as a new line. `ShouldWait()` is true again because the pipe was seen, so the call gets a fresh 20 s.
   - **When it bites:** a busy pipe, or a bridge that keeps failing the hello or the replay (2 + 5 + 10 s per attempt). The shim spends most of its time connecting, so this repeats.
   - **Evidence:** in a review copy, the fake connector failed each attempt after 800 ms. A call with `CallWait` set to 1.5 s got no answer within 15 s.
   - **Fix:** keep each call's deadline with it in the buffer, as `(line, deadline?)`. In `FailConnectingAsync`, answer the calls whose deadline has passed instead of waiting again. Add this case as a test.

2. **Minor: a waiting call is not woken when a hold appears.** `ShimSession.cs:352`. The waiter only wakes when the connection comes up or its deadline passes. A refused hello, `NotOwned`, the first look finding the task missing, or `quit-by-user.json` appearing mid-wait all still cost the full 20 s; this is from reading the code, not run. **Fix:** a "state changed" signal that the waiter also waits on, pulsed by `_permanent`/`_notOwned`, by `Triggered()`, and after the watcher's first look.

3. **Minor: `resumed: true` is sent on a session's first real connection when an earlier attempt failed.** `ShimSession.cs:496-497`. It counts attempts (`++_connects`), not successful connections, so the bridge logs `session.resumed … known=false` for a brand-new session. Reproduced: one failed attempt, then a successful one, gave `Hello.Resumed == true`. **Fix:** set it from a "connected before" flag that is set in `ConnectAsync` on success.

4. **Minor: a waiting call can be reordered, and its cancellation is lost.**
   - A `tools/call` waiting in no-bridge mode is relayed only after `ConnectAsync` has sent the buffered lines. So a call B sent while connecting reaches the bridge before an earlier call A; §10.2 says lines go "buffered in order".
   - A `notifications/cancelled` for A sent while there is no bridge is dropped (`LocalServer` drops notifications), and A then runs anyway.
   - **Fix:** put waiting calls into the same ordered queue that is flushed at connect, and drop a queued request when its cancellation arrives.

5. **Minor: in the dev install, a bridge that is just starting is mistaken for a Phase A bridge.** `Program.cs:50` takes the mutex, but `QuitEvent.Listen` only runs at `:74`, after the host is built and started. In `task.ps1`, `Stop-BridgeByEvent` returns `no-event` when the mutex exists but the event does not yet. The install then tells the user to quit an "older build" from the tray, waits, and fails. A shim trigger landing just before `Disable-BridgeTask` causes this. `TestTask.StopBridgeAsync` already works around the same race. **Fix:** create the event right after the mutex, and have `Stop-BridgeByEvent` retry opening it for a few seconds before deciding `no-event`.

6. **Minor: a task found already running counts as "start under way" with no time limit.** `StartPolicy.cs:137` and `:210`. While Task Scheduler reports the task as running but there is no pipe (for example a bridge hung during start-up), every call waits 20 s and the shim calls COM every 500 ms indefinitely. The deviation itself is right. **Fix:** cap it: after `StartWindow` of continuous `Running`, fall back to the normal interval and stop treating the start as under way.

7. **Minor: a failure to create the quit event is not handled.** `Program.cs:74`. If `QuitEvent.Listen` throws (for example a squatted name with another ACL), the bridge crashes before `app.Run`. It writes no `start-failed.json`, so shims keep triggering it, and the crash comes before 60 s so Windows does not restart it either. **Fix:** catch it and go through `StartFailed`, or log it and run without the event.

8. **Minor: the dev install can leave the task disabled.** `dev-install.ps1:536` enables the task again only if this run disabled it. Suppose an earlier run was killed between disable and `finally` (console closed), and re-registration then fails in the next run: the task stays disabled, and every shim says "being updated" forever. **Fix:** in `finally`, enable the task whenever `-not $SkipTask` and the task exists.

9. **Nit: problems around the COM trigger's 30 s timeout.** `TaskSchedulerCom.cs:154` and `ShimSession.cs:119`.
   - On timeout the detached `schtasks` fallback runs while the COM thread may still call `Run`. `IgnoreNew` makes this harmless.
   - After stdin closes, `RunAsync` awaits the watcher, which can be inside that trigger, so the shim can take up to 30 s to exit.
   - **Fix:** don't await the watcher on shutdown when it is inside the trigger.

10. **Minor (tests): timing assertions that may be flaky.**
    - `ShimAndTaskTests.cs:129` asserts the bridge starts within 4 s of re-enabling the task. That is the 2 s retry plus the task and bridge start-up, on real time.
    - `ShimSessionTests.cs:35` asserts `initialize` answers within 1 s.
    - Widen the first to about 8 s, or assert on the shim's log ("started SW-Agent's scheduled task") instead.

11. **Minor (tests): the fixture kills a process by PID without checking its name.** `TestTask.cs:199`. `StopBridgeAsync` kills `pid` with its whole process tree up to 60 s after reading it, with no process-name check (`KillBridgeAsync` has one). **Fix:** reuse that check.

12. **Minor (gap): two manual checks are not done.**
    - The `claude -p` check of §16, behind acceptance items 7 and 8, was not run. Nothing yet shows that real Claude Code accepts the shim-answered `initialize`, the replay and `list_changed`.
    - The by-hand `RegisterApplicationRestart` check is also outstanding.
    - The coordinator should either have them run before merge or record them explicitly as B5 work.

13. **Nit: the test command code ships in Release.** `ClientRole.Test` and `TestCommands` are compiled into Release builds and are refused only because their object is null. They are unreachable, but wrapping `NewTestCommands` and the `test`-role branch in `#if DEBUG` would make the boundary structural.

14. **Simplifications.**
    - `ToolsJson.Write` and `BridgeStartMarkers.WriteAtomically` duplicate the temp-file-and-move code; one shared helper in Core would do.
    - `ShouldWait()` mixes three sources (`_looked`, `_pipeSeenTicks`, `StartUnderWay`). A single "start under way until T" value kept by `StartPolicy`, including the pipe-seen case, would remove `_looked`/`_pipeSeenTicks` and make findings 1, 2 and 6 easier to get right.

**Deviations:** all ten are acceptable. Notes on four of them:
- **Running task not run:** keep it, with the cap in finding 6.
- **First moments count as a start under way:** keep it, with the wake in finding 2.
- **`tools.json`'s `"tools"` is the whole `tools/list` result object:** fine, but update the wording in SPEC §11.4 to match.
- **`session.resumed` logged for an unknown id:** fine, once finding 3 stops it from appearing on new sessions.

The two reproductions are in the scratch copy: `/mnt/c/SwAgentBuild/review-phaseB-b2/tests/SwAgent.Shim.Tests/ReviewTests.cs`. They need a `Delay` property I added to `FakeConnector` in that copy's `Support/ShimRig.cs`. Run them with `dotnet test --project tests\SwAgent.Shim.Tests\SwAgent.Shim.Tests.csproj -c Debug --no-build --filter-class SwAgent.Shim.Tests.ReviewTests`. Nothing in `/home/m0obot/repos/SW-Agent-b2` was changed.

## Coordinator decisions

- Findings 1–11, 13 and 14 fixed on the branch before merge (14: the shared atomic-write helper; the single "start under way until T" if it makes 1, 2 and 6 simpler).
- 12: the `claude -p` and `RegisterApplicationRestart` checks belong to B5 (with the user for the restart check if it needs a crash on screen).
- SPEC/02 §11.4 wording updated: `tools` holds the whole `tools/list` result.

## Verification of the fix pass (7d32d3e)

**Verdict: merge.** All of the review's fixes (1–11, 13, 14a and 14b) are correct and complete, and a test covers each one. I found no new races, deadlocks, lost or duplicated messages, or Debug-only code leaking into Release. What's left is one nit and some open items for you.

**Test runs on Windows (worktree at 7d32d3e, copied to `C:\SwAgentBuild\review-phaseB-b2`)**
- **`check.cmd`, Debug:** build exit 0, and all five test projects exit 0. That includes Host, so the intermittent recovery test passed on this run.
- **Release, rebuilt from scratch (`SwAgent.CI.slnf`):** 0 warnings. Bridge Release had 294 tests, 0 failed. Shim Release had 287 tests, 0 failed, 4 skipped.
- **Release `SwAgent.Bridge.dll`:** it contains neither `ServeTestCommandAsync` nor `NewTestCommands`, so the fix for 13 holds in the shipped build.
- **Shim Debug suite:** I ran it three more times; it passed every time.

**What I checked in the code**
- **Queue (1, 4):** every change to `_queue` happens under `_gate`. The background loop that answers waiting calls, the connect and a failed connect each take items out under that lock, so no call can be both answered locally and sent to the bridge.
- **Order (4):** a call sent while the shim is starting to connect cannot land between the state change and the flush. The state becomes Connecting under the lock, so the call is queued and goes out in the client's order.
- **Deadlines (1):** each call keeps its own deadline through failed connects. One that runs out during a connect is answered right then.
- **Wake-ups (2):** a signal sent just before the loop starts waiting is not lost, because the semaphore keeps the pulse. A hold appearing while the shim is connecting is acted on when that connect fails.
- **`resumed` (3) and shutdown (9):** both are correct.
- **"Task found running" cap (6):** it resets when the trigger reports anything else.
- **Bridge start (5, 7):** the quit event's handle is released before the mutex. A failure to create the event writes `start-failed.json`.
- **Dev install (5, 8):** `Stop-BridgeByEvent` stops waiting at once if the mutex goes away, and the `finally` enables the task again when it exists and is disabled.

**Findings**

1. **Nit: the background loop can wait forever by mistake.** `src/SwAgent.Shim/ShimSession.cs:395-397`.
   - **Problem:** `Timeout.InfiniteTimeSpan` (−1 ms) means both "no deadline left" and a real wait. If `deadline - now` comes out at exactly −1 ms, the loop waits with no time limit.
   - **Effect:** the call is then answered only at the next signal. With no bridge that comes within about 2 s; while connecting, it comes when the connect ends.
   - **Evidence:** this is from reading the code, not run. The odds are tiny (one 100 ns window per loop).
   - **Fix:** branch on `next is null` for the endless wait, and otherwise wait `Max(deadline - now, 0)`.

2. **Gap: SPEC/02 §10.3 is not updated.** Four behaviours are new or changed and need writing up in the spec:
   - the 30 s cap on a task found already running;
   - dropping a waiting call when its `notifications/cancelled` arrives;
   - answering waiting calls early once no start is under way;
   - "before the first look" counting as a start under way.

   The fixer left this to you.

3. **Gap: review finding 12 is still open.** Neither manual check has been run: the `claude -p` check from §16 and the by-hand `RegisterApplicationRestart` check. Either run them before merging or record them as B5 work.

4. **Flaky test outside B2.** `WorkerRecoveryTests.An_attach_elsewhere_that_never_reaches_the_awaited_solidworks_ends_left_open_not_done` passed in my run, but the fixer saw it fail twice. Their diagnosis looks plausible: the attach that `WaitAsync` gave up on keeps running on the STA thread. AGENTS.md asks for flaky tests to be fixed, so this should be tracked against B1's recovery code rather than left alone.

Coordinator: nit 1 fixed at merge; 2 written into SPEC/02 §10.3; 3 is B5 work; 4 checked after merging main (B1 fixed a recovery-attach race).
