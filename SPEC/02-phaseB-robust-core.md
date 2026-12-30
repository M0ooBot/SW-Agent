# 02 — Phase B: robust core

Deliverable: the Phase A tools, unchanged for the agent, keep working through SolidWorks dialogs,
hangs and crashes, worker crashes and recycles, and bridge restarts. A session survives the bridge
going away and coming back, with no `/mcp` → reconnect and the same session id. With no bridge
running, a new session starts one. Nothing in Phase B writes a model file.

`DESIGN.md` is the overview and wins on intent; this spec adds what an agent needs to build Phase B.
References written **D§N** are to `DESIGN.md`; **A§N** are to `SPEC/01-phaseA-thin-slice.md`; **§N**
are to this spec. Phase A's code is the base: where this spec does not change something, it stays as
A§ and the code have it.

**Gates:** spike 1 and spike 7 are finished and `DESIGN.md` states both outcomes (D§19 Phase 0
status), so nothing waits. Spike 1 proved the heartbeat signal behind a dialog, so D§7.3's rule
(suspend a deadline only while a call is held) is the one built, never the fallback. Spike 7 proved
the scheduled-task start from a WSL-launched shim under Native AOT, by the COM trigger and by the
detached `schtasks /run`.

**Shape (decided 2026-11-19, D§1 "In the Engineering Harness", D§4.1 instance slots):** everything
that serves one SolidWorks is built **per instance slot**. Only the `user` slot exists in Phase B;
Phase E3 adds the `study` slot. No code may assume there is one slot; tests run the bridge with two
slots on the fake worker (§3). **Nothing Codex-specific** is built (D§1): the shim no longer waits at
start for a client that may ignore `list_changed` (§10.4).

## Out of scope (later phases)

Package install, update, review and digest checks (C); snapshots, the user-busy precheck (P4-1),
P4-5's refusal of a hidden open while the user's dialog is up, `Kit.Select`, the SW File Manager
mutex (D); every write tool, the write slot, change records, steps 1, 5 and 6 of D§7.4 (E1); the input
hold-off and its journal entry (E2); the `study` slot, the client interface, launching SolidWorks
from the bridge (E3); the monitor, `--hook`, flags and hints, the WezTerm profile, tray agent setup and
**Start SolidWorks** (F); installer, user-approved updates, the real logon flow of a released build (G). Where
Phase B needs a stand-in for one of these (a preference toggled by a test job instead of
`Kit.Prefs`), §7 says so.

## 1. Prerequisites

