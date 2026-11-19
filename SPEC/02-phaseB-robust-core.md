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
**Start SolidWorks** (F); installer, signing, the real logon flow of a released build (G). Where
Phase B needs a stand-in for one of these (a preference toggled by a test job instead of
`Kit.Prefs`), §7 says so.

## 1. Prerequisites

Phase A's (A§1) are in place: .NET 10 SDK, the MSVC build tools for the AOT shim, SolidWorks 2026 at
`C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (3)\`, the 2024 interop for the build. Nothing new
is installed. Task Scheduler is used without elevation: a per-user task with an interactive token
can be registered by the user (spike 7 did).

## 2. Test safety

A§2 holds in full: no test closes, attaches to or touches a SolidWorks it did not start; Smoke starts
its own and announces runs that show windows; test switches exist only in Debug builds. Added:

- **Scheduled tasks** registered by tests use test-instance names only (`\SwAgent\Bridge-<instance>`,
  §11.1), point at the Debug bridge of that instance, and are removed when the test ends (also when
  it fails). No test registers or triggers the product task `\SwAgent\Bridge`.
- **The bridge is stopped by its quit event** (§11.3), never by killing a bridge the test did not
  start. Killing a bridge is done only to a test instance's bridge started by that test.
- **Preferences.** A test that sets a SolidWorks user preference (§7.2) reads the value first and sets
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
slots own (PID and start time). Its ranking (D§7.2, A§5.2) skips them, and it never binds their
monikers. The supervisor of a slot also refuses to report `ready` for an instance another slot has
attached (a check in the bridge, by PID and start time, on every `state` message): it logs
`slot.conflict` and detaches that worker (`selection` re-sent). In Phase B the exclusion set is always
empty in the product; tests exercise it.

### 3.4 Test slots (Debug only)

`--test-slots <n>` (Debug bridge) adds `n` slots `test-1…` beside `user`, each with its own worker
(the fake worker in `SwAgent.Bridge.Tests`, or the real one with its own `--sw-pid` in Smoke), and a
Debug-only argument `slot` on `sw_query` routes a call to one. Used to prove independence: a job hung
in one slot never delays another slot's jobs, and a kill, recovery or recycle in one leaves the other
`ready`.

## 4. Bridge ↔ worker

### 4.1 Messages added

As A§5.1, framed the same way. New:

| Message | Direction | Fields | Meaning |
|---|---|---|---|
| `heartbeat` | worker → bridge | `jobId`, `inComCallSince?` | every second while a job runs (§4.2) |
| `progress` | worker → bridge | `jobId`, `line` | a log line for the job's caller; in Phase B only the worker's own stage notes (a long open, a replay hold), since `ctx.Log` arrives with scripts |
| `instances` | worker → bridge | `list: [{pid, start, revision?, exeVersion, inRot, startupDone?, usable, reason?, elevated?, title?}]`, `asOf` | the SolidWorks processes the worker can see (§9.1), on change and at most every 2 s |
| `selection` | bridge → worker | `pinned?: {pid, start}`, `excluded: [{pid, start}]` | the slot's instance choice (§9); sent after `ready` and on every change |
| `test` | bridge → worker | `jobId`, `what`, `args` | Debug only, refused by a Release worker: the test jobs of §7.2 |

`run.deadlines` is unchanged; deadline suspension is the bridge's (§5.3).

### 4.2 Heartbeat (D§4.1, spike 1, P1-1)

- At start, on the STA thread, the worker creates a **message-only window** (`HWND_MESSAGE` parent)
  whose window procedure only clears the "posted" flag below.
- A **heartbeat thread** (not the STA, not the thread pool: a dedicated background thread) runs while
  a job runs. Every second it posts `WM_APP + 1` to that window, unless the previous post has not
  been seen yet (the "posted" flag; only one post outstanding, so the STA queue never fills during
  long work outside COM), and sends `heartbeat {jobId, inComCallSince}`.
- `ComMessageFilter.MessagePending` is called while an outgoing COM call waits and a message arrives
  (spike 1: once per posted message, `PENDINGTYPE_TOPLEVEL`, `tickCount` = time in the call; never
  outside a call). It records `callStart = now - tickCount` and `lastPending = now`, clears the posted
  flag, and returns `PENDINGMSG_WAITDEFPROCESS` as today. `RetryRejectedCall` records the same
  (`tickCount` there too is time in the call).
- `inComCallSince` = `callStart` while `lastPending` is under 2 s old, else absent (the call
  returned). Both values are read by the heartbeat thread under a lock or as one interlocked 64-bit
  pair; the STA never blocks on the heartbeat thread.
- **Reuse:** spike 1's harness (`spikes/Common/Sta.cs`, `MessageFilter.cs`, `NativeMethods.cs`,
  `spikes/Spike01.Worker/Commands.cs`) has a working version; port it, do not reinvent it.
- The heartbeat also feeds MCP progress (§10.6) and `sw_change`'s stage detail.

## 5. Connection states and the watchdog

### 5.1 States

The worker's states stay `NoSolidWorks`, `Attached`, `Lost` (A§5.2). The bridge derives the slot's
**connection** state, which `sw_status` reports as `connection` (wire names in brackets), from the
worker's state, the watchdog and the running job's heartbeat:

| Connection | When | SolidWorks tools return |
|---|---|---|
| `NoSolidWorks` (`no_solidworks`) | the worker reports it | `sw_not_running`; when the only SolidWorks running is one the worker cannot reach, `sw_not_running` with `reason` (§9.3) |
| `Attached` (`attached`) | the worker reports it, and none of the rows below holds | results |
| `Lost` (`lost`) | the attached instance exited (A§5.2) | `sw_lost` once for the job in flight, then `sw_not_running` |
| `ModalDialog` (`modal_dialog`) | the watchdog sees a dialog of the attached SolidWorks (§5.2) **and** the running job's `inComCallSince` is at least 2 s old (D§7.3); or recovery holds for a dialog (A§5.4) | `sw_modal_dialog {title, text}` to calls that would wait for this slot (§5.4); the held job's `sw_change` shows stage `waiting-for-dialog` with the same |
| `Unresponsive` (`unresponsive`) | the running job is past its deadline and no such dialog is seen (from that moment until the kill ends, §6), or recovery waits for SolidWorks with no dialog (A§5.4 `waiting_for_solidworks`) | `sw_busy {what: "SolidWorks is not responding"}` |

- The worker lifecycle state of A§5.4 (`starting`, `ready`, `recovering`, `waiting_for_solidworks`,
  `left_open`, `start_failed`, `stopping`) stays as `state` beside it, plus `recycling` (§8).
- **A modal the user opened while no call is held is not `ModalDialog`** (D§7.3, P4-6): reads of
  open documents go on. The watchdog still records the dialog for `sw_status` (`userDialog`), and
  nothing else in Phase B acts on it (the refusals of P4-5 and P4-1 are Phase D's).
- A hung main window (§5.2) is reported in `sw_status` as `notResponding: true` and in the tray
  status line, and changes no state: a long rebuild hangs the window legitimately (D§7.1).

### 5.2 Watchdog

One thread per slot in the bridge (`src/SwAgent.Bridge/Watchdog/`), **Win32 only, no COM call to
SolidWorks, ever**. It watches the process the slot's worker reports attached (`state.swPid` and
`swStart`; nothing when none).

- **Every 500 ms while a job runs or recovery holds, every 2 s otherwise** (no polling with no
  SolidWorks attached and no recovery):
  - **dialog**: A§5.4's rule, exactly (a shown top-level window of the process that is disabled and
    owns a window, directly or as the root of the owner chain, of any process; or a minimized frame
    with itself or a window it owns disabled; IME helper windows excluded). Move that rule out of
    `SwAgent.Host/Connection/SolidWorksDialogs.cs` into code both the worker and the bridge use
    (`SwAgent.Core` has no Windows-only API today: put it in a new `SwAgent.Win32` project,
    `net10.0-windows`, referenced by Host and Bridge, P/Invoke through `LibraryImport`). One copy.
  - **its title and text**: the dialog's caption, and its text from its static controls; when there is
    none (a task dialog: spike 1 found 2026's `SendMsgToUser2` box is a `#32770` whose text a
    `DirectUIHWND` draws), through UI Automation (`spikes/Common/UiaText.cs` has a working reader;
    the bridge is a WPF app and may use `System.Windows.Automation`), with a 1 s budget; text cut at
    500 characters. Read once per dialog window handle, not every poll.
  - **hung**: `IsHungAppWindow` on the main frame.
