# 01 — Phase A: thin slice

Deliverable: agents in Claude Code (WSL and Windows-native) query a running SolidWorks 2026 through
`sw_query` and a few read tools, and look things up in SW-Macro-Database, through a tray bridge and
a worker process. Read-only: nothing in Phase A writes a model file.

`DESIGN.md` is the overview and wins on intent; this spec adds what an agent needs to build Phase A.
References written **D§N** are to `DESIGN.md`; **§N** are to this spec.

**Gate:** spike 1 (`SPEC/00-phase0-spikes.md`) is finished, and `DESIGN.md` states its outcome,
before Phase A code that kills workers or replays the journal is enabled. Everything else in Phase A
can start at once. **Decided (2026-11-18):** that code may merge *disabled*, behind
`KillGate.Spike1Settled = false` (`src/SwAgent.Bridge/Worker/WorkerSupervisor.cs`), and is enabled
only once `DESIGN.md` states spike 1's finding. While it is disabled the bridge never kills a live
worker: a job past its deadline is sent `cancel` and, if it stops, ends `timeout`; one that ignores
the cancel runs on (the tray says so), and a worker that will not exit is left to end by itself or
with the bridge (its kill-on-close job object). The known limits this leaves are listed under §14.
**Spike 1 is finished (2026-11-18, `docs/spikes/01-kill-mid-call.md`), and `DESIGN.md` states its
outcome** (D§7.3–D§7.5, D§19 Phase A): the preferred one. A killed worker's call runs to completion;
while it keeps SolidWorks busy (an open, a rebuild) SolidWorks answers no other client (0.2 s
to 24 s after the kill, by how much of the call was left), but while a dialog holds the dead call
SolidWorks does answer other clients (spike 1 step 5: 2 ms with the box up). The documents it left
close at once (first try, 0.2 s after the kill, held pointers or not), and the heartbeat makes
`MessagePending` fire once a second behind a dialog. So the gate's condition is met;
`KillGate.Spike1Settled` stays `false` until **the gate-enabling change**, scheduled separately,
which in this order:

1. adds the refusal of SolidWorks documents and outputs on the WSL filesystem (`\\wsl.localhost\…`
   and `\\wsl$\…`, reads included: `invalid_argument`), in `Kit`'s path resolution so tools and
   `sw_query` both get it (D§9, spike 8; §7.1, §8.1, §14 item 15);
2. makes replay hold while any dialog owned by the target SolidWorks' frame is up (a Win32 check;
   §5.4, §6, D§7.4 step 3);
3. makes a recovering worker (§5.4: its predecessor was killed or crashed while running a job or
   a replay, or it finds journal entries for its SolidWorks instance; not after a failed start) send
   `recovery {stage: waiting}` before its ROT bind, so the bind's wait counts as waiting and the
   start timeout skips it;
4. then sets `KillGate.Spike1Settled = true`.

**The gate-enabling change landed (2026-11-18), in that order, and `KillGate.Spike1Settled` is
`true`:** the limits under §14 no longer apply. As built: the refusal checks the path as written
and its canonical identity (a mapped or `subst` drive or a link leading there is refused too;
when the lookup identity is incomplete the gate's fresh probe is tried, and a path still
unverified is refused: "could not verify the path is not on the WSL file system"); the dialog rule
is §5.4's, checked on SolidWorks 2026 with `SendMsgToUser2`'s box (a `#32770` owned by the
disabled frame); and the bridge passes `--recovering` (with `--recovering-instance` when it knows the
SolidWorks) on the worker's command line (§5.4). Smoke checks §14 items 3 (through the real bridge),
5 and 15 against SolidWorks 2026, and the hold with a real box. The first review of the change
(2026-11-18) added: a recovering attach that fails keeps probing while that SolidWorks runs, the
broader dialog rule, replay limited to the open's own documents with strays reported (§6), the
quit report, and a later attach's replay reported like the start's.

## Out of scope (later phases)

Reconnecting shim, session grace, scheduled-task start, `RegisterApplicationRestart` (B); watchdog,
`Unresponsive`/`ModalDialog` states and the dialog rules (B); worker recycle (B); instance pinning in
the tray and the elevation diagnosis (B); `status.json` (B); package install, update, review and
digest checks (C); snapshots, `Kit.Select`, the SW File Manager mutex (D); every write tool (E1+);
monitor, WezTerm profile, tray agent setup (F); installer and user-approved updates (G).

## 1. Prerequisites