Phase A's (A§1) are in place: .NET 10 SDK, the MSVC build tools for the AOT shim, SolidWorks 2026 at
`C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (3)\`, the 2024 interop for the build. Nothing new
is installed. Task Scheduler is used without elevation: a task at the root folder running as the user with an
interactive token can be registered by the user (spike 7 registered and ran one that way).

## 2. Test safety

A§2 holds in full: no test closes, attaches to or touches a SolidWorks it did not start; Smoke starts
its own and announces runs that show windows; test switches exist only in Debug builds. Added:

- **Scheduled tasks** registered by tests use test-instance names only (`SwAgent-Bridge-<SID>-<instance>`,
  §11.1), point at the Debug bridge of that instance with its test arguments (`--test-headless`,
  `--sw-pid`, §11.1), and are removed when the test ends (also when it fails). No test registers or
  triggers the product task.
- **Which SolidWorks a test worker may touch:** every Smoke case that runs a worker without `--sw-pid`
  (the ranking, pin and "closed and started" cases) gives it a Debug-only **allow list**: at bridge
  start with `--test-allow <pid>@<start>` (repeatable) or `--test-allow-none`, passed to the worker's
  `--selection` before it ranks anything, and changed later through the Debug `allow` command (§16).
  Ranking, attach and the `instances` scan see nothing else, so a SolidWorks the user starts mid-run is
  never touched. A Debug bridge refuses `--test-jobs` or `--test-commands` unless it also has
  `--sw-pid`, `--test-allow` or `--test-allow-none`.
- **The bridge is stopped by its quit event** (§11.3), never by killing a bridge the test did not
  start. Killing a bridge is done only to a test instance's bridge started by that test.
- **Preferences.** A test that sets a SolidWorks user preference (§7.3) reads the value first and sets
  it back at the end of its run, whatever happened, and fails loudly if it cannot. User preferences
  are per Windows user, so a test instance of SolidWorks changes the user's own setting while it runs.
- **Elevation** (§9.3) is tested by hand only: starting SolidWorks as administrator needs the user's
  UAC answer. Automatic tests use the classifier on recorded process facts.

## 3. Instance slots

### 3.1 What a slot is

`SlotId` (Core, a string-valued record or enum with wire name): `user` in the product; Debug-only test
slots named `test-<n>`. A **slot** (`src/SwAgent.Bridge/Slots/InstanceSlot.cs`) owns everything that
serves one SolidWorks:

| Part | Phase A | Phase B |
|---|---|---|
| worker supervisor (start, restart cap, recovery, recycle) | one in `BridgeHost` | one per slot |
| job queue and running job (`JobScheduler`) | one | one per slot |
| bridge state and connection state | one `BridgeState` | per slot (§5.1) |
| watchdog (§5) | none | one thread per slot |
| journal file | `journal.json` | `journal\<slot>.json` (§7.1) |
| instance selection (pin, exclusions) | `--sw-pid` only | per slot (§9) |
| status cache (`status` messages, last `instances` report) | one | per slot |

Shared by all slots: the agent pipe and sessions (§10.5), tool dispatch, knowledge tools, the timing
log (each line gains `slot`), results, the data root, `status.json` (one file, §12), the tray icon.

### 3.2 Routing

- Every `JobRequest` names its slot. In Phase B every SolidWorks tool routes to `user`. Tools that
  never touch SolidWorks stay outside slots (D§4.1 Queue).
- `sw_status` reports the `user` slot in its existing top-level fields (no shape change for agents)
  plus the additions of §12.1. Phase E3 decides how other slots appear.
- `sw_change` and `sw_cancel` find a job in whichever slot holds it (job ids are unique across slots).

### 3.3 Exclusion between slots

Each slot's worker is told, through the `selection` message (§4.1), the SolidWorks instances other
slots own (PID and start time). Its ranking (D§7.2, A§5.2) skips them and it never binds their
monikers; a worker whose attached instance becomes excluded detaches between jobs (after replaying
any outstanding journal entries for it, §9.2's rule). The bridge also watches every `state` message:
when two slots report the same instance, **the slot that attached first keeps it**, and the other
gets the instance in its exclusions (logged `slot.conflict`). In the product the exclusion set is
empty in Phase B; tests exercise it.

### 3.4 Test slots (Debug only)

`--test-slots <n>` (Debug bridge) adds `n` slots `test-1…` beside `user`, each with its own worker,
and `--test-slot-sw-pid <slot>=<pid>` (repeatable) gives a test slot's worker its `--sw-pid` (the
`user` slot keeps `--sw-pid`). With `--test-slots`, `sw_query` accepts a Debug-only argument
`slot`, added to the tool's schema only in that mode (as Phase A's `test_sleep` is added under
`--test-sleep-job`, `ToolCatalog`), never in `--dump-tools` or `tools.json`. Used to prove
independence: a job hung in one slot never delays another slot's jobs, and a kill, recovery or
recycle in one leaves the other `ready`. `SwAgent.Bridge.Tests` runs the same with the fake worker.

## 4. Bridge ↔ worker

### 4.1 Messages added and changed

As A§5.1, framed the same way. New:

| Message | Direction | Fields | Meaning |
|---|---|---|---|
| `heartbeat` | worker → bridge | `jobId`, `inComCallSince?` | every second while a job runs (§4.2) |
| `progress` | worker → bridge | `jobId`, `line` | a log line for the job's caller; in Phase B only the worker's own stage notes (a long open, a replay hold), since `ctx.Log` arrives with scripts |
| `instances` | worker → bridge | `list: [{pid, start?, exeVersion?, inRot, revision?, startupDone?, usable, reason?, certain?, title?, wasRegistered?}]`, `asOf` | the SolidWorks processes the worker can see (§9.1), on change and at most every 2 s |
| `selectionResult` | worker → bridge | `seq`, `applied` (bool), `reason?`, `attached? {pid, start}` | the outcome of each `selection` change, once it has been applied or refused (§9.2: refused while the current instance has outstanding entries or a dialog holds replay); the tray and the Debug `pin`/`allow` commands wait for it |
| `selection` | bridge → worker | `pinned?: {pid, start}`, `excluded: [{pid, start}]`, `allowedOnly?: [{pid, start}]` (Debug only, §2; absent = no limit, `[]` = nothing allowed), `seq` (echoed by `selectionResult`, so an answer is paired by number, never by order) | a **change** of the slot's instance choice (§9), applied between jobs. The choice at start comes on the worker's command line (below), so it holds before the first ranking or bind |

Changed:

- `run.kind` gains `test` (Debug worker only; a Release worker answers `invalid_argument`): the test
  jobs of §7.3, queued and run as any job, so deadlines, the watchdog and recovery apply to them.
- `status` gains `privateBytes` and `scriptsLoaded` (the recycle inputs, §8; `scriptsLoaded` stays 0
  until packaged scripts exist).
- The worker's command line gains `--slot <id>` (§7.1) and `--selection <json>` (the same object as the
  `selection` message), applied **before its first ranking, bind or replay**.
- `recovery {stage: left_open}` gains `cause` (`unfinished`, the default, or `dialog_stayed_up`: a recovering
  start with nothing to replay held for a dialog past the 30 minutes, §6) and then names that `dialog`; row 3 of
  §5.1 answers with its text (as built, B6).
- **As built (B6):** the worker posts the `state` that names its instance **before** `ready` (one lock, nothing
  between them) when it is attached or lost; A§5.4 had `ready` first. The bridge takes the state as at any time, so
  nothing sees a ready, attached slot without its instance and a job sent at ready gets its in-flight marker; a `cancel` goes out only
  once the job's `run` has been written (the worker ignores a cancel for a job it does not know); a `status` read
  from the instance before a switch is checked and posted under the lock the switch's `state` is posted under, and
  the bridge drops the documents it holds when the attached instance changes.

**In-flight marker (bridge).** Before the bridge sends `run` **while the slot is attached to a
SolidWorks**, it writes
`<data root>\inflight\<slot>.json` (`{jobId, swPid, swStart, at}`, temp file and move); it deletes the
file when the job's result arrives or the job's worker has been recovered. A bridge that starts and
finds the file, and finds that PID **with that start time** still running (the previous bridge was
killed or crashed during a job, D§7.4: its worker died with it and SolidWorks may still be running
that call), starts that slot's first worker as a **recovering** one (`--recovering --recovering-instance <pid>@<start>`, A§5.4), then deletes the file; a marker whose SolidWorks is gone is deleted and ignored. Without this
the new worker would wait for the dead call against the 60 s start timeout and count a failed start.

### 4.2 Heartbeat (D§4.1, spike 1, P1-1)

- At start, on the STA thread, the worker creates a **message-only window** (`HWND_MESSAGE` parent).
- A **heartbeat thread** (a dedicated background thread, not the STA, not the thread pool) runs while
  a job runs. Every second it posts `WM_APP + 1` to that window, unless the previous post has not been
  taken yet (the "posted" flag: one post outstanding at most, so the STA queue never fills during long
  work outside COM), and sends `heartbeat {jobId, inComCallSince}`.
- `ComMessageFilter.MessagePending` is called while an outgoing COM call waits and a message arrives
  (spike 1: once per posted message, `PENDINGTYPE_TOPLEVEL`, `tickCount` = time in the call; never
  outside a call). It records `callStart = now - tickCount` and `lastPending = now`, **removes the
  heartbeat message from the queue** (`PeekMessage(hwnd, WM_APP + 1, WM_APP + 1, PM_REMOVE)`, that
  window and that message only), clears the posted flag, and returns `PENDINGMSG_WAITDEFPROCESS` as
  today. Outside a call the window procedure takes the message and clears the flag. `RetryRejectedCall`
  records the same timestamps.
- `inComCallSince` = `callStart` while `lastPending` is under 2 s old, else absent (the call
  returned). The pair is read by the heartbeat thread under a lock held only for the copy; the STA never
  waits on the heartbeat thread.
- **Port spike 1's working version** (`spikes/Common/Sta.cs` with its `TakeHeartbeatFromQueue`,
  `MessageFilter.cs`, `NativeMethods.cs`, `spikes/Spike01.Worker/Commands.cs`); spike 1's numbers
  (60 `MessagePending` calls in 60 s behind a dialog, none without the post, none outside a call) were
  measured with exactly that code.
- The heartbeat also feeds MCP progress (§10.6) and `sw_change`'s stage detail.

## 5. Connection states and the watchdog

### 5.1 States

The worker's states stay `NoSolidWorks`, `Attached`, `Lost` (A§5.2), and the slot's lifecycle state
stays A§5.4's (`starting`, `ready`, `recovering`, `waiting_for_solidworks`, `left_open`,
`start_failed`, `stopping`) plus `recycling` (§8). From these, the watchdog (§5.2) and the running
job's heartbeat, the bridge derives the slot's **connection** state (D§7.1), which `sw_status` reports
as `connection`. **One table** (`src/SwAgent.Bridge/Slots/SlotAnswer.cs`) maps a slot's situation to
both the connection state and what a SolidWorks tool gets; it is applied in one place and pinned by a
unit test. First matching row wins:

| # | Situation | `connection` | A call that needs this slot gets |
|---|---|---|---|
| 1 | lifecycle `stopping` | as last known; `modal_dialog` while the stop waits for a held call's dialog (§6) | `sw_busy {what: "SW-Agent is shutting down"}` |
| 2 | lifecycle `start_failed` | as last known | `sw_busy {what: "worker failed to start"}` |
| 3 | lifecycle `left_open` | as last known | `sw_busy` with A§5.4's text; for a dialog that stayed up with nothing to replay (§6), a text naming the dialog |
| 4 | recovery holds while a dialog of that SolidWorks is up (A§5.4's rule) | `modal_dialog` | `sw_modal_dialog {title, text}` at once (replaces A's `sw_busy` "a SolidWorks dialog is waiting") |
| 5 | lifecycle `waiting_for_solidworks`, no dialog | `unresponsive` | A§5.4: waits its first 5 s, then `sw_busy {what: "waiting for SolidWorks to respond"}` |
| 6 | lifecycle `recycling` | as last known | waits up to 5 s, then `sw_busy {what: "the SolidWorks worker is restarting"}` |
| 7 | lifecycle `recovering` or `starting` | as last known | A§5.4 |
| 7a | `ready`, a pin waits for its instance to finish starting (§9.2) | `no_solidworks` | `sw_busy {what: "waiting for the pinned SolidWorks (PID n) to finish starting"}` |
| 8 | `ready`, worker `NoSolidWorks` | `no_solidworks` | `sw_not_running`; with `reason` when every running SolidWorks is unreachable (§9.3) |
| 9 | `ready`, worker `Lost` | `lost` | `sw_lost` once for the job in flight, then `sw_not_running` |
| 10 | `ready`, the running job's call is **held** by a dialog (§5.3) | `modal_dialog` | `sw_modal_dialog {title, text}` at once, instead of waiting 5 s for `sw_busy`; the held job's `sw_change` shows `stage: "waiting-for-dialog"` with `dialog` |
| 11 | `ready`, the running job is past its deadline and not held (until the kill ends) | `unresponsive` | `sw_busy {what: "SolidWorks is not responding"}` |
| 12 | `ready`, worker `Attached` | `attached` | queued and run as usual (D§10.2) |

- **As built (B3):** rows 8 and 9 are answered by the worker itself (a call is dispatched, and the worker
  answers `sw_not_running` / `sw_lost`), so an attach just happening is never missed; row 7a is answered
  by the bridge at once. An exclusion wins over a pin (another slot owns the pinned instance: the pin is
  dropped); with Debug `--sw-pid`, a pin in `settings.json` is ignored, not erased, and `pin` is
  refused. Pin changes are serialised per slot.
- **A modal the user opened while no call is held** changes no row (D§7.3, P4-6): reads of open
  documents go on. `sw_status` shows it as `userDialog {title}`; nothing else in Phase B acts on it
  (P4-5's and P4-1's refusals are Phase D's).
- **As built (issue #12):** a dialog whose title or text matches the bridge's list of "SolidWorks is
  unusable" texts (the assembly rollback lock) is said as such in the summary, not as one whose reads
  go on; `userDialog` carries `{title, text, since}`; and the bridge keeps it, hang windows,
  `sw_faulted` results and Windows' crash reports in `sw_status.health` (D§7.3).
- A hung main window (§5.2) is shown in `sw_status` as `notResponding: true` and in the tray status
  line, and changes no row: a long rebuild hangs the window legitimately (D§7.1).

### 5.2 Watchdog

One thread per slot in the bridge (`src/SwAgent.Bridge/Watchdog/`), **Win32 only, no COM call to
SolidWorks**. It watches the process the slot's worker reports attached (`state.swPid`, `swStart`), or
the one recovery waits for; nothing when there is none.

- **Every 500 ms while a job runs or recovery holds, every 2 s otherwise:**
  - **dialog:** A§5.4's rule exactly (a shown top-level window of the process that is disabled and owns
    a window, directly or as the root of the owner chain, of any process; or a minimized frame with
    itself or a window it owns disabled; IME helper windows excluded). Move that rule out of
    `SwAgent.Host/Connection/SolidWorksDialogs.cs` into a new project **`SwAgent.Win32`**
    (`net10.0-windows`, `LibraryImport`, referenced by Host and Bridge; its tests move with it). One
    copy, used by the worker's replay hold and the bridge's watchdog.
  - **hung:** `IsHungAppWindow` on the main frame.
- **The dialog's title and text** are read off the watchdog thread: the title at once
  (`GetWindowText`); the text from the dialog's static controls, and when there is none (a task
  dialog: spike 1 found 2026's `SendMsgToUser2` box is a `#32770` whose text a `DirectUIHWND` draws)
  through UI Automation on **one dedicated MTA "dialog reader" thread** of the bridge, one read at a
  time (port `spikes/Common/UiaText.cs`; the bridge may use `System.Windows.Automation`). The
  watchdog publishes the dialog at once with `text: null` (pending) and never waits for the reader. A
  read still running after 1 s is abandoned for that poll (its result is used if it arrives while the
  handle lives); an empty or failed read is retried while the handle lives (a box being created shows
  no text yet): every 1 s for the first three, then after 2, 4 and at most 8 s (each try of a box with
  no static text is a UI Automation walk through SolidWorks' UI thread, and a user's dialog may stay
  open, textless, for long). Text cut at 500 characters.
