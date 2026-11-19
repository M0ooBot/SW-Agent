# Phase B acceptance, 2026-11-19 (batches B5 and B6)

SolidWorks 2026 (34.0.0) at `C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (3)\`. Every SolidWorks in every run
was started by Smoke itself; none other ran at any point, so the EndToEnd tests ran in full each time.

## Final result (B6, branch `phaseB-b6` at `b3c9744`)

`SwAgent.Smoke --acceptance --yes`, the first runs with B4 merged: Phase B's cases in SPEC/02 §17's order, each
through the real Debug bridge and the real shim, then Phase A's suites (§17 item 13). Runs 3 and 4 back to back on
the final build, both exit code 0:

| Section | Run 3 | Run 4 |
|---|---|---|
| B§17.1 SolidWorks closed and started | PASS 11 of 11 | PASS 11 of 11 |
| B§17.2 dialog | PASS 8 of 8 | PASS 8 of 8 |
| B§17.3 loop with a dialog up | PASS 9 of 9 | PASS 9 of 9 |
| B§17.4 unresponsive | PASS 6 of 6 | PASS 6 of 6 |
| B§17.5 journal | PASS 17 of 17 | PASS 17 of 17 |
| B§17.6 recycle | PASS 7 of 7 | PASS 7 of 7 |
| B§17.9 pin | PASS 11 of 11 | PASS 11 of 11 |
| B§17.11 two slots | PASS 8 of 8 | PASS 8 of 8 |
| A§14 items 2, 4, 15 (Smoke worker) | PASS 52 of 52 | PASS 52 of 52 |
| A§14 items 3, 15 (Smoke query) | PASS 41 of 41 | PASS 41 of 41 |
| **All** | **170 of 170** | **170 of 170** |

`check.cmd` on that build: Core 471, Win32 28, Host 675, Bridge 464 (+7 skipped), Shim 286 (+2 skipped), EndToEnd 18;
all passed, no warnings.

How SPEC/02 §17 stands:

| Item | How checked | Status |
|---|---|---|
| 1 closed and started | Smoke | PASS |
| 2 dialog (`SendMsgToUser2`) | Smoke | PASS |
| 3 loop with a dialog up | Smoke | PASS |
| 4 unresponsive | Smoke | PASS |
| 5 journal | Smoke | PASS |
| 6 recycle | Smoke, unit test | PASS |
| 7 bridge killed mid-session | end to end; `claude -p` | end to end PASS (EndToEnd tests, B5's MCP-client stand-in); `claude -p` **open** |
| 8 no bridge, new session | end to end; `claude -p` | end to end PASS; `claude -p` **open** |
| 9 pin | Smoke | PASS |
| 10 elevation | by hand; classifier unit tests | unit tests PASS; by hand **open** |
| 11 two slots | unit tests; Smoke | PASS |
| 12 `status.json`, `tools.json` | unit and end to end | PASS |
| 13 Phase A acceptance | Smoke | PASS |

§16's `RegisterApplicationRestart` check passed by hand in B5 (below).

### The runs

| Run | Build | Result |
|---|---|---|
| 1 | main after B5 (`c4ab331`) | 168 of 169: one Phase A query check failed (below) |
| 2 | the first B6 fixes | 169 of 169, but its pin case showed the next product bug (below) |
| pin by name | the status fix | 11 of 11 with the new check |
| 3, 4 | final, `b3c9744` | 170 of 170 each |

What the B4 cases showed, the same in every run:

- **dialog:** the `messageBox` job's box (`SOLIDWORKS Design`, a `#32770` task dialog) held its call past the 5 s
  deadline with no kill. `sw_status` said `modal_dialog` with the title, and with the text read through UI
  Automation: "SW-Agent Smoke: a test job's call waits behind this box past its deadline; Smoke answers it itself."
  A second session's query got `sw_modal_dialog` at once (0.0 s). After Smoke's OK the job ended `ok` 0.1 s later,
  with the same worker.
- **loop with a dialog up:** `while(true){}` behind Smoke's own box was killed at 8.1 to 8.3 s: the 5 s deadline plus
  the up-to-3 s heartbeat wait of SPEC/02 §5.3, after which the call is found not held. Recovery held for the box
  (`waiting_for_solidworks`, `modal_dialog`), a call got `sw_modal_dialog` (row 4), and `recovery.done` was
  logged only after OK.