- It never sends a message that SolidWorks must answer (no `SendMessage` without
  `SMTO_ABORTIFHUNG` and a timeout of at most 100 ms) and never activates, focuses or answers
  anything (D§7.3: **the bridge never answers a SolidWorks dialog**).
- It publishes a snapshot `{dialog?: {hwnd, title, text, since}, hung, asOf}` that the slot's state
  derivation (§5.1), the scheduler (§5.3) and the tray read.

### 5.3 Deadlines with a dialog (D§7.3)

In the slot's scheduler, on each deadline check (A§5.3's 250 ms timer):

- **Held:** while the connection is `ModalDialog` because of this job (dialog seen and
  `inComCallSince` ≥ 2 s old), the job's deadline clock is **suspended**: the time held is added to
  every deadline of the job's current phase.
- **Grace:** when the hold ends and the job is already past a deadline, it gets 30 s more from that
  moment before the kill.
- **Not held:** a dialog with no held call does not suspend anything: a job looping outside COM is
  killed at its deadline even while a dialog (the user's, or another client's box) is up.
- **The 2 s limit of D§7.3** stands: a call that is merely long while a dialog is up is treated as held.
  Logged as `job.heldByDialog` with the dialog's title, so the timing report can show it.
- While held, the tray shows one notification per dialog: "SolidWorks is showing “<title>”. SW-Agent's
  call waits for your answer." The status line names the dialog until it closes.

