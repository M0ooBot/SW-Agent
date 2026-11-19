# Phase B acceptance run, 2026-11-19 (batch B5, before B4)

Branch `phaseB-b5` (main after the B1–B3 merges, plus B5's Smoke cases). SolidWorks 2026 (34.0.0) at
`C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (3)\`, every instance started by Smoke itself; no other
SolidWorks ran at any point. Batch B4 (watchdog, the dialog rows of SPEC/02 §5.1, deadline suspension, Stop now)
was not merged yet, so the three cases that need it wait for it.

## `SwAgent.Smoke --acceptance --yes`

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

## Re-run after the B5 review fixes (`e8bc04b`)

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

## Open

- B§17 items 2, 3 and 4 after B4 is merged.
- `claude -p`, as above (needs a login in a scratch configuration).
- Elevation (B§17 item 10): by hand, with the user's UAC answer.

## Running it again

```
SwAgent.Smoke --acceptance --yes                 # Phase A suites, then every Phase B case
SwAgent.Smoke phase-b --yes [--case <name>]...   # closed-and-started, dialog, loop-with-dialog, unresponsive,
                                                 # journal, recycle, pin, two-slots
```

Each Phase B case uses a test instance of its own (`SwAgentData-smoke-b-<case>`, made fresh, logs kept). A journal
that a dead run left with entries is never deleted: Smoke stops and names it.