- **unresponsive:** a `busyCall` on the heavy part (a 21 s rebuild) was killed at 2.2 to 2.3 s. About 89 polls
  between 2.4 s and 19.4 s after the kill read `waiting_for_solidworks/unresponsive`, each with `recovery.waiting`
  logged and no `recovery.done` yet. It was `ready` after about 20.8 s.
- Smoke set the user's `swSearchWhileTyping` back to its value (true) in every run, and SolidWorks never held the
  foreground.

### Found and fixed in B6

- **Run 1, Smoke query, "the real bridge is ready, attached to Smoke's own SolidWorks" (product).** `sw_status` read
  `ready`, `attached` with no PID ("SolidWorks is attached."). The worker posts `ready` and then the `state` that
  names the instance; a call that came between the two saw a ready, attached slot with no instance. A job sent in that
  moment also went out without its in-flight marker. Now the bridge takes a `ready` that says attached together with
  the `state` after it. Covered by a supervisor test with a fake worker that delays the state.
- **Run 2, pin (product).** After the pin, `sw_status` showed the pinned SolidWorks with "1 document open, active:
  part.SLDPRT", the other instance's document, and the next query read 0. The worker checked "still the same
  instance" and posted the status separately, so a switch between the two let the old instance's status follow the
  new instance's `state`. Now the worker checks and posts under the lock the switch posts its state under, and the
  bridge drops the documents it holds when the attached instance changes. Smoke's pin case now checks the documents
  shown after the switch, both right away and after the worker's next status. It passed by name, then in runs 3 and 4.
