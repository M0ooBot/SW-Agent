# Code review — Phase B batch B5 (opus, 2026-11-19)

Branch phaseB-b5 at 215f729.

**Verdict: merge after fixes.** Nothing in B5 can touch a SolidWorks that Smoke did not start. The worker fix is correct by the design. Finding 1 should be fixed before merge (Smoke's unresponsive check is weaker than the spec), and findings 2 and 3 are small enough to fix in the same pass. I did not run check.cmd or Smoke, because B4 tests share the machine. All findings come from reading the diff against main.

**Safety (checked, nothing found):**
- **Which SolidWorks a case can reach:** every case limits its worker with `--sw-pid` or the allow list (`--test-allow`, `--test-allow-none`). The B4 probe uses `--test-allow-none`.
- **Boxes and closing:** `Raise` binds only Smoke's own process id. `NoDialog`, `FindDialogAsync` and `AnswerIfStillUpAsync` look only at that process and re-check the handle before pressing OK. `SmokeRig` closes only instances it started, and only when nothing but its own documents is open.
- **What Smoke leaves behind:** the shim triggers only the test-instance task name, and Smoke registers no tasks. Bridges and shims run in kill-on-close jobs. `Fresh()` refuses to delete a journal that still has entries.
- **The start-up box:** answering SolidWorks' "A journal file could not be created" box is narrowly scoped. It only happens inside `WaitForStartupAsync` of a process Smoke started, for a visible `#32770` window whose Static text starts with that exact sentence, by pressing the button captioned OK. Deviation 2 is acceptable. The match is English-only, so a localised SolidWorks would time out instead, which is safe.

## Findings

1. **Major: `src/SwAgent.Smoke/PhaseBSmoke.cs:502-517`, the unresponsive case is weaker than §16.**
   - **What's wrong:** `sawUnresponsive` passes on any `sw_status` reading `connection: "unresponsive"` after the call returns.
   - **Why it matters:** §16 says to assert it "while recovery waits for the rebuild to end … not in the milliseconds before the kill". After B4, row 11 (past the deadline, not held, "until the kill ends") also reads `unresponsive`. So the first poll can pass even if row 5 (the recovery wait) is wrong.
   - **Fix:** require at least one poll with `State == "waiting_for_solidworks" && Connection == "unresponsive"`. Ideally also require the worker log's `recovery.waiting` with no `recovery.done` yet at that poll.

2. **Minor: `src/SwAgent.Smoke/PhaseBSmoke.cs:598-613`, the preference is not always set back loudly.**
   - **What's wrong:** if `sw.RunAsync` throws in the `finally` (Smoke's SolidWorks died or stopped answering), the "SMOKE COULD NOT SET BACK YOUR SOLIDWORKS PREFERENCE" line is never printed. The case only shows up as `case journal: COMException…`. §2 says to fail loudly about the preference itself.
   - **Fix:** wrap the restore in try/catch. On failure, print the loud line naming `swSearchWhileTyping` and `original`, and keep the journal, as it does now.

3. **Minor: `src/SwAgent.Smoke/PhaseBSmoke.cs:443-460`, the loop case cannot catch the bug the builder fixed without B4.**
   - **What's wrong:** the only checks that show recovery held for the box are the B4 ones (`modal_dialog`, `sw_modal_dialog`). "then replay ends done" only waits for `ready` after OK, so it would also pass if `done` came before OK.
   - **Fix:** add log-order checks: `recovery.dialogHold` logged before OK is pressed, and `recovery.done` logged after.