### 5.4 What callers get

- A call that would queue behind a held job gets `sw_modal_dialog {title, text}` at once, instead of
  waiting its 5 s (D§10.2) and then `sw_busy`: the answer will not come within 5 s, and the agent
  should tell the user.
- `sw_change` on the held job returns `pending` with `stage: "waiting-for-dialog"` and `dialog
  {title, text}`.
- `sw_status` shows `connection: "modal_dialog"` and `dialog {title, text, since}`.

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
- `Unresponsive` (§5.1) is the state from a deadline passing until the new worker's `recovery` stage
  or `ready`.
- Steps 1, 5 and 6 (marking and restoring a change) arrive with changes in Phase E1; Phase B leaves no
  stub for them.

## 7. Journal (the rest of D§7.5)

### 7.1 One file per slot

- `<data root>\journal\<slot>.json` (D§5), same format and rules as A§6 (version, entries per
  SolidWorks instance by PID and start time, write-ahead, temp file and replace, written only by the
  slot's attached worker). The worker takes the path from a new required argument `--slot <id>`;
  `DataRoot` gains `JournalPath(SlotId)`.
- **Migration:** at start, before any worker starts, the bridge moves a Phase A
  `<data root>\journal.json` to `journal\user.json` when the latter does not exist (one rename, logged
  `journal.migrated`). When both exist, it leaves both, logs `journal.migrationConflict`, and the
  `user` worker replays `journal\user.json` then `journal.json`'s entries for any instance not in it
  (read-only; the old file is renamed `journal.json.old` once replayed).
- The quit report (A§6) reads every slot's file.

### 7.2 Entry types

| Entry | Written before | Replay |
|---|---|---|
| `documentVisible {type, old}` | (A§6) | (A§6) |
| `hiddenOpen {path, at, openBefore[]}` | (A§6) | (A§6) |
| `graphics {doc, kind: "view" \| "featureTree", old}` | turning off graphics updates of a document's model views (`IModelView.EnableGraphicsUpdate`) or its FeatureManager (`IFeatureManager.EnableFeatureTree`, `EnableFeatureTreeWindow`) | set the old value on that document if it is still open (found by path, or title for an unsaved one); a closed document needs nothing |
| `commandInProgress {old}` | setting `ISldWorks.CommandInProgress` | set the old value (spike 6: a killed setter's `true` can stay up to 33 s) |
| `preference {scope: "user", kind: "toggle" \| "integer" \| "double" \| "string", id, old}` | changing a user preference (`SetUserPreferenceToggle` / `IntegerValue` / `DoubleValue` / `StringValue`) | set the old value; read it back; a value that does not take is `left_open` like a failed close |

- Each entry is removed when the worker sets the state back normally. Replay order: `commandInProgress`,
  `preference`, `graphics`, `documentVisible`, then the `hiddenOpen` sweep (A§6), so documents are
  closed with graphics and visibility as the user had them.
- **Who writes them in Phase B:** nothing in the product does (`Kit.Batch`, `Kit.Prefs` and the
  hold-off arrive later). They are written by the worker's journal API
  (`WorkerJournal.Before…`/`Restored…`), which later `Kit` code calls, and in Phase B by the
  **Debug-only test jobs** below, so a kill can land on each.
- **Test jobs** (`test` message, Debug worker only; a Release worker answers `invalid_argument`; the
  Debug bridge exposes them to Smoke only through the worker driver, never as an MCP tool):
  - `setPreference {kind, id, value, holdMs}`: journal, set, hold (a cancellable sleep), set back,
    remove the entry. The preference used by Smoke is a **user toggle with no effect on models or on
    the user's work**, chosen by the builder from `swUserPreferenceToggle_e` and recorded in Smoke with
    the reason; Smoke reads the user's value first and restores it at the end (§2).
  - `setGraphics {path, kind, holdMs}`, `setCommandInProgress {holdMs}`: the same pattern.
  - `messageBox {text}`: calls `ISldWorks.SendMsgToUser2` on the STA (a call held by a dialog,
    D§19 Phase B acceptance).
  - `busyCall {path}`: a long SolidWorks call (`ForceRebuild3` on Smoke's heavy fixture part), for
    the `Unresponsive` path.

## 8. Worker recycle (D§4.1)

- **When:** the slot is idle (no running job, no queued job, not recovering) and one of these holds
  (defaults in `settings.json`, `worker.recycle`, D§20 item 4 still to confirm): the worker's
  private bytes over 1.5 GB (the worker reports `privateBytes` in each `status` message); 2,000
  assemblies loaded since it started (queries now, scripts later; the worker reports `loadedAssemblies`);
  or a newer worker build on disk than the running one (the worker's file version and write time,
  checked by the bridge every minute; a dev install or update replaced it). Also tray **Restart worker**
  (shown when a worker runs): now if idle, else after the running job.
- **How:** the slot stops dispatching (calls wait as for `starting`: `state: "recycling"`, waitable,
  D§10.2's 5 s then `sw_busy {what: "the SolidWorks worker is restarting"}`); sends `shutdown`; waits
  for the worker process to **exit** (its handle signalled), at most 30 s, and kills it after that
  (then the next worker starts as a recovering one, A§5.4). **Only after the old process has exited**
  does it start the new worker, which attaches, replays its journal and sends `ready`. A recycle does
  not count against the restart cap.
- **Never two workers attached:** the supervisor holds at most one worker process per slot at any time
  (an invariant checked in code: starting a worker while another's process handle is unsignalled
  throws), so this holds by construction, and tests check it from outside too (§16).

## 9. Choosing the instance

### 9.1 Seeing instances without touching them

The worker scans every 2 s on a **non-STA thread** (an MTA thread of its own), and reports changes with
`instances` (§4.1):

- `SLDWORKS.exe` processes in the worker's session: PID, start time, the exe's file version
  (`FileVersionInfo`: the major gives the revision major, 34 for 2026), main window title;
- which of them have a `SolidWorks_PID_<pid>` moniker in the Running Object Table (display names
  only, **no bind**: a bind to another, busy SolidWorks would wait as long as its call, spike 1);
- `revision` and `startupDone` as the attach loop last read them (only for instances it has bound).

Nothing in the scan makes a COM call to SolidWorks; the STA keeps the A§5.2 attach loop, which binds
only the instance it chooses.

### 9.2 Pinning (D§7.2 "A tray Pin instance choice wins")

- Tray submenu **SolidWorks instance**: **Automatic** (checked when nothing is pinned), then one item
  per process from the last `instances` report: "SolidWorks 2026 · PID 12345 · <window title> ·
  started 09:12", with a check on the pinned one; an unusable one is disabled with its reason
  (§9.3, "older than 2024", "still starting").
- Choosing one pins it: `settings.json` `slots.user.pinned = {pid, start}`, sent to the worker in
  `selection`. The worker, between jobs (a running job finishes first), detaches from its instance
  (journal entries for it stay, keyed by instance) and attaches to the pinned one by the usual path
  (its replay first when it has entries). Choosing **Automatic** clears the pin, and the worker
  re-ranks at once (between jobs).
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
  session that has run for at least 30 s and has **no moniker** in the ROT is *unreachable*. Its token:
  open the process with `PROCESS_QUERY_LIMITED_INFORMATION` and its token with `TOKEN_QUERY`; if the
  token opens, read `TokenElevation` (elevated → `reason: "elevated"`); if opening the token is
  refused (`ERROR_ACCESS_DENIED`), `reason: "elevated"` too (a same-session process whose token a
  non-elevated user cannot open is, in practice, running as administrator), with `certain: false`;
  anything else, `reason: "not-registered"` (still starting past 30 s, or a broken SolidWorks).
- **The bridge's own elevation** (its token) is read at start. An elevated bridge logs it and the tray
  warns once: "SW-Agent is running as administrator; it cannot see a SolidWorks started normally".
- **Reported:** `sw_status` gains `elevation {bridge: bool, unreachable: [{pid, reason, certain}]}` (in
  `summary` detail only when non-empty), and `sw_not_running` carries `reason: "elevated"` and a
  message ("SolidWorks is running as administrator and SW-Agent is not; restart SolidWorks normally")
  when every running SolidWorks is unreachable for that reason. The tray says it once per process.

## 10. Shim and sessions

### 10.1 What changes

The shim becomes a **reconnecting relay** (D§6.3): it no longer exits when the pipe drops, and no
longer gives up after one connect. It still never exits because the bridge is missing, and still exits
when stdin closes (spike 7: no parent check). The relay stops being byte-for-byte: it reads both
directions **line by line** (MCP's stdio transport is newline-delimited JSON-RPC, and so is the SDK's
stream transport on the pipe) and looks at each message's top level only (`jsonrpc`, `id`, `method`),
with `Utf8JsonReader` (AOT-safe), passing every line on byte for byte otherwise. A line is at most
64 MiB (A§5.1's frame limit); longer is a protocol error that ends that pipe connection (then
reconnect).

### 10.2 State the shim keeps

- the client's `initialize` request line and its `notifications/initialized` line, as sent;
- the `initialize` result the client got (from the bridge, or from the shim itself, §10.4);
- **in-flight client requests**: id → method, from the request line until a response with that id
  passes down;
- the session id (a GUID made at start, A§11), sent in every hello.

### 10.3 When the pipe drops

1. Every in-flight request is answered by the shim at once: a `tools/call` with a `CallToolResult`,
   `isError: true`, whose text is the standard failure JSON with `bridge_restarted` ("SW-Agent restarted
   while this call ran; call sw_changes_list before retrying a write" until Phase E1 adds that tool:
   "…; retry the call"); any other request with JSON-RPC error `-32603` and `data: {code:
   "bridge_restarted"}`. They are then forgotten (a late response with that id from a new bridge
   cannot come: the new bridge never saw them).
2. The shim enters **reconnecting**: it tries the pipe at once, then with backoff 100 ms doubling to
   1 s. When the pipe is **absent** (not merely busy) it triggers the bridge's start (§11.2), at most
   once every 30 s while absent.
3. On connect: the hello (protocol 2, same session id, `resumed: true`; §10.5), then the cached
   `initialize` request sent **with a shim-chosen id** (`"swagent-shim-init-<n>"`, so it cannot
   collide with the client's ids), whose response the shim reads and drops (a JSON-RPC error there:
   back to reconnecting, logged), then the cached `notifications/initialized`, then
   `notifications/tools/list_changed` **to the client**. The relay resumes.
4. The client keeps the `initialize` result it got first (D§6.3); changed instructions or capabilities
   take effect at its next session.

### 10.4 With no bridge (at start, or while reconnecting)

- **`initialize` is answered at once, never waiting** (decided 2026-11-19, D§6.3): from
  `<data root>\tools.json` (§11.4) when it is readable and valid, else from the list built into the
  shim (A§11), negotiating `protocolVersion` as A§11 does. Instructions are the bridge's (from
  `tools.json`) or A§11's built-in text; they do not say "not running" (the session outlives the gap).
- `tools/list` from the same source; `ping` → `{}`; notifications ignored; other methods as A§11.
- **`tools/call`:** when a bridge start is under way (the shim triggered one within the last 30 s, or
  is reconnecting after a drop), the call **waits for the connection up to 20 s**, then is sent to the
  bridge as usual; otherwise, and after the 20 s, it gets `bridge_unavailable` naming the reason (A§11's
  texts, plus "SW-Agent is starting; try again in a moment" while a start is under way).
- The shim keeps trying to connect in the background (§10.3 step 2, the start trigger included). On
  connect it does §10.3 step 3. The client then sees `list_changed` and its next calls go to the
  bridge.
- A **refused** hello (protocol, A§11) is not retried: the shim stays in no-bridge mode with that reason
  for the rest of the session (a restart of the agent session is what fixes it). A pipe owned by
  another user or elevation level (A's `PipeNotOwned`) is retried every 30 s only.

### 10.5 Bridge sessions

- **Hello, protocol 2:** `HelloLine.ProtocolVersion = 2`; the hello gains optional `resumed` (bool).
  The bridge accepts 1 and 2 (A's rule, current and previous). A protocol-1 shim is a Phase A shim:
  served as today.
- **Session registry** (`src/SwAgent.Bridge/Mcp/SessionRegistry.cs`): session id → `{caller,
  client, role, connectedAt, disconnectedAt?}`. A hello with a known id **resumes** that entry
  (`session.resumed` in the log); if that id is still connected on another pipe (the drop not yet
  noticed), the old connection is closed first. On a drop the entry is kept **60 s** (D§6.3 session
  grace), then removed (`session.expired`). A new bridge has an empty registry: a resumed hello for an
  unknown id is simply a new entry (D§6.3: "a restarted bridge recognises a session it never saw").
- **Ownership is by session id** (as A's jobs already record it), so grace changes nothing for jobs:
  running jobs continue after a drop (D§10.2) and the same id may cancel them later. What grace adds
  in Phase B is the identity in logs and `status.json`'s session counts; in Phase E1 it also decides
  when a waiting confirmation dialog is cancelled.
- A job id from before a bridge restart is unknown to the new bridge: `sw_change` answers
  `not_found` "unknown job id (SW-Agent may have restarted since it was started)".

### 10.6 Progress notifications (D§10.2)

When a `tools/call` carries `_meta.progressToken`, the bridge sends `notifications/progress` for
it until the call returns: at each stage change (`queued`, `compiling`, `opening-document`,
`running`, `serialising`, `waiting-for-dialog`), on each worker `progress` line, and every 15 s
while nothing else was sent (driven by the heartbeat), with `progress` a counter and `message` the
stage or line. `sw_change`'s long poll sends them the same way. No progress without a token.

## 11. Starting the bridge

### 11.1 The scheduled task (D§6.4)

- **Name:** `\SwAgent\Bridge` (folder `\SwAgent\`), or `\SwAgent\Bridge-<instance>` for a test
  instance (`--instance`, A§2). `Endpoints` gains `BridgeTaskPath(instance)`.
- **Registered from explicit XML** (`tools/lib/bridge-task.xml` as a template, filled in by the dev
  install, §15): the bridge exe as the action (with `--instance <name>` for a test instance), working
  directory the bridge's folder, `LogonType` `InteractiveToken`, `RunLevel` `LeastPrivilege`,
  `MultipleInstancesPolicy` `IgnoreNew`, `DisallowStartIfOnBatteries` and
  `StopIfGoingOnBatteries` false, `ExecutionTimeLimit` `PT0S`, `<Priority>5</Priority>` (P7-2), no
  trigger (the Run entry starts it at logon; the task is for on-demand starts only), `Enabled` true.
  Registered with `Register-ScheduledTask -Xml … -TaskPath \SwAgent\ -TaskName …` as the user, no
  elevation; replaced on re-install.
- The **Run entry** stays the logon start (A§10), unchanged.
- A bridge started by the task runs inside a job without breakaway (spike 7, surprise 3): its worker
  is in the bridge's own kill-on-close job anyway, and the bridge launches nothing else in Phase B.

### 11.2 The shim's trigger

- **COM first:** `ITaskService.Connect()` → `GetFolder("\SwAgent")` → `GetTask(name)` → `Run(null)`,
  through source-generated COM interop (`[GeneratedComInterface]`, `StrategyBasedComWrappers`),
  Native AOT. Port `spikes/Spike07.Shim/TaskSchedulerCom.cs`.
- **Fallback** when the COM call fails: `schtasks /run /tn <path>` started fully detached
  (`CreateProcess`, no inherited handles, `DETACHED_PROCESS | CREATE_NO_WINDOW |
  CREATE_BREAKAWAY_FROM_JOB`, never waited on), as spike 7.
- A task that does not exist (a Phase A dev install, or none) is logged once per shim and leaves the
  shim in no-bridge mode with "SW-Agent is not running and could not be started (its scheduled task is
  missing; run the dev install again)".
- The shim never starts the bridge as its own child (D§6.4).

### 11.3 Quit request

The bridge waits on a named event `Local\SwAgent.Bridge.Quit.<SID>[-<instance>]` (`Endpoints`); when it
is set, the bridge quits exactly as tray **Quit** does (worker `shutdown`, quit report if a kill was
needed, A§6). The dev install (§15) and tests use it instead of asking the user (A§10's open item).
Only the user's own processes can open it (default security of a `Local\` object for the user's
session is enough: same user, same session).

### 11.4 `tools.json` (D§5, D§6.3)

At start, once its tool catalog is built (the `sw_query` description from the installed
`SwAgent.Kit.xml` included), the bridge writes `<data root>\tools.json` by temp file and replace:
`{"schema": 1, "bridge": "<version>", "writtenAt": "…", "serverInfo": {…}, "instructions": "…",
"capabilities": {…}, "tools": <the tools/list result>}`. The shim validates the schema number and the
shape before using it (else the built-in list, logged).

### 11.5 `RegisterApplicationRestart`

At start, after the mutex is taken, the bridge calls `RegisterApplicationRestart(<its arguments>,
RESTART_NO_PATCH | RESTART_NO_REBOOT)`: Windows restarts it after a crash or a hang once it has run
60 s (not after a kill, D§4.1; then the next shim's trigger, or the next logon, brings it back). A
second bridge started by that restart while another holds the mutex exits as today.

## 12. Status

### 12.1 `sw_status` additions

Beside A§7.2's fields, for the `user` slot: `connection` (§5.1 wire names), `state` (lifecycle,
`recycling` added), `dialog {title, text, since}` while `ModalDialog`, `userDialog {title}` when a
dialog the user opened is up and no call is held, `notResponding`, `pinned` (bool) and `waitingFor`
(a pinned instance not yet usable, §9.2), `elevation` (§9.3), `sessions` (count of connected agent
sessions). `detail: "full"` adds `instances` (the last `instances` report). Summary line examples:
"Attached to SolidWorks 2026 (PID 12345), part.SLDPRT active", "SolidWorks dialog waiting: “…”".

### 12.2 `status.json` (D§13.2)

`<data root>\status.json`, rewritten by the bridge on every event that changes what it holds (slot
state, connection, dialog, running job start and end, a `status` message, a session opening or
closing), at most every 250 ms (the last change within a burst is always written), by temp file and
`File.Replace` retried up to 5 times 50 ms apart when a reader holds the file (then the next event
writes it). Contents, **Windows paths**, UTF-8, `schema: 1`:

```json
{"schema": 1, "asOf": "…", "bridge": {"version": "…", "pid": 1234},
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

Every code of D§10.5 exists in `ErrorCode` already. Phase B starts returning: `sw_modal_dialog`
(§5.4), `bridge_restarted` (the shim, §10.3), `sw_not_running` with `reason` (§9.3), `sw_busy` with
the new `what` texts below. A unit test pins the wire names to D§10.5's table (one each, unique,
snake_case), and `sw_busy`'s texts per state to this table:

| State | `what` |
|---|---|
| `recycling` | "the SolidWorks worker is restarting" |
| `Unresponsive` | "SolidWorks is not responding" |
| (A§5.4's states) | unchanged |

Codes still unused after Phase B (the write path's, `user_busy`) keep their definitions; nothing returns
them yet.

## 14. Tray

Menu, top to bottom: status line (connection and lifecycle, the dialog's title while `ModalDialog`);
**Stop now** (while a job runs, §6); **Retry** (as A§5.1); **SolidWorks instance** ▸ (§9.2); **Restart
worker** (§8); **Open data folder**; **Quit**. Notifications (balloon, each once per occurrence): a
dialog holding a call (§5.3), a kill waiting for a dialog (§6), an unreachable or elevated SolidWorks,
an elevated bridge (§9.3), a pin cleared (§9.2), and A's existing ones. Test instances keep their name
in the icon text (A).

## 15. Dev install

`tools/dev-install.ps1` changes:

- **Stopping the bridge:** set the quit event (§11.3), then wait for the bridge's process to exit
  (`-QuitTimeoutSeconds`, default 60 now that no one has to click); fall back to asking the user only
  when the event cannot be opened (a Phase A bridge, which does not listen).
- **Registers the scheduled task** (§11.1) after the app swap, for the product and for a test instance
  (its own name). `-SkipTask` skips it; `-RemoveTask` only removes this instance's task and exits
  (tests' cleanup).
- `tools/test-dev-install.ps1` checks the filled task XML against a schema of the fields above (no
  registration), and the quit-event path with a stand-in process.
- The real install into the user's Claude Code configs still waits for the user (HANDOFF); Phase B's
  checks use test instances.

## 16. Tests

- **Unit (CI where no interop is needed):** the shim's line reader and top-level message scan (ids as
  numbers and strings, `method` absent on responses, notifications, batches only where A§11 allows,
  lines at the limit); the reconnect state machine on fake streams (drop with requests in flight →
  their answers; re-init with the shim's own id; the dropped response; `list_changed` sent once; a
  `tools/call` waiting up to 20 s while a start is under way and failing after; a refused hello not
  retried); `tools.json` round trip and validation; the session registry (resume, replace, expiry at
  60 s on a fake clock); deadline suspension and the 30 s grace on a fake clock (held, not held, the
  2 s rule); the connection-state derivation from (worker state, watchdog snapshot, heartbeat); the
  dialog rule on recorded window snapshots (moved from Host, its tests moved with it); the elevation
  classifier on recorded process facts; ranking with a pin and with exclusions; journal migration (only
  old, only new, both); each journal entry's replay against a fake; recycle ordering on the fake worker
  (no second worker process while the first's handle is unsignalled; queued calls wait and then run);
  two test slots: a hung job in one, the other's queries answer (`SwAgent.Bridge.Tests` with the fake
  worker); `status.json` contents and the retry when the file is held open; `sw_busy` texts; the
  quit event.
- **End to end without SolidWorks** (`tests/SwAgent.EndToEnd.Tests`, developer machine): a test task
  `\SwAgent\Bridge-e2e-<random>` registered for a test-instance Debug bridge (removed after); the real
  shim started as a process with that instance:
  - with no bridge: `initialize` answers at once; the first `tools/call` (`db_search`) waits while the
    shim's trigger starts the bridge, and succeeds;
  - bridge killed mid-session (a test-started bridge, `Kill`): an in-flight `sw_change` long poll gets
    `bridge_restarted`; the shim's trigger brings the bridge back; the next call succeeds with no new
    shim; the bridge log shows `session.resumed` with the same session id; the client got one
    `list_changed`;
  - the quit event stops a headless bridge cleanly;
  - `status.json` exists and follows a call's start and end.
- **`SwAgent.Smoke` against SolidWorks 2026 it starts itself** (A§2), new cases (`--acceptance` runs
  them in §17's order):
  - **dialog:** a `messageBox` test job past its deadline is not killed while the box is up;
    `sw_status` shows `modal_dialog` with the box's title and text (the task-dialog text read through
    UI Automation); a second session's query gets `sw_modal_dialog` at once; Smoke presses OK
    (`SmokeDialogs.PressOkAsync`) and the job finishes `ok`, within the 30 s grace when its deadline had
    passed;
  - **loop with a dialog up:** Smoke raises a box from its own COM client (owned by the frame, not by
    the worker's call) and runs `while(true){}` as a query: it is killed at its deadline (`timeout`),
    recovery holds for the box (A§5.4), Smoke presses OK, replay ends `done`;
  - **unresponsive:** a `busyCall` test job with a deadline shorter than the call: `Unresponsive`
    reported, the kill, recovery `waiting` until SolidWorks answers, then `ready`;
  - **journal:** a kill inside each test job of §7.2 (`setPreference`, `setGraphics`,
    `setCommandInProgress`) leaves the value restored after replay (read back through the next worker);
  - **recycle:** with queries queued, **Restart worker** recycles; at no moment do two worker
    processes of the bridge exist (Smoke samples the bridge's child processes every 50 ms), the queued
    queries complete;
  - **SolidWorks closed and started:** the bridge with no SolidWorks running reports
    `sw_not_running`; Smoke starts its SolidWorks; the worker attaches without a restart; Smoke closes
    it: `sw_lost`/`sw_not_running`, then a second start reattaches. This case runs only when no other
    SolidWorks runs (it runs the worker without `--sw-pid`, as A§14 item 13);
  - **pin:** two SolidWorks started by Smoke, the one with an active document ranked first; pinning
    the other through the tray's code path (a Debug pipe command or the settings write the tray does)
    switches the worker to it between jobs; closing it clears the pin and the worker returns to
    ranking;
  - **two slots** (Debug `--test-slots 1`, each slot's worker with its own `--sw-pid`, the two
    SolidWorks started by Smoke): a hung query in `test-1` does not delay `user`'s queries.
- **By hand, with the user** (not part of `--acceptance`): elevation (SolidWorks started as
  administrator, one UAC answer: `sw_status` and the tray say so, `sw_not_running` carries
  `reason: "elevated"`); `RegisterApplicationRestart` (a Debug `--test-crash-after <s>` bridge that
  fails fast after 70 s is restarted by Windows, observed; if Windows Error Reporting on the machine
  is set not to restart, recorded as a NOTE).
- **Through Claude Code** (`claude -p`, as A§13): from WSL, with a test instance registered in a
  scratch config: a session that starts with no bridge gets a working `sw_status` without a manual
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
reviewed by a fresh subagent, then merged to `main`. At most two builders at once; batches in the same
row may run in parallel.

| Batch | Content | Parallel with |
|---|---|---|
| **B1** | `SwAgent.Win32` project (dialog rule moved, its tests moved; elevation classifier; process scan helpers); worker: `--slot`, journal per slot and migration, the new entry types and replay order, Debug test jobs (§7.2), heartbeat thread and message-only window, `instances` scan (§9.1), `selection` handling (pin, exclusions), the new messages in Core | B2 |
| **B2** | Shim: line relay, reconnect state machine, no-bridge answers from `tools.json`, 20 s call wait, task trigger (COM + fallback); bridge: hello protocol 2, session registry with grace, `tools.json` writer, quit event, `RegisterApplicationRestart`; dev install: task XML and registration, quit through the event, `-SkipTask`/`-RemoveTask`; the end-to-end shim tests of §16 | B1 |
| **B3** | Bridge: slots (`InstanceSlot`, routing, `--test-slots`, the `slot` debug argument), per-slot supervisor and scheduler, recycle, pin (settings, tray submenu, `selection`), `status.json`, `sw_status` additions, tray menu | — (needs B1, B2) |
| **B4** | Bridge: watchdog, connection-state derivation, deadline suspension and grace, `sw_modal_dialog`, Stop now, kill waiting for a dialog, progress notifications, elevation reporting | — (needs B3) |
| **B5** | Smoke: the new cases of §16, `--acceptance` order of §17; run on SolidWorks 2026; fix until §17 passes (items 10 and the restart check with the user) | — |