- **.NET 10 SDK** on Windows (`winget install Microsoft.DotNet.SDK.10`); today only 8.0.425 is there.
- **Claude Code on Windows** (native) as well as in WSL, for acceptance 1.
- **SolidWorks 2026** (`C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (3)\`, revision 34.0.0) for
  every SolidWorks test. 2024 SP5 (32.5, `SOLIDWORKS (2)`) is the build target: the product compiles
  against its interop, which drives 2026 the same way, and 2024 is tested before Phase G (D§19).
  2025 is installed too.
- **Interop DLLs for the build (D§20 Q2), settled as the first task of Phase A.** Preferred: if
  SolidWorks' API redistribution terms allow it (needs verification: read the terms that ship with
  the API SDK), commit `SolidWorks.Interop.sldworks.dll` and `SolidWorks.Interop.swconst.dll` from
  the 2024 `api\redist` folder to `lib/swinterop/32.5/` in this private repo, so CI builds
  everything. Otherwise the projects reference `$(SwInteropDir)` (default: the 2024 `api\redist`
  folder), CI builds only the projects without interop, and a self-hosted runner on this machine
  builds the rest. Record the decision in D§20. **Decided (2026-11-18): the DLLs are not
  committed** (the redistribution grant is subject to licence terms that limit use to internal
  business use and could not be read in full; D§20 Q2 has the evidence). Interop projects
  reference `$(SwInteropDir)`; CI builds `SwAgent.CI.slnf`.

## 2. Test safety

Tests drive a real SolidWorks on the user's machine, so:

- **No test ever closes, attaches to or touches a SolidWorks it did not start.** `SwAgent.Smoke`
  launches its own 2026 instance without activation (through WMI's `Win32_Process.Create`, not as
  its own child: started from the foreground process's chain, SolidWorks held the foreground for
  most of each run; it still shows its windows, behind the user's) and passes its PID to the worker
  with the test-only `--sw-pid <pid>` switch, which overrides D§7.2's ordering. Without that switch
  the worker attaches by the ordering, which in a dev session may be the user's own 2026.
  Its windows coming up behind the user's is accepted (decided 2026-11-18); whether SolidWorks ever
  held the foreground during a run is a NOTE in Smoke's table, not a check.
- If a SolidWorks the test did not start is running, `SwAgent.Smoke` says so and asks before going
  on; it never closes it.
- Every Smoke run that shows windows or dialogs is announced to the user first (the same rule as the
  spikes).
- **Test switches** exist only in Debug builds and are rejected by Release builds. The bridge takes
  `--instance <name>`, `--sw-pid <pid>` and the `--test-*` switches (`--test-crash-at-start`,
  `--test-delay-open <s>`, `--test-sleep-job`) and forwards the worker's ones; its own
  `--test-headless` shows no tray icon and no message box (a failure is logged and it exits 1) and
  quits, shutting the worker down, when its standard input closes (the end-to-end tests). `--instance` suffixes
  the bridge mutex, the agent pipe name and the data root (`SwAgentData-<name>`), so Smoke runs its
  own bridge beside a dev-installed one and never talks to it (names are lower-case letters,
  digits and `-`: the pipe and folder names ignore case but the mutex name does not); the shim's Debug-only
  `--instance <name>` connects to that pipe. `--test-delay-open <s>` holds each hidden open that
  long once `OpenDoc6` has returned, inside the open and before visibility is set back, so a kill
  there leaves what spike 1 found a killed hidden open leaves (§14 item 5).

## 3. Solution layout

```
SwAgent.sln
Directory.Build.props          net10.0-windows (x64) by default, Nullable, TreatWarningsAsErrors, analyzers
Directory.Packages.props       pinned package versions
src/SwAgent.Core/              shared: IPC messages, paths and SwPath, error codes, job ids, journal schema (no COM, no UI)
src/SwAgent.Kit/               Kit.Read, its record types, SwPath, CallerContext, ScriptContext, IKitRuntime; references the interop
src/SwAgent.Host/              the worker: STA runner, connection, HiddenDoc, query compiler, journal; implements IKitRuntime
src/SwAgent.Bridge/            WPF tray app: pipe server, MCP sessions, jobs, worker lifecycle, knowledge tools
src/SwAgent.Shim/              Native AOT console (net10.0, win-x64); no interop, no WPF
src/SwAgent.Smoke/             tests and measurements against a SolidWorks 2026 it starts itself
tests/SwAgent.Core.Tests/      unit tests (xUnit), no SolidWorks
tests/SwAgent.Host.Tests/      unit tests of the query analyzer and compiler, no SolidWorks
tests/SwAgent.Bridge.Tests/    unit tests of the bridge's own logic (knowledge tools and index, tool results), no SolidWorks
tests/SwAgent.Shim.Tests/      unit tests of the shim, and process tests of the Debug shim against a fake bridge pipe
tests/SwAgent.EndToEnd.Tests/  the real Debug bridge (--instance) and real worker, no SolidWorks (skipped if one runs)
src/Shared/mcp-tools.json      the tool definitions: the shim embeds them; the bridge's tools/list must equal them (§11)
tests/knowledge-questions*.json  the db_search questions (§13): the gating set and the "hard" metric set
plugin/                        Claude Code plugin source (§10): common/ plus the windows/ and wsl/ overlays
tools/dev-install.ps1          the dev install script (§10); tools/dev-install-wsl.sh is its part inside WSL
tools/lib/process.ps1          process helpers the PowerShell tools share (exact arguments, UTF-8 output)
tools/lib/install.ps1          the dev install's ownership, swap, shim, JSON and template helpers
tools/test-dev-install.ps1     checks those helpers in a scratch folder (§10)
tools/test-deny-hook.ps1       acceptance 11: runs the installed deny hooks on both sides (§10)
tools/build-knowledge-package.ps1  builds and extracts the knowledge package pinned in knowledge.pin (§9)
tools/test-build-knowledge-package.ps1  checks its replace and refusal paths, with locked files, in a scratch folder
knowledge.pin                  the SW-Macro-Database commit Phase A uses (one line: 40-hex sha)
```

- Dependencies: Core ← Kit ← Host; Core ← Bridge; Core ← Shim (AOT-safe subset; Core therefore
  targets plain `net10.0` and is `IsAotCompatible`). `Directory.Build.targets` fails the build
  on a reference against these directions. **Kit never
  references Host.** Kit defines `IKitRuntime` (§8.1); Host implements it and installs it for each
  job on the STA thread.
- `SwPath` and `CallerContext` are defined in `SwAgent.Kit`, and **Kit's public surface uses no
  Core type**, so a query compilation and the published v0 reference assembly need only Kit (Core's
  translation logic is internal to Kit's implementation: built as Kit referencing the Core
  assembly and using it only internally, the Core ← Kit arrow above; `tests/SwAgent.Host.Tests`
  checks that no public or protected Kit signature names a Core type). Host installs the per-job runtime through an `internal` setter visible only to Host
  (`InternalsVisibleTo("SwAgent.Host")`); queries cannot reach it.
- The bridge does not reference Kit (that would drag in the interop); it ships `SwAgent.Kit.xml` as
  content for `kit_help` and the `sw_query` description. **Decided:** the bridge build does not
  copy it (CI cannot build Kit). `tools/dev-install.ps1` (and later the installer) builds Kit
  and copies `SwAgent.Kit.xml` from Kit's output next to the published bridge. No copy is checked
  in, since it would drift from the code. A bridge without the file still starts: `kit_help`
  answers that the Kit reference is not installed, and the `sw_query` description falls back to
  a fixed short text.
- All projects that touch the interop reference it with `EmbedInteropTypes = false` (D§4.1).
- `SwAgent.Host` is `OutputType = WinExe` with no window, self-contained, **not** single-file and
  **not** trimmed (D§4.1 worker build). It is installed in the bridge's `worker\` subfolder, with
  its own runtime set, and the bridge starts it from there (§10).
- Packages (pin exact versions when work starts): `ModelContextProtocol.Core` (the official MCP C# SDK
  without its hosting layer, which the bridge does not use),
  `Microsoft.CodeAnalysis.CSharp`, `Microsoft.Data.Sqlite` (its bundled SQLite includes FTS5), a
  reference-assembly package for compiling queries against .NET 10 (`Basic.Reference.Assemblies`,
  or the shared framework's reference pack if that package has no .NET 10 build:
  **verified 2026-11-18**, `Basic.Reference.Assemblies.Net100` exists), xUnit (v3, on
  Microsoft.Testing.Platform). Pinned in `Directory.Packages.props`.

## 4. Reused code

From SW File Manager `src/SwFm.Core/Sw/`, moved to .NET 10 and the `SwAgent.Host` namespace:

| File | Use | Change |
|---|---|---|
| `StaComRunner.cs` | the worker's STA thread | it is a `BlockingCollection` loop with no Win32 message pump; add a pump (`MsgWaitForMultipleObjectsEx` while waiting for work) and the message filter (§5.2) |
| `ComActivation.cs` | ROT enumeration | add an enumerate-all method (today it returns only the first match; ranking needs every instance) |
| `HiddenDoc.cs` | open-use-close of closed files | journal each `DocumentVisible` toggle and each open (§6); bring over the `SwFileTypes` and disconnect-check helpers it uses (failures throw instead of returning `OpResult`, so a job can tell `sw_lost` from `sw_rejected`); the close sweep is **changed** (decided 2026-11-18, after review): it closes only documents that are provably its own, the same rule as replay (§6): saved, not open before the open (matched by file name, since SolidWorks holds one document per file name), invisible, and not held in memory by a visible document (a loaded, unsuppressed component, or a drawing view's model); one a visible document holds belongs to that document's lifecycle, the user's: logged, never closed, never counted as the worker's (decided 2026-11-18, third review); every close reads the open documents afresh, leaves a target that has become visible (the user's now) or that a visible document now holds, and asks by the document's exact path or its title as listed, never by a name that any visible document or any document not being closed could answer to, and counts only when the listing no longer has it; what visible documents hold is read once per sweep pass (and once for the leftovers retried), and again only when a fresh listing shows another set of visible documents, since reading it walks every visible assembly's components across processes (decided 2026-11-18, fifth review); `DocumentVisible` is off only for the open itself (restored, and its entries removed, as soon as `OpenDoc6` returns); a document with the same file name already open is read in place when it is the same file by canonical identity, and otherwise refused (`invalid_argument`), never opened. Spike 5 (2026-11-19) confirmed that the visible-target check is what stops a `QuitDoc` from closing a user's window and unsaved edits: the user's File > Open of the hidden document makes that same document visible. **Decided (spike 5, P5-1/P5-2, coordinator 2026-11-19; confirmed by part D the same day, so both ship):** the live sweep is limited to the open's scope, as replay is (§6): the target and its `GetDocumentDependencies2` list, no external references (part D, D2: every document the assembly, in-context part and drawing hidden opens dragged in was in it, and the in-context part loaded no context assembly); any other invisible newcomer held by no visible document that is in the listing read in the same STA work item right after the visibility restore is made visible (`IModelDoc2.Visible = true`, re-checked against a fresh listing; D1: a normal, writable window) and named to the bridge for the tray, never closed (not for replay); showing makes it active, so the read then restores the user's previous active document (`ActivateDoc3`; decided in review 2026-11-19, untested after a show); one that first appears invisible later (a user's load still running at the restore, say) is reported, never shown, never closed (the cut-off: what SolidWorks opens after the restore loads visible, D3). Order: listing right after the restore → (work, sweep) → show → restore the active document → verify; a shown document and one made writable (P5-5) are expected changes, reported, never `verify_failed` (D§12.1, D§12.6). Reason: a document the user opens during the window loads invisible and would be swept. **P5-5 (adopted after part D, D4):** a read-only document of the open found visible or held by a visible document (`TakenByUser`, `HeldByVisible`) is given back writable with `SetReadOnlyState(false)` and `IsOpenedReadOnly` read back; only a failure is carried up for the tray hint (P5-4). Reason: on the user's read-only window it made the document writable in place, with no message, and Ctrl+S then saved. **P5-3 (adopted, decoupled, lands now against today's code):** a test for the target itself turning visible during the work (asserting no close and `hidden.skipVisible`) |
| `SwConnector.cs` | only its dependency reading (`GetDocumentDependencies2`, lines ~150–190) for `Read.References` | everything else is **rewritten** (§5.2): ROT by moniker only, no ProgID, no launch |

## 5. Bridge and worker

### 5.1 Processes and IPC

- **Bridge:** single instance per user (named mutex `Local\SwAgent.Bridge.<SID>`); tray icon with a
  WinForms `NotifyIcon` (WPF has none); menu: one status line, **Retry** (shown in
  `start_failed` and `left_open`; it starts a new worker, which waits and replays again),
  **Open data folder**, **Quit**. Starts the worker at launch.
- **Worker:** started by the bridge inside a job object with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`,
  with the private pipe name (and, in tests, `--sw-pid`) on its command line, and `--recovering`
  for a recovering start, with `--recovering-instance <pid>@<start ticks>` naming the SolidWorks
  its predecessor was attached to when the bridge knows it (§5.4; every build takes both). Never
  shows a window. It reads the private pipe from the start, so a `shutdown` or a closed pipe during
  recovery (a hold can last 30 minutes) ends it before `ready`.
- **Private pipe:** `\\.\pipe\SwAgent-worker-<guid>`, `PipeOptions.CurrentUserOnly`. Frames are a
  4-byte little-endian length (at most 64 MiB; larger is a protocol error that kills the worker) then
  UTF-8 JSON. Messages are C# records in `SwAgent.Core` with System.Text.Json source generation and a
  `type` discriminator.

| Message | Fields |
|---|---|
| `ready` | `kitVersion`, `state` |
| `state` | `state` (`NoSolidWorks` / `Attached` / `Lost`), `swPid`, `swStart`, `revision` |
| `status` | `activeDocument {path, type, configuration}?`, `openDocuments`, `asOf`; sent after every job and at most every 5 s while idle and attached |
| `recovery` | `stage` (`waiting`, `replaying`, `left_open`, `done`), `since`, `dialog?` (with `waiting` only: the title of the dialog replay holds for), `report?` (with `done` or `left_open` only: what replay found and left alone on purpose, §6); sent before `ready` by a recovering worker (§5.4: its predecessor was killed or crashed while running a job or a replay, or it finds journal entries for its SolidWorks instance) or by one whose instance has journal entries, and after `ready` when a SolidWorks attached later has entries (the same replay; the bridge sends no job meanwhile) |
| `run` | `jobId`, `kind` (`tool`, `query`), `tool`, `payload` (JSON), `caller {kind, distro, automount}`, `deadlines {computeMs, openMs}` |
| `cancel` | `jobId` |
| `phase` | `jobId`, `phase` (`compiling`, `opening-document`, `running`, `serialising`) |
| `result` | `jobId`, `ok`, `value` or `error {code, message}`, `timing`, `truncated`, `fullResultPath?` |
| `shutdown` | — |

The worker writes `<data root>\results\<jobId>.json` for a truncated result and returns its path.
Results older than 7 days are pruned by the bridge at start. Heartbeats and progress lines arrive in
Phase B with their consumers.

### 5.2 Connection (worker)

- States `NoSolidWorks`, `Attached`, `Lost` (D§7.1); the others arrive in Phase B.
- **Attach:** enumerate the ROT for monikers `SolidWorks_PID_<pid>`, ask each `RevisionNumber`, keep
  majors ≥ 32 whose start-up has completed (`StartupProcessCompleted`; one still starting is
  skipped with the reason logged and taken at a later poll: a SolidWorks 2026 asked to work before
  then raised a box hidden and hung, spike runs 2026-11-18), rank by D§7.2 (an active document
  first, then highest revision, then longest-running process), attach to the first; `--sw-pid`
  overrides the ranking. Poll every 2 s while `NoSolidWorks`.
- **Lost:** watch the attached process (`Process.Exited`) and treat `RPC_E_DISCONNECTED` /
  `RPC_S_SERVER_UNAVAILABLE` as lost. The job in flight gets `sw_lost`; then `sw_not_running`.
- **Message filter** (`IMessageFilter` registered on the STA): `RetryRejectedCall` retries with
  backoff for up to 10 s, then the call fails as `sw_rejected`.

### 5.3 Jobs and queue (bridge)

As D§10.2, for reads:

- Every SolidWorks-touching tool call is a job with an id (`j_` + ULID). One job at a time goes to
  the worker; a call that cannot reach the worker within 5 s returns `sw_busy {what, since}`.
- **Inline window 20 s:** the result, or `{ok: true, pending: true, id, stage}` with `stage` one of
  `queued`, `compiling`, `opening-document`, `running`, `serialising`.
- `sw_change(id, waitSeconds = 45)` long-polls a job; finished results are kept in memory 1 hour.
- `sw_cancel(id)`: owning session only; never queued; the bridge sends `cancel`, and the worker sets
  the job's cancellation token, which every `Kit.Read` call checks.
- **Deadlines:** read tools and `sw_query` compute 30 s (`timeoutSeconds` on `sw_query`, ≤ 300);
  opening a document 10 min per open, counted separately using `phase` messages.
- **A second session is unaffected** means: while one session's job hangs and is killed, a second
  session's `db_*` calls answer at once and its SolidWorks calls queue and then succeed.

### 5.4 Deadline kill, restart cap, recovery states

Phase A has no watchdog: a deadline kill happens **even when a SolidWorks dialog is holding the
call** (D§7.3's rule arrives in Phase B). The dialog stays up after the kill, and SolidWorks still
answers the new worker's probe meanwhile (spike 1 step 5), so replay checks for it itself (Win32
window enumeration, read-only, no COM; D§7.4 step 3). It holds while a shown top-level window of
the target SolidWorks is disabled and owns a window, visible or not, directly or as the root of the
owner chain, of **any** process (a modal box disables its direct owner: the frame, or a modeless
pane when the box is the pane's; an add-in or another COM client may show it), or while a SolidWorks
frame is minimized with itself or a window it owns disabled. Windows' input-method helper windows
(`IME`, `MSCTFIME UI`) are never dialogs.

- Past a deadline the bridge kills the worker (`Process.Kill(entireProcessTree: true)`), returns
  `timeout` for that job and starts a new worker.
- **Start timeout:** a worker that does not send `ready` within 60 s of start counts as a failed
  start; time spent in `recovery` stages `waiting` and `replaying` is excluded. A **recovering
  worker** sends `recovery {stage: waiting}` **before** it binds the moniker, since the bind itself
  waits while a dead worker's call keeps SolidWorks busy (24 s in spike 1). A recovering worker is
  one whose predecessor was killed while running a job or a replay (a deadline kill, **Stop now**)
  or crashed while doing so (the bridge says so on its command line), or one that finds journal
  entries matching a ROT entry's PID and process start time (the PID from the moniker's name, the
  start time from the process, both read without binding). A kill for a failed start does not count.
  While its bind or probe fails and the SolidWorks it waits for (the one `--recovering-instance`
  names, else those the journal or the ROT shows, by PID and start time) still runs, it tries again
  every 250 ms, still `waiting`, within the 30 minutes, binding only that SolidWorks' moniker (an
  attach to any other instance while it still runs is let go); it sends `done` only once attached
  to it and replayed, or once that SolidWorks has gone.
  Any other start sends nothing new: if it has not sent `ready` 20 s after it started, the bridge
  reports `starting` (below) and the normal 60 s start timeout still applies. The worker replays by
  itself before `ready`; the bridge does not drive replay.