- UI Automation sends `WM_GETOBJECT` to SolidWorks' UI thread; that is the one message the bridge
  lets reach SolidWorks, and only from the reader thread, so a SolidWorks that does not answer stalls
  only the text, never detection or deadlines. Otherwise no `SendMessage` without
  `SMTO_ABORTIFHUNG` and at most 100 ms; nothing is ever activated, focused or answered (D§7.3:
  **the bridge never answers a SolidWorks dialog**).
- It publishes `{dialog?: {hwnd, title, text?, since}, userDialog?, hung, asOf}` for §5.1, §5.3 and
  the tray.

### 5.3 Deadlines with a dialog (D§7.3)

In the slot's scheduler, on each deadline check (A§5.3's 250 ms timer):

- **Held** means: the watchdog sees a dialog of that SolidWorks, **and** the running job's last
  heartbeat arrived within the last 3 s and carries `inComCallSince` at least 2 s old. While held, the
  job's deadline clock is **suspended**: the time held is added to every deadline of its current phase.
- **At a due kill with a dialog seen**, the scheduler waits up to 3 s for heartbeats (a posted message
  reaches `MessagePending` within 1 s and a heartbeat carries it within 1 s more), then decides with the
  2 s rule: a call that entered the dialog just before its deadline is held, not killed (P1-2).
- **Grace:** when a hold ends and the job is already past a deadline, it gets 30 s more from that
  moment before the kill.
- **Not held:** a dialog with no held call suspends nothing: a job looping outside COM is killed at its
  deadline even while a dialog (the user's, or another client's box) is up.
- **The limit of D§7.3** stands: a call merely long while a dialog is up counts as held. Logged
  `job.heldByDialog` with the title, so the timing report can show it.
- While held, the tray shows one notification per dialog: "SolidWorks is showing “<title>”. SW-Agent's
  call waits for your answer." The status line names the dialog until it closes.

### 5.4 What callers get

Rows 4 and 10 of §5.1: `sw_modal_dialog {title, text}` at once (the answer will not come within 5 s;
the agent should tell the user); `sw_change` on the held job: `pending`, `stage: "waiting-for-dialog"`,
`dialog {title, text}`; `sw_status`: `connection: "modal_dialog"`, `dialog {title, text, since}`.
`text` may be `null` for a moment while the reader works.

**As built (B4):**

- The watchdog (`src/SwAgent.Bridge/Watchdog/SlotWatchdog.cs`) publishes `{dialog?: {hwnd, title, text?, since}, hung, asOf, pid}`;
  `userDialog` is derived by the supervisor (a dialog seen that is neither row 4's nor row 10's), since only the
  supervisor has the heartbeat that tells a held call from a user's dialog. A box with no caption is named by its
  window class. The hung test looks at the main frame: the root of the dialog's owner chain while one is up, else the
  process's shown, unowned window that owns the most windows (SolidWorks' right-click menu is an unowned, topmost
  window first in Z order that owns none, spike 4; the frame's class is a generic `Afx:` one).
- The dialog reader (`DialogReader.cs`) reads static controls (`WM_GETTEXT`, `SMTO_ABORTIFHUNG`, 100 ms) and, when
  there are none, UI Automation (the names of the box's text elements, else of every element but buttons, trimmed and
  without repeats), both on the reader thread; hidden static controls are left out; the watchdog thread itself sends no message at all. Its UI Automation path is not yet checked
  against SolidWorks 2026's task dialog (Smoke "dialog", B5).
- Held is evaluated by the supervisor (heartbeats + watchdog) and read by the scheduler on each 250 ms check
  (`IWorkerPort.HoldOf`). While held the job's stage is `waiting-for-dialog` (a stage change: `sw_change` returns,
  progress is sent), and its phase stage comes back when the hold ends. Row 11 holds from the moment the scheduler
  decides the kill until the worker ends; after a deadline kill the "as last known" connection is `unresponsive`
  until the next worker's first recovery stage or `ready` (§6).
- Calls queued before a hold began get `sw_modal_dialog` as soon as the hold begins (rows 4 and 10), as a new call does.
- Stop now whose job finishes by itself while the kill waits for the dialog does not kill: the job keeps its own
  result. A deadline kill decided a moment before the call was found held waits for the dialog, then gives the job
  the 30 s grace of §5.3 (a job that finishes meanwhile is not killed).
- Quit (and every other stop of a worker: `StopWorkerAsync`) with a job in flight **sends `cancel`, not `shutdown`**
  (`worker.stopCancelsJob`), and sends `shutdown` only once no job is in flight: the real worker exits by itself about
  30 s after `shutdown` (its 20 s wait for the job, then a 10 s detach), call or no call, which would leave a box shown in
  that call answering nobody. The stop waits for the job's result (`SupervisorOptions.StopJobWait`, 30 s); a dialog
  that holds the call, up at the start or shown after the cancel, is waited for with no limit and the user told at once
  (tray notice and status line, `connection: modal_dialog` and `dialog` in `sw_status`/`status.json` through row 1),
  and after it closes the 30 s start again. A job still in flight then is killed (`KillWhenNoHoldAsync`, which waits
  for a dialog that holds the call), and no `shutdown` is sent; a job that ends is followed by `shutdown`, the 30 s wait
  for the worker's own exit, and only then a kill. A cancel that cannot be sent (the pipe closed) skips the job wait:
  the result cannot come either. With the kill switched off (tests), a job that outlives the wait is left in flight for
  the shutdown. The bridge stops before the tray closes (`Program.cs`), so the tray can say which dialog to answer;
  every caller of the bridge's and the supervisor's stop awaits the one stop, so the application's end never runs
  beside it. While quitting, tray Stop now is disabled, Quit reads "Quitting…", and a Stop now asked of the supervisor
  is answered "SW-Agent is shutting down".