4. **Minor: `src/SwAgent.Host/Journal/WorkerRecovery.cs:119`, the new hold also applies to a SolidWorks recovery never waited for.**
   - **What's wrong:** `HoldWhileDialogAsync` runs for any attached instance. `AttachRecoveringAsync` can attach to a different instance in two cases:
     - `awaited.Count == 0`: recovering, and no SolidWorks ran.
     - Line 326: the awaited SolidWorks has gone ("this instance has nothing of it").
   - **Why it matters:** in those cases the dead call cannot own a dialog there, and with nothing to replay there is nothing to race. Yet a user's Tools > Options in that SolidWorks would hold recovery for up to 30 minutes, then report `left_open`, which says "documents open or settings changed; restart SolidWorks".
   - **Fix:** hold only when `(attached.Pid, attached.Started)` is one of the instances recovery waited for. Pass `awaited` out, or keep a flag. Add a unit test for an attach elsewhere after the awaited instance exits.

5. **Minor, the decision the builder asked for (deviation 3): the worker fix is correct and should be kept.**
   - DESIGN §7.4 step 3 says the state stays `ModalDialog` "until the probe returns and no such dialog is up". It also says this "holds for a dialog the user opened too … P4-6's narrowing does not apply to recovery".
   - SPEC/01 §5.4's `waiting_for_solidworks` row is cleared only by "an answer with no such dialog up".
   - The old Phase A comment contradicted both. The change is correct otherwise: off-STA Win32 only, the shared `_waited` budget, `left_open` at the limit, an exit when the instance changes, and a plain start does not hold.
   - **Follow-ups:**
     - Write the "holds even with nothing to replay" case into SPEC/02 §6 or A§5.4 so it isn't reverted again.
     - Consider a `left_open` report for this case that says a dialog stayed up, not "documents open or settings changed".
     - `HoldWhileDialogAsync` duplicates the hold block in `ReplayAsync` (lines 415-430). A shared helper would keep the two identical.

6. **Minor: `src/SwAgent.Smoke/PhaseBSmoke.cs:727-736`, the pin case doesn't prove "switches … between jobs".**
   - **What's wrong:** `running` is only printed in the detail text. If the 1000-call query ends within the 300 ms delay, the check still passes without testing a pin that arrives mid-job.
   - **Fix:** assert `running`, and make the job long enough to still be running (more calls, or a test job that sleeps).

7. **Minor: `src/SwAgent.Smoke/PhaseBSmoke.cs:268-277`, the B4 detection is fragile.**
   - **What's wrong:** it sends an unknown command (`list-commands`) and searches the error text (`TestCommands.cs:70`, "the commands are: …") for `stop-now`. If that wording changes, or the probe bridge fails, `--acceptance` quietly marks three acceptance items "waiting" with exit code 4.
   - **Fix:** probe `stop-now` directly with a bad argument and accept "stop-now takes no arguments" as present. Treat a probe failure as a failed check, not as "waiting".

8. **Minor: SPEC/02 §16 "Through Claude Code" (deviation 1) is acceptable only as an interim.**
   - The MCP-client stand-in plus `claude mcp list` is good evidence.
   - Items 7 and 8 of §17 stay open until `claude -p` is run with the user (log in to a scratch config), along with elevation (item 10).
   - Phase B must not be called accepted before then.