- **Restart cap:** the first start and three restarts, after 2 s, 10 s and 30 s (D§7.4); when all
  four fail the tray shows an error with **Retry**. A worker that ends while it runs a job, or is
  killed for a deadline, is restarted without counting; one that ends idle within a minute of
  `ready` counts as a failed start.
- **States the bridge reports** while a worker is not ready:

| State | Entered | Tools that need SolidWorks return | Cleared by |
|---|---|---|---|
| `recovering` | a kill or crash | `sw_busy {what: "recovering after a stopped call"}` | the new worker's `ready` |
| `starting` | a start that is not recovering (above) and has not sent `ready` 20 s after it started; the worker reports nothing new | `sw_busy {what: "SolidWorks is not answering"}` | the worker's `ready`, or the 60 s start timeout (a failed start) |
| `waiting_for_solidworks` | `recovery {stage: waiting}`: sent before the ROT bind by a recovering worker (above), and held while the bind or the probe gets no answer (D§7.4 step 3: again every 250 ms while that SolidWorks runs) or a dialog (the rule above) is up; also by a replay at a later attach | for its first 5 s, with no dialog seen, a call waits (its usual 5 s: most waits end in milliseconds); then `sw_busy {what: "waiting for SolidWorks to respond"}`, or, while the Win32 check sees such a dialog, at once `sw_busy {what: "a SolidWorks dialog is waiting: <title>"}`; after 2 minutes the tray says SolidWorks has not answered and a SolidWorks dialog may be waiting: answer No (or names the dialog) | an answer with no such dialog up (then replay), or 30 minutes without that (then `left_open`) |
| `left_open` | `recovery {stage: left_open}`: replay could not finish, or after 30 minutes SolidWorks still had not answered or such a dialog was still up | `sw_busy {what: "SolidWorks was left with documents open or settings changed; restart SolidWorks"}` | a SolidWorks with a different PID or start time attaches, a later replay's `done` (the attach that did not answer in time finally does, and its replay finishes), or tray **Retry** |
| `start_failed` | the restart cap | `sw_busy {what: "worker failed to start"}` | tray **Retry** |

Knowledge tools answer in every state.

## 6. Journal (Phase A subset)

`<data root>\journal.json`, written by the worker only, before each state change, by writing a
temporary file and replacing. Entries are kept per SolidWorks instance (PID and start time), so
two instances' entries coexist; entries of an instance that no longer runs are dropped (D§7.5).

| Entry | Written before | Replay |
|---|---|---|
| `documentVisible {type, old}` | each `DocumentVisible` toggle | set the old value |
| `hiddenOpen {path, at, openBefore[]}` | each hidden open | close, with `QuitDoc`, the open's own documents only (the file at `path` and its file-level dependencies, read at replay with `GetDocumentDependencies2`, as written and as the search rules resolve them), each only while it is not in `openBefore` (by file name), invisible and not held in memory by a visible document; sweep newest first until a pass closes nothing; release every pointer at once (as `HiddenDoc.IsOpen`). Any other document that looks stray is reported, never closed. An entry older than 24 h is reported and dropped, not swept |