- **Run 1, closed and started (the B5 review #9 follow-up, seen again).** `sw_status` said "SolidWorks PID n runs but
  never registered for automation" for the instance Smoke had just closed. Fixed by follow-up 1 below; the line was
  gone from runs 2 to 4.
- **Flaky test (Bridge.Tests `HeldCallTests`).** It read `status.json` at the moment the bridge was replacing it, and
  failed once with a sharing violation. It now reads the file the way `SlotsTests` does, treating that moment as not
  there yet.

### Review follow-ups (each with a test)

1. **Instance scan:** an exiting SolidWorks revokes its moniker seconds before its process ends. For 10 s after its
   moniker leaves the Running Object Table it is now reported `reason: "closing"` (unusable, named so in the tray),
   and the elevation classifier judges it only if it still runs then. Tested with a fake clock in `InstanceScannerTests`.
2. **`left_open` text:** `recovery {stage: left_open}` now carries a `cause`. For a dialog that stayed up with
   nothing to replay (`dialog_stayed_up`) it also names the dialog. Row 3's `what` (refused calls, `sw_status`, the
   tray's status line and balloon) now says "a SolidWorks dialog (“…”) stayed up after a stopped call, with nothing
   left to undo: answer the dialog in SolidWorks, then use Retry in the SW-Agent tray menu", not "documents open or
   settings changed". The tray's report balloon no longer says SolidWorks "was set back" after a `left_open`.
   Tested in the Core message tests, `SlotAnswerTests`, `TrayStatusLineTests`, `WorkerRecoveryTests`, and with a
   fake worker in `WorkerSupervisorTests`.
3. **Pin sizing in Smoke:** a warm-up query runs before the 20- and 100-call timings. The per-call estimate is at least
   2 ms, and the count is capped so that, even at the 100-call query's whole time per call, the job stays within half
   of its 120 s timeout. Runs 3 and 4 sized it to 403 and 396 calls, and the job was running when the pin came. There
   is no unit test project for Smoke (B5's accepted deviation); the case's own checks cover it.
4. **Quit as a job is sent:** a `cancel`, whether from a stop with a job in flight or from `sw_cancel`, now goes out
   only once the job's `run` has been written. The supervisor holds a per-job "sent" signal set when `SendAsync`
   returns. Tests hold the send between marking the job in flight and writing it, then start a stop (or a cancel)
   and release the send. The job ends `cancelled`, and no kill happens. Before the fix, the stop's cancel went out
   first and the job was killed after `StopJobWait`.

## B5 runs (before B4 was merged)

Branch `phaseB-b5` (main after the B1–B3 merges, plus B5's Smoke cases). SolidWorks 2026 (34.0.0) at
`C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (3)\`, every instance started by Smoke itself; no other
SolidWorks ran at any point. Batch B4 (watchdog, the dialog rows of SPEC/02 §5.1, deadline suspension, Stop now)
was not merged yet, so the three cases that need it wait for it.

### `SwAgent.Smoke --acceptance --yes`

Phase A's acceptance through the existing `worker` and `query` suites, then SPEC/02 §16's cases in §17's order,
each through the real Debug bridge and the real shim (exit code 4: every check passed, cases waited). Run on the
branch's final build (`1c8638a`, with the worker fix below), the same as on the run before the fix.

`check.cmd` on that build: Core 467, Win32 28, Host 669, Bridge 383 (+7 skipped), Shim 286 (+2 skipped),
EndToEnd 18; all passed.

| Section | Result | Checks passed |
|---|---|---|
| A§14 items 2, 4, 15 (Smoke worker) | PASS | 52 of 52 |
| A§14 items 3, 15 (Smoke query) | PASS | 41 of 41 |
| B§17.1 SolidWorks closed and started | PASS | 11 of 11 |
| B§17.2 dialog | waiting for B4 | – |
| B§17.3 loop with a dialog up | waiting for B4 | – |
| B§17.4 unresponsive | waiting for B4 (passed 6 of 6 when run by name, below) | – |
| B§17.5 journal | PASS | 17 of 17 |
| B§17.6 recycle | PASS | 7 of 7 |
| B§17.9 pin | PASS | 9 of 9 |
| B§17.11 two slots | PASS | 8 of 8 |

145 of 145 checks passed. SolidWorks never held the foreground in any run.

The B4 cases wait when the bridge's Debug pipe has no `stop-now` command (B4 adds it); `--case <name>` runs a case
regardless. Once B4 is merged, `SwAgent.Smoke phase-b --yes --case dialog --case loop-with-dialog --case unresponsive`
(or `--acceptance` again) runs them.

Worth knowing from the runs:

- **unresponsive, run by name before B4:** passed 6 of 6. The heavy part sized itself to 143 x 143 pattern
  instances (one `ForceRebuild3` 19.8 s; 110 x 110 took 8.6 s). A `busyCall` with a 2 s deadline was killed at
  2.3 s, and `sw_status` went `recovering/attached` → `waiting_for_solidworks/unresponsive` → `ready/attached`
  after 20 s. Run it again after B4, which changes the deadline path.
- **journal:** each kill landed while the change was in place (Smoke read it from its own client), and the
  recovering worker set it back (`replay.preference`, `replay.graphics` for `view`, `featureTree`,
  `featureTreeWindow`, `replay.commandInProgress`). The preference toggled is `swSearchWhileTyping` (357): it only
  affects the title-bar search box. The user's value (true) was read before and was true again after every run.
- **recycle:** `restart-worker` was answered 1.2 s after it was sent. The old worker exited at 09:11:10.723 and
  the new one was created at 09:11:10.732. The 50 ms sampling never saw two workers.
- **pin:** a 1,000-call query that was running when the pin came finished on the instance it started on, the second
  one (the one with the document open: each of the 1,000 counts was 1, so the sum was 1000), and the worker switched
  to the pinned first instance after it.
- **Second SolidWorks 2026:** a second 2026 instance on this machine shows SolidWorks' own box at start-up, "A
  journal file could not be created. Auto recover will not work. Another session of SOLIDWORKS may already be
  running on this machine." (#32770, OK only), and its start-up does not complete until it is answered. Smoke
  answers that one box, and only in an instance it started and while that instance starts. It posts
  `WM_COMMAND` from the OK button, whose control id is 2; `IDOK` does not close it. The pin and two-slots cases need two
  instances.
- **Fixed (product, worker):** a recovering worker with nothing to replay reported `done` while a dialog of that
  SolidWorks was up. The Phase A code said "nothing to undo, so nothing to hold for". DESIGN.md §7.4 step 3, SPEC/01
  §5.4's `waiting_for_solidworks` row and SPEC/02 §16 "loop with a dialog up" all hold until SolidWorks answers with
  no such dialog up. It was reproduced with the loop case run by name: after the kill, the query came back `ok` while
  Smoke's own box was still up. `WorkerRecovery` now holds the same way (`waiting` with the dialog's title,
  `left_open` after the 30 minutes); a plain start still does not hold. Three unit tests cover it. Run again, the
  case then showed `waiting_for_solidworks: a SolidWorks dialog is waiting: SOLIDWORKS Design` and `connection:
  modal_dialog`; only row 4's `sw_modal_dialog` answer, which is B4's, was still missing.
- **dialog and loop with a dialog up, run by name before B4 (harness check):** the boxes were found and answered,
  and nothing was left up. As expected, the checks that need B4 failed: the `messageBox` job was killed at its
  deadline, there was no `dialog` in `sw_status`, and the answers were `sw_busy`/`ok` instead of `sw_modal_dialog`.
- **Seen once, not fixed (product):** right after the pinned SolidWorks exited, the `sw_status` summary said
  "SolidWorks PID n runs but never registered for automation (still starting, or broken)" for the instance that had
  just exited. The worker's `instances` scan caught it after its moniker was revoked but before the process had
  ended, and so classified it `not-registered`. The next scan drops it 2 s later. The message is misleading for that
  moment; it is left for the coordinator (SPEC/02 §9.3 has no "closing" reason).

### Re-run after the B5 review fixes (`e8bc04b`)

`--acceptance` now runs Phase B's cases first and Phase A's suites last (SPEC/02 §17's order: item 13 is last). The B4
cases are found waiting by sending `stop-now` with an argument (B4's bridge answers "stop-now takes no arguments");
a probe that fails is a failed check, not "waiting". The pin case sizes its job from two timed queries (about 10 s;
674 calls here) and checks that it is running when the pin is sent. `check.cmd`: Core 467, Win32 28, Host 674,
Bridge 383 (+7 skipped), Shim 286 (+2 skipped), EndToEnd 18; all passed, no warnings.

| Section | Result | Checks passed |
|---|---|---|
| B§17.1 SolidWorks closed and started | PASS | 11 of 11 |
| B§17.2 dialog | waiting for B4 | – |
| B§17.3 loop with a dialog up | waiting for B4 | – |
| B§17.4 unresponsive | waiting for B4 | – |
| B§17.5 journal | PASS | 17 of 17 |
| B§17.6 recycle | PASS | 7 of 7 |
| B§17.9 pin | PASS | 10 of 10 |
| B§17.11 two slots | PASS | 8 of 8 |
| A§14 items 2, 4, 15 (Smoke worker) | PASS | 52 of 52 |
| A§14 items 3, 15 (Smoke query) | PASS | 41 of 41 |

146 of 146 checks passed (exit code 4). Run by name on the same build, before B4: **unresponsive** passed 6 of 6.
`waiting_for_solidworks/unresponsive` was seen in 88 polls from 2.4 s to 20.3 s after the kill, each with the new
worker's `recovery.waiting` logged and no `recovery.done` yet. **loop with a dialog up** passed 8 of 9: the hold
was logged before OK and `recovery.done` after it. Only row 4's `sw_modal_dialog`, which is B4's, failed (`sw_busy`
naming the dialog).

## RegisterApplicationRestart (SPEC/02 §16 "By hand", second item)

A Debug bridge of test instance `b5restart`, `--test-headless --sw-pid <a PING.EXE stand-in> --test-crash-after 70`,
started detached (Start-Process; no standard input). Windows Error Reporting has no policy values set on this machine.

```
14:04:15.617 [72336] bridge.restartRegistered args=--instance b5restart --test-headless --sw-pid 37452 --test-crash-after 70
14:05:25.743 [72336] bridge.crashing --test-crash-after            (Environment.FailFast; exit 255)
14:05:30.552 [77876] bridge.restartRegistered args=…same…          (created 14:05:30.492, parent WerFault, already gone)
14:05:30.650 [77876] bridge.start …
14:05:47.981 [77876] bridge.quit the quit event was set            (the check's cleanup)
14:05:48.031 [77876] bridge.exit code=0
```

**Restarted by Windows**, about 4.7 s after the crash, with the same arguments. An earlier attempt showed that a
restarted bridge which crashes again is restarted again. That attempt's cleanup had a script bug, so its restarted
bridge kept running until it was stopped through its quit event at 14:03. Afterwards no `b5restart` bridge, task or
data root was left.

## Through Claude Code (SPEC/02 §16, §17 items 7 and 8)

Test instance `b5claude` installed by `tools/dev-install.ps1 -Instance b5claude -TaskArguments '--sw-pid','<PING.EXE
stand-in>' -SkipWindowsClaude -WslClaudeConfigDir <new scratch folder> -Python python`. That registered its task and
the WSL plugin into the scratch configuration only.

- `claude plugin list` (scratch `CLAUDE_CONFIG_DIR`) listed `sw-agent@sw-agent-local-b5claude`, enabled.
  `claude mcp list` showed `plugin:sw-agent:swagent … ✔ Connected`. Real Claude Code accepted the shim's own
  `initialize`, and its health check started the bridge through the task.
- **`claude -p` itself was not run:** a scratch configuration has no Claude login, and copying the user's
  credentials into one was refused (correctly). **Open, for the user**: log in once in a scratch configuration
  (`CLAUDE_CONFIG_DIR=<scratch> claude`, then `/login`), install a test instance into it as above, and run
  `claude -p "call sw_status, then run sleep 30, then call sw_status again" --allowedTools
  "mcp__plugin_sw-agent_swagent__*,Bash(sleep:*)" --output-format json`, killing that instance's bridge during the
  sleep.
- In its place, an MCP client in WSL (a Python script) started the installed launcher exactly as the plugin's
  `.mcp.json` does, with no bridge running:
  - `initialize` was answered by the shim in 0.05 s, with `{"tools": {"listChanged": true}}`.
  - The first `sw_status` was answered by a bridge the shim's trigger had started (COM `Run` S_OK) in 0.35 s.
    It reported `versions.bridge` 0.1.0, and `state: starting` because the worker attaches to nothing.
  - The bridge was then killed. The next `sw_status` worked with no reconnect: "connect 2, resumed", two
    `list_changed` notifications, and `session.resumed` in the new bridge's log with the same session id.

Removed afterwards: the bridge (quit event), the task (`-RemoveTask`), the stand-in, `SwAgent-b5claude` and
`SwAgentData-b5claude`, the WSL launcher `~/.local/bin/sw-agent-shim-b5claude` and the scratch configuration.

## Still open, for the user

- **Elevation (B§17 item 10), by hand:** start SolidWorks as administrator (one UAC answer). `sw_status`'s
  `elevation`, `sw_not_running`'s `reason: "elevation-mismatch"` and the tray should all say so.
- **`claude -p` (B§17 items 7 and 8):** needs a Claude login in a scratch configuration. Run `CLAUDE_CONFIG_DIR=<scratch>
  claude`, then `/login`, then install a test instance into it as in "Through Claude Code" above, and run the
  `claude -p` session described there, killing that instance's bridge during the sleep.
- **The real dev install** into the user's own Claude Code configurations (Windows and WSL) and the product scheduled
  task: waits for the user (HANDOFF). Every Phase B check used test instances only.

Phase B is not called accepted until the first two are run with the user.

## Running it again

```
SwAgent.Smoke --acceptance --yes                 # Phase A suites, then every Phase B case
SwAgent.Smoke phase-b --yes [--case <name>]...   # closed-and-started, dialog, loop-with-dialog, unresponsive,
                                                 # journal, recycle, pin, two-slots
```

Each Phase B case uses a test instance of its own (`SwAgentData-smoke-b-<case>`, made fresh, logs kept). A journal
that a dead run left with entries is never deleted: Smoke stops and names it.


## With the user, 2026-11-19 (evening)

**Elevation (§17 item 10): passed.** SolidWorks 2026 started by the user with *Run as administrator*; a Debug
test bridge (`--instance elevcheck`, not elevated) reported it in `sw_status`:
`elevation.unreachable: [{pid: 78564, reason: "elevation-mismatch", certain: true}]`, summary "SolidWorks PID
78564 runs at a different elevation than SW-Agent (one as administrator): restart SolidWorks normally"; and an
`sw_query` got `sw_not_running` with `reason: "elevation-mismatch"` and the same advice. **Found on the way:**
the bridge's tray icon and its balloon did not appear on the user's screen (bridge started from WSL through
PowerShell `Start-Process`); investigated on branch `phaseB-tray`.

**`claude -p` (§17 items 7 and 8): passed.** Test instance `pcheck` installed by `tools/dev-install.ps1 -Instance
pcheck -TaskArguments @('--sw-pid','<PING stand-in>') -SkipWindowsClaude -WslClaudeConfigDir <scratch>`; the user
logged in once in the scratch configuration. With no bridge running (its previous one quit through the event),
`claude -p` was asked to call `sw_status`, sleep 30 s, and call it again; its bridge was killed 8 s after the
first call. Result (`is_error: false`): both calls answered by a bridge ("No SolidWorks (2024 or newer) is
running…", the worker attached to nothing by design). Bridge log: `bridge.start` 17:19:21 (started by the shim's
trigger) and `session.open 911beded… resumed=False`; after the kill, `bridge.start` 17:19:30 and
`session.resumed 911beded… known=false`, `resumed=True`: the same session, no manual reconnect. The instance,
its task, the stand-in, the scratch configuration (with the login) and the launcher were removed afterwards.

**Disk:** during this, C: (1.9 TB) ran full; old build mirrors in `C:\SwAgentBuild` (about 13 GB) were deleted.