9. **Minor, product follow-up (the builder's open item): the instance scan reports an exiting SolidWorks as `not-registered` for about 2 s.**
   - This comes from the B1/B3 instance scan: the moniker is revoked before the process ends.
   - **Fix (for that code's owner):** classify `not-registered` only for a process that is still running past a short wait, or check whether it is exiting. Log it as a to-do; don't fix it in B5.

10. **Nit: `docs/phaseB-acceptance-2026-11-19.md` misstates the pin result.**
    - It says the 1000-call query "finished on the first instance (1000)". The sum of 1000 means each count was 1, so it ran on the second instance (the one with the document), as the code intends.
    - **Fix:** correct the wording.

11. **Nit: `src/SwAgent.Smoke/SmokeBridge.cs:146-157`, dead code.**
    - `KillAsync` and `HasExited` are never used. Remove them. Unused kill code also invites a later breach of §2's "never kill a bridge the test did not start".

12. **Nit: `src/SwAgent.Smoke/AcceptanceSmoke.cs:55-59`, the run order differs from §17's.**
    - `--acceptance` runs Phase A's suites (item 13) first, whereas §16 says §17's order.
    - It is harmless, but either move them last or note the order in the usage text and the acceptance note.

13. **Nit: `src/SwAgent.Smoke/PhaseBSmoke.cs:823-837`, `Fresh()` checks only `journal\*.json`.**
    - It then deletes the whole data root, including any differently named set-aside journal file and the legacy `journal.json` (`DataRoot.LegacyJournalPath`).
    - This is low risk for fresh test instances. Including those files in the "has entries" guard would make "never deleted" true without exception.

Deviation 4 (no unit-test project for Smoke) is acceptable. B4's branch touches none of `src/SwAgent.Host`, `src/SwAgent.Smoke` or the Host tests, so the two batches should merge without conflicts.

## Coordinator decisions

- 1–4, 6, 7, 10–13 fixed before merge; 5: the worker fix kept, its rule written into SPEC/02 §6, its `left_open` text for a dialog that stayed up, and the shared hold helper.
- 8: Phase B is not called accepted until `claude -p` and elevation are run with the user.
- 9: follow-up list (instance scan reports an exiting SolidWorks as not-registered for ~2 s).

## Verification of the fix pass (00ecbcb)

**Verdict: merge.** Every fix (1, 2, 3, 4, 5, 6, 7, 10, 11, 12, 13) is correct and complete. I found no bugs the fixes introduced: no threading or race problems, the hold still runs its Win32 checks off the STA thread, and nothing Debug-only is exposed in Release. My `check.cmd` run on the synced tree passed everything with exit 0. Per your instructions I did not run Smoke and did not touch SolidWorks.

How each fix holds up:
- **4:** the new rule `awaited.Contains((attached.Pid, attached.Started))` matches the test the attach already uses (line 329). Both new "no hold" tests would hit the 30-minute limit and report `left_open` without the fix, so they do prove it.
- **5:** the shared helper changes nothing in how replay behaves: it still checks "SolidWorks gone" before "dialog up", and still sends `Replaying` again after a dialog closes.
- **7:** B4's branch answers exactly "stop-now takes no arguments", and it checks the arguments before it stops anything.
- **13:** the legacy `journal.json` uses the same `JournalStore` format, so the guard reads it correctly.

Two minor findings, neither blocking:

1. **Minor: `src/SwAgent.Smoke/PhaseBSmoke.cs:964-977` (`CallsForAsync`), the pin job's size can be badly overestimated.**
   - **Problem:** the 20-call query is the first `sw_query` on a fresh worker (`PinAsync` runs no query before it, lines 780-790). It may therefore carry the one-off script start-up cost, which the 100-call query does not. Then `large - small` shrinks and the per-call estimate comes out far too small.
   - **Evidence:** a time per call of about 1 ms gives 10,000 calls. At the measured 15 ms per call (674 calls in about 10 s) that is about 150 s, past the job's `timeoutSeconds = 120`. The upper clamp of 1,000,000 doesn't match that 120 s limit either. Only a negative difference falls back to 1000 calls. The one passing run doesn't rule this out.
   - **Fix:** run a short query to warm up before timing. Also cap `calls` so `calls * (large / 100)` stays well under the job timeout, or fall back to 1000 when the estimate is under a sane minimum (for example 2 ms per call).

2. **Minor: `src/SwAgent.Bridge/Worker/BridgeState.cs:75`, two messages now contradict each other for the dialog `left_open`.**
   - **Problem:** the new `DialogLeftUp` report says "close the dialog, then use Retry". But the bridge's message for every `left_open`, shown on every refused call, still says "SolidWorks was left with documents open or settings changed; restart SolidWorks".
   - **Evidence:** the fixer's own "Not done" note. `What()` has one string for `BridgeState.LeftOpen`.
   - **Fix:** this needs a decision from you, since it is outside B5's files. Either base the bridge message on the stored report or the cause of the `left_open`, or log it as a to-do with review finding 9.

Coordinator: merged; both minor findings go to the follow-up batch.