An entry is removed when `HiddenDoc` finishes normally: `documentVisible` entries as soon as the
open returns, the `hiddenOpen` entry when the sweep is done. `HiddenDoc`'s own close sweep uses the
same rule as the `hiddenOpen` replay ("referenced by a visible document" meaning held in memory by
one; a document that appeared during the call and that a visible document holds is that document's,
the user's: logged, not closed, not journaled or counted as the worker's). **Decided (spike 5,
P5-1, coordinator 2026-11-19; confirmed by part D, D2, so it ships):** the live sweep takes replay's scope rule too (the file and its
file-level dependencies, read once per open; part D found nothing a hidden open dragged in outside them), because a document the user opens while
`DocumentVisible` is off is an invisible newcomer held by nothing, and today's sweep would close
it (`docs/spikes/05-hidden-docs.md`). Documents of its own that
will not close stay open hidden:
the worker records them as its own (never counted among the user's documents, and tried again
before its next hidden open), their `hiddenOpen` entry stays, and the read fails with `query_failed`
naming them (results carry no warning field, D§10.1). A `documentVisible` entry whose old value
cannot be set back, whatever the failure, stays, in the journal and in the worker's state for that
instance (a failure for one type never stops the others being set back): the next hidden open sets it
back first, and while it is outstanding its type's old value is taken from the entry, not from the
live setting (the worker's own "off"); the read that could not set it back fails saying so. When the
worker's state for an instance is made, the `documentVisible` entries the journal already holds for
it (an earlier worker's) count as outstanding too, and the worker gives that visibility back at
attach, before `ready` (decided 2026-11-18, fifth review: it closes nothing and is cheap), even
before replay exists; what it cannot give back there is logged loudly (`attach.visibilityNotRestored`)
and stays outstanding for the next hidden read. Replay runs in every new worker after
SolidWorks answers and before it reports `ready`. It holds while any dialog owned by the target
SolidWorks' frame is up (the hold counts as `waiting`, not against replay's deadline, and is bounded
by the 30 minutes of D§7.4 step 3); a close that fails is retried within replay's 60 s deadline
(D§7.4 step 4: spike 1 found a killed client's documents close at once), and what is still open then
ends `left_open`. A SolidWorks attached after `ready` whose entries are still there is replayed by
the same rules, hold included, with the stages reported (the bridge sends no job meanwhile, and its
`done` clears `left_open`).

**Reported, not touched (decided 2026-11-18, first review of the gate change):** replay closes only
what it can tie to the replayed open; each entry's scope is read once (and kept while the entry
stays). Documents that look stray (invisible, not open before any replayed open, held by nothing)
but in no replayed open's scope and not the worker's own leftovers, judged once per pass after
every entry, and entries older than 24 hours (what was open then says too little now: not swept,
their dependencies not read, and what they may have left is listed with the strays), are logged (`replay.strays`, `replay.tooOld`) and carried in the `recovery` message's
`report`; `sw_status` shows it as `recoveryReport` and the tray says it once. **Quit report:** when
Quit has to kill a worker that did not shut down within its 30 s, the bridge reads the journal and,
when it holds entries for a SolidWorks that still runs (`DocumentVisible` left off, documents opened
hidden), writes `<data root>\quit-report.txt`; the next bridge start writes it to the bridge log in
full and removes the file only once that write succeeded, and the tray says once, briefly, that
details are in the log; when the log cannot take it, the file stays (shown again at the next start)
and the tray points at `quit-report.txt` in the data folder instead. The bridge never touches SolidWorks: the next worker replays those entries if
that SolidWorks still runs.

## 7. Tools

### 7.1 Results

As D§10.1: JSON with `ok`, `summary`, tool fields, `asOf` on status-like results; lists as
`{columns, rows}`; past 20,000 characters the rows are cut, `truncated: true`, and the full result
path returned (§5.1). A result whose bulk is one text rather than rows (`db_entry`'s markdown) is
cut instead at the last heading before the cap (else a paragraph break, else a line end; headings
inside fenced code do not count; a boundary counts only if it keeps at least half the allowance,
else the text is cut at the allowance without splitting a surrogate pair), with `truncated: true`
and `fullResultPath` naming a file that holds the whole text: for `db_entry`, the entry's own file
in the package, rendered for the caller (no copy is written). A failure carries a one-line `summary`
too. A failure or a change report over the cap keeps its `error` and every receipt field (IDs,
hashes, paths, the document and artifacts, the diagnostic, any field of at most 1,000 characters);
only bulk, such as a snippet's returned value or the log inside an embedded worker receipt, is
left out, largest first, with `truncated: true` and `fullResultPath` (issue #18).

The cap applies where an agent receives a result. A job result the bridge reads itself, such as a
write's preflight plan or act receipt, is kept whole until the bridge has read it; the job then
keeps only its capped form. A change record keeps its report, interruption and recovery evidence
within the cap, with the whole report in `results\<id>.json` (pruned with the other results; a
service change's file is named by its service job and kept with it), and the record's report is
bounded together with the queue receipt read with it. An agent's answer still over the cap after its
bulk is left out keeps the first elements of its `findings`, `items` and `outputs` that fit, with
`omittedElements` counting the rest; a kept record never loses list elements, which undo and
recovery read. A service reply carries the job's outcome as recorded: a write's or study's bounded
change report, a read's capped result. The reply must also fit one 256 KiB service frame (UTF-8
bytes as sent): past that the outcome loses its bulk, then list elements, then all but the fields
that identify it, so every reply can be sent.

Paths are `SwPath` values rendered in the caller's style (D§9). A SolidWorks document path on
the WSL filesystem (`\\wsl.localhost\…` or `\\wsl$\…`, including a WSL caller's `/home/…`) is
refused with `invalid_argument` naming the path and advising a Windows drive, before anything is
opened, by `Kit`'s path resolution (§8.1), so `sw_query` gets the same refusal (D§9, spike 8; part
of the gate-enabling change, see the gate). Every tool carries `readOnlyHint: true`. Descriptions
and the server instructions stay under 2,048 characters. Server instructions: what SW-Agent is,
start with `sw_status`, use `sw_query` for reads, on `pending` poll `sw_change`.

### 7.2 Tools

| Tool | Input | Output |
|---|---|---|
| `sw_status()` | — | from the bridge's cache only, never queued: connection or recovery state (§5.4), SolidWorks revision and PID, active document, open-document count, `asOf` (the worker's last `status`), caller kind and distro, bridge / protocol / `Kit` / package versions |
| `sw_query(code, timeoutSeconds?)` | C# (§8) | the query's value as JSON |
| `sw_feature_tree(file, filter?, detail = "summary")` | path; `filter` matches name or type | columns name, type, suppressed, error; capped at 500 rows unless `detail: "full"` |
| `sw_references(file, traverse = "direct", search = false)` | path | columns path, type, exists |
| `kit_help(name?)` | — or a type / member | the `Kit.Read` reference from its XML docs |
| `sw_change(id, waitSeconds = 45)` | job id | state or final result |
| `sw_cancel(id)` | job id | `ok` |
| `db_search(query, k = 5)` | text | id, title, status, `verified_on`, answers |
| `db_entry(id)` | entry id | the whole entry markdown, marked "no C# recipe; translation needed" (cut past the cap as §7.1) |
| `api_status(member)` | member or `Interface.Member` | ledger rows: section, member (call form), status, purpose, `on` where present |
| `gotchas_for(members?, topic?)` | exactly one of `members` (string array) or `topic` (string) | matching gotchas: number, title, text |
| `scripts_list()` | — | id, title, params, effects, irreversible, status |

Error codes used in Phase A (D§10.5): `bridge_unavailable`, `sw_not_running`, `sw_lost`, `sw_busy`,
`sw_rejected`, `timeout`, `cancelled`, `compile_error`, `rejected_symbol`, `query_failed`,
`invalid_argument`, `not_found`, `not_owner`. A refused path (D§9) is `invalid_argument`; a query
that throws is `query_failed`, its message the exception type and message, with no stack frames
beyond the query's own.

## 8. `Kit.Read` and `sw_query`

### 8.1 `Kit`

```csharp
namespace SwAgent;
public static class Kit { public static class Read { /* below */ } }   // Kit.Read.X(), Read.X() or X()
// Kit.Read
IReadOnlyList<DocInfo>     OpenDocuments();
IReadOnlyList<RefInfo>     References(SwPath path, Traverse traverse = Traverse.Direct, bool search = false);
IReadOnlyList<FeatureInfo> FeatureTree(SwPath path, string? filter = null);
IReadOnlyList<PropInfo>    Properties(SwPath path, string? configuration = null);
IReadOnlyList<ConfigInfo>  Configurations(SwPath path);

record DocInfo(SwPath? Path, string Title, DocType Type, bool Visible, bool Dirty, string? ActiveConfiguration, bool IsActive);
record RefInfo(SwPath Path, DocType Type, bool Exists);
record FeatureInfo(string Name, string Type, bool Suppressed, int ErrorCode, int Depth);
record PropInfo(string Name, string Value, string Evaluated, string? Configuration);
record ConfigInfo(string Name, bool IsActive, string? Parent);
enum DocType { Part, Assembly, Drawing, Other }
enum Traverse { Direct, All }

// SwPath: a sealed class (not a struct) with value equality on the canonical, case-insensitive
// path; an implicit conversion from string (any D§9 form, translated
// with the job's caller) and to string (the Windows path); renders in the caller's style when
// serialised. ToString() gives the Windows path.

// The runtime seam: Kit calls only this; Host installs one per job on the STA thread.
public interface IKitRuntime
{
    ISldWorks App { get; }
    CancellationToken Cancel { get; }
    CallerContext Caller { get; }
    T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read);   // HiddenDoc + journal
}
public sealed class ScriptContext { /* full D§11.2 surface; Phase A ships it for the v0 reference assembly, no host behind it yet */ }
```

- An open document is read in place; a closed one is read through `IKitRuntime.WithHidden`
  (open-use-close). Before either, `Kit.Read`'s path resolution, the one place tools and `sw_query`
  both pass, refuses a SolidWorks document on the WSL filesystem (D§9; `invalid_argument`), and
  `WithHidden` checks again as a backstop (part of the gate-enabling change). `References` on a
  closed file uses `GetDocumentDependencies2` without opening it.
- `FeatureInfo.Type` is `GetTypeName2`'s name, except where SolidWorks 2026 answers `ICE` (every
  cut-extrude, and every boss-extrude after the first): there it is `GetTypeName`'s, `Cut`, with
  its `Boss` read as `Extrusion`, so every boss-extrude reads the same (Smoke, 2026-11-18).
- Every method checks `Cancel` before each SolidWorks call.
- **Every method returns a fresh collection, or an immutable one, on each call** (never a cached
  `List<T>` or array): a query can downcast the `IReadOnlyList<T>` it gets (`(List<DocInfo>)x`
  is a conversion, which the allowlist does not stop) and mutate it through allowlisted members,
  which must not change what the next call or the next job sees.
- XML doc comments on every public member feed `kit_help` and the `sw_query` description.

### 8.2 Compilation and the read-only check

- **Shape check first:** the agent's code is parsed **on its own** as a method body (statements, or
  one expression). It is rejected unless it parses with no errors as that shape: so it cannot close
  `Run()` and declare its own types. Then it is placed in the wrapper: `static object Run()` in a
  generated class with `using System; using System.Linq; using System.Collections.Generic; using
  SwAgent; using static SwAgent.Kit; using static SwAgent.Kit.Read;` (the first static using brings
  in the nested type name `Read`, so `Read.X()` works; the second, bare `X()`). Nullable analysis
  is off in query compilations (its warnings could never fail a query, and its rewriter recurses
  deeply). A single expression becomes `return (…);`, and so does a lone expression statement
  (`X();`).
- **Compiled without optimisation** (`OptimizationLevel.Debug`, decided 2026-11-18): the JIT then
  keeps every frame of the query's, which `query_failed` reads its "(at query line N)" from.
  Optimised, a call in tail position returning a reference (`return docs[docs.Count];`,
  `return list.Single(…);`) left no frame of the query's on the stack, and the line was lost (first
  Smoke run against SolidWorks 2026). A query's time is SolidWorks', not its own code's.