- The supervisor's loop says when it has taken the Stop command; from then the stop is awaited with no limit, so
  `DisposeAsync` (and the bridge's disposal of the job object after it) never runs beside the loop. The time limit
  (`StopPickupWait`: by default the connect timeout, the job wait and the shutdown wait, plus 5 s, extended while a
  kill waits for a dialog or has just stopped waiting for one) applies only to a loop that has not picked the Stop up
  yet (it may be finishing a step first: a connect, a deadline kill's grace, a recycle's stop). A loop that never does
  is logged `worker.stopTimedOut`, left running, and what it uses is not disposed; the job object ends the worker
  with the bridge.
- MCP progress keep-alives come from a 15 s timer per followed call rather than from heartbeats (a queued job has
  none).
- `selectionResult` pairing (`Worker/SelectionPairing.cs`): an applied answer closes its seq and older ones; a
  refused answer closes only its own (and versions never sent), and while a newer selection is on its way it closes
  nothing (the newer one's answer counts) — so an early refusal never reverts a pin the worker goes on to apply.

## 6. Recovery (D§7.4)

Phase A has steps 3 and 4 and the restart cap (A§5.4). Phase B adds, per slot:

- **Step 2, kill behind a dialog:** when a kill is due (a deadline past its grace, **Stop now**, a
  worker that will not shut down) and the job's call is held by a dialog, the supervisor **waits for the
  dialog to close first** (P1-2: killing first would leave the box answering nobody while the user's
  answer still takes effect), telling the user in the tray: "SW-Agent will stop its call when you
  answer “<title>” in SolidWorks". Then it kills. The state is `ModalDialog` meanwhile.
- **Stop now** (tray, shown while a job runs): kills the running job's worker and runs recovery as a
  deadline kill does; the job ends `cancelled` with "stopped from the tray". It is the tray's
  equivalent of a deadline kill, not of `sw_cancel` (which stays cooperative).
- **A kill the worker outlives** (30 s; 5 s when the kill itself reports a failure): the worker is not taken as
  ended. Its job stays in flight and its result is still taken, the tray says SW-Agent could not stop its worker,
  and Stop now may be asked again. A recycle ends as a failed start (Retry), a quit goes on, and no second worker
  starts beside the first. Should it end later, its job ends as stopped by that kill.
- `Unresponsive` (§5.1 rows 5 and 11) runs from a deadline passing until the new worker's `recovery`
  stage or `ready`.
- **A recovering worker holds while a dialog of the SolidWorks it waited for is up, even with nothing to
  replay** (D§7.4 step 3: the state stays `ModalDialog` "until the probe returns and no such dialog is
  up", a user's dialog included; fixed in B5, 2026-11-19, after Phase A answered `done` at once). It does
  not hold for a SolidWorks it attached to elsewhere (the awaited one gone, or none awaited). If the dialog
  outlasts the 30 minutes, the `left_open` report says a dialog stayed up, not "documents open".
- **The bridge itself restarting after a kill or crash during a job** (D§7.4's first list) is handled by
  the in-flight marker (§4.1): the new bridge's first worker for that slot starts as a recovering one.
- **Quit with a job in flight** (and every other stop of a worker: Retry in `left_open`, a recycle, a
  start that timed out) **sends `cancel` first, not `shutdown`**, and waits for the job's result:
  the real worker, once asked to shut down, exits by itself after its own 20 s wait for the job, call or
  no call, which would leave a dialog SolidWorks shows in that call answering nobody (P1-2). A dialog that
  holds the call meanwhile, up when the user quits or shown later (a "missing references" box of the open
  being cancelled), is waited for with no limit (the same step 2: the tray says which dialog to answer),
  and its time does not count: a job that has not ended 30 s after the cancel, or after the last hold
  ended, is killed (the kill, too, waits for a dialog that holds the call). `shutdown` goes out only
  once no job is in flight; then the 30 s wait for the worker's own exit, and a kill if it does not. The
  dev install's quit wait (§15) times out with a message naming the dialog case.
- **A job the quit gets no result for** (its worker killed, exited, left running with the kill switched off, or
  the Stop never taken by the supervisor's loop) is ended by the bridge, so that the quit itself ends. Its
  outcome is unknown and it answers `bridge_restarted`, which tells the agent to look at the change list before
  retrying a write (a deadline or tray kill the quit overtook keeps
  `timeout` or `cancelled`). A change records what its stage allows, as after a worker crash: nothing was
  written if the act boundary was not crossed; otherwise its backups are kept and it keeps whatever recovery
  its route offers. A preflight, a checkpoint or a change still at its backup has written nothing, so it ends `cancelled`, saying so. A killed owned-document job also lists the documents that may still be open. The quit
  report (A§6) is written for any such job, not only after the quit's own kill.
- **A recovery running at quit** is recorded only if it finished (`restored`, `conflict` or `verified`).
  Cancelled, still queued, refused or lost, the change keeps its stage and the next start recovers it.
- Steps 1, 5 and 6 (marking and restoring a change) arrive with changes in Phase E1; Phase B leaves no
  stub for them.

## 7. Journal (the rest of D§7.5)

### 7.1 One file per slot

- `<data root>\journal\<slot>.json` (D§5), same format and rules as A§6 (version, entries per
  SolidWorks instance by PID and start time, write-ahead, temp file and replace, written only by the
  slot's attached worker). The worker takes the slot from the new required argument `--slot <id>`;
  `DataRoot` gains `JournalPath(SlotId)`.
- **Migration:** at start, before any worker starts, the bridge merges a Phase A
  `<data root>\journal.json` into `journal\user.json` (entries are keyed by instance, so a merge is a
  union; an instance in both keeps both entry lists, in order), writes `journal\user.json`, then
  renames `journal.json` to `journal.json.migrated` (logged `journal.migrated`). Done once; nothing
  else reads the old name.
- The quit report (A§6) reads every slot's file.

### 7.2 Entry types

| Entry | Written before | Replay |
|---|---|---|
| `documentVisible {type, old}` | (A§6) | (A§6) |
| `hiddenOpen {path, at, openBefore[]}` | (A§6) | (A§6) |
| `graphics {doc, target, old}`, `target` one of `view` (`IModelView.EnableGraphicsUpdate`, for **every** model view of the document: one entry per document, old value per view in order), `featureTree` (`IFeatureManager.EnableFeatureTree`), `featureTreeWindow` (`IFeatureManager.EnableFeatureTreeWindow`) | turning that setting off on a document | set the old value(s) on that document if it is still open (found by path, or title for an unsaved one); a closed document needs nothing |
| `commandInProgress {old}` | setting `ISldWorks.CommandInProgress` | give one `false` per entry whose old value was false, and only while it reads true: SolidWorks counts the flag (SPEC/12; spike 6: a killed setter's `true` can stay up to 33 s) |
| `preference {valueType: "toggle" \| "integer" \| "double" \| "string", preference, old}` (user preferences; the JSON names avoid the entry's own `kind` discriminator) | changing one (`SetUserPreferenceToggle` / `IntegerValue` / `DoubleValue` / `StringValue`) | set the old value and read it back; a value that does not take is marked `owed`, told to the user and retried while idle; a preference never ends the replay in `left_open`, which would refuse every job (changed 2026-12-25). **A preference entry outlives its instance** (decided 2026-11-19, B1 review #9): user preferences belong to the Windows user, not to one SolidWorks, so when its instance is gone the entry is kept and replayed at the slot's next attach to a SolidWorks **of the same major version** (each major keeps its own preferences, `HKCU\Software\SolidWorks\SOLIDWORKS <year>`; the journal records each instance's major); entries for another major wait for one |

- Each entry is removed when the worker sets the state back normally **and has read the value back** (a set-back that does not take keeps the entry). Replay order:
  `commandInProgress`, `preference`, `graphics`, `documentVisible`, then the `hiddenOpen` sweep (A§6),
  so documents are closed with graphics and visibility as the user had them.
- **Per-user options** (added 2026-12-25). A preference entry no live scope holds is retried at each job's start and end and
  while the worker is idle, with the back-off and short window of the `CommandInProgress` give-back, stopping at the first
  call SolidWorks refuses; one whose restore failed is marked `owed` and told to the user (`sw_status.unrestoredOptions`, the
  tray, the quit report) until it goes back, as is one whose SolidWorks is gone. An entry records what SW-Agent left where it
  knows it: an option that reads neither that nor its old value was chosen since and is left. Around every write snippet the
  options of `WatchedOptions` are read, journaled (`watch`) and compared. After a snippet that succeeded the entries are
  removed before anything else (one that cannot be is remembered as settled, removed at a later job or idle tick and never
  set), and a change by a raw call is reported with both values and left; after a throw or a cancel it
  is put back, and so does the replay for a dead worker on the same SolidWorks. A `watch` entry whose SolidWorks has closed is
  never set: the next attach of that version reads it, reports a difference and drops it. Preference entries of a SolidWorks
  that is gone do not block an update.
- **Who writes them in Phase B:** nothing in the product (`Kit.Batch`, `Kit.Prefs` and the hold-off
  arrive later). The worker's journal API (`WorkerJournal`) gains a `Before…`/`Restored…` pair per
  type, which later `Kit` code calls; in Phase B the Debug test jobs (§7.3) call it, so a kill can land
  on each.

### 7.3 Test jobs (Debug only)

A Debug bridge started with `--test-jobs` adds an MCP tool **`test_job {what, args, timeoutSeconds}`**
to its catalog (as Phase A's `test_sleep`, never in `--dump-tools` or `tools.json`). It is queued and
dispatched as a normal job (`run {kind: "test", tool: null, payload: {what, args}}`), so the scheduler, deadlines (`timeoutSeconds`,
default 30), the watchdog, `sw_modal_dialog`, kills and recovery all apply. A Release worker refuses
`kind: "test"`. `what`:

- `setPreference {kind, id, value, holdMs}`: journal, set, hold (a sleep that checks the job's
  token every 50 ms), set back, remove the entry. Smoke uses a **user toggle with no effect on models
  or on the user's work**, chosen by the builder from `swUserPreferenceToggle_e` and recorded in Smoke
  with the reason; Smoke reads the user's value first and restores it at the end (§2).
- `setGraphics {path, kind, holdMs}`, `setCommandInProgress {holdMs}`: the same pattern.
- `messageBox {text}`: `ISldWorks.SendMsgToUser2` on the STA, so the call is held by a dialog.
- `busyCall {path}`: `ForceRebuild3` on Smoke's heavy fixture part, a long SolidWorks call for the
  unresponsive path (the fixture is sized so the rebuild takes well over the job's deadline).

## 8. Worker recycle (D§4.1)

- **When:** the slot is idle (no running or queued job, not recovering) and the worker's private bytes
  exceed 1.5 GB, or it has loaded 200 packaged scripts or snippets since it started (D§4.1's
  thresholds, D§20 item 4 still to confirm; in `settings.json` `worker.recycle`). Queries do not count:
  they load into collectible contexts, and Phase A measured the worker flat over 1,000 queries
  (A§14 item 10). Both values come in the worker's `status` messages (§4.1). Also tray **Restart
  worker** (while a worker runs): now if idle, else after the running job. A new `Kit` reaches a
  running bridge only with a bridge update, which restarts the bridge anyway.
- **How:** the slot stops dispatching (calls wait as for `starting`: `state: "recycling"`, §5.1 row
  6); sends `shutdown`; waits for the worker process to **exit** (its handle signalled), at most 30 s,
  then kills it (and the next worker starts as a recovering one, A§5.4). **Only after the old process
  has exited** does it start the new worker, which attaches, replays its journal and sends `ready`. A
  recycle does not count against the restart cap.
- **Never two workers:** the supervisor holds at most one worker process per slot (an invariant in
  code: starting a worker while the previous one's process handle is unsignalled throws), so this holds
  by construction; tests check it from outside too (§16).

## 9. Choosing the instance

### 9.1 Seeing instances without touching them

The worker scans every 2 s on a **non-STA thread** (an MTA thread of its own), and reports changes with
`instances` (§4.1):

- `SLDWORKS.exe` processes in the worker's session: PID, start time, the exe's path through
  `QueryFullProcessImageName` on a `PROCESS_QUERY_LIMITED_INFORMATION` handle (never
  `Process.MainModule`, which needs `PROCESS_VM_READ` and fails on an elevated process) and that
  file's version (the major gives the revision major, 34 for 2026), main window title; a fact that
  cannot be read is recorded as unknown, never thrown;
- which of them have a `SolidWorks_PID_<pid>` moniker in the Running Object Table (display names
  only, **no bind**: a bind to another, busy SolidWorks would wait as long as its call, spike 1);
- `revision` and `startupDone` as the attach loop last read them (only for instances it has bound).

Nothing in the scan makes a COM call to SolidWorks; the STA keeps the A§5.2 attach loop, which binds
only the instance it chooses. With a Debug `allowedOnly` list (§2) the scan and the ranking see only
the listed instances.

### 9.2 Pinning (D§7.2 "A tray Pin instance choice wins")

- Tray submenu **SolidWorks instance**: **Automatic** (checked when nothing is pinned), then one item
  per process from the last `instances` report: "SolidWorks 2026 · PID 12345 · <window title> ·
  started 09:12", with a check on the pinned one; an unusable one is disabled with its reason
  (§9.3, "older than 2024", "still starting").
- Choosing one pins it: `settings.json` `slots.user.pinned = {pid, start}`, sent to the worker in
  `selection`. The worker, between jobs (a running job finishes first), detaches from its instance and
  attaches to the pinned one by the usual path (its replay first when it has entries). Choosing
  **Automatic** clears the pin, and the worker re-ranks at once (between jobs).
- **A switch is refused** while the current instance has outstanding journal entries (a
  `documentVisible` that could not be set back, A§6) or the slot is `left_open`: those must be replayed
  on the instance they belong to first. The tray says why and keeps the old choice.
- **A pin is to a process**, not a version: when the pinned process exits, the pin is cleared, the
  tray says once "Pinned SolidWorks closed; back to Automatic", and the worker ranks as usual. A pin
  read at bridge start for a process no longer running (PID and start time) is dropped.
- While a pin is set and its instance is unusable (still starting), the worker waits for it and does
  not fall back to another (the user chose it); `sw_status` says `pinned: true` and why it waits.
- Debug `--sw-pid` stays as A§2 says and wins over a pin.
- Changing the pin is refused while the slot's write slot is held: not reachable before Phase E1, so
  Phase B has no code for it.

### 9.3 Elevation (D§6.4)

- **Classifier** (`SwAgent.Win32`, unit-tested on recorded facts): a `SLDWORKS.exe` in the worker's
  session that has run for at least 30 s and has **no moniker** in the ROT the worker sees is
  *unreachable*. Its elevation: open the process with `PROCESS_QUERY_LIMITED_INFORMATION` and its token
  with `TOKEN_QUERY`, read `TokenElevation`, and compare with the worker's own. Different →
  `reason: "elevation-mismatch"` (either way round), `certain: true`. Opening the token refused
  (`ERROR_ACCESS_DENIED`) while the worker is not elevated → `"elevation-mismatch"`, `certain: false`
  (a same-session process whose token a non-elevated user cannot open is, in practice, elevated). Same
  elevation → `reason: "not-registered"` (still starting past 30 s, or a SolidWorks that never
  registered). **As built (B6):** a SolidWorks whose moniker left the table (as an exiting one's does, seconds
  before the process ends) is reported `reason: "closing"` for 10 s, and classified only if it still runs then;
  both carry `wasRegistered: true`, and `sw_status` says such a `not-registered` one is "no longer registered"
  rather than "never registered". **Limit (accepted):** the memory of a moniker is the scanner's, so it lasts one
  worker: a worker whose scan starts while a SolidWorks is exiting (any worker start, restart or recycle at that
  moment) never saw its moniker, so it reports that SolidWorks `not-registered` ("never registered") for the
  seconds until it ends, as before B6. It takes a worker start inside those seconds, and it clears when the process ends.
- **The bridge's own elevation** is read at start. An elevated bridge logs it and the tray warns once:
  "SW-Agent is running as administrator; it cannot see a SolidWorks started normally".
- **Reported:** `sw_status` gains `elevation {bridge: bool, unreachable: [{pid, reason, certain}]}`
  (in the summary only when non-empty), and `sw_not_running` carries `reason: "elevation-mismatch"`
  and a message ("SolidWorks and SW-Agent run at different elevation (one as administrator); restart
  SolidWorks normally") when every running SolidWorks is unreachable for that reason. The tray says it
  once per process.

## 10. Shim and sessions

### 10.1 What changes

The shim becomes a **reconnecting relay** (D§6.3): it no longer exits when the pipe drops and no
longer gives up after one connect. It still never exits because the bridge is missing, and still exits
when stdin closes (spike 7: no parent check). The relay is no longer byte for byte: it reads both
directions **line by line** (MCP's stdio transport is newline-delimited JSON-RPC, and so is the SDK's
stream transport on the pipe) and looks only at each message's top level (`id`, `method`, and
whether it is a response), with `Utf8JsonReader` (AOT-safe), passing lines on unchanged otherwise.

- **One line limit, 16 MiB** (today's `NoBridgeServer.MaxLineBytes`), both directions. An overlong
  line from stdin is answered with JSON-RPC `-32600` and a null id, and the pipe stays up; an
  overlong line from the pipe ends that connection (then reconnecting, §10.3).
- **No partial lines:** a line is passed on only once its `\n` has arrived; a partial line left when
  the pipe ends or breaks is dropped, never relayed.
- **One writer to stdout:** relayed lines, the shim's own answers and its notifications go through one
  serialised writer, a whole line at a time.

### 10.2 The shim always answers `initialize` itself (decided 2026-11-19)

So that one path runs in every session, not only after a drop (review r10 #25):

- **Before the client's `initialize`:** the shim answers `ping` (`{}`), `server/discover` (`-32601`, in
  every mode, never relayed: MCP 2026-07-28 has no `initialize`, and every session must use it), any
  other request with `-32600` "send initialize first", and drops notifications. It does not connect to
  the bridge yet (a session the bridge would count for a client that never initializes), but it does
  check the pipe and trigger a start (§10.3) at once, so the bridge is coming up meanwhile.
- **`initialize`** is answered **by the shim, at once**:
  - `protocolVersion` negotiated as A§11 (the client's when the shim knows it, else the newest);
  - `capabilities`: the constant `{"tools": {"listChanged": true}}`, nothing else (the bridge's
    `ToolsCapability` sets `ListChanged = true` too, and a bridge test checks that the SDK's real
    `initialize` result offers the same tools capability; whatever else the SDK adds by itself, such as
    `logging`, the shim does not promise);
  - `serverInfo` and `instructions` from `<data root>\tools.json` (§11.4) when readable and valid,
    else built in. **The instructions move to `src/Shared/mcp-instructions.md`**, embedded in both the
    bridge and the shim (the bridge's `ToolCatalog.Instructions` constant goes), so the built-in answer
    carries the product text, never a "not running" note.
- The shim keeps the client's `initialize` request line and, once it arrives, its
  `notifications/initialized` line.
- **Connecting** (after the client's `initialize`, at first and after every drop; a state of its own,
  §10.3): the hello; then the client's `initialize` request sent with a **shim-chosen id**
  (`"swagent-shim-init-<n>"`, so it cannot collide with the client's ids) and with
  `params.protocolVersion` **rewritten to the version the shim answered** (`Utf8JsonReader`/`Utf8JsonWriter`,
  AOT-safe), so the bridge's SDK negotiates exactly what the client already has; the bridge's response
  read and dropped; then `notifications/initialized` if the client has sent it (once per connection;
  if it comes later it is relayed then); then `notifications/tools/list_changed` **to the client**
  (harmless when nothing changed). Client lines arriving while connecting are **buffered in order** and
  sent once the replay is done. A JSON-RPC error to the replayed `initialize`, or a different
  `protocolVersion` in its result, closes that connection and leaves the shim in no-bridge mode for the
  session with §10.4's "different protocol version" text. A `Bridge.Tests` case checks that the SDK
  accepts every version in `McpProtocolVersions.Supported` unchanged.
- The client keeps the `initialize` result it got (D§6.3); changed instructions take effect at its next
  session.

### 10.3 Connection states of the shim

| State | Client lines | Leaves when |
|---|---|---|
| **uninitialized** | §10.2's "before the client's `initialize`" | the client's `initialize` → *no bridge* or *connecting* |
| **connecting** | buffered in order (§10.2) | replay done → *connected*; failure → *no bridge* |
| **connected** | relayed (except `server/discover`); in-flight requests tracked (id → method, until a response with that id passes down) | pipe drop → *no bridge* (after answering in-flight requests) |
| **no bridge** | answered by the shim (below) | pipe present → *connecting* |

- **At a drop**, every in-flight request is answered at once: a `tools/call` with a `CallToolResult`,
  `isError: true`, whose text is the standard failure JSON with `bridge_restarted` ("SW-Agent restarted
  while this call ran; retry it" — Phase E1 adds "call sw_changes_list before retrying a write"), or,
  when `quit-by-user.json` is present, with `bridge_unavailable` and the "quit from the tray" text; any
  other request with JSON-RPC error `-32603` and `data: {code: "bridge_restarted"}`. They are then
  forgotten. The shim knows the start is under way (it is reconnecting).
- **Watching the pipe:** `WaitNamedPipe(name, 1)` (`ERROR_FILE_NOT_FOUND`: **absent**; success or
  `ERROR_SEM_TIMEOUT`: present, then connect), never by opening it (an open would reach the bridge as a
  session with no hello). Absent: check again with backoff 100 ms doubling to 1 s (every 2 s once a
  start is no longer under way).
- **Triggering a start** (§11.2), while the pipe is absent, unless one of these says not to:
  - `quit-by-user.json` present (§11.3): never;
  - `start-failed.json` (§11.6) less than 10 minutes old: never; its reason goes into
    `bridge_unavailable`;
  - the task **disabled** (`SCHED_E_TASK_DISABLED`: a dev install or update is swapping files): no
    fallback; retried every 2 s; "SW-Agent is being updated";
  - otherwise at most once per interval, the interval starting at 30 s and doubling up to 10 minutes
    each time a trigger brought no pipe within 20 s (reset when a bridge is reached).
- **In *no bridge***: `tools/list` from the same source as `initialize`, `ping` → `{}`, notifications
  dropped, other methods as A§11; `tools/call`: when `quit-by-user.json` or `start-failed.json` says no
  start will come, answered at once (§10.4); when a start is under way (a trigger in the last 30 s, a
  reconnect after a drop, an update), the call **waits for the connection up to 20 s** and is then
  relayed as it is (no check against the shim's catalog: Debug tools such as `test_job` are not in it);
  else, and after the 20 s, `bridge_unavailable`. Each waiting call keeps its own deadline (also through
  failed connects); waiting calls and lines buffered while connecting form **one ordered queue**,
  relayed in the client's order at connect; a waiting call is answered early as soon as nothing is under
  way any more (quit-by-user appears, a hello is refused, the task is found missing); a
  `notifications/cancelled` for a queued call drops both. A task that reports *Running* with no pipe
  counts as a start under way for at most 30 s, then the normal interval applies (as built in B2).
- **Hello, protocol 2** (`resumed: true` after a drop, §10.5). A **refused** hello (protocol, A§11) is
  not retried: *no bridge* with that reason for the rest of the session. A pipe owned by another user or
  elevation (A's `PipeNotOwned`) is retried every 30 s.

### 10.4 `bridge_unavailable` texts (Phase B)

A§11's texts tell the user to use `/mcp` → reconnect; that is wrong once the shim reconnects by itself.
`BridgeUnavailable` gets one text per case:

| Case | Text |
|---|---|
| starting, 20 s passed | "SW-Agent is starting and did not answer within 20 s; try again in a moment" |
| being updated | "SW-Agent is being updated; try again in a moment" |
| no start possible (task missing, §11.2) | "SW-Agent is not running and could not be started (its scheduled task is missing; run the dev install again, or start SW-Agent by hand); this session connects by itself once it runs" |
| start failed (§11.6) | "SW-Agent failed to start: <reason>; this session connects by itself once it runs" |
| quit from the tray (§11.3) | "SW-Agent was quit from its tray icon; start it again to use the SolidWorks tools (this session connects by itself)" |
| refused hello | A§11's protocol texts ("restart the agent session" / "update SW-Agent") |
| different protocol version (§10.2) | "SW-Agent answered with another MCP protocol version than this session uses; restart the agent session" |
| other user or elevation | A's `PipeNotOwned` text |

The shim keeps watching the pipe in every case but a refused hello or a protocol-version mismatch,
since the Run entry or a manual start can still bring the bridge up.

### 10.5 Bridge sessions

- **Hello, protocol 2:** `HelloLine.ProtocolVersion = 2`; the hello gains optional `resumed` (bool).
  The bridge accepts 1 and 2 (A's rule: current and previous). A protocol-1 shim is a Phase A shim,
  served as today.
- **Session registry** (`src/SwAgent.Bridge/Mcp/SessionRegistry.cs`): session id → `{caller, client,
  role, connectedAt, disconnectedAt?}`. A hello with a known id **resumes** that entry (log
  `session.resumed`); if that id is still connected on another pipe (the drop not yet noticed), the old
  connection is closed first. After a drop the entry is kept **60 s** (D§6.3 session grace), then removed
  (`session.expired`). A new bridge has an empty registry: a resumed hello for an unknown id is a new
  entry (D§6.3: "a restarted bridge recognises a session it never saw").
- **Ownership is by session id** (as A's jobs record it), so grace changes nothing for jobs: running
  jobs continue after a drop (D§10.2) and the same id may cancel them later. In Phase B grace gives the
  identity in logs and `status.json`'s session counts; in Phase E1 it also decides when a waiting
  confirmation is cancelled.
- A job id from before a bridge restart is unknown: `sw_change` answers `not_found` "unknown job id
  (SW-Agent may have restarted since it was started)".

### 10.6 Progress notifications (D§10.2)

When a `tools/call` carries `_meta.progressToken`, the bridge sends `notifications/progress` for it
until the call returns: at each stage change (`queued`, `compiling`, `opening-document`, `running`,
`serialising`, `waiting-for-dialog`), on each worker `progress` line, and every 15 s while nothing
else was sent (driven by the heartbeat), with `progress` a counter and `message` the stage or line.
`sw_change`'s long poll sends them the same way. No progress without a token.

## 11. Starting the bridge

### 11.1 The scheduled task (D§6.4)

- **Name, at the root folder:** `SwAgent-Bridge-<SID>`, or `SwAgent-Bridge-<SID>-<instance>` for a test
  instance (`Endpoints.BridgeTaskName(sid, instance)`). Task names are machine-wide, so the SID keeps
  two Windows users apart; the root folder because creating a folder may need elevation, and spike 7
  registered and ran its task at the root, non-elevated.
- **Registered from explicit XML** (template `tools/lib/bridge-task.xml`, filled in by the dev install,
  §15), as spike 7's `spikes/Spike07/spike07.ps1` does: `Principal` with `UserId` the user's SID,
  `LogonType` `InteractiveToken`, `RunLevel` `LeastPrivilege`; `MultipleInstancesPolicy` `IgnoreNew`;
  `DisallowStartIfOnBatteries` and `StopIfGoingOnBatteries` false; `ExecutionTimeLimit` `PT0S`;
  `<Priority>5</Priority>` (P7-2); no trigger (the Run entry starts it at logon; the task is for
  on-demand starts); action: the bridge exe, working directory its folder. The product action's argument is `--started-by-task` (§11.6). For a **test instance** the
  action's arguments are `--instance <name> --test-headless` plus the test's own (`--sw-pid <pid>`, so
  its worker can attach to nothing else; `--test-sleep-job`, `--test-jobs` as needed), written by the
  test that registers it. Registered with `Register-ScheduledTask -Xml` as the user, no elevation;
  replaced on re-install.
- The **Run entry** stays the logon start (A§10), unchanged.
- A bridge started by the task runs inside a job without breakaway (spike 7, surprise 3): its worker is
  in the bridge's own kill-on-close job anyway, and the bridge launches nothing else in Phase B.

### 11.2 The shim's trigger

- **COM first:** `ITaskService.Connect()` → `GetFolder("\\")` → `GetTask(name)` → `Run(null)`, through
  source-generated COM interop (`[GeneratedComInterface]`, `StrategyBasedComWrappers`), Native AOT.
  Port `spikes/Spike07.Shim/TaskSchedulerCom.cs`.
- **Fallback** when the COM call fails for another reason than a missing task: `schtasks /run /tn
  <name>` started fully detached (`CreateProcess`, no inherited handles, `DETACHED_PROCESS |
  CREATE_NO_WINDOW | CREATE_BREAKAWAY_FROM_JOB`, never waited on), as spike 7.
- A **missing task** (a Phase A dev install, or none) is logged once per shim and gives §10.4's
  "could not be started" text; the shim keeps watching the pipe.
- The shim never starts the bridge as its own child (D§6.4).

### 11.3 Quitting

- **Quit event:** the bridge waits on a named event `Local\SwAgent.Bridge.Quit.<SID>[-<instance>]`
  (`Endpoints`); when it is set, the bridge quits as tray **Quit** does (a job in flight sent
  `cancel` and its result waited for, a held call's dialog with no limit, then worker `shutdown`, §6; the
  quit report if a kill was needed, A§6). The dev install (§15) and tests use
  it instead of asking the user (A§10's open item). A `Local\` object of the user's session.
- **`--test-headless`** (Debug) quits on that event, and on its standard input ending **only when it
  was started with one**: `GetStdHandle(STD_INPUT_HANDLE)` is neither 0 nor `INVALID_HANDLE_VALUE`. A
  task-started bridge has none (spike 7), and in a WinExe `Console.OpenStandardInput()` is then
  `Stream.Null`, which today's reader takes as an immediate end.
- **Quit from the tray is the user's choice and is kept** (decided 2026-11-19 by the coordinator, confirmed by the user the same
  day; review r10 #7): tray **Quit** writes `<data root>\quit-by-user.json` (`{at}`)
  before quitting; a shim that finds the pipe absent and that file present **never triggers the task**
  (it watches the pipe and answers with §10.4's "quit from the tray" text), and every bridge start
  deletes it. So Quit stays quit until the user starts SW-Agent again (by hand, or at the next logon
  through the Run entry). A quit through the event (an update) writes nothing: the shims bring the new
  bridge back.

### 11.4 `tools.json` (D§5, D§6.3)

At start the bridge writes `<data root>\tools.json` (temp file and move): `{"schema": 1, "bridge":
"<version>", "writtenAt": "…", "serverInfo": {…}, "instructions": "…", "tools": <the whole tools/list result object the
bridge serves, `{"tools": [...]}`>}` (no capabilities: the shim's are a constant, §10.2), i.e. the catalog from `src/Shared/mcp-tools.json` as the
bridge serves it (A§11; the Debug-only test tools never appear in it). The shim validates the schema
number and the shape before using it (else the built-in list, logged). The bridge's
`--write-tools-json <file>` (beside `--dump-tools`, before the mutex, the tray or the worker) writes
the same file and exits; the dev install uses it so a first `tools.json` exists before the bridge ever
ran (D§6.3).

### 11.5 `RegisterApplicationRestart`

At start, after the mutex is taken, the bridge calls `RegisterApplicationRestart(<its arguments>,
RESTART_NO_PATCH | RESTART_NO_REBOOT)`: Windows restarts it after a **crash** once it has run 60 s
(for a windowless tray app the "hang" case, a user closing a not-responding window, does not arise;
not after a kill, D§4.1, when the next shim's trigger or the next logon brings it back). A second
bridge started by that restart while another holds the mutex exits as today. A Debug bridge with
`--instance` registers only when it was given `--test-crash-after <s>` (§16), so Windows never
restarts a test bridge after its test has cleaned up.

### 11.6 A bridge that fails to start

- A bridge started with `--started-by-task` shows **no message box** (nobody asked for it on screen; a
  shim did): a start failure (`BridgeHost` construction, the pipe taken) is logged and written to
  `<data root>\start-failed.json` (`{at, reason}`), and the bridge exits 1. Started otherwise (by hand,
  the Run entry), it shows the box as today and writes the file too.
- Every successful start deletes `start-failed.json`. Shims do not trigger while it is under 10 minutes
  old and show its reason (§10.3, §10.4), so a broken install never makes the shims of every open
  session restart it in a loop.

## 12. Status

### 12.1 `sw_status` additions

Beside A§7.2's fields, for the `user` slot: `connection` (§5.1), `state` (lifecycle,
`recycling` added), `dialog {title, text, since}` while `ModalDialog`, `userDialog {title}` when a
dialog the user opened is up and no call is held, `notResponding`, `pinned` (bool) and `waitingFor`
(a pinned instance not yet usable, §9.2), `elevation` (§9.3), `sessions` (count of connected agent
sessions). `detail: "full"` adds `instances` (the last `instances` report). As built (issue #12):
`userDialog {title, text, since}` and `health {state, pid, started, warnings}` (D§7.3); `status.json`
carries `solidWorks.health` (the state). Summary line examples:
"Attached to SolidWorks 2026 (PID 12345), part.SLDPRT active", "SolidWorks dialog waiting: “…”".

### 12.2 `status.json` (D§13.2)

`<data root>\status.json`, rewritten by the bridge on every event that changes what it holds (slot
state, connection, dialog, running job start and end, a `status` message, a session opening or
closing), at most every 250 ms (the last change within a burst is always written), by temp file and
`File.Move(temp, path, overwrite: true)`; when a reader holds the file, the move is retried on a
timer every 100 ms until it succeeds or a newer state supersedes it (never left stale). At Quit the
bridge writes a last state, `solidWorks.state: "stopped"`; readers also check that the process `bridge.pid`
with start time `bridge.start` is alive. Contents, **Windows paths**, UTF-8, `schema: 1`:

```json
{"schema": 1, "asOf": "…", "bridge": {"version": "…", "pid": 1234, "start": "…"},
 "solidWorks": {"state": "ready", "connection": "attached", "pid": 12345, "revision": "34.0.0",
   "pinned": false, "notResponding": false, "dialog": null, "userDialog": null},
 "activeDocument": {"path": "C:\\…\\part.SLDPRT", "type": "part", "configuration": "Default"},
 "openDocuments": 3,
 "running": {"id": "j_…", "tool": "sw_query", "stage": "running", "since": "…", "session": "…"},
 "pendingConfirmation": null, "currentWrite": null,
 "lastCallAt": "…", "flags": 0,
 "sessions": {"agent": 2}}
```

`pendingConfirmation`, `currentWrite` and `flags` stay `null`/`0` until Phases E1 and F fill them;
they are there so readers written now keep working. Phase E3 decides how a second slot and clients
appear (D§20 item 7). A missing data root is created; a write that fails is logged, never fatal. Readers
(the WezTerm profile, a status line) are Phase F's.

## 13. Error codes

Every code of D§10.5 exists in `ErrorCode` already. Phase B starts returning `sw_modal_dialog` (§5.1
rows 4 and 10), `bridge_restarted` (the shim, §10.3), `sw_not_running` with `reason` (§9.3), and
`sw_busy` with `recycling`'s and `Unresponsive`'s texts (§5.1 rows 6 and 11). **§5.1's table is the
single place** that maps a slot's situation to a code and `what` (A's `SupervisorSnapshot.WhatOf`
becomes that table); a unit test pins every row, and another pins the wire names to D§10.5's table
(one each, unique, snake_case). Codes still unused after Phase B (the write path's, `user_busy`)
keep their definitions.

## 14. Tray

Menu, top to bottom: status line (connection and lifecycle, the dialog's title while `ModalDialog`);
**Stop now** (while a job runs, §6); **Retry** (as A§5.1); **SolidWorks instance** ▸ (§9.2); **Restart
worker** (§8); **Open data folder**; **Quit**. Notifications (balloon, each once per occurrence): a
dialog holding a call (§5.3), a kill waiting for a dialog (§6), an unreachable or elevated SolidWorks,
an elevated bridge (§9.3), a pin cleared (§9.2), and A's existing ones. Test instances keep their name
in the icon text (A).

**As built after Phase B (branch `phaseB-tray`, 2026-11-19):** the tray icon is the SW-Agent icon (design C, a
light tile with a wireframe part and an amber node; source `src/SwAgent.Bridge/Tray/SwAgent.svg`, drawn per size by
`tools/make-bridge-icon.ps1`), also the bridge exe's icon. The tooltip keeps a test instance's name ("SW-Agent
(<instance>): <status>"). When every running SolidWorks is unreachable for an elevation mismatch, the status line
says so, in the words `sw_status` uses. The bridge logs where Windows put the icon (`tray.shown`: on the taskbar,
or under ^ until the user turns it on in Settings > Personalization > Taskbar > Other system tray icons) and every
balloon it asks for (`tray.balloon`); balloons vanish after Windows' display time and are kept nowhere (persistent
toast notifications: Phase F). Windows lets only the user put an icon on the taskbar; the real install's summary says
how (no automatic registry write, decided with the user).


## 15. Dev install

`tools/dev-install.ps1` changes:

- **Stopping the bridge:** first **disable** this instance's scheduled task (`Disable-ScheduledTask`),
  so a running session's shim cannot start the old bridge again during the swap (its shims say "being
  updated", §10.3); the task is enabled again in a `finally`, whatever happens after; then set the quit
  event (§11.3) and wait for the bridge's process to exit (`-QuitTimeoutSeconds`, default 60 now that no
  one has to click; on timeout the message says a SolidWorks dialog may be holding a call, §6); fall back
  to asking the user only when the event cannot be opened (a Phase A bridge, which does not listen).
  After the swap the task is registered again (enabled), `quit-by-user.json` is left alone, and when a
  bridge was running before the install, the install starts the new one with `Start-ScheduledTask`
  (not with `-Start` alone).
- **Writes a first `tools.json`** with the new bridge's `--write-tools-json` (§11.4).
- **Registers the scheduled task** (§11.1) after the app swap, for the product and for a test instance
  (its own name, with the test's arguments given by `-TaskArguments`, which must contain `--sw-pid`,
`--test-allow` or `--test-allow-none`: the install refuses a test task that could attach to any
SolidWorks, §2). `-SkipTask` skips registering, and the disable before the quit, too; `-RemoveTask` only removes this instance's task and exits
  (tests' cleanup).
- `tools/test-dev-install.ps1` checks the filled task XML against a schema of the fields above (no
  registration), and the quit-event path with a stand-in process.
- The real install into the user's Claude Code configs still waits for the user (HANDOFF); Phase B's
  checks use test instances.

## 16. Tests

- **Unit (CI where no interop is needed):** the shim's line reader and top-level scan (ids as numbers
  and strings, responses, notifications, batches only where A§11 allows, lines at the 16 MiB limit,
  a partial line at a drop dropped); the shim's connection state machine on fake streams (the shim's
  own `initialize` answer with `listChanged: true`; the re-initialize with the shim's id and its
  response dropped; a connect before the client's `initialize` waiting for it; drop with requests in
  flight → their answers; `list_changed` after each connect; a `tools/call` waiting up to 20 s while a
  start is under way and failing after; `server/discover` → -32601; a refused hello not retried; the
  quit-by-user file stopping the trigger; absent vs busy pipe through a fake `WaitNamedPipe`);
  `tools.json` round trip and validation; the session registry (resume, replace, expiry at 60 s on a
  fake clock); deadline suspension, the re-decision at a due kill and the 30 s grace on a fake clock
  (held, not held, the 2 s rule, a stale heartbeat); §5.1's table, every row; the dialog rule on recorded
  window snapshots (moved with `SwAgent.Win32`); the dialog reader's pending / retry / abandon logic
  with a fake reader; the elevation classifier on recorded facts; ranking with a pin, exclusions and an
  allow list; the journal merge (only old, only new, both); each entry's replay against a fake;
  the in-flight marker (written, deleted, read at start → recovering first worker); recycle ordering on
  the fake worker (no second worker process while the first's handle is unsignalled; queued calls wait
  and then run); two test slots on the fake worker (a hung job in one, the other's queries answer; a
  kill in one, the other stays `ready`); `status.json` contents, the retry while a reader holds it,
  the last write at Quit; the quit event; the test task XML filled in (no registration).
- **End to end without SolidWorks** (`tests/SwAgent.EndToEnd.Tests`, developer machine): a test task
  `SwAgent-Bridge-<SID>-e2e-<hex>` registered for that instance's Debug bridge with `--test-headless
  --sw-pid <the test process> --test-sleep-job --test-commands` (removed after, also on failure; at
  start the fixture also removes stale `…-e2e-*` tasks whose bridge mutex is free, left by a crashed
  run); the real Debug shim started as a process with that instance:
  - with no bridge: `initialize` answers at once; the first `tools/call` (`sw_status`) waits while the
    shim's trigger starts the bridge and is **answered by the bridge** (its `versions.bridge` present);
  - bridge killed mid-session (found through the task's `EnginePID` or its command line, never by
    name): an in-flight `test_sleep` gets `bridge_restarted`; the shim's trigger brings the bridge
    back; the next call is answered by the bridge with no new shim; the bridge log shows
    `session.resumed` with the same session id; the client got a `list_changed`;
  - tray quit (the `quit-by-user` Debug command, §16's pipe commands, calling the same handler as the
    menu): the shim does not start the bridge, and its call gets the "quit from the tray" text at once;
  - the task disabled: a call gets "being updated"; re-enabled, the shim starts the bridge within 2 s;
  - the quit event stops the headless bridge cleanly. (`status.json` following a call and saying
    `stopped` after quit is added in batch B3, which builds `status.json`.)
- **`SwAgent.Smoke` against SolidWorks 2026 it starts itself** (A§2), new cases, through the **real
  bridge** with `--test-jobs` (§7.3) and the real shim (`--acceptance` runs them in §17's order). Every
  case that runs a worker without `--sw-pid` sets the Debug allow list (§2) to the SolidWorks Smoke
  started:
  - **dialog:** a `messageBox` test job past its deadline is not killed while the box is up;
    `sw_status` shows `modal_dialog` with the box's title and text (the task dialog's text through UI
    Automation); a second session's query gets `sw_modal_dialog` at once; Smoke presses OK
    (`SmokeDialogs.PressOkAsync`) and the job finishes `ok`, within the 30 s grace when its deadline
    had passed;
  - **loop with a dialog up:** Smoke raises a box from its own COM client (owned by the frame, not by
    the worker's call) and runs `while(true){}` as a query: it is killed at its deadline (`timeout`),
    recovery holds for the box (§5.1 row 4: `sw_modal_dialog`), Smoke presses OK, replay ends `done`;
  - **unresponsive:** a `busyCall` test job with a deadline well under the rebuild's time: after the
    kill, `sw_status` shows `connection: "unresponsive"` while recovery waits for the rebuild to end
    (asserted then, not in the milliseconds before the kill), then `ready`;
  - **journal:** a kill inside each test job of §7.3 (`setPreference`, `setGraphics`,
    `setCommandInProgress`) leaves the value restored after replay (read back by the next worker);
  - **recycle:** `restart-worker` recycles; the new worker's creation time (`GetProcessTimes`) is
    later than the old one's exit time (Smoke holds both process handles), with a 50 ms sampling of the
    bridge's child processes as a second check; queries sent during the recycle either complete or get
    `sw_busy` "the SolidWorks worker is restarting" (§5.1 row 6: a real worker's restart with its
    Roslyn warm-up can outlast the 5 s wait, decided 2026-11-19), and queries sent after `ready` succeed;
  - **SolidWorks closed and started:** with no SolidWorks running, `sw_not_running`; Smoke starts its
    SolidWorks and adds it to the allow list; the worker attaches without a restart; Smoke closes it:
    `sw_lost`/`sw_not_running`; a second start (allowed in turn) reattaches;
  - **pin:** two SolidWorks started by Smoke (both allowed), the one with an active document ranked
    first; pinning the other through the tray's code path switches the worker to it between jobs;
    closing it clears the pin and the worker ranks again;
  - **two slots:** `--test-slots 1` with `--sw-pid <first>` and `--test-slot-sw-pid test-1=<second>`,
    the two SolidWorks started by Smoke: a hung query in `test-1` does not delay `user`'s queries, and
    its kill leaves `user` `ready`.
- **Debug pipe commands** (`--test-commands`, Debug bridge only): on its agent pipe, a hello with role
  `test` (`ClientRole` gains `test`; a Release bridge refuses it) followed by **one command line**;
  the bridge answers one line `{"ok": true}` or `{"ok": false, "error": "…"}` and closes. Each command
  calls the handler the tray uses, and answers **when its action has finished**, within 120 s:
  `quit-by-user` (answers, then quits); `restart-worker` (when the new worker is `ready`); `pin
  <pid>@<start>` and `unpin` (when the worker is attached to the chosen instance, or has re-ranked);
  `allow <pid>@<start>…` and `allow-none` (when the worker has the new list; an empty `allow` is an
  error, `allow-none` is the empty list). B2 builds the mechanism with `quit-by-user`; B3 adds the rest.
- **By hand, with the user** (not part of `--acceptance`): elevation (SolidWorks started as
  administrator, one UAC answer: `sw_status`, `sw_not_running`'s `reason` and the tray say so); and
  `RegisterApplicationRestart` (a Debug `--test-crash-after <s>` bridge that fails fast after 70 s is
  restarted by Windows, observed; if Windows Error Reporting on the machine is set not to restart,
  recorded as a NOTE).
- **Through Claude Code** (`claude -p`, as A§13): from WSL, with a test instance registered in a
  scratch config, its task's `--sw-pid` naming a long-lived stand-in process the test starts (so its
  worker attaches to nothing): a session that starts with no bridge gets a working `sw_status` without a manual
  reconnect; the bridge killed during a session, the next call works. Evidence kept.

## 17. Acceptance

From D§19 Phase B, with how each is checked:

1. With SolidWorks closed: `sw_not_running`; starting it attaches without a restart; closing it
   gives `Lost`, then a reattach when it starts again (Smoke "SolidWorks closed and started").
2. A job blocked in a COM call behind a modal dialog (`SendMsgToUser2`) is not killed;
   `sw_modal_dialog` is reported with the dialog's title and text; the job finishes when the box is
   answered (Smoke "dialog").
3. A looping job is killed at its deadline even while a SolidWorks dialog is open (Smoke "loop with a
   dialog up"; the box stands in for Tools > Options: both are modal boxes owned by the frame that hold
   no call of the worker's).
4. A job past its deadline with no dialog gives `Unresponsive`, then recovery (Smoke "unresponsive").
5. Killing the worker with a preference toggled (test job) leaves it restored after replay; so do
   graphics updates and `CommandInProgress` (Smoke "journal").
6. A recycle never has two workers (Smoke "recycle", unit test).
7. Killing the bridge mid-session: the shim's scheduled-task trigger brings it back, the session works
   again without a manual reconnect and keeps its session id (end to end; `claude -p`).
8. With no bridge running, a new session gets working tools through the scheduled task (end to end;
   `claude -p`).
9. A pinned instance wins over the ordering (Smoke "pin").
10. SolidWorks run elevated is reported by `sw_status` (by hand, with the user; classifier unit tests
    automatic).
11. Per-slot structure: two slots run independently (unit tests; Smoke "two slots").
12. `status.json` follows the bridge's state and survives a reader holding it open; `tools.json` is
    written at start and the shim's no-bridge answers come from it (unit and end to end).
13. Phase A's acceptance still passes (A§14, `SwAgent.Smoke --acceptance` Phase A part).

## 18. Build order

Each batch is one branch in its own worktree, built and tested on Windows (`C:\SwAgentBuild\check.cmd`),
reviewed by a fresh subagent, then merged to `main`. At most two builders at once. **File ownership**
for the parallel pair: B1 alone edits `SwAgent.sln`, `SwAgent.CI.slnf`, `src/SwAgent.Core/Ipc/Messages.cs`,
`src/SwAgent.Core/DataRoot.cs` (with **every** Phase B path: the journal folder, `inflight\`,
`quit-by-user.json`, `start-failed.json`), `src/SwAgent.Host` and `WorkerSupervisor`'s launch arguments;
B2 alone edits `Hello.cs`, `HelloLine.cs`, `Endpoints.cs`, the shim, `BridgeOptions.cs`, `Program.cs`,
`BridgeHost.cs`, `src/SwAgent.Bridge/Mcp/` and the dev install; anything else both need is added in new
files.

| Batch | Content | Parallel with |
|---|---|---|
| **B1** | `SwAgent.Win32` project (dialog rule moved with its tests; elevation classifier; process scan helpers), added to the solution and to `SwAgent.CI.slnf` where it builds without interop; worker: `--slot` and `--selection` (every place that launches a worker passes `--slot user` in this batch: `WorkerSupervisor`'s launch, `WorkerDriver`, the fake worker), journal per slot, the new entry types and replay order, `run.kind: "test"` and the test jobs, heartbeat thread and message-only window, `instances` scan, `selection` handling (pin, exclusions, allow list), `status` additions; the new messages in Core | B2 |
| **B2** | Shim: line relay, the shim-answered `initialize` and re-initialize, connection state machine, 20 s call wait, `server/discover`, Phase B texts, task trigger (COM + fallback) and its back-off rules, `src/Shared/mcp-instructions.md`; bridge: hello protocol 2, session registry with grace, `listChanged: true`, `tools.json` writer and `--write-tools-json`, quit event, `--test-headless` stdin rule, `RegisterApplicationRestart` and `--test-crash-after`, `--started-by-task` and `start-failed.json`, the quit-by-user write, `--test-commands` with `quit-by-user`; dev install: task XML and registration, disable / quit / re-enable / start, first `tools.json`, `-SkipTask`/`-RemoveTask`/`-TaskArguments`; the end-to-end shim tests of §16 (not `status.json`) | B1 |
| **B3** | Bridge: slots (`InstanceSlot`, routing, `--test-slots`, `--test-slot-sw-pid`, the Debug `slot` argument), the journal merge at start (§7.1), per-slot supervisor and scheduler, the in-flight marker, recycle, pin (settings, tray submenu, `selection`), `--test-allow`/`--test-allow-none`, `--test-jobs` with `test_job`, the rest of the Debug pipe commands, `status.json` (with its end-to-end checks), `sw_status` additions, tray menu | — (needs B1, B2) |
| **B4** | Bridge: watchdog and the dialog reader thread, §5.1's table, deadline suspension, re-decision and grace, `sw_modal_dialog`, Stop now, kill waiting for a dialog, progress notifications, elevation reporting | — (needs B3) |
| **B5** | Smoke: the new cases of §16, `--acceptance` in §17's order; run on SolidWorks 2026; fix until §17 passes (item 10 and the restart check with the user) | — |