- **Compile server (decided 2026-11-18, review 4).** Queries are compiled out of the worker, in a
  **compile server**: the same `SwAgent.Host.exe` run with `--compile-server` (no SolidWorks, no
  COM), which the worker starts as a child in a job object of its own (kill-on-close, so it dies
  with the worker; a process memory limit of 1 GiB, with its GC heap held to three quarters of
  that through `DOTNET_GCHeapHardLimit`; no error dialog on a crash). The worker starts it with
  `CreateProcessW` and a `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` naming exactly the handles it
  inherits (its two protocol pipe ends, the null device for its standard input and output, a pipe
  for its standard error), each inheritable only for the moment of that call, so no other child
  can inherit them; it is created suspended, put in its job, then resumed, so it never runs
  outside the job. The worker sends the code and
  the limits over an anonymous pipe of their own (never the server's standard output, which the
  server silences, so nothing the runtime or a library prints can corrupt the protocol); the
  server answers on a second one with the diagnostics or the emitted assembly and PDB
  (length-prefixed binary frames, `Query/Server/CompileProtocol.cs`). The worker writes the
  request and reads the answer in one task and waits on it with the wall-clock limit and the job's
  token (waiting behind another compilation observes the token too); the worker loads the bytes into the collectible context and
  runs them on the STA as before. **This is the safety bound:** every new exponential shape the
  reviews found (lambda overloads, nested queries, doubled types and constants, …) costs only the
  server. A compilation that runs out of memory or runs past the **wall-clock limit (20 s)** gets the
  server killed and answers `compile_error` "the query is too costly to compile: <reason>"; a
  server that cannot be started, dies, or answers something that cannot be read is killed too,
  and the query gets `compile_error` "the query could not be compiled: the compiler failed: <reason>"
  (also when the worker's compiler is shut down while the compilation runs: "it was shut down")
  (exit code first, then the memory peak, decide which); the next query starts a fresh server.
  **The SolidWorks worker is never recycled for a compile.** Compiling never runs on the STA
  thread (its wait would pump messages and let COM re-enter): the job runner compiles before it
  queues the job to the STA, and `QueryCompiler.Compile` refuses an STA caller. Cancelling a job
  while it compiles kills the server too (it cannot be interrupted). The server warms Roslyn when
  it starts; the worker starts it at worker start (`QueryCompiler.Warm()`, off the STA). Measured
  2026-11-18: first compile, server start included, 0.95 s; a warm compile through the server
  (transfer and load included) 26 ms median, against 10 ms in-process. The worker's managed heap no
  longer holds Roslyn's caches (flat from query 300 to 1,000: +0.6%).
- **Fast refusals before Roslyn binds** (`QueryLimits`; each is `compile_error` with a clear reason;
  ergonomics now, not the safety bound): at most 64 Ki characters; brackets nested at most 64 deep
  and at most 3 interpolated strings inside one interpolated string, both counted on tokens before
  parsing (inside an interpolated string, level by level through its holes, skipping literals); a
  syntax tree at most 1,000 levels deep; lambdas passed as call arguments nested at most 4 deep; a
  **weighted binding cost** of at most 10,000, where each lambda passed as a call argument counts
  10^(d-1) and each query expression 2^(q-1) through what is around it (a chain of 4 argument
  lambdas is 1,111; 4 deep with 5 at each level about 127,000; 14 nested query expressions 16,383);
  and a **constant string** of at most 64 Ki characters, estimated from the syntax (literals, and
  constant locals concatenated or interpolated, each estimated once). A lambda counts as an
  argument when it reaches a call argument through any expressions around it (`?:`, switch arms,
  `checked`, `!`, casts, parentheses); the climb stops at a statement, a variable initializer or an
  enclosing lambda's or local function's body. **After binding and before emitting**, every type in
  the bound body (values, locals, parameters, return types) is measured expanded (tuples, anonymous
  types, type arguments, array elements as nested trees): more than 1,000 type nodes is
  `compile_error`; an emitted assembly and PDB over 16 MiB likewise. The server's **compile budget
  (10 s)** is its cancellation token; Roslyn looks at it between statements and members but not
  while it binds one expression, so a single costly expression can run past it, and the wall-clock
  limit is the bound. Measured 2026-11-18 (Roslyn 5.12), the shapes behind these limits: about
  17,000 levels of nested lambdas overflowed a 256 MiB stack in the binder; interpolated strings
  nested in one another bind in exponential time (20 deep: 12 s); nested collection expressions
  parse in cubic time; lambdas passed to overloaded methods rebind per overload (`Sum` 4 deep:
  1.3 s, 5 deep: past any budget), and nested query expressions about twice per level (16 deep: 6 s,
  20 deep: past 30 s); a type doubled at each step is exponential metadata (22 steps: a 62 MB
  assembly); a constant string doubled at each step is exponential memory (22 steps: a 400 MB image).
- **Rejected before analysis:** `extern`, any attribute (so no `[DllImport]` local functions),
  `unsafe`, `fixed`, `stackalloc`, function pointers, `__arglist`, `__makeref`, `__reftype`,
  `__refvalue`, `dynamic`, `typeof`, `nameof` on non-local symbols, `System.Linq.Expressions`.
  Also, by name, because D§11.1 excludes tasks and threads: `async`, `await` and `lock`; and
  `new T()` on a type parameter, which calls `Activator.CreateInstance` (seen in the walk). And
  naming `DefaultInterpolatedStringHandler` at all (`var` standing for it included): only the
  compiler may use it, for `$"…"` (see the allowlist below).
- **Allowlist walk over the IOperation tree** (not the syntax tree), so implicitly bound members
  are seen: LINQ query clauses, `foreach` `GetEnumerator`/`MoveNext`/`Current`/`Dispose` and its
  element conversions, collection-initializer `Add`, interpolated-string handlers, implicit
  conversions, deconstruction, patterns, indices and ranges, tuple `==`/`!=` element by element
  (every user-defined candidate operator of each element pair), collection-expression spreads (the
  operand's enumerator and the element conversion), and the `Dispose` a `using` calls (a ref
  struct's pattern-based one included). Every method, property, field, event, constructor and
  operator reached is checked by its **original definition's containing type** (so
  `"x".GetType()` is `object.GetType`, which is not allowed even though `string` is). Lambdas and
  local functions declared in the query are walked, not exempted. **The walk fails closed:** it
  accepts only an explicit set of operation kinds; any other kind (a new language feature) is
  rejected by name, and so is a known kind in a syntax shape the walk does not expect. A
  user-defined `&&`/`||` is checked with every `operator true`/`false` candidate of its type. An
  interpolated string may be converted only to `string` (not `FormattableString` or
  `IFormattable`, whose construction the walk cannot see).
- **Allowlist file** `src/SwAgent.Host/Query/allowlist.txt`: one documentation-comment id per line
  (`T:` all members **declared by** that type, `M:`/`P:`/`F:` single members; a leading `-` denies
  one, and a denial wins over any allowance). Starting set:
  `SwAgent.Kit.Read`, its record and enum types, `SwAgent.SwPath`; `System.Linq.Enumerable`;
  `List<T>`, `Dictionary<K,V>`, `HashSet<T>`, arrays, `IEnumerable<T>`, `IEnumerator<T>`,
  `KeyValuePair`, `ValueTuple`, anonymous types; primitives, `string`, `Math`, `StringComparison`,
  `Regex` and `Match`/`Group` (match members only: no overload taking a timeout, no `CacheSize`). Because
  members are judged by their declaring type, the set also lists: `IEnumerator.MoveNext`,
  `IDisposable.Dispose`, `IReadOnlyCollection<T>.Count`, the `IReadOnlyList<T>` indexer,
  `IGrouping<K,T>.Key`, the nested enumerator and key/value collection types of `List<T>` and
  `Dictionary<K,V>`, and `Enum.ToString`. A `T:` line covers the members the type declares and the
  members of its nested types.
  Anything else: `rejected_symbol` naming it.
  - **Not listed: `DefaultInterpolatedStringHandler`** (it was in the first starting set). It is a
    copyable ref struct over an `ArrayPool` buffer: a query that copies it returns the same buffer
    to the pool twice, which corrupts every later formatted string in the whole worker (security
    review 2026-11-18). The walk lets only the compiler's own, implicit use of it through (its
    creation and `Append…` calls for a `$"…"`), and a query may not name the type, so it can
    neither hold nor copy one. **Rule for every future addition:** never list a type a query could
    use to corrupt state shared with the rest of the worker: pooled buffers, process-wide tables,
    or a copyable ref struct owning a resource.
  - **Denied inside allowed types:** `string.Intern` and `string.IsInterned` (the intern pool is
    process-wide and never shrinks); `MemoryExtensions.TryWriteInterpolatedStringHandler` (a
    copyable ref struct handler a query has no use for).
  - **Added to the starting set, with reasons:** `object`'s and `ValueType`'s `ToString`,
    `Equals` and `GetHashCode` (values typed as `object`; never `GetType`); `Nullable<T>` (`int?`);
    `StringComparer` (case-insensitive `Distinct`, `ToDictionary`, `GroupBy`); `Index` and `Range`
    (`^1`, `1..3`); `CharEnumerator` (`foreach` over a string); `ILookup<K,T>` (what `ToLookup`
    returns); `CollectionExtensions.GetValueOrDefault`; `IEnumerable.GetEnumerator` and
    `IEnumerator.Current` (`foreach` over an array is bound to them, and over a non-generic
    collection such as `MatchCollection`); `MemoryExtensions`, `Span<T>` and `ReadOnlySpan<T>`
    (C# 14 binds `array.Contains(x)` and the like to `MemoryExtensions` over spans; spans are views
    of the query's own memory); `Exception.Message` (a query that catches an exception can say why).
- **Compile:** in the compile server, `CSharpCompilation`, references = .NET 10 reference
  assemblies + `SwAgent.Kit`, no metadata or source resolvers. Emit to memory; the worker loads the
  bytes into a collectible `AssemblyLoadContext`; LRU of
  50 keyed by SHA-256 of code + `Kit` version, and bounded by the total size of the cached
  assemblies and PDBs too (64 MiB); an assembly over 4 MiB is never cached (its job runs it, and
  it unloads when the job is done); an evicted context is unloaded. The compile server
  is started and Roslyn warmed at worker start by compiling a trivial query, so the first real
  query meets D§13.1's 1 s target.
- **Run:** on the STA thread. The value is converted to a `JsonNode` by a custom walker (records,
  anonymous types, enumerables to arrays, recursively; `string` is not treated as a sequence;
  `SwPath` rendered for the caller; the 20,000-character cut applied by rows), inside the deadline.
  **The walker is iterative (or depth-capped) and detects cycles**, so a deep or self-referencing
  value cannot overflow the STA thread's stack. As built (`Query/QueryResultWalker.cs`): depth-capped
  at 32 levels (JSON readers on the way refuse 64 with the result's envelope); objects (anonymous
  types, `Kit`'s records, `KeyValuePair`) keep their C# property names in declaration order;
  dictionaries are objects in their own order, or `[{Key, Value}]` when a key is not a scalar or
  two keys read the same; groupings are `{Key, Items}`; tuples are arrays; enums are names; NaN and
  infinities are strings; a regex match is its text; a value past about 4 million characters of
  JSON, nested deeper, containing itself, or of another type (a delegate, an exception, a `Regex`,
  a plain `object`) is `query_failed` saying where (`value[2].Missing`) and what to return
  instead. The result is `{ok, summary, value}`; a top-level list over the cap is cut to its first
  items (the summary says so) and the whole value is in `fullResultPath`; any other value over the
  cap is reduced by the bridge to its summary and a `fullResultPath` it writes (§7.1). No reflection-based serializer options are shared
  across jobs, so nothing keeps a collectible context alive. `AppContext`
  `REGEX_DEFAULT_MATCH_TIMEOUT` is 2 s. A job cancelled while its query ran ends `cancelled` even
  if the query caught the cancellation (the runner checks the token after materialising).
- **Stack (decided 2026-11-18):** the worker's STA thread is created with a 256 MiB stack reserve
  (`ThreadStacks.StaThreadBytes`, shared with the compiler thread's `ThreadStacks.QueryCompilerBytes`;
  reserved address space, committed only as used), so deep but finite recursion in a query works.
  Unbounded recursion is treated like D§11.1's tight loop: the stack overflow ends the worker, the
  bridge restarts it, and the agent gets an error that says the query probably overflowed the stack
  (the bridge words it, from a worker exit with `STATUS_STACK_OVERFLOW`, 0xC00000FD, during a query).

## 9. Knowledge (read-only, schema-1 package)

- **Package:** the dev install script builds, through `tools/build-knowledge-package.ps1`, the SW-Macro-Database package from the commit in
  `knowledge.pin` (98 entries today; the v1.0.0 release has 77): `git -c core.autocrlf=false -c core.eol=lf archive <sha>` (plain `git archive`
  applies the working-tree CRLF conversion of a clone with `core.autocrlf=true`) from a dedicated
  clone the script keeps at `<data root>\cache\SW-Macro-Database\` (fetched from GitHub), into a
  clean temporary folder, then that repo's
  `tools/build_package.py --version 0.0.0+<short-sha> --out <tmp>` with Windows Python 3.12 (the
  script's `-Python` switch names another), and extracts the zip into a staging folder beside
  `skills\` on the same volume (`<data root>\skills.staging\`), moving it to
  `<data root>\skills\0.0.0+<short-sha>\` only when complete, so a reader of `skills\` never sees a
  partial package. Moves are single directory renames (`[System.IO.Directory]::Move`; Windows
  PowerShell's `Move-Item` falls back to moving files one by one). Without `-Force` the script
  never replaces a folder of that name holding anything else; with it, the old package is renamed
  aside, put back if the new one cannot be renamed in, and deleted only once the new one is in place. The short sha is the commit's first 7 hex digits; the bridge compiles the pin
  in and opens the folder of that name, and answers `not_found` (saying why) while it is missing
  or its `package.json` names another version. No digest checks or updates until Phase C.
- **Index:** at bridge start, if missing, build `<data root>\index\<version>.db` (outside the
  package folder, which stays byte-identical; D§5 is corrected to say so) with Microsoft.Data.Sqlite,
  into a temporary file in `index\` that replaces the index only when complete (temporary files
  left by an interrupted build are swept first; if the replace fails and the file there is a
  current index, that one is used). An index of another format (`PRAGMA user_version`) or row
  count is rebuilt too:

  ```sql
  CREATE VIRTUAL TABLE entries USING fts5(id UNINDEXED, title, answers, keywords, api, body);
  CREATE VIRTUAL TABLE gotchas USING fts5(number UNINDEXED, title, body);
  SELECT id, bm25(entries, 0, 8.0, 6.0, 4.0, 4.0, 1.0) AS r FROM entries WHERE entries MATCH $q ORDER BY r LIMIT $k;
  ```

  `keywords` and `api` arrays are joined with spaces. **Query text:** split on whitespace and
  punctuation the same way the `unicode61` tokenizer does (`_` and `.` separate tokens), drop empty
  tokens and tokens that repeat an earlier one ignoring case, wrap each in double quotes (doubling
  any quote inside) with a trailing `*`, join with ` OR `. Quoting keeps `AND`, `OR`, `NOT`, `NEAR`
  as plain words. No tokens: return an empty list without querying. These weights move to the
  package's `search.sql` in v2.0.0. (A short English stopword list dropped before the join was
  measured on 2026-11-18 and changed nothing: 30 of 30 on the first questions set, 24 of 30 on the
  set with natural rewrites, with or without it; it is not used.)
- `db_entry` returns the entry file; `scripts_list` reads `scripts/*/script.json`.
- **`api_status` parsing `API-LEDGER.md`** (normalise CRLF first): `##` headings are section names
  (they are not always interfaces: "Geometry interrogation", "INote, IAnnotation and ICenterMark");
  table rows split on `|` not preceded by `\`, with `\|` unescaped; the header row names the
  columns (`Member`, `Status`, `Purpose`, and `On` where present). A cell can hold several
  backticked members and qualifiers; every backticked identifier in the Member cell is indexed.
  Matching: the query's member name (with or without `Interface.`) equals an indexed identifier's
  member part, case-insensitively; whole-identifier match, not substring.
- **`gotchas_for`** splits `GOTCHAS.md` on `## N. Title` headings. `members`: gotchas whose text has
  the member as a whole backticked identifier or `Interface.Member` (not a substring, so `Name` does
  not match everything). `topic`: the `gotchas` table, same query building, ranked by
  `bm25(gotchas, 0, 8.0, 1.0)` (the title weighs as the entries' title does against their body),
  best 5. `topic: "always"`
  returns `not_found` with "the always-list arrives with package v2".

## 10. Plugin and dev install

**Plugin** (`plugin/`), generated into two local marketplaces, `<data root>\plugin\windows\` and
`…\plugin\wsl\`, each:

```
.claude-plugin/marketplace.json   {"name":"sw-agent-local","owner":{"name":"SW-Agent"},"plugins":[{"name":"sw-agent","source":"./sw-agent"}]}
sw-agent/.claude-plugin/plugin.json   {"name":"sw-agent","version":"<bridge version>"}
sw-agent/.mcp.json                {"mcpServers":{"swagent":…}}: the shim with --caller windows, or sh -c 'exec "$HOME/.local/bin/sw-agent-shim"'
sw-agent/hooks/hooks.json         PreToolUse, matcher "Read|Edit|MultiEdit|Write|NotebookEdit|Grep" → the deny check, in exec form
                                  (command plus args, no shell), timeout 30 s:
                                  Windows build: command "<data root>\\bin\\SwAgent.Shim.exe", args ["--deny-check"];
                                  WSL build: command "sh", args ["${CLAUDE_PLUGIN_ROOT}/hooks/deny-check.sh"]
sw-agent/hooks/deny-check.sh      WSL build only: src/SwAgent.Shim/wsl/sw-agent-deny-check.sh, filled in
sw-agent/skills/sw-agent/SKILL.md stub: start with sw_status; sw_query for reads; db_* first; calls self-contained; on pending poll sw_change
```

**Source layout, as built:** `plugin/common/` (the marketplace, `plugin.json` and the skill) and one
overlay per build, `plugin/windows/` and `plugin/wsl/` (`.mcp.json` and `hooks/hooks.json`). The dev
install copies `common` plus the overlay and fills in the marketplace name, the plugin version (the
published bridge's product version), the Windows shim path and a test instance's `--instance`.
`SwAgent.Shim.Tests` (`PluginTests`) checks the source: both matchers name exactly the tools the
deny check reads, as a plain list; exec form; no `onFailure`; server key `swagent`; the names that make
the tool prefix `mcp__plugin_sw-agent_swagent__`.

**Checked against the Claude Code documentation on 2026-11-18** (code.claude.com/docs: plugins
reference, plugin loading, CLI reference, hooks, MCP; Claude Code 2.1.293 on Windows, 2.1.327 in
WSL). Where it differs from the earlier text, the documentation was followed:

- **Exec-form hooks.** A hook `command` without `args` runs through a shell: `sh -c` on Linux, but on
  Windows Git Bash, or PowerShell when Git Bash is missing, so the Windows command line would be
  re-read by whichever shell the machine has. With `args` the executable is spawned directly with
  that argument vector on every platform (the documented way to pass a path, spaces included).
  Both builds use it.
- **Hook timeout 30 s.** The default for a command hook is 600 s; a hung check would hold a Read for
  ten minutes. A timed-out hook renders no decision (the call goes ahead), the same as a hook that
  cannot start, which is the no-`onFailure` choice below.
- **`.mcp.json`** wraps the servers in `mcpServers` (the documented form; a bare map is accepted too).
- **No `claude plugin update` after a regeneration** (answers the D§14.3 "needs verification"): a
  plugin whose marketplace was added from a local folder, with a relative `source`, is **loaded in
  place** from that folder, not copied into Claude Code's cache, at every session start (or
  `/reload-plugins`), whatever its `version` says. Rewriting `<data root>\plugin\…` therefore reaches
  the next session on its own, and there are no plugin updates to turn on (D§14.5). The version is
  kept for display and diagnosis.
- **`claude plugin marketplace add`** also declares the marketplace in the user's settings
  (`extraKnownMarketplaces`); the dev install still never edits Claude Code's files itself.
- **`CLAUDE_CONFIG_DIR`** moves Claude Code's whole configuration (settings, plugins); the dev
  install's `-ClaudeConfigDir`/`-WslClaudeConfigDir` use it to register into scratch
  configurations for tests.

**Deny check:** reads the hook's JSON on stdin, takes `tool_input.file_path` (Read, Write, Edit,
MultiEdit), `notebook_path` (NotebookEdit) and `path` (Grep; a Grep without one searches the
working folder and is allowed), and
denies when one names a `.sldprt`, `.sldasm` or `.slddrw` file **ignoring case**: it prints
`{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"…"}}`
and exits 0. (The reason was "SolidWorks files are binary; use the sw_* tools"; since issue #8 it names the
alternatives: Glob or `ls` for existence, `sw_references` for references, the `sw_*` tools for content.
`DenyCheck.DenyJson` holds the text.) Windows build: the shim's `--deny-check` mode (the one mode that needs no `--caller`).
It reads the input as a stream with no size limit, keeping only those fields; judges a path as
Windows opens it (`Path.GetFullPath` unless `\\?\`, a stream suffix such as `::$DATA` dropped,
`/mnt/<d>/…` and `/<d>/…` also as `<D>:\…`, and for a file that exists its long name, so an 8.3
alias, and a link's final target); and **fails closed**: when it cannot decide for a file tool (or a
tool it cannot name) it exits 2 with the reason on stderr, which blocks the call. A catch-all makes
any unexpected failure (a lone surrogate escape in the input, a stdout that cannot be written) a
block too, never a crash: a crashed hook is a non-blocking error to Claude Code.
WSL build: `src/SwAgent.Shim/wsl/sw-agent-deny-check.sh`, a template filled in like the launcher
(§11; the shim's path from `wslpath -u`, so the automount root is honoured). It hands stdin to the
Windows shim's `--deny-check` through interop and passes its answer on (exit 0 or 2). When the
shim cannot run (missing, interop off, any other exit) it falls back to a case-insensitive
extension match on the path fields with `grep -E` (no `jq` dependency), so SolidWorks paths are
still denied by name, and says so on stderr. `tools/test-wsl-launcher.sh` checks it with a
stand-in shim.

**No `onFailure: "block"` on the hook** (decided 2026-11-18). A hook command that cannot start
(a missing or half-updated exe, interop off) would then block every Read, Edit, Write and Grep in
every project, not only SolidWorks files. The deny check guards a cooperative agent against
mistakes (D§2), not a hostile one, and the check itself fails closed whenever it runs: the shim
blocks when it cannot decide, and the WSL script falls back to the extension check.

**`tools/dev-install.ps1`** (run on Windows, Windows PowerShell 5.1 or PowerShell 7; safe to re-run):
1. Stop a running bridge (its Quit path) and wait for it to exit.
2. Create the data root `%LOCALAPPDATA%\SwAgentData\` (D§5).
3. `dotnet publish` bridge, worker (self-contained, not trimmed) and shim (AOT) into
   `%LOCALAPPDATA%\SwAgent\app\`. Copy the shim to `<data root>\bin\SwAgent.Shim.exe` by rename-swap:
   rename a running copy aside, write the new one, delete old copies that are no longer locked.
4. Build and extract the knowledge package (§9).
5. Register the `HKCU\…\Run` entry; start the bridge **detached** (`Start-Process`, no inherited
   console), never as a child of a WSL-launched shell.
6. Generate both plugin marketplaces; run `claude plugin marketplace add` and `claude plugin install`
   on Windows, and inside each chosen WSL distro through `wsl.exe -d <distro> -- bash -lc`, locating
   `claude` as D§14.5 describes. Write the WSL launcher (§11) with the data root's WSL path from
   `wslpath -u`.

**As built (build step 8, 2026-11-18)**, with these decisions:

- **Order.** First a check of everything the install would replace (the app folder, its staging
  folder, the two marketplaces, and each distro's launcher through the WSL helper's
  `check-launcher`), so an install that would be refused stops before any work. Then everything is
  published into `%LOCALAPPDATA%\SwAgent\app.staging\`, so a failed build leaves a running bridge
  alone; then the bridge is stopped and the staged app is swapped in by directory renames (the old
  folder renamed aside, put back if the new one cannot be renamed in, then deleted). The staging
  folder is removed when that part ends, whether it succeeded or failed.
- **Stopping the bridge.** The bridge has no remote quit yet, so the script detects it by its mutex
  (`Local\SwAgent.Bridge.<SID>[-<instance>]`), asks the user to **Quit** from the tray and waits
  (`-QuitTimeoutSeconds`, default 300); it stops, having installed nothing, if the bridge or any
  process from the app folder still runs. An automatic stop needs a quit request the bridge
  listens for (open item for the bridge).
- **Not started by default** (decided: a starting bridge attaches its worker to a running
  SolidWorks, perhaps the user's, and every SolidWorks run needs the user's consent). The Run entry
  (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, value `SwAgent`) starts it at the next
  logon; `-Start` starts it now with `Start-Process`.
- **The worker in its own folder** (decided 2026-11-18, after review): the bridge is published into
  `app\` and the worker into `app\worker\`, each self-contained with its own runtime set; the bridge
  starts `<bridge folder>\worker\SwAgent.Host.exe`. (Publishing both into one folder made them share
  runtime files that differ: the worker, on the base framework, has the base runtime's facades of
  `Microsoft.VisualBasic.dll`, `System.Drawing.dll` and `WindowsBase.dll`, the WPF bridge the
  desktop framework's.) `SwAgent.Kit.xml` comes with the worker's publish (Kit's documentation
  file) and is copied beside the bridge, where `kit_help` reads it. Checked 2026-11-18 with no
  SolidWorks running: a devtest bridge from the dev install started `app\worker\SwAgent.Host.exe`,
  which reported ready in `NoSolidWorks`, and answered `sw_status` and `db_search` through the shim.
- **The shim without the MSVC linker** (decided): Native AOT links with the MSVC linker, which needs
  Visual Studio or its Build Tools with "Desktop development with C++" (the script asks
  `vswhere` as the ILCompiler package does). Without it the script publishes the shim
  self-contained, single-file and ReadyToRun (`-p:PublishAot=false`), with a warning: the same
  code and behaviour, a slower start (about 60 ms per deny check measured on the development
  machine, Debug build). `-RequireAot` makes the missing linker an error. CI's AOT publish keeps
  the AOT build honest.
- **Knowledge:** `build-knowledge-package.ps1` with `-Clone <data root>\cache\SW-Macro-Database`,
  `-SkillsDir <data root>\skills`; `-Python` passes through (the development machine has no `py`
  launcher: `-Python python`), `-ForceKnowledge` passes `-Force`.
- **WSL.** The distros are `-WslDistro`, or the default distro (from the registry; `-SkipWsl` for
  none). Commands run with `wsl.exe -d <distro> --exec` (no Linux shell re-reads the arguments) and
  `WSL_UTF8=1`. The data root's WSL path comes from each distro's `wslpath -u`. `tools/dev-install-wsl.sh`
  is copied to `<data root>\cache\dev-install\` and run inside the distro: it installs the launcher
  (filled in by the PowerShell side, LF, no BOM, `'` written `'\''`) as `~/.local/bin/sw-agent-shim`
  (mode 755, replacing only an SW-Agent launcher), locates `claude` as D§14.5 says (the user's login
  shell, then an interactive one, then bash, then `~/.local/bin`, `~/.claude/local`, npm and nvm
  folders) and runs it. One WSL marketplace serves every distro, so its `deny-check.sh` names the
  shim by the first distro's path; a distro whose automount root gives another path gets a warning
  (its hook falls back to the extension check).
- **Registration, each side:** `claude plugin validate` on the marketplace and the plugin folder,
  `claude plugin marketplace add <folder> --scope user` (a marketplace of that name listed from
  another folder is removed and added again), `claude plugin install sw-agent@sw-agent-local --scope
  user`, then `claude plugin list --json` must show it loading without errors (a disabled plugin is
  reported, not re-enabled). A side without `claude` (Windows-native Claude Code is not installed on
  the development machine's PATH; the script also looks in `%USERPROFILE%\.local\bin` and npm) is a
  warning, not a failure. `-SkipWindowsClaude` skips the Windows side.
- **Ownership.** Every folder the script creates (the app, staging folders, the two marketplaces)
  carries a `.sw-agent-dev-install` marker; a folder in the way without one stops the install, so it
  never deletes or replaces what it did not create. A launcher is replaced only when it is an
  SW-Agent launcher. The data root itself is never removed.
- **Checked without SolidWorks or an install:** the safety helpers live in `tools/lib/install.ps1`;
  `tools/test-dev-install.ps1 -ScratchRoot <new folder>` (Windows PowerShell 5.1, in the style of the
  knowledge harness) checks refusing unowned folders, the swap's put-back with a file held open,
  the shim's rename-swap with the old shim running, idempotent re-runs, argument quoting
  (`CommandLineToArgvW` round trips: empty, spaces, trailing `\`, embedded `"`), the JSON writer and
  the WSL template fill. `tools/test-wsl-launcher.sh` checks the WSL helper's launcher install and
  its refusal of a foreign file.
- **Test instances** (`-Instance <name>`, §2; the name checked case-sensitively, as `InstanceName`): a Debug build (Release refuses `--instance`), data root
  `SwAgentData-<name>`, app `%LOCALAPPDATA%\SwAgent-<name>\app\`, marketplace `sw-agent-local-<name>`,
  launcher `sw-agent-shim-<name>` (the launcher passes its own arguments on, §11, so the WSL entry
  adds `--instance <name>`), no Run entry, and registration only into the scratch configurations
  given with `-ClaudeConfigDir` and `-WslClaudeConfigDir` (`CLAUDE_CONFIG_DIR`), never the real ones.
- **Acceptance 11:** `tools/test-deny-hook.ps1 [-Instance <name>]` runs the installed hooks as Claude
  Code runs them (the `hooks.json` entry whose matcher names the tool, its command and args,
  `${CLAUDE_PLUGIN_ROOT}` filled in, the WSL one inside the distro, the hook JSON on stdin) for
  Read, Edit and Write of `part.sldprt` and `PART.SLDPRT` (Windows paths; in WSL under `/tmp` and
  `/mnt/c`), expecting a deny, plus two other-extension controls expecting an allow.

## 11. Shim

- Native AOT, `win-x64`. Modes: `--caller wsl --distro <name> --automount <root>`, `--caller
  windows`, `--deny-check`. Anything else prints usage and exits 2.
- **Session id:** a GUID generated at start.
- **Connect once at start** to `\\.\pipe\SwAgent-<user SID>` (SID from the process token) with a
  2 s timeout. Then the **handshake** (the shim waits at most 5 s for the reply, else no-bridge mode):
  - shim → bridge, one JSON line ending `\n`:
    `{"role":"agent","protocol":1,"client":"0.1.0","caller":"wsl","distro":"Ubuntu","automount":"/mnt","sessionId":"…"}`;
  - bridge → shim, one JSON line: `{"ok":true}` or `{"ok":false,"reason":"…"}`.

  The bridge reads the hello **byte by byte up to `\n`** (never through a buffered reader, which
  would swallow the start of `initialize`), answers, then hands the raw pipe stream to the MCP SDK's
  stream transport. On `ok:false` the shim falls back to no-bridge mode with the reason.
- **Relay:** after the handshake, stdin ↔ pipe ↔ stdout byte for byte. If the pipe drops, the shim
  exits, so `/mcp` → reconnect starts a fresh one. Exits when stdin closes.
- **No-bridge mode** (no pipe, or refused): the shim is a minimal MCP server on stdio
  (newline-delimited JSON-RPC 2.0):
  - `initialize`: `protocolVersion` = the client's requested version if it is one the bridge
    supports (a list compiled in), else the newest one; `capabilities`: `{"tools":{}}` only;
    `serverInfo`; `instructions`: "SW-Agent is not running. Start it, then /mcp → reconnect." (when
    the bridge refused the session or could not be reached, the instructions name that reason
    instead, as the tool results do);
  - `ping` → `{}`; notifications are ignored; unknown methods → error -32601; JSON-RPC batches
    only when 2025-03-26 (the one version that has them) was negotiated, else -32600;
  - `tools/list` → the embedded list (below);
  - `tools/call` → a `CallToolResult` with `isError: true` and text
    `{"ok":false,"summary":"…","error":{"code":"bridge_unavailable","message":"…"}}`.
- **Embedded tool list:** `src/Shared/mcp-tools.json`, a `tools/list` result, is the single source
  of truth for the tool definitions; the shim embeds it as a resource. The bridge has
  `--dump-tools <file>`, which writes its `tools/list` result and exits before taking the mutex or
  starting the tray or worker; `SwAgent.Bridge.Tests` runs it and fails on any difference from the
  shared file, so the list cannot drift (the comparison is skipped until build step 5 adds the
  switch). The `sw_query` description in the dump is the fixed text, not one built from an
  installed `SwAgent.Kit.xml`. (Build step 6 chose this over the shim build running the bridge:
  no build-order dependency and no WPF exe run at build time.)
- **MCP protocol versions** the no-bridge `initialize` accepts: those the pinned SDK accepts through
  the `initialize` handshake (SDK 2.4.0: 2024-11-05, 2025-03-26, 2025-06-18, 2025-11-25; newest
  2025-11-25). The SDK's 2026-07-28 revision has no `initialize`; its `server/discover` gets -32601.
- **Hand-written server, not the SDK:** the SDK's Core package is Native AOT compatible
  (`IsAotCompatible`), but the no-bridge mode serves one fixed list and one fixed answer, so the
  shim implements those four methods on `JsonDocument`/`Utf8JsonWriter` and stays free of the
  SDK's hosting, logging and AI-abstraction dependencies.
- **WSL launcher** `~/.local/bin/sw-agent-shim`, written by the dev install script:

  ```sh
  #!/bin/sh
  root=$(awk -F= '
    /^[[:space:]]*\[/ { sec = tolower($0); next }
    sec ~ /\[automount\]/ && $1 ~ /^[[:space:]]*root[[:space:]]*$/ {
      v = $2; sub(/[[:space:]]*#.*/, "", v); gsub(/^[[:space:]"]+|[[:space:]"]+$/, "", v); print v }' /etc/wsl.conf 2>/dev/null | tail -n1)
  root=${root:-/mnt}; root=${root%/}; root=${root:-/}
  distro=${WSL_DISTRO_NAME:-}
  [ -n "$distro" ] || distro=$(wslpath -w / | sed -n …)   # \\wsl.localhost\<distro>\ or \\wsl$\<distro>\
  exec '<data root WSL path>/bin/SwAgent.Shim.exe' --caller wsl --distro "$distro" --automount "$root" "$@"
  ```

  The template is `src/SwAgent.Shim/wsl/sw-agent-shim.sh` (published beside the shim), with
  `@DATA_ROOT_WSL@` for the path; the path is single-quoted, so the install script writes each `'`
  in it as `'\''`, and writes the file LF, without a BOM. `root=${root:-/}` keeps an automount
  root of `/` (which `${root%/}` empties). Arguments given to the launcher follow the caller's (`"$@"`,
added in build step 8: a test instance's WSL entry passes `--instance <name>`, §10).
`tools/test-wsl-launcher.sh` checks it (CI runs it).

## 12. Timing log

One JSON line per call to `<data root>\logs\timing-<date>.jsonl`: time, session, tool, job id, queue
wait, compile, SolidWorks, serialise and total milliseconds, result characters, outcome.
`SwAgent.Smoke --timing-report` prints per-tool medians and the slowest calls.

## 13. Tests

- **Unit (CI):** path translation for every D§9 form both ways (including canonical identity:
  case, `subst` drives, junctions, mapped drive ↔ UNC); message round-trips and frame limits; the
  shape check and every rejected construct, by name; allowlist cases (`"x".GetType()`, a LINQ query
  clause, `foreach` over an allowed type and over a `Kit.Read` result, a `GroupBy` reading `.Key`, an
  `extern` local function, a lambda calling a disallowed member); compilation cache and unloading; FTS query building (`OR`, quotes, empty, underscores);
  ledger and gotcha parsing against the pinned package (escaped pipes, multi-member cells, the
  `On` column, CRLF).
- **End to end without SolidWorks (developer machine, not CI: the worker needs the interop):**
  `tests/SwAgent.EndToEnd.Tests` starts the real Debug bridge with `--instance` and the real worker
  in `worker\` under it, and calls `sw_query` over an MCP session: a query that does not touch
  SolidWorks succeeds, one that calls `Kit.Read` gets `sw_not_running`, compile errors and refused
  members come back named, a long list is cut with the whole value in a file; and the compile
  server is the worker's child and ends when the bridge is killed, and a headless bridge stops
  cleanly with its worker. Its bridges run with `--test-headless` (no tray icon), with
  `--sw-pid <the test process>` (the worker can attach to nothing, even a SolidWorks started
  mid-run) and in a kill-on-close job of the test process. It skips when any SolidWorks runs,
  checked before each test; the shared bridge is stopped if one has appeared.
- **`SwAgent.Smoke` (SolidWorks 2026 it starts itself, §2):** builds fixtures through the API (as the
  spike harness, including a heavy part and the older-version part saved by 2024, to check whether
  closing it in 2026 raises GOTCHAS §22's box and that the tray message then says so), then runs every tool through
  a real bridge and shim, and the kill, cap, recovery and replay cases. `--acceptance` runs §14 in
  order and prints a pass/fail table.
- **Questions file** `tests/knowledge-questions.json`: at least 20 questions an agent would ask, each
  with the entry id expected in the top 5, many worded as an agent or an error message would put
  them rather than in the entry's own words. Natural questions the ranking misses go to
  `tests/knowledge-questions-hard.json`, reported as a metric, not gating: each is a keyword gap to
  fix in SW-Macro-Database.
- **Through Claude Code:** `claude -p` in WSL and in Windows, with the plugin installed and
  `--allowedTools "mcp__plugin_sw-agent_swagent__*"`, asked to call each tool; the run's JSON output
  is kept as evidence.

## 14. Acceptance

From D§19 Phase A, with how each is checked:

1. Claude Code from WSL **and** Windows-native lists and calls every Phase A tool (`claude -p` runs).
2. Each tool has a passing `SwAgent.Smoke` test against SolidWorks 2026.
3. The D§11.1 example runs; every rejected construct is rejected by name (unit tests).
   `while(true){}` ends at its deadline and the next query runs; a second session is unaffected
   (§5.3). `sw_cancel` on a running query stops it.
4. A read of a closed file leaves no hidden document (open documents and `DocumentVisible` equal
   before and after).
5. Killing the worker inside a hidden open of the fixture assembly (`--test-delay-open` holds the
   open so the kill lands inside it) leaves `DocumentVisible` restored and no hidden document, its
   references included, after replay. Ending `left_open` is a failure of this item: spike 1 took the
   preferred outcome.
6. A worker that crashes at start (`--test-crash-at-start`) stops after the first start and three
   restarts (D§7.4) with the tray error, and **Retry** starts it again.
7. A document that takes minutes to open (`--test-delay-open`) returns `pending` and completes; a
   synthetic 3-minute job (`--test-sleep-job`) completes under a client with a 60 s tool timeout.
8. With no bridge running, a session starts, lists the tools and gets `bridge_unavailable`.
9. Every question in the questions file finds its entry in the top 5 of `db_search`.
10. Worker memory is flat: the managed heap after a forced full GC at query 1,000 is within 10% of
    the same measure at query 300 (the cache is full by then).
11. `Read`, `Edit` and `Write` of `part.sldprt` and `PART.SLDPRT` are denied by the hook, on both
    sides.
12. Every path form of D§9 round-trips (unit tests).
13. With two SolidWorks 2026 instances started by the test, and **no other SolidWorks running** (the
    test refuses otherwise, since it runs without `--sw-pid`), the D§7.2 ordering picks the one with
    an active document.
14. The public releases-only repo exists, and the v0 `Kit` reference assembly (`Kit.Read`, its
    types, `SwPath`, `CallerContext`, `ScriptContext`) and the script-wrapper template are published
    there as a release `kit-v0.1.0` with assets `SwAgent.Kit.Reference-0.1.0.zip` and
    `script-wrapper-0.1.0.cs` (the names SW-Macro-Database's `kit.version` and CI will pin).
15. A read tool given a part, an assembly or a drawing under `\\wsl.localhost\…`, under `\\wsl$\…`,
    or as `/home/…` from a WSL caller returns `invalid_argument` naming the path; so does an
    `sw_query` that passes such a path to `Kit.Read`; and in both cases SolidWorks' open documents
    are unchanged (part of the gate-enabling change).

**Known limits while the gate was closed** (until the gate-enabling change of 2026-11-18; they no
longer apply, and are kept for the record): in item 3, `while(true){}` did not end at its deadline,
since a loop that never calls `Kit` never sees the cancel; it held the worker, so every other
SolidWorks call answered `sw_busy` naming it, until the user quit SW-Agent from the tray (knowledge
tools kept answering). A query that does call `Kit` stopped at the cancel and ended `timeout`.
Item 5 (kill inside a hidden open, then replay) could not run until the gate opened.

## 15. Build order

Each step is one or more PRs, reviewed before merge; `main` stays green.

1. Interop decision (§1); solution skeleton, `Directory.Build.props`, CI.
2. `SwAgent.Core` and `SwAgent.Kit`'s types: paths, `SwPath`, messages, error codes, `IKitRuntime`.
3. Worker: STA runner with pump, connection and message filter, `Kit.Read`, `HiddenDoc` with the
   journal (kill and replay code merges disabled and is switched on by the gate-enabling change,
   see the gate).
4. Query shape check, analyzer and compiler.
5. Bridge: pipe server and handshake, MCP sessions, jobs, worker lifecycle and recovery states,
   tools, timing log, `--dump-tools`.
6. Shim (embeds the bridge's tool list) and the WSL launcher.
7. Knowledge tools and the index.
8. Plugin, deny check and `dev-install.ps1`.
9. Public releases-only repo `MoZ200701/SW-Agent-Releases` (creating a public repo is outward-facing:
   **ask the user first**); publish the v0 `Kit` reference assembly and wrapper template (§14 item 14).
10. `SwAgent.Smoke --acceptance`; fix until §14 passes.
