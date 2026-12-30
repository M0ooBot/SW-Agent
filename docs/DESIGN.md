# SW-Agent design

Status: **build spec**, 2026-11-19. This document is the overview; each phase has its own spec
under `SPEC/` (`00-phase0-spikes.md`, `01-phaseA-thin-slice.md`, …), in the style of SW File
Manager's `SPEC/`.

The [agent-directed writes proposal](../SPEC/06-agent-directed-writes.md) describes the proposed
default for agent-authored operations and how clients can request a verified recovery guarantee.

## 1. What SW-Agent is

A Windows tray app, the **bridge**, through which AI coding agents (Claude Code, Codex) work with a
running SolidWorks. Agents reach it as an MCP server through a small **shim** executable. The
bridge supervises a disposable **worker** process that holds the SolidWorks COM connection and runs
all agent-written code. It gives agents three things they lack today:

1. **Fewer, bigger steps.** A read-only query tool and a helper library, so a task is one or two
   tool calls instead of fifteen. This is the main fix for both token use and wall-clock time.
2. **Cheap knowledge lookups.** Search tools over the SW-Macro-Database package, so an agent reads
   a few rows instead of ~60k tokens of manifest, gotchas and entries.
3. **Safe writes.** One change gate (preflight → confirm if risky → backup → act → verify →
   report) for closed files and for open documents, with a record and a way back for every change.
   Its confirmation dialog belongs to the bridge, so an agent's permission mode cannot answer it.
   The gate protects against an agent's mistakes, not against an agent set on avoiding it (§2).

### Goals

- Token-efficient: results are terse by default; agents pull detail only when they ask.
- Fast: the worker stays attached; no process start, attach or import per call; fast SolidWorks
  patterns are the default, not something each script rediscovers (§13).
- Engine-neutral: everything is plain MCP, so Claude Code and Codex get the same tools.
- Safe on real files and on the user's open documents: gate, backups, verification, undo.
- Robust: a stuck call, a SolidWorks dialog or a crashed worker never takes the bridge or the
  other sessions down, and never leaves SolidWorks in a changed state without a record.

### Non-goals

- A terminal emulator or chat UI. The front end is WezTerm with a Lua profile (§14).
- The Claude Agent SDK. Its terms forbid offering claude.ai sign-in in third-party products; agents
  are the user's own installed CLIs.
- A file index, where-used graph or criticality data. Those stay in SW File Manager (§16).
- A security boundary against a hostile agent (§2).

### In the Engineering Harness (decided 2026-11-19)

SW-Agent is the core CAD server of the [Engineering-Harness](https://github.com/M0ooBot/Engineering-Harness)
stack (its `CHARTER.md`, Part 1b), whose direction the user settled on 2026-11-18. The proposal
that carried it here is `docs/HANDOFF-SIM-SERVER-AND-CLIENTS.md` (merged 2026-11-19); this section
and the places it names record what this repo took from it.

- **SW-Agent owns every SolidWorks session** (CHARTER A3): the user's own, and later a hidden
  **study instance** the bridge starts to rebuild and export CAD variants. Other MCP
  servers of the stack (SW-Agent-Sim, Plane-Builder, Plane Slicer, Systems) never attach to
  SolidWorks themselves; they are **bridge clients**, so there is one change gate. The core is
  therefore built **per instance slot** (§4.1) from Phase B on, with only the user's slot active
  until Phase E3 adds the study slot and the client interface (§19).
- **Claude Code and Codex** use the same MCP tools on Windows and WSL (§6.3, §14.5). The bridge
  and worker enforce the change gate for both clients. Local plugins add client-specific setup,
  the shared SW-Agent skill, and guards for generic tool access to SolidWorks files.
- **Agent instructions live in `AGENTS.md`**; `CLAUDE.md` is the single line `@AGENTS.md` (A1c,
  done 2026-11-19).
- **Results** follow §10.1, which the harness adopted as its shared format (C4). Its `checked` /
  `notChecked` lists (C1) are adopted in Phase E1's verify report once the harness settles their
  names; read results do not carry them.
- **Units and frame.** Every length SW-Agent hands out states its unit (SolidWorks' API gives
  metres; the harness works in mm), and positions are in the SolidWorks frame measured from the
  plane's fixed datum (OQ-F3, OQ-H8). No `Kit` read returns geometry yet; the phase that adds one
  (positions and mates for Systems) specifies both, and how the datum is declared (§20 item 7).
- **Re-check works on a copy** taken from the user's open session, including unsaved edits.
  Sim receives an immutable STEP snapshot and geometry manifest. When a variant requires CAD
  changes, the study instance rebuilds and exports a self-contained copy. Original files stay in
  the user's session (OQ-C2). Sim runs CFD in headless OpenFOAM.
  [Sim D27](https://github.com/M0ooBot/SW-Agent-Sim/blob/2e3a35d4fd5b60efca88e5741b9b7fe7d7fd353d/DESIGN.md#L547-L568).

## 2. Threat model

The gate guards a **cooperative agent against mistakes**. It is not a sandbox:

- An agent with a shell can drive SolidWorks COM directly (pywin32, cscript) without the bridge.
- Snippets and packaged scripts run in the worker with full trust: raw `ISldWorks`, `System.IO`.
- Verification compares a defined watch set (§8.2). A `System.IO` write outside it is not caught.
- Only `sw_query` is enforced read-only (§11.1).

Mitigations, none of them a hard block on a determined agent:

- The `sw-agent` skill says never to drive COM outside the bridge.
- A plugin `PreToolUse` hook on the shell tools reads the command, and a local script it runs
  (`python`/`py`, `cscript`/`wscript`, `powershell -File`, or a script run directly; read-only,
  the first 256 K characters, local files only, failing open; every symbolic link or junction
  along its path is resolved one hop at a time and must stay local before anything is opened), for direct SolidWorks COM. It adds context
  for the agent in two tiers:
  - **Raw-COM write calls** (`EditSketch`, `AddDimension2`, `ChangeSketchPlane`,
    `InsertRefPlane`, `FeatureManager` feature and `Insert…` calls, `EditRebuild3`,
    `ForceRebuild3`, `Save3`, `SaveAs…`, suppression and reference edits): a specific warning
    every time. Editing a document an open assembly references through raw COM can lock the
    assembly in rollback state and crash SolidWorks, losing the user's work (issue #12); the
    warning points to `sw_status.writeCapabilities` and the agent-v1 route, or says to ask the
    user. It cites no SW-Macro-Database gotcha number until that gotcha is in the installed package.
  - **Other direct COM** (`win32com`, `GetActiveObject`, `SldWorks.Application`, `cscript` on a
    SolidWorks script): a generic reminder at most once per agent session (an empty marker per
    session under `hook-sessions\`, the newest 256 kept), and never in a project whose folder or
    a folder above it holds a `.sw-agent-native-com` file: the documented opt-out where the user
    has authorized native COM. The write warning still applies there.

  Commands that only read or print text (`grep`, `rg`, `sed -n`, `cat`, `head`, `git grep`,
  `git show`, `Select-String`, `Get-Content` and the like, in pipelines of their own), and `git`
  or `gh` whose arguments are text (a commit message; not `git bisect run`, `rebase -x` or
  `submodule foreach`, which run commands), are never automation, whatever COM names
  they mention; one that writes a script file (`printf … > edit.py`) is. Member names are matched
  ignoring case, as late binding accepts them; names other libraries share (`SaveAs`, `Insert…`,
  `Feature…`) count only in text that also names SolidWorks. The hook never denies: it cannot know whether the
  target document is referenced by an open assembly, or which SolidWorks a script reaches, and
  legitimate native development (pywin32 in SW-Macro-Database, a disposable test session) keeps
  the original permission flow. Each advisory shown writes flag metadata under
  `logs/direct-com`, which the monitor and the `--timing-report` command count.
- A plugin `PreToolUse` hook denies the file tools (`Read`, `Edit`, `MultiEdit`, `Write`,
  `NotebookEdit`, `Grep`) on `.sldprt/.sldasm/.slddrw`. None of them is metadata-only, so all
  are denied; the reason points to Glob or `ls` for existence, `sw_references` (or
  `Kit.Read.References`, whose rows carry `Exists`) for references, and the `sw_*` tools for
  content. Codex's shell guard lets metadata-only commands name those files: in WSL `ls`, `stat`,
  `test`, `find` without `-exec` or `-delete`; on Windows, where Codex runs PowerShell,
  `Test-Path`, `Get-Item`, `Get-ChildItem`, `dir` and the like. Each shell has its own list,
  matched as that shell resolves names (POSIX case-sensitive), and its own null device. Without a
  WSL root the command is also read as bash, so a separator or quote only one shell sees cannot
  hide a second statement. The exemption is deliberately narrow: the program must be the first
  word and a bare name (no wrapper, assignment, folder or `.exe`), no word may hold an
  expansion, and nothing may be redirected but to the null device; anything else is denied as
  before, and patches and unreadable hook input get Codex-specific reasons.
- The same file hook denies `Edit`, `MultiEdit`, `Write` and `NotebookEdit` on a data root's
  `settings.json` (`%LOCALAPPDATA%\SwAgentData*\settings.json`; from WSL any
  `/mnt/c/Users/*/AppData/Local/SwAgentData*/settings.json`), which holds the user's safety mode; reading it is
  allowed. The Windows check also catches other spellings of the same file: `\\?\` and `\\.\` prefixes, `\\?\UNC\`,
  administrative shares (`\\host\C$\…`), and junctions, links and 8.3 short names, by comparing the target's file
  identity (volume serial and file index; its folder's identity for a file that does not exist yet) with each data
  root's. Codex's guard denies patches to it, resolving each patch path against the call's working directory, and
  the shell hook adds an advisory, every time, to a command that may write it (a redirect into it, `sed -i` or
  `perl -i` on it, or any other program than a text reader that names it).
- A call that declared no disk writes fails verification, by name, on any save it can be tied to
  and on any change to a target's file or its closure (§12.6).
- The confirmation dialog cannot be confirmed by accident (§12.4).
- The pipe accepts the current Windows user only.

**Safety mode (SPEC/11).** The user chooses Guarded, Ask or Auto in the tray; a new install is Guarded. The bridge reads
`safetyMode` from `settings.json` once at start and holds it; only the tray changes it while the bridge runs, and a
change that cannot be saved is refused and reported there. Every other write to `settings.json` puts the held mode back.
No request field, tool, environment variable, CLI flag or agent-written file raises it while the bridge runs; agents
read it in `sw_status.safetyMode`. Each change freezes the mode at admission, and
extensions and service clients always run Guarded. The tamper path is the file itself: an agent with a shell can edit
`settings.json` and restart the bridge. The hooks above stop a cooperative agent from doing that by accident, nothing
more, so the mode is made visible instead: the tray icon carries a badge in Ask (a blue disc) and a different one in
Auto (a yellow warning triangle), the tooltip names the mode, a bridge that starts in Ask or Auto shows a notification
with **Switch to Guarded**, and `safetyMode.since` says when the mode was set. The bridge keeps its own record of the
last mode the tray saved (`safety-mode.json`); when `settings.json` disagrees with it, `since` is the file's last
write and the notice says the mode was changed outside the tray. Auto counts only after the user confirmed the current
version of the Auto window (`safetyModeAutoConfirmedVersion`); a hand-edited `auto` without it starts Guarded, logged
and with a tray warning, and so does an unreadable `settings.json`.

## 3. Decisions

| Topic | Decision |
|---|---|
| Audience | The author plus a small team. Needs an installer and a choice about when to update. WSL is optional. |
| Agents | Claude Code and Codex, both Windows-native and in WSL (§14.5). |
| Lifecycle | One always-on tray bridge per Windows user, started at logon. Agents launch the shim, which relays to the bridge over a named pipe. |
| Process model | Bridge = supervisor, never touches COM or runs agent code. Worker (`SwAgent.Host`) = STA thread, COM, Roslyn, `Kit`; killable and restartable. |
| SolidWorks | 2024 and newer. Build against the 2024 interop. A member newer than 2024 is called late-bound through `IDispatch`, gated by the running revision number. |
| Platform | C# on **.NET 10** (LTS). Bridge and worker self-contained; shim Native AOT. |
| Script language | C#, compiled with Roslyn as ordinary compilations, for queries, snippets and packaged scripts. |
| Helper library | `Kit` is one project in this repo, built and tested in CI, shipped with the bridge. |
| Backups, records | Under a per-user data root outside the installer's folder (§5), never next to model files. |
| Installer | Velopack, per-user, unsigned. Users choose updates from GitHub releases (§18). |
| Extensions | User-reviewed packages supply MCP tools scoped to each agent session. Calls use the same SolidWorks queue and change gate (§6.2, §10.6). |
| Front end | WezTerm + a Lua "CAD profile", no fork. Revisit only when a real limit shows up. |

## 4. Components

```
 WSL or Windows                              Windows (same user session as SolidWorks)
┌─────────────────────┐  stdio   ┌────────────┐  named pipe  ┌──────────────────────────────────┐
│ Claude Code / Codex │ ───────► │ SwAgent    │ ───────────► │ SwAgent.Bridge (tray supervisor) │
│  + sw-agent plugin  │   MCP    │ .Shim.exe  │ current user │  MCP sessions · job queue        │
└─────────────────────┘          └────────────┘              │  write slot · gate · dialogs     │
 SwAgent.Monitor (TUI) ──────────── same pipe ─────────────► │  watchdog · db tools · packages  │
 SW File Manager (H), servers (E3) ─ same pipe ────────────► │  status.json · timing log        │
                                                             └───────────────┬──────────────────┘
                                                               private pipe  │  job object
                                                             ┌───────────────▼──────────────────┐
                                                             │ SwAgent.Host (worker)            │
                                                             │  STA thread ─► SolidWorks COM    │
                                                             │  Roslyn · Kit · journal          │
                                                             └──────────────────────────────────┘
```

| Project | Role |
|---|---|
| `SwAgent.Bridge` | WPF tray app, single instance per user. Owns the agent pipe and MCP sessions, the job queue, the write slot, gate orchestration (dialog, backup file copies, change records, reports), the Win32 watchdog, worker lifecycle, knowledge tools and package manager, the extension catalogue and supervised extension front ends, `status.json`, the event stream and the timing log. No COM, no agent code. |
| `SwAgent.Host` | The worker. Windowless process with one STA thread: SolidWorks connection and message filter, Roslyn compilation and collectible load contexts, `Kit`, snapshots, journal writes. Runs every job that touches SolidWorks. |
| `SwAgent.Core` | Shared by bridge, worker and shim: IPC messages, path translation and identity, error codes, change-record and journal schemas. No UI, no COM. `SwPath` itself lives in `SwAgent.Kit`, which references Core and uses it only internally, so Kit's public surface (and the published `Kit` reference assembly) needs no Core type. |
| `SwAgent.Kit` | The helper library (§11.3). `Kit.Read` is the query surface. |
| `SwAgent.Shim` | Native AOT console exe: reconnecting relay stdin ↔ pipe ↔ stdout, and `--hook` (§6). |
| `SwAgent.Monitor` | Console TUI for a WezTerm side pane; subscribes to the bridge's event stream (§13.2). |
| `SwAgent.Smoke` | Self-tests, measurements and on-SolidWorks recipe verification, run without an agent. |
| `plugin/` | Source of the Claude Code plugin and the shared `sw-agent` skill used by both clients (§14.3, §14.5). |
| `wezterm/sw-agent.lua` | The WezTerm CAD profile (§14.5). |

### 4.1 Bridge ↔ worker contract

- **Start.** The bridge starts the worker inside a job object with kill-on-close, so the worker
  dies with the bridge. They talk over a private named pipe (random name on the worker's command
  line, current user only) carrying length-prefixed JSON messages:

  | Direction | Message | Meaning |
  |---|---|---|
  | worker → bridge | `ready {kitVersion, state}` | started, Roslyn warm, connection state |
  | worker → bridge | `state {state, swPid, swStart, revision}` | connection state changed (§7.1) |
  | bridge → worker | `run {jobId, kind, payload, caller, deadlines}` | run one job: `tool`, `query`, `snippet`, `script`, `gate-step`, `replay` |
  | bridge → worker | `cancel {jobId}` | set the job's cancellation token |
  | bridge → worker | `holdoff.end {jobId}` | end the input hold-off now: the tray notification's **Release input** (§8.4, P6-5). Like `cancel`, it is served off the STA thread: the pipe thread hands it straight to the hold-off thread |
  | worker → bridge | `holdoff.state {jobId, state: on \| off, reason, secondsLeft}` | the hold-off went on or off. `reason` is `act-ended`, `esc-esc`, `stop` or `refused`; `secondsLeft` is the time to act's deadline. It drives the tray notification (§8.4) |
  | worker → bridge | `progress {jobId, line}` | a `ctx.Log` line or a heartbeat |
  | worker → bridge | `heartbeat {jobId, inComCallSince?}` | every second, from a worker thread other than the STA. That thread also posts a message every second to a message-only window owned by the STA thread (decided 2026-11-18: a window message survives the STA thread entering a modal loop, a thread message would not; Phase B implements it), so the message filter's `MessagePending` is called while an outgoing COM call waits; `inComCallSince` is set from it (and from `RetryRejectedCall`). Spike 1 proved the signal: 60 `MessagePending` calls in 60 s behind a dialog, none without the posted message, none outside a call (`docs/spikes/01-kill-mid-call.md`) |
  | worker → bridge | `phase {jobId, phase}` | `compiling`, `opening-document`, `running`, `serialising`, and for changes `preflight`, `backup`, `acting`, `verifying` (deadline accounting, §10.2) |
  | worker → bridge | `writeBoundary {jobId, changeId, workerGeneration, nonce, expected, next, deadlineMs}` | ask the bridge to make the change's next stage (`acting`, `verifying`) durable before the STA goes on (§12.3, write boundaries) |
  | bridge → worker | `writeBoundaryAck {jobId, changeId, nonce, next, committed, reason?}` | the final decision for that request: committed (durable) or refused (not crossed) |
  | worker → bridge | `result {jobId, ok, value \| error, timing, stamp}` | job finished |
  | bridge → worker | `shutdown` | close what it opened, restore journaled state, exit |

- **Compile server.** The worker starts one child of its own, `SwAgent.Host.exe --compile-server`
  (no SolidWorks, no COM), in a job object with kill-on-close and a 1 GiB process memory limit, and
  compiles queries, snippets and scripts there over two dedicated pipes it inherits: Roslyn's
  cost, whatever the code, is spent outside the worker. A compilation past 20 s or out of memory
  gets the child killed and a `compile_error`; the next compilation starts a fresh child; the
  worker itself is never restarted for a compile (§11.1, SPEC/01 §8.2).
- **Queue.** The FIFO queue lives in the bridge. One job is dispatched to the worker at a time;
  jobs are never interleaved. Tools that do not touch SolidWorks (`db_*`, `api_status`,
  `gotchas_for`, `scripts_list`, `kit_help`, `sw_change`, `sw_changes_list`, `sw_cancel`) and
  `sw_status` (served from the bridge's cache, §8.4) never enter it. A change's preflight (its
  re-preflight, after a dialog), backup, act and verify run as **one queue item**, so nothing (no
  other job, and no user edit the precheck would miss) lands between them. A change that needs the
  dialog runs a first preflight as its own item before it. A write whose slot is free but whose
  preflight waits behind a long read returns `pending` with stage `queued`.
- **Deadlines.** Every job has a hard deadline held by the bridge. Past it the bridge kills the
  worker and runs recovery (§7.4). Cancellation inside the worker is cooperative only.
- **Gate steps** run where their resources are:

  | Bridge | Worker |
  |---|---|
  | write slot, risk decision, dialog, change record at every stage, restore file copies (the worker may be dead), report | preflight and baseline, all backup copies (disk files and SaveAs copies), act, verify, snapshots, journal |

- **Recycle.** The bridge replaces the worker when it is idle and has run 200 compiled scripts or
  holds more than 1.5 GB (defaults, to confirm), in this order: the old worker gets `shutdown` and
  confirms it (or is killed after 30 s); only then is the new worker started, and it attaches,
  replays the journal and accepts jobs. Exactly one worker is attached to a SolidWorks at any time. A new `Kit`
  arrives with a bridge release and is picked up at the next recycle. The bridge also sends
  `shutdown` before it exits or updates, and registers with `RegisterApplicationRestart`, so a
  bridge that crashed after running at least 60 s is restarted by Windows (not after a forced
  kill; then the next shim's scheduled-task trigger, or the next logon, brings it back).
- **Instance slots** (decided 2026-11-19, §1 "In the Engineering Harness"). Everything above is
  held **per slot**: a slot is one SolidWorks the bridge serves and everything that serves it, its
  worker and supervisor (start, restart cap, recycle), its queue and running job, its connection
  and recovery state, its watchdog, and its journal file. The `user` slot attaches to the user's
  SolidWorks by §7.2; Phase E3 adds the `study` slot (a hidden SolidWorks the bridge starts and
  owns), so the user's reads can proceed during a variant rebuild. Slots share the agent pipe, the
  sessions, the knowledge tools, the timing log and the data root. A slot never attaches to a
  SolidWorks another slot owns. Until E3 only the `user` slot exists, but the code is written per
  slot from Phase B on.
- **Interop.** `Kit`, the worker and compiled scripts all reference the SolidWorks interop with
  `EmbedInteropTypes = false`, so `ISldWorks` is one type everywhere (as in SW File Manager).
- **Worker build.** Self-contained, not single-file and not trimmed, carrying reference assemblies
  for Roslyn (for example `Basic.Reference.Assemblies`), so compilations can be given metadata
  references.

### 4.2 Reused code

`StaComRunner` and `ComActivation` (Running Object Table enumeration) from SW File Manager and
SW-Macro-Database `code/csharp/`, and SW File Manager's `src/SwFm.Core/Sw/HiddenDoc.cs` (global
`DocumentVisible` handling, sweeping dragged-in references, releasing RCWs before close), all moved
to .NET 10. `SwConnector` is **rewritten**: the existing one falls back to the generic ProgID, then
the first ROT match, then a hidden launch, and §7.2 forbids all three.

## 5. Data root

Everything the bridge writes, and the shim itself, lives in `%LOCALAPPDATA%\SwAgentData\`. It is
deliberately **not** Velopack's install folder (`%LOCALAPPDATA%\SwAgentRelease\`), which an install or
uninstall replaces or removes whole.

| Path | Contents | Lifetime |
|---|---|---|
| `bin\SwAgent.Shim.exe`, `bin\SwAgent.Monitor.exe` | the shim and the monitor, fixed file names (§6.3) | replaced by rename-swap |
| `backups\<changeId>\` | file copies + `manifest.json` of original paths | never auto-deleted; tray cleanup lists by age |
| `backups\<changeId>\` with `copies.json` | an unrestricted snippet's best-effort copies: `live\` (unsaved documents, assembly copies repointed to their components' copies) and `disk\` (saved files and the output folder's files) (SPEC/11 §7.3) | pruned when the next unrestricted snippet starts: at most the newest 20 kept, fewer while they exceed 10 GB together, never fewer than the newest 3 |
| `changes\<changeId>.json` | change record and report (§12.7) | never auto-deleted; same cleanup |
| `save-set-preflight\<changeId>\part-content.json` | private Exact part content collected before first-save set approval | deleted when the change ends, including decline and expiry. Bridge startup clears remnants of an interruption. |
| `journal\<slot>.json` | write-ahead journal of SolidWorks-side state, one file per instance slot (§4.1, §7.5); Phase A's `journal.json` becomes `journal\user.json` at the first Phase B start | entries cleared when restored |
| `results\` | full results of truncated calls (§10.1) | pruned after 7 days |
| `logs\timing-<date>.jsonl` | timing log and flags (§13) | kept |
| `contrib\` | contribution captures (§17) | kept until dismissed |
| `skills\<version>\`, `skills\current.json` | installed knowledge packages, byte-identical to the release (§14.1) | current and previous kept |
| `skills.pending\<version>\` (+ `.release.json`), `skills.staging\` | a verified package waiting for review; downloads in progress (SPEC/03 §13.1) | pending until installed or replaced; staging emptied at start |
| `cache\knowledge-update.json` | update check state: ETag, last check, retry time, refusal (SPEC/03 §13.2) | rewritten by each check |
| `knowledge.lock` | the knowledge lock: held open by whichever process writes packages, indexes or the plugin (SPEC/03 §13.1) | released when its holder exits |
| `index\<version>-<sha8>.db` | the search index built from a package, named by its version and `package.json` hash | built when missing; unused ones swept |
| `cache\dev-install\` | the dev install's working files: the WSL helper, the shim's WSL templates, each distro's filled launcher (SPEC/01 §10) | rewritten by each dev install |
| `plugin\windows\`, `plugin\wsl\` | local Claude Code marketplaces (§14.3): generated by the bridge (Phase C, SPEC/03 §15) from `plugin\generate.json`, which the dev install writes | rebuilt on package install or rollback, bridge update, or by a dev install |
| `tools.json` | server information and instructions, the shared tools and the enabled extension catalogue for a disconnected shim | rewritten at bridge start and after catalogue changes |
| `extensions\installed.json`, `extensions\<id>\<version>\` | accepted extension identities and installed package files | updated through the tray |
| `extensions\sessions.json` | opened extension identities keyed by the SHA-256 of each session id | pruned 24 hours after disconnect |
| `extensions\faults.json` | persistent fault and quarantine state | updated as faults occur and users clear quarantine |
| `status.json` | live status for status bars (§13.2) | rewritten on events |
| `monitor.json`, `settings.json` | flag thresholds; pinned instance, deadline settings and the safety mode (`safetyMode`, `safetyModeSince`, `safetyModeAutoConfirmedVersion`; SPEC/11) | user-edited / tray (the safety mode: tray only) |
| `safety-mode.json` | the bridge's record of the last safety mode the tray saved and when (SPEC/11; §2) | rewritten by each tray change |

## 6. Transport and sessions

### 6.1 Agent ↔ shim

MCP over stdio. The registered command states who is calling; nothing is inferred from the
environment or the working directory (`WSL_DISTRO_NAME` does not reach a Windows process, and the
working directory of a WSL-launched exe is unreliable).

- **Windows clients** register `<data root>\bin\SwAgent.Shim.exe --caller windows`.
- **WSL clients** register the launcher `~/.local/bin/sw-agent-shim`, an `sh` script written by
  agent setup. It runs the Windows shim through WSL interop with `--caller wsl --distro
  "$WSL_DISTRO_NAME" --automount <root>`, where the root is `[automount] root` from
  `/etc/wsl.conf` (default `/mnt`). Stdio crosses the boundary with no networking setup.
- `--caller` is required. Without it the shim prints usage and exits non-zero.

### 6.2 Shim ↔ bridge

- Named pipe `\\.\pipe\SwAgent-<user SID>`, created with `PipeOptions.CurrentUserOnly`. No network
  listener. The bridge checks the connecting Windows user.
- One MCP server session per agent connection, on the MCP C# SDK's stream transport.
- Each connection opens with a **hello** before any MCP traffic: `role` (`agent`, `hook`,
  `monitor`, `app`), `protocol` (integer), client version, `caller`, `distro`, `automount` and
  `sessionId`. The bridge accepts the current and the previous protocol version;
  anything else is refused with a reason, which the shim reports as `bridge_unavailable`
  ("this session's shim is older than the bridge; restart the agent session").
- MCP `initialize` never waits on SolidWorks.
- Server `instructions` and each upfront tool description stay under 2,048 characters (Claude Code
  cuts them by default; reports differ between 2,048 and 4,096, so design to the lower). Longer reference text lives in the skill and behind lookup tools.
- Tools carry MCP annotations. Read tools carry `readOnlyHint` and write tools carry `destructiveHint`.
  The extension catalogue marks `extension_call` destructive because the routed tool can write.
- `tools/list` combines the shared tools, the four catalogue tools while any extension is enabled,
  and the tools the agent opened in this session. Open and close notify this session. Installing,
  enabling, disabling, updating, removing or quarantining an extension notifies every connected
  agent session. An affected session drops any tools it had opened for that package.

#### Service clients

The `app` role uses the same pipe and hello line. Its hello adds a `service` object with
`name`, `ownerToken`, `versions`, and `operations`. Generate a random 32-byte token, encode it
as 64 hexadecimal characters, and persist it with the service name to use the same identity on
reconnect. The bridge derives the job owner from that pair at registration. The hello's
`sessionId` does not grant ownership of service jobs or agent sessions.

An accepted reply includes `service.version` and `service.operations`. Service version 1 offers
`listOpenDocuments` and `exportOpenPartStep` on the user slot. Listing takes `{}` and returns live
document metadata with Windows paths. Export takes a fully qualified Windows `source` path to a
saved part open in SolidWorks, a fully qualified Windows `outputFolder` path, and a STEP
`fileName` leaf. It uses the E2 live source checks, user confirmation and backup gate, and can
export qualifying unsaved edits. After the hello, send one request and read one reply at a time.
Each frame uses a four-byte little-endian length followed by that many UTF-8 JSON bytes, up to 256 KiB.

| Frame `type` | Request fields |
|---|---|
| `service.submit` | `requestKey`, `operation`, `input`, optional `initiatingSessionId` and `studyId` |
| `service.poll` | `jobId` |
| `service.cancel` | `jobId` |

Each reply has `type: "service.reply"` and a `result` object. A submission or poll receipt has
the job `id`, `state`, `operation`, `requestKey`, `slot`, and `client`. It carries the initiating
session, study, progress and outcome when available. To recover the original job ID after
reconnect, resend the original submission with the same `requestKey`, `operation`, `input`,
`initiatingSessionId`, and `studyId`. Preserve any omitted optional fields. The bridge rejects
reuse of a request key with changed fields. Poll reads the bridge's records. A terminal job
has `state: "done"` and an `outcome` with the tool result. An admitted export has a durable
`changeId`. While it runs, `state` reflects the write gate's current stage, such as `confirming`.

The following messages show a Sim registration, submission and poll. Replace the token with
your persisted random secret, use a fresh connection session ID, and copy the receipt's job ID
into the poll.

```json
{"role":"app","protocol":2,"client":"0.1.0","sessionId":"cea2ecae-b9ae-425a-ae24-7922ce8cb7bf","caller":"windows","service":{"name":"sim","ownerToken":"REPLACE_WITH_64_HEX_CHARACTERS","versions":[1],"operations":["listOpenDocuments","exportOpenPartStep"]}}
```

After the bridge acknowledges the hello and selects the operation, send the framed submit:

```json
{"type":"service.submit","requestKey":"study-42-docs","operation":"listOpenDocuments","input":{},"studyId":"study-42"}
```

Use the ID from `result.id` in the framed poll:

```json
{"type":"service.poll","jobId":"j_01ARZ3NDEKTSV4RRFFQ69G5FAV"}
```

To export an open part, submit the negotiated export operation and poll its returned job ID:

```json
{"type":"service.submit","requestKey":"study-42-step","operation":"exportOpenPartStep","input":{"source":"C:\\Work\\part.sldprt","outputFolder":"C:\\Work\\exports","fileName":"part.step"},"studyId":"study-42"}
```

Study capture, the hidden slot and the STEP-and-manifest handoff remain open under SPEC/05 §§8–9.

### 6.3 The shim

- **Stable path.** `<data root>\bin\SwAgent.Shim.exe`, outside the folder the updater swaps, so
  an update never kills a live session. An update renames the running exe aside and writes the new
  one under the fixed name; old copies are deleted once unlocked.
- **Session id.** The shim generates the `sessionId` (a GUID) when it starts and sends it in every
  hello, so a restarted bridge recognises a session it never saw, and change ownership survives a
  bridge restart. Because the id authenticates its session, results never show one session's id to
  another: they name a session by `s-` and the first twelve hex digits of its SHA-256 (`session`,
  `service.initiatingSession`), and holders and queue entries say `yours` for the calling session.
- **Reconnecting relay.** The shim caches the client's `initialize` exchange. When the pipe
  drops it reconnects with backoff, replays `initialize` with its `sessionId`, and then sends
  `notifications/tools/list_changed` itself; the bridge's own `list_changed` notifications pass
  through. Requests in flight at the drop are answered by the shim with `bridge_restarted`: a tool call
  as a tool error result (`isError`), any other request as a JSON-RPC error (SPEC/02 §10.3). The client keeps the `initialize` result it got first; changed server
  instructions or capabilities take effect at the next session.
- **Session grace.** The bridge keeps a session for 60 s after its pipe drops, so a reattach keeps
  its identity, its jobs and its ownership of changes. When the grace period ends the session is
  closed and a confirmation dialog waiting for it is cancelled. Running jobs continue (§10.2).
  Opened extension tools follow the session across reconnects and bridge restarts for 24 hours
  after disconnect. The bridge persists the full SHA-256 of the session id and accepted package
  identities.
- In three fresh sessions per platform, Windows Codex 0.171 alpha and a separately extracted WSL Codex 0.172.0
  used the default refresh behavior and an explicit permission for `extension_call`. Each opened Echo and
  completed the addition through that fallback. In the earlier Windows spike, `approval_policy=never` without
  the tool permission blocked the fallback. The installed WSL 0.142.5 client received a model-catalogue
  refusal before invoking a tool. With experimental refresh enabled, both tested clients called the 32-character
  tool by name. Claude Code opened and called tools by name on both platforms.
  [Production trials](spikes/09-extension-client-production.md) · [Earlier approval-policy trial](spikes/09-extension-client-refresh.md)
- **No duplicate writes.** A bridge crash kills the worker, so a change in flight is interrupted
  and recovered (§12.10), not finished twice. A request that was in flight gets `bridge_restarted`,
  and the skill tells the agent to check `sw_changes_list` before retrying a write.
- **Never exits because the bridge is missing.** Claude Code skips a failed plugin stdio server
  for 15 minutes (needs verification) and Codex allows 10 s for start-up. **The shim always answers
  `initialize` itself** (decided 2026-11-19, SPEC/02 §10.2: one path in every session, not only after
  a drop) and replays the client's request to the bridge at each connect. It answers from `tools.json` (the bridge's last `initialize` result and `tools/list` response),
  negotiating `protocolVersion` against the client's request rather than replaying the stored
  one. The installer writes a first `tools.json`, so the tool list is never empty (the list built
  into the shim stands in when the file is missing or unreadable). `initialize` is answered at
  once, never waiting for the bridge. The catalog should be usable even when a client retains the
  tool list it received on startup (§20 item 5). A tool
  call made while the shim is starting the bridge waits for the connection, up to 20 s, so the
  first call of a session that had to start the bridge works; past that, or when no start is under
  way, it gets `bridge_unavailable`. The shim keeps trying to connect (triggering the scheduled
  task, §6.4) and sends `list_changed` once connected.
- **Lifetime.** The shim exits when its stdin closes. Spike 7
  (`docs/spikes/07-bridge-start-wsl.md`): whichever way a WSL client dies (stdin closed, shell
  killed or hung up, process tree or interop proxy killed) the Windows shim is gone within 10 ms
  (3–8 ms as Native AOT), by its own exit or ended by WSL interop, and is never orphaned. So the shim
  has **no parent-liveness check** (its Windows parent is one shared, long-lived `wsl.exe`, useless
  for one anyway), and nothing depends on the shim's own exit path running: even an AOT shim that
  had already seen stdin end and begun to exit was terminated before it finished. The dropped pipe
  is the bridge's signal, and session grace covers it.
- `--hook` forwards one hook event (§13.2) and exits. It never starts the bridge and exits at once
  when the pipe is absent.

### 6.4 Starting and updating the bridge

- **At logon:** an `HKCU\…\Run` entry.
- **On demand:** when the pipe is absent the shim triggers a Task Scheduler task registered at
  install (`SwAgent-Bridge-<SID>` at the root folder: names are machine-wide, and a folder may need
  elevation; SPEC/02 §11.1). **Quit from the tray is kept** (decided 2026-11-19 by the coordinator,
  confirmed by the user the same day): it leaves a marker in the data root, and while it is there no shim starts the bridge; the
  next bridge start, by hand or at logon, removes it. An update's quit leaves none. The bridge is never launched as a child of the shim: a child of a WSL-launched process
  can hold the interop call open and inherit stdio and a UNC working directory. The task is
  registered from explicit XML: runs on battery and keeps running on battery, no execution time
  limit, normal priority (`<Priority>5</Priority>` written explicitly: Task Scheduler's default, 7,
  is below normal; spike 7), `MultipleInstances = IgnoreNew`, interactive token, not elevated.
  Trigger: the Task Scheduler COM API from the shim (source-generated COM interop); fallback,
  `schtasks /run` started fully detached (`CreateProcess`, no inherited handles,
  `DETACHED_PROCESS | CREATE_NO_WINDOW | CREATE_BREAKAWAY_FROM_JOB`, never waited on). Spike 7
  proved both from a WSL-launched shim, built with JIT and **as Native AOT** (2026-11-18): the WSL
  call returns in 0.05–0.12 s (AOT; JIT 0.09–0.17 s), the COM trigger takes 14–37 ms (AOT; JIT
  24–48 ms; `Run` itself about 1 ms), and the bridge runs as the user, not elevated, in the
  interactive session, with no stdio and the task's working directory; a second trigger starts
  nothing (`IgnoreNew`). The fallback is equally proven under AOT; the shim uses it only if the
  COM call fails.
- **Elevation.** When SolidWorks and the bridge run at different elevation the bridge cannot
  attach. `sw_status` detects a SolidWorks process it cannot reach for that reason and says so.
- **Updates.** The user chooses the offered release before download. A bridge update waits until both slots are idle (a pending dialog,
  `needs_recovery` and `left_open` all count as held). Sessions survive it through
  the reconnecting shim.

## 7. SolidWorks connection and recovery

### 7.1 Connection states

The worker holds one state machine; the bridge mirrors it and runs happily with no SolidWorks.

| State | Meaning | SolidWorks tools return |
|---|---|---|
| `NoSolidWorks` | no usable instance running | `sw_not_running` |
| `Attached` | connected and answering | results |
| `Lost` | the attached instance exited or crashed (process watch, a disconnect error). `RPC_E_DISCONNECTED` alone only when the application then does not answer: a closed document gives it too | `sw_lost` once for the job in flight, then `sw_not_running` |
| `Unresponsive` | a job is past its deadline, or recovery is waiting for SolidWorks to answer, and no dialog is detected. Never raised while the current job is within its deadline: long rebuilds and opens hang the window legitimately | `sw_busy` with `what: "SolidWorks is not responding"` (while recovery waits: "waiting for SolidWorks to respond", SPEC/02 §5.1) |
| `WaitingOnDialog` (bridge, SPEC/11 §14) | nothing is attached, and a SolidWorks the slot could attach to shows a dialog while it starts that SW-Agent does not answer (§7.3): it cannot finish starting until someone answers | `sw_modal_dialog` with the dialog's title and text, saying SolidWorks cannot finish starting |
| `ModalDialog` | the watchdog sees SolidWorks showing a modal dialog **while a job's call is held** (in one COM call for at least 2 s, §7.3), or during recovery (§7.4). A modal the user opened while no call is held is not this state (spike 4, P4-6): calls that need the precheck get `user_busy` (§8.4), and so does a read that needs a hidden open of a closed file (P4-5, §8.4); reads of already-open documents go on | `sw_modal_dialog` with the dialog's title and text |

**A closed document is not a lost SolidWorks.** A document closed under a job, by the script or by another program,
disconnects its own COM objects with `RPC_E_DISCONNECTED`. On that code only, the worker asks the application for its
process id (on the STA thread, unless the main window is hung, rejected calls retried for about 2 s). If it answers, the
connection is kept and the job still fails, under the code any other failure of it would have: its message begins "A
document was closed while SW-Agent was working on it" ("Most likely …" when every target is still open) and it has a
`documentClosed` finding. For a write, a target no longer open is named, with whether its file was written since the
change started. The worker then waits up to 2 s for an exit, since a SolidWorks that is shutting down closes its documents
first: if it goes, the job is `sw_lost`.

- From `Lost` or `NoSolidWorks` the worker attaches automatically when a usable SolidWorks appears.
- A message filter (`IMessageFilter`) retries `RPC_E_CALL_REJECTED` and `SERVERCALL_RETRYLATER`
  with backoff for up to 10 s, then the call fails with `sw_rejected`.

### 7.2 Choosing an instance

- Attach only through the Running Object Table, to SolidWorks 2024 or newer. No generic ProgID, no
  "first ROT match".
- A tray **Pin instance** choice wins. Otherwise, among usable instances (2024 or newer, and done
  starting: one whose `StartupProcessCompleted` is still false is skipped, since a SolidWorks 2026
  asked to work before then raised a box hidden and hung; meanwhile another usable instance, if any,
  is ranked and attached as usual, and the one starting is considered at a later poll only while
  the worker has none, decided 2026-11-18): one with an active document first (that is where the
  user is working), then the highest revision, then the longest-running process. SW-Macro-Database connect/05 discusses both orderings; this is the
  one SW-Agent uses.
- **A slot never ranks another slot's SolidWorks** (§4.1). Phase E3's study slot attaches only to the
  hidden SolidWorks the bridge started for it (by PID and start time), and the `user` slot's
  ranking and pin never consider that instance.
- The bridge never launches SolidWorks on an agent's request. **Exception (Phase E3):** the study
  slot's hidden SolidWorks, which the bridge starts and owns for the stack's study jobs (§1); when it
  starts and closes is E3's to specify. **Start SolidWorks** exists only in
  the tray menu and launches it visible, through the shell, so it does not inherit the job object
  of a bridge that Task Scheduler started (ending the task must not end SolidWorks).
- Write preflight reads the open documents and loaded references of each accessible SolidWorks in
  the ROT on the worker STA. It matches each binding by PID and process start time. It also probes
  each closed target by opening the file with no sharing for an instant, so a lock can be detected
  even when its owner has no ROT entry. A process or reference whose ownership cannot be established
  blocks the write. The report identifies the affected path, owning document or unresolved process
  as available.

### 7.3 Watchdog

A bridge thread inspects the SolidWorks process through Win32 only (window enumeration, hung-window
test), never COM, so it works while COM is blocked. It detects a modal dialog owned by the
SolidWorks main frame and reads its title and text (static controls, or UI Automation for
task-dialog-style dialogs); it detects a main window that has
stopped responding. Findings drive `ModalDialog` and `Unresponsive`, go to the tray as a
notification and to the agent as the error above or as the `stage` detail of a pending job.

**Startup watch (SPEC/11 §14).** SolidWorks shows some dialogs while it starts, before it registers
in the Running Object Table, and does not finish starting until they are answered, so nothing can
attach to it. From the moment the slot sees a SolidWorks process it could attach to that is still
starting (the worker's `instances` report, which holds only what the slot's choice allows: one not
registered yet, or registered with its start-up not completed; the study slot's and a test slot's
own process from its launch) until it attaches, the watchdog also looks at that process's startup
dialog every 500 ms. A process that has started but refused the attach is not watched so. A startup
dialog exists only while the process shows no frame (a shown, unowned window with a title bar that is
not a dialog; the splash has no title bar): a box owned by the splash (shown and disabled while the
box is up), or a shown top-level `#32770` with a caption whose owner, the frame being made, is not
shown yet (`DialogRule.FindStartupDialog`). Once the frame is shown, a box over it (Save As, Options)
is the user's. While nothing is attached, the startup dialog first goes to the dialog acknowledger
(below); while it reads it or answers a known message, a call waits (`sw_status` row 8b: the
connection as last known). Once it has left the dialog alone, the slot's connection is
`waiting_on_dialog` (§7.1, SPEC/02 §5.1 row 8a) with its title and text in `sw_status.dialog`, the
tray tells the user once, and a SolidWorks call gets `sw_modal_dialog` at once instead of waiting for
an attach that cannot come. While a pin is set, only the pinned process is the slot's state; any other
starting SolidWorks, like one starting beside an attached one, is watched for the known messages below
only: its dialog is handed over once the dialog reader has its text and it matches an entry, it
changes no state, and no "waiting on you" notice is sent for it.

The bridge **answers no SolidWorks question** (on a file saved by an older version, "Yes"
rewrites it: GOTCHAS §22, §100), and does not kill a worker whose call a dialog is holding; the
user is told which dialog is waiting and the call continues when they answer it.

**The one exception: known informational messages (SPEC/11 §14).** A message whose only button is
OK has no choice to get wrong. A dialog of a watched SolidWorks process (its own window, not a box
another process shows over it) whose whole text and caption match an entry of the maintained list
`KnownDialogs`, which shows no input (edit box, check box, list, link, owner-drawn button…), and whose
enabled buttons are exactly the entry's, read through UI Automation (off-screen elements count; a
tree larger than a message box's is not read, so never answered), is acknowledged by the bridge's
dialog acknowledger thread (its own MTA thread; a study slot's runs on that slot's desktop). Right
before it presses, it checks again that the window is that process's and reads the dialog again;
a dialog that changed (a task dialog can show another page under the same window) is decided afresh.
It presses only when the dialog's shown, enabled Win32 push buttons are exactly the one decided on,
of the dialog's own process, and only OK, the common button IDOK (1): the press sends the dialog
the click that very button would send it, and only for that id. For a task dialog (SolidWorks 2026's
toolbar message) that is `TDM_CLICK_BUTTON`, the message a task dialog documents for
clicking one of its buttons, with the button's id; a task dialog's Win32 buttons all have control id
0, so the id is read from the button's own UI Automation element (its native window is the button),
whose AutomationId is `CommandButton_<id>`: observed comctl32 6 behaviour (SolidWorks 2026's OK is
`CommandButton_1`), so a button whose element carries another or no id is never pressed. For a
classic dialog or message box it is `WM_COMMAND`/`BN_CLICKED` from the button's control id, which
must be IDOK, with the one exception Windows makes itself: a message box with OK alone (`MB_OK`)
gives that button IDCANCEL (so Esc closes it) and returns IDOK for it, so an OK with id IDCANCEL is
pressed only when it is the dialog's only Win32 button of any kind, shown or hidden. SolidWorks'
second-session journal box is such a message box (34.1.1, 2026-12-06: pressed with `WM_COMMAND`
from control 2, closed on the first press). A button anywhere else (not the dialog's child, not in a task dialog's
`CtrlNotifySink`) is never pressed. Right before the send it checks that the button is still shown
and enabled. The click is sent with `SendMessageTimeout` (blocking, aborted if the dialog's thread
is hung, 1 s), so the dialog has handled it before the press returns; a click that is not confirmed
in time is not pressed again, and the dialog is left alone (logged `dialog.leftAlone` with the Win32
error). None of this needs activation, focus or the foreground, and it never uses SendInput, SetFocus
or SetForegroundWindow. (UI Automation's Invoke on a Win32 button does not qualify: its proxy first
tries SetForegroundWindow, then registers a window-station hotkey and sends it with SendInput, waits
up to 2 s, then sends `BM_CLICK`, which can fail on an inactive dialog. Two such presses at once, in
any processes, collide on the hotkey: before this, about one press in three failed with "Hot key is
already registered" while other processes pressed.) This applies in every mode, to the user's SolidWorks and to the
ones SW-Agent starts, before and after attach. Each acknowledgement is written to the health history
(`acknowledged`, a record that changes no state), the bridge log (`dialog.acknowledged`, with how
long the look took) and shown as one tray notification per window ("SW-Agent clicked OK on …", with
what the user should still know, such as "Auto recover is off in this SolidWorks session."). A press
that does not close the dialog is tried again a second later, three times at most. A read that is
incomplete (no text yet, no enabled button yet, a failed read: a box being built) is tried again for
5 s; only a complete read that does not qualify leaves the dialog alone. A dialog with more than one
enabled button, an input, or text not on the list is never answered on the user's SolidWorks, in any
mode. Only in a SolidWorks SW-Agent started itself may an entry name one button of several, each with
its own evidence that the choice changes no file; there is no such entry yet (the SOLIDWORKS
Simulation add-in prompt of PR #42 was not captured with its buttons, so it is reported as
`waiting_on_dialog` and left to the user). "Started itself" is the study slot's process and a Debug
test slot's `--test-slot-sw-pid` process: that switch must name a disposable SolidWorks the test
started, never the user's. The list (add an entry only with the dialog as SolidWorks showed it, its
buttons and structure, and where it was seen):

| Entry | Text | Buttons | Evidence |
|---|---|---|---|
| `toolbar-inconsistent` | "Toolbar information is inconsistent, default toolbar setting will be used." (caption starts "SOLIDWORKS") | OK | SolidWorks 34.1.1 startup, 2026-12-06: a task dialog owned by the splash; `docs/spikes/s0e-toolbar-dialog-34.1.1.png`. Cause: the 2026 profile's toolbar layout (`HKCU\Software\SolidWorks\SOLIDWORKS 2026\User Interface`) lists 128 bars but holds 112, the last empty, as left by a SolidWorks ended while it saved its layout at exit |
| `second-session-journal` | "A journal file could not be created. Auto recover will not work. Another session of SOLIDWORKS may already be running on this machine." (caption starts "SOLIDWORKS") | OK | SolidWorks 34.0.0, a second session's startup, Smoke runs from 2026-11-18: a message box whose owner is not shown yet; 34.1.1 (task dialog, "SOLIDWORKS Design") and 32.5.0 ("SOLIDWORKS") through the bridge, 2026-12-06. The tray notice adds "Auto recover is off in this SolidWorks session." |

**Ending a disposable SolidWorks (SPEC/11 §14, S0e).** A SolidWorks that exits saves its toolbar
layout into the user's profile (`HKCU\Software\SolidWorks\SOLIDWORKS <year>\User Interface`), shared
with the user's own SolidWorks of that year. One ended while it saves leaves the layout
inconsistent, and every later start of that year shows the toolbar message; one that exits cleanly
after the message replaces the user's layout with the default one. So a SolidWorks that SW-Agent,
its tooling or a test harness started is ended by killing it while it is idle (its own documents
closed without saving first, when it has any), never with `ExitApp` first and never by
`ExitApp` followed by a kill after a delay. The study slot already ends its process by closing its
job object; Smoke (`OwnSolidWorks.StopAsync`) and the spike harness (`SwSession.Stop`) kill their
idle process. Only the spike harness's graceful-only qualification runs, whose evidence is a clean
exit, call `ExitApp`, from an empty inventory and without a kill. The user's registry and profile
are never changed by SW-Agent. The test harness starts each disposable SolidWorks with a temporary folder of the run's own;
a bridge attached to one must have that SolidWorks' `TEMP`/`TMP`, as its worker looks for virtual parts there.

**A SolidWorks that is still starting is not idle.** One ended then asks at the next start of that
year, the user's own included, whether to continue loading the add-in it was loading (SolidWorks CAM,
seen with 2024 and 2026 on 2026-12-26; the study slot starts only 2026). The study slot therefore
closes its job only once SolidWorks has **settled**: its worker has attached (the worker never
attaches before `StartupProcessCompleted`), no question is open (a start-up one, or a box holding a
shown window), and both have held for 60 s, as the test harnesses wait. For a quit alone 15 s is
enough: the user waits for it, and 60 s would make a quit soon after a start noticeably slow.

- **Left to finish.** A start that fails, passes its 45 s deadline, is cancelled or stops at a
  question, and a study that fails or is cancelled before SolidWorks has settled, leave the process
  running; the caller and the tray are told. A later study request takes up a start that is still in
  progress. A process whose study did not end well is not used again: it is ended as soon as it has
  settled, and the next study starts a new one.
- **Then ended.** Once settled it is ended after the idle time (10 minutes). One that never settles is
  ended 45 minutes after its launch, or 10 minutes after a question nobody can answer appeared:
  nothing else would end it. The long limit is measured need: with SOLIDWORKS CAM's temporary icon
  names used up (`%TEMP%\swt*.tmp`, 65,535 names), one start took 31 minutes and then finished.
- **Meanwhile** the tray menu says the hidden SolidWorks is still starting and that quitting SW-Agent
  ends it, and an update is held off.
- **Quit** stops the other slots at once and waits up to 2 minutes for this one to settle; an attached,
  settled SolidWorks is ended without waiting. One ended before that is told at the next start, with
  the advice to answer the add-in question with Yes.
- **Locked or UAC-prompted desktop.** The input desktop cannot be read then, and is taken not to be
  the private one while waiting. No failure of the wait leaves the process running or cuts the quit
  short.
- **Still ended at once,** settled or not: when it shows on the user's desktop.
- **Accepted, not prevented:** the job's kill-on-close ends it, settled or not, when the bridge itself
  crashes or is ended, and Windows shutting down or signing out ends it whatever the bridge waits for.
  The next start of SolidWorks may then ask the add-in question. A process that outlived the bridge to
  prevent this would have to hold the job open, which is not worth it.

The study slot answers no add-in question: no evidence says an answer changes no file (SPEC/11 §14).
What only a real SolidWorks can show is listed in
[the study slot's start checks](spikes/study-slot-start-checks.md).

- **Rule (spike 1 proved the heartbeat signal, §4.1):** while `ModalDialog` holds, a job's deadline
  is suspended only while the worker has been in the same outgoing COM call for at least 2 s.
  `inComCallSince` is stale (the call has returned) once 2 s pass without `MessagePending`. Only one
  posted message is outstanding at a time, so the STA queue never fills during long non-COM work.
  A job looping outside COM is therefore killed at its deadline even while a dialog is up; a job
  whose call a dialog holds is not. (The earlier fallback, suspending every deadline while any
  dialog is up, is not needed.)
- A worker that dies behind a dialog anyway (a crash) leaves the dialog up for the user, and
  SolidWorks still answers the next worker while it is up (spike 1); the user's answer then returns
  to nobody but still takes effect. Replay holds until the dialog closes (§7.4 step 3).
- When the dialog closes, a deadline that has already passed gets 30 s of grace before the kill.
- **Health history (issue #12).** The watchdog publishes only what it sees now, so the bridge keeps a
  bounded history (20 entries) per SolidWorks process (PID and start time): the attached one is shown,
  one switched away from is kept (at most 4; dropped once the process no longer runs), so a pin back to
  a damaged SolidWorks still shows it. Entries: dialogs whose title or text matches a maintained list of
  "SolidWorks is unusable" texts (`UnusableDialogs`: the assembly rollback lock, "the assembly is
  inaccessible"), hang windows (start, end, duration), job results `sw_faulted` or with a
  `solidWorksFaulted` finding (sticky; credited to the SolidWorks attached when the job was sent),
  faults a job caught and carried on past (`solidWorksFaultCaught`: a warning), and Application Error
  (1000) and Application Hang (1002) reports Windows logged for that process. Those are read by a
  thread of the slot's own (`AppEventWatch`, not the watchdog's, so a slow Event Log service never
  delays dialog or hang detection) every 10 s through the event log API (no COM), from the process
  start the first time and past the newest record id after, waiting at most 5 s per read; a failure
  is logged once until a read succeeds. `sw_status.health` is `restart_recommended` after a known
  dialog, a fault or a crash report; `warning` after hangs or caught faults, for 15 minutes after the
  last; `attached` says whether the SolidWorks it describes is the attached one (false once it has
  exited). A fault or a crash report is also one tray notification per incident. A known unusable
  dialog the user has open is never described as harmless. The state is advisory: calls, writes
  included, are not refused by it (the agent is told to stop and the user decides). Event 1002 is
  logged only once the hung process is ended, so it is rarely seen; hang windows cover a hang
  SolidWorks lives through.
- The 5 s status refresh (§8.4) pauses while `ModalDialog` holds.
- **In the study slot (Phase E3) nobody can answer a dialog**: the SolidWorks is hidden. There a
  dialog is never waited for: what can be suppressed is suppressed, and a dialog that holds a call
  ends the job with `sw_modal_dialog` and a recovery, never left waiting. A known informational
  message is acknowledged there as anywhere; the study waits up to 15 s for it to close. The rules above are the
  `user` slot's.
- **A modal the user opened is not a held call** (spike 4, P4-6, adopted 2026-11-19). Tools >
  Options is a modal owned by the frame, with the frame disabled, which is everything the watchdog
  looks for. Yet the worker's reads were answered at full speed while it was up. So `ModalDialog`
  raises the tray notification and `sw_modal_dialog` only while a job's call is held (the rule
  above: in one COM call for at least 2 s). Otherwise the dialog is the user's own. A call that
  needs the precheck then gets `user_busy` (§8.4). So does a read that needs a hidden open of a
  closed file: it opens nothing while the frame is disabled or a dialog or the Measure window owned by the
  frame is up
  (P4-5, adopted 2026-11-19, §8.4). Reads of documents already open go on. **Limit:** the 2 s test cannot
  tell a call that is merely long from a held one. A read that runs 2 s or more while the user has
  Options open is reported as held by the user's dialog, and its deadline is suspended until that
  dialog closes. Recovery is unchanged (§7.4).

### 7.4 Deadline kill and recovery

When a job passes its hard deadline, the worker crashes, the bridge restarts after a crash,
SolidWorks exits during a job, or the user picks **Stop now** in the tray, recovery runs in this
order:

1. **Mark.** If a change was in flight its record goes to `needs_recovery` and the write slot stays
   held in that state (§12.10).
2. **Kill** the worker if it is alive. If a SolidWorks dialog is holding its COM call (§7.3), wait
   for the dialog to close first, telling the user; then kill.
3. **Wait for SolidWorks to answer.** A call in SolidWorks runs to completion after its client dies.
   While that call keeps SolidWorks busy (an open, a rebuild) it answers no other client (spike 1:
   every killed open and rebuild was answered exactly when the call would have ended, 0.2 s to 24 s
   after the kill; even the new worker's bind through the Running Object Table waits for it). While
   a dialog holds the dead call instead, SolidWorks does answer other clients (spike 1 step 5:
   `RevisionNumber` in 2 ms with the box up), so an answer alone does not mean replay is safe. A
   worker started after the previous one was killed while running a job or a replay (a deadline
   kill, **Stop now**) or crashed while doing so, or one that finds journal entries matching a ROT
   entry's PID and process start time (the PID from the moniker's name, the start time from the
   process, both read without binding), reports `recovery {stage: waiting}` **before** it binds the
   moniker, so the bind's wait counts as waiting; a kill for a failed start does not count. It then
   attaches and probes with a trivial call, binding only the SolidWorks it waits for (the
   predecessor's, by PID and start time, which the bridge passes when it knows it); while the bind
   or the probe fails and that SolidWorks still runs, it tries again every 250 ms, still waiting, and it reports `done` only once attached
   and replayed or once that SolidWorks has gone. **Replay holds while a dialog of that SolidWorks
   is up** (a cheap, read-only Win32 check, done in Phase A already: the dialog may be the dead
   call's, or a "save?" box replay must not race): a shown SolidWorks top-level window that is
   disabled and owns a window, visible or not, directly or as the root of the owner chain, of any
   process (a modal box disables its direct owner, which may be a modeless pane, and may come from
   an add-in or another COM client), or a minimized frame with itself or a window it owns disabled.
   The state is `Unresponsive`, or `ModalDialog` while such a dialog is up, until the probe returns
   and no such dialog is up. This holds for a dialog the user opened too (Tools > Options): the check
   cannot tell whose dialog it is, and replay must not race it, so P4-6's narrowing (§7.3) does not
   apply to recovery. Probing continues (a killed worker's call can legitimately run for
   minutes); the user is told after 2 minutes, and the outcome is `left_open` if, after 30 minutes,
   SolidWorks has not answered or such a dialog is still up. If the attach finally answers after
   that, the replay then (at that later attach, same rules) reports `done` and clears `left_open`.
   If SolidWorks exited, skip to step 5. (Any other start, one that
   meets neither condition and finds SolidWorks not answering, is not recovery: it uses the normal
   start timeout and says "SolidWorks is not answering".)
4. **Replay the journal** (§7.5) under its own deadline (default 60 s); a close that fails is
   retried within it, and replay holds (the clock stopped) while a dialog owned by SolidWorks'
   frame is up, bounded by step 3's 30 minutes. Spike 1 found a dead worker's documents close at
   once (on the first try, 0.2 s after the kill, whether it held pointers to them or not), so a
   minute is ample. If replay cannot finish (a hang), the outcome is `left_open`: the tray and the
   report say "SolidWorks was left with documents open or settings changed; restart SolidWorks",
   and no further kill is attempted. What replay finds and leaves alone on purpose (§7.5: strays,
   entries too old) is reported with `done` or `left_open`, never acted on. A kill at **Quit**
   (the worker did not stop when asked) cannot be followed by a replay; when the journal then holds
   entries for a SolidWorks that still runs, the bridge writes a quit report that the next bridge start
   logs in full (the tray points at the log, or at the report file when the log cannot take it, which
   then stays), and the next worker replays them if that SolidWorks still runs.
5. **Restore** per §12.10, only if the interruption happened inside `acting`. The record is set to
   `restore_pending` before the first copy and that state is persisted; an unfinished restore
   resumes at the next attach or bridge start. **Exception:** an interrupted document-profile
   `sw_undo_change` is never resumed automatically; its record ends `partial` (§12.8).
6. **Verify** the restored files against the backup manifest, then release the slot.

Worker restarts are capped: three attempts with backoff (2 s, 10 s, 30 s). After that the bridge
stops restarting workers, shows a tray error with **Retry**, and tools return `sw_busy` naming the
failed recovery.

### 7.5 Journal

The journal (`journal\<slot>.json`, one file per instance slot, §4.1) records every SolidWorks-side state the worker changes, **before** it changes it
(write-ahead), keyed by the SolidWorks process id and start time. The worker writes it; the bridge
and the next worker read it. Entries:

| Entry | Replay |
|---|---|
| graphics / FeatureManager updates turned off (`Kit.Batch`) | turn back on |
| `CommandInProgress` set, which SolidWorks counts: one `false` is given per entry (`Kit.Batch`; the open-session capture's reads, #60; a write's other reads and, when set, the snippet, SPEC/12) | reset |
| user preference changed (old value recorded) | set old value |
| `DocumentVisible` toggled | restore the per-type values recorded for this SolidWorks PID and start time (§8.6). Either app can repair new records. The worker still replays its legacy per-type entries |
| hidden document opened by the worker | close without saving the open's own documents (the file and its file-level dependencies, `GetDocumentDependencies2`), each only while invisible, not open before, and held by no visible document (§8.3); other documents that look stray are reported, never closed. A stray may be a document the user opened while `DocumentVisible` was off, which loads invisible (spike 5), so the report says so |
| user input held off during act (§8.4) | nothing to do: the window and the hook end with the worker process (spike 6) |
| SW File Manager mutex held (§8.6) | acquire the mutex and check the instance's shared recovery record, including when the last handle disappeared with the previous owner |

Spike 1 confirmed the hidden-open and `DocumentVisible` entries against a real kill: a hidden open
killed at any point leaves the document loaded invisible and `DocumentVisible` off for every type,
and nothing else the open did needs undoing. The other entries were not part of the spike. Spike 6
confirmed the hold-off entry: a killed worker's window and hook were gone at once, and the user had
input back. It also showed that `CommandInProgress`, set by a worker that was then killed, still
read true 2 s later. It read false within 33 s, cause unknown, so its reset stays.

An entry is removed when the worker restores that state normally. Entries keyed to an instance that
no longer exists are dropped. A hidden-open entry older than 24 hours is reported and dropped, not
replayed: what was open then says too little about what is open now (decided 2026-11-18). A new worker replays before it accepts jobs. Only the slot's attached worker
writes its journal (§4.1), always by writing a temporary file and replacing.

## 8. Shared state

SolidWorks is one single-threaded application shared by the user and every agent. **Global:** the
active document and system preferences. **Per document:** selection, active configuration, undo
stack. The queue keeps calls from colliding inside COM; the rules below keep them from breaking
each other's work, and the user's, between calls.

### 8.1 Every call is self-contained

No tool depends on state left by an earlier call. Tools take explicit file paths, never "the active
document" implicitly; anything that needs a selection or an active document sets it up inside one
query, snippet or script, which runs to completion on the queue.

### 8.2 Stamp and snapshot

The worker brackets every job so that "leave nothing behind" is enforced rather than promised.

- **Dedicated reads and allowlisted queries: a cheap stamp** before and after: open-document count, active document, and the
  documents `Kit.Docs` itself opened. After the call the worker closes what the call opened (unless
  a later cache keeps it, §8.3), restores visibility and the user's active document, and checks the
  preferences `Kit` touched. Cost is a handful of COM calls whatever is open.
- **Full-API reads** use the snapshot, write observation and verification rules of SPEC/04 §3.
- **Writes: a full snapshot** before and after:
  - every open document: path or title, visible, dirty, opener (user / bridge / other);
  - active document and its configuration; preferences toggled;
  - modified times of the **watch set**: files of open documents, the targets and their reference
    closure, everything under the output folder.
- **The snapshot diff is the ground truth for verification** in both gate profiles (§12.6).
  SolidWorks save events are recorded as supporting evidence only; they are not reliable enough to
  be the mechanism.
- **Attribution.** A watched file that changed with evidence that the job changed it (a save event
  from the attached instance, a watched document's save flag clearing, or the script reporting it)
  counts as changed **by** the job; without evidence it is reported as **changed during the job**.
  For calls that declared no disk write, a change to a target's file or its closure fails whatever
  the evidence (§12.6).
- **Document identity** in snapshots, slot and gate is the canonical path (§9). An untitled
  document is identified by its title plus the SolidWorks process id and start time.
- Not covered: a `System.IO` write outside the watch set (§2).

### 8.3 Hidden documents (no cache at first)

Reading a closed file means opening it hidden, through `HiddenDoc` (read-only and silent, inside
the SW File Manager mutex, §8.6). The worker **opens, uses and closes it inside the call**, and
closes every reference the open dragged in. Nothing hidden is left between calls. It closes only
what is provably its own: documents that appeared during the call, are invisible and are not
held in memory by a visible document (the journal's replay rule, §7.5); anything else is treated
as the user's, including one that appeared during the call but that a visible document holds
(that document's lifecycle: it is left open and not counted as the worker's). `DocumentVisible` is off only
for the open itself, so a document the user opens meanwhile comes up hidden only in that window; a default not set back
stays outstanding and is set back at the next attach or hidden read. A document with the same file name already open is read in place when it is the same
file, and the read is refused otherwise (SolidWorks holds one document per file name). A document
of its own that will not close is recorded as its own and the read fails saying so.

*Spike 5 (2026-11-19, `docs/spikes/05-hidden-docs.md`, part D included)* answered what this depends on:
- **A user who opens a document the worker holds hidden gets that same document.** It becomes
  visible and stays read-only: the title shows "[Read-only]", and Ctrl+S warns and then offers
  Save As. If it is then closed with `QuitDoc`, **the user's window closes.** A document a visible
  assembly holds stays loaded, keeps the user's unsaved edits in memory, and **loses its save flag**
  (part D, D5: the unsaved rename was still in the feature names, `dirty` true → false). The edit is
  then unsaved, but SolidWorks no longer counts it as unsaved, so it can be lost later without a
  prompt. So the check made before every close (a document visible in a fresh listing
  is the user's and is never closed) is what protects the user. It is the hard rule: **never
  `QuitDoc` a document visible in the listing read just before the close.**
- **References dragged in by a hidden read-only open load mostly writable, some read-only,
  repeatably** (part D, D2/D4). In a fresh session, `part.SLDPRT`, which the in-context part
  references, loaded read-only through the assembly; the plain components loaded writable. Later in
  the same session (not fresh), the drawing's open loaded `part.SLDPRT` and its assembly read-only,
  while `in-context.SLDPRT`, read-only as an earlier target, came back writable, which argues
  against a carry-over. So read-only is read per document
  (`IsOpenedReadOnly`), never assumed. The user can open and save a writable one, and closing the
  hidden assembly leaves the user's window of it open.
- **A document the user opens while `DocumentVisible` is off loads invisible, and stays invisible
  after visibility is restored.** This holds for File > Open and for an Explorer double-click.
  Nothing appears and nothing tells the user. Keeping the window to the open itself (spike 1:
  0.34 s for a heavy part's hidden open) shrinks this race but does not remove it. Until P5-1 and
  P5-2 ship, it is a known limitation. Today the sweep would close such a document, since
  it is an invisible newcomer held by nothing. The user loses no edits, since they never saw it,
  but their open silently fails.
- **What a hidden open drags in is the target and its `GetDocumentDependencies2` list** (part D,
  D2: the assembly, the in-context part and the drawing; both search modes the same). A hidden open
  of an in-context part loads no context assembly, at that session's external-reference settings
  (P5-8).
- **`IModelDoc2.Visible = true` on such a document gives a normal window** (part D, D1): view, tree,
  title, writable, and it becomes the active document. It took 4 s for a document that had no model
  view.
- **`SetReadOnlyState(false)` on the user's read-only window makes it writable in place** (part D,
  D4): "[Read-only]" leaves the title, no message, and Ctrl+S then saves.

**Decided (spike 5, P5-1 and P5-2, coordinator 2026-11-19; part D confirmed both, so both ship).** Reason: scope is what tells the read's own documents from the user's, and showing a document destroys nothing.
- **(P5-1)** The live sweep closes only the open's own scope, as replay does (§7.5): the target and
  its file-level dependencies (`GetDocumentDependencies2`, as written and as the search rules
  resolve them), read once per open. Part D (D2) found nothing a hidden open dragged in outside it,
  so external references do not join the scope. Residual: a file the user opens inside the window
  that is in the scope cannot be told from the read's own, and is closed; they never saw it.
- **(P5-2)** Any other document that appeared invisible during the call and is held by no visible
  document, **if it is in the listing read in the same STA work item right after the visibility
  restore**, is **made visible** (`IModelDoc2.Visible = true`), re-checked against a fresh listing
  first, and named once in the tray. Part D (D1) showed this gives a normal window. Showing makes the
  document active, so **the read then gives the user's previous active document back
  (`ActivateDoc3`)** when the worker still owns the activation. (On SolidWorks 2024 the switches that decide this are found
  by comparing the active document before and after, not by `ActiveDocChangeNotify`: SPEC/11 §4.1, spike 14.) A subsequent user switch takes
  precedence (SPEC/04 §4). This preserves the user's active document (§8.2; coordinator,
  review of 2026-11-19). Re-activation after a show is untested, including the case where no document
  was active before (D1's), where there is nothing to go back to. An invisible newcomer that first
  appears later in the call is reported through the tray, never shown and never closed. This is the
  cut-off: anything SolidWorks opens after the restore loads visible (part D, D3), the user's own, and
  is never touched; a user's load still running at the restore that finishes invisible after the
  listing is such a late one, reported. Not for replay (its strays may be SW File Manager's or an
  add-in's). **Order:** the listing right after the visibility restore → (the read's work and the
  sweep) → show the newcomers → restore the user's active document → verify. A document shown here
  and a read-only state changed by P5-5 are expected changes: listed in the job's report, never
  `verify_failed` (§12.1, §12.6).
- **(P5-3, adopted, decoupled)** A `HiddenDocTests` case pins the target itself turning visible
  during the work; it lands now against today's code (the coordinator schedules it). Reason: nothing pins the hard rule above for the target.

**Decided (spike 5, P5-4 and P5-5, adopted; P5-5 after part D):** when a close finds a read-only
document of the call visible or held by a visible document (the user opened it, or an assembly
using it), the worker **gives it back writable with `SetReadOnlyState(false)`** (P5-5) and reads
`IsOpenedReadOnly` back. Reason: part D (D4) made the user's window writable in place, with no
message, and Ctrl+S then saved, which is the window the user's own open would have given. Only when
that fails (the call fails or returns false, or the read-back still says read-only, as with a
read-only file on disk) does the tray say once that it is read-only in the user's window and why
(P5-4; detection in Phase D, the hint in Phase F). Reason: otherwise the user gets a read-only
window with no explanation. The held-by-visible case was not run in part D, so the read-back is
what proves it.

**Proposed (spike 5 part D, not decided):**
- **(P5-7, with P4-5)** With the user's SolidWorks File > Open box up, `OpenDoc6` returned nothing
  at once with load error 0 and no warning (seen once, no control). Today that reads as "could not
  open it (error 0)", which blames the file. Proposed: a hidden open that returns nothing with load
  error 0 while SolidWorks' frame is disabled (§8.4's clause 1a) ends the read `user_busy`, naming
  the dialog. The trigger is assumed: part D did not log whether the frame was disabled, only that
  the box, owned by the frame, was up. *(Spike 4 re-run:)* P4-5 (adopted 2026-11-19, §8.4) checks
  clauses 1a and 1b before the open, so the box stops the read before `OpenDoc6` is called,
  whichever of the two it trips.
- **(P5-8)** The external-reference setting (`swLoadExternalReferences`) was not logged in part D.
  A setting that loads an in-context part's context assembly would drag in a document outside the
  scope, which P5-2 would then show the user. Proposed: log the setting with each hidden open, and
  treat a newcomer outside the scope that has the target or one of its dependencies among its
  loaded components as the read's own (closed, never shown). An automatic run on that setting
  would confirm it.

**Later, only if the timing log shows reopening costs time:** a small cache of hidden documents
between calls (2 minutes idle, at most 5 top-level documents; dragged-in references released with
their holder; modified time and size checked on every hit; released on recycle and before any
write that needs the file closed). It would need: takeover when the user opens or shows a cached
document or a visible document comes to reference it, re-checked before every close; the held
files in `sw_status`, `status.json` (`heldFiles`) and the tray with **Release**; SW File Manager
reading `heldFiles` and holding the named event `Local\SwFileManager.SwAgentAware.v1` (the bridge
disables the cache when an SW File Manager runs without it). Spike 5 answered what happens when
the user opens a file the cache holds hidden: they get the cached document itself, read-only. So
the takeover check before every close is required, and the takeover gives the document back
writable (P5-5 above; P5-4's hint when that fails).

### 8.4 The interactive user

- **User-busy precheck** (spike 4, `docs/spikes/04-user-busy.md`). Before anything that activates,
  selects or edits, the worker checks whether the user is busy. If so, the call returns `user_busy`
  naming what it saw, and touches nothing. Rule (P4-1, adopted 2026-11-19; clause 1b as narrowed
  and the new clause 1c adopted the same night after the re-run P4-7, P4-8; clause 4 and clause
  3's drawing limit adopted after P4-7(d), P4-9 and P4-10): busy if any of these holds, checked in
  this order:
  1. *Win32, no COM call:* (a) the SolidWorks frame is disabled (a modal dialog, such as Tools >
     Options); or (b) a visible top-level window of the SolidWorks process,
     **owned by the frame**, with a non-empty title, that is either **a dialog**, class `#32770`
     (Options; Mass Properties and a dimension's Modify box, for which `GetRunningCommandInfo`
     reports -3; any other dialog SolidWorks leaves open, which `user_busy` names), or **the Measure
     window**, an MFC `Afx:` class whose style has `WS_CAPTION` and `WS_SYSMENU` and neither
     `WS_POPUP` nor `WS_EX_TOOLWINDOW` (the command id reads -3 for Measure too). No other owned
     window counts, so a floating PropertyManager, Task Pane, toolbar or CommandManager never blocks
     the user, whatever its title; or (c) the frame's UI thread
     (`GetGUIThreadInfo`) has the **mouse capture** in a SolidWorks window (a context menu: an
     unowned `swPopup` window, not a Win32 menu) or its **keyboard focus in an `Edit` control with a
     caret** (an in-place rename in the FeatureManager tree). The tests are structural (class, owner,
     style, focus), never titles: titles are localised, and Measure's title changes under a hidden open.
     *Not shown:* no floating layout was recorded in either run, so that a floating pane fails the
     Measure test (as a popup or a tool window, as MFC docking frames usually are) is expected, not
     seen. It is recorded on a machine where someone floats panels before the team release (part
     of P4-8's adoption); if one passes, Measure is told by its command events instead (open 92, close `Exit_Measure` 2961,
     paired in all six Measures seen).
  2. `ISldWorks.GetRunningCommandInfo` returns a command id other than -3 (`swCommands_NoCommand`):
     a running tool or PropertyManager command (Line: 43, `"Line Properties"`; Extrude: 8,
     `"Boss-Extrude"`; in an assembly Mate: 90, `"Mate"`; in a drawing Line 43 and Smart Dimension,
     which runs as 1516, `"Dimension"`) or a modal command (Options: 342). The reply names the
     command (`swCommands_e`) and the PropertyManager title.
  3. The active document's `IModelDoc2.GetActiveSketch2()` is not null: in a sketch with no tool
     running, the command id is -3 and only this route sees it. **Not for a drawing** (P4-10,
     adopted 2026-11-19): in a drawing it read non-null in every poll, idle included, so it would
     make every active drawing busy; there the sketch tools are commands, which clause 2 sees.
     *Open:* a drawing view's sketch edited with no tool running was not tried; no clause would see
     it (the hold-off and the diff still cover act), and `ActiveDrawingView` is the candidate signal.
  4. (P4-9, adopted 2026-11-19) The active document's `IModelDoc2.IsEditingSelf()` is false:
     the user is editing a component in context (Edit Component). Clauses 1–3 do not see it
     (command -3, the assembly's `GetActiveSketch2` null, no window). It read false in all 10 polls
     of that state and true in all 240 other polls of spike 4 (parts, an assembly, a drawing), at
     about 1.3 ms median, so no false positive in 250 polls. `IAssemblyDoc.GetEditTargetComponent`
     then names the component for the report (2.7 ms, only when busy).

  Cost on SolidWorks 2026: about 9 ms median and 20 ms at most for the COM part (`ActiveDoc` and
  clauses 2–4; 8 ms and 18 ms before clause 4),
  and about 2 ms at most for the window list (0.9 ms median, 1.6 ms at most with the styles and the
  GUI thread, in the re-run). No call was refused or blocked in any state, a modal dialog
  included. **Not used:** `CommandInProgress` (false in every state: it is the API's own flag);
  `SketchManager.ActiveSketch` (the same answer as `GetActiveSketch2`, at about seven
  times the cost); the PropertyManager page routes (they always agreed with the command's
  PropertyManager title); and SolidWorks' command events (they reach an out-of-process client, but
  Line and Circle never send a close, so state built on them sticks; P4-3, adopted). A selection
  alone is not busy (P4-2, adopted): picking happens inside a command, a PropertyManager or
  Measure, which the rule catches.
  - **In act** (P4-4, adopted, §12.3): hold-off → precheck → snapshot → code. The hold-off goes on
    first, so the user cannot start a command between the check and the code; a busy user ends the
    change `user_busy` with the hold-off released and SolidWorks untouched. Spike 6 kept the
    hold-off. If it cannot be put on, or the user ends it (P6-3), act carries on without it. A command the user starts after the precheck, or anything
    they change once the hold-off is off, is reported as "changed during the job" through the
    stamp-and-snapshot diff below.
  - **What the precheck cannot see** falls back to the input hold-off during act, and behind it to
    the stamp-and-snapshot diff below: a drag (not tried), a tool window not on clause 1b's list,
    and a drawing view's sketch edited with no tool running (untried, P4-10). **SolidWorks' own tool
    windows stay live under the hold-off** (an undocked FeatureManager, a floating PropertyManager,
    a dimension's Modify box: P6-1 covers the frame only). An edit made through them during act is
    caught only by the stamp-and-snapshot diff afterwards. Spike 6 confirmed this with a floating
    CommandManager: during a hold-off its Sketch button put SolidWorks into a sketch while the model
    stayed held. A command started that way runs beside act, and the diff sees only what it
    commits. What an open user command does to act's code is not tested.
  - **Hidden opens of closed files (§8.3) during a user's dialog or Measure** (P4-5, revised
    after the re-run P4-7(a) and adopted 2026-11-19; reason: Measure broke two out of two). A read that needs a hidden open checks clause 1 (1a, and 1b
    as P4-8 narrows it) in the same STA work item just before `OpenDoc6`; if it holds, the read
    opens nothing and ends `user_busy`, naming the window ("close Measure, then ask again").
    Clauses 1c, 2 and 3 do not stop a read, and a read of a document already open is never stopped
    (§10.3). Evidence: a hidden open and `QuitDoc` during the Line tool and the Extrude
    PropertyManager changed nothing any route reads, in both runs, and the user watching SolidWorks
    in the re-run saw nothing change and carried on normally. **During Measure it broke Measure:**
    the result stayed on screen, but the next face picked was only selected, with no measurement,
    both times in the re-run ("the meausre kinda got reset"; no control run), and the window's Win32
    title lost the document name at the moment of the open (`"Measure - part.SLDPRT"` → `"Measure"`,
    which the user does not see on the window). Mass Properties, the Modify box and Options were not
    tried under a hidden open; they are stopped too, being the same kind of window on the active document, since a
    refused read costs the agent a retry and a broken tool costs the user. The check before the open
    also covers P5-7's case (§8.3): the user's File > Open box, owned by the frame, stops the read
    by 1a if it disables the frame, and by 1b's dialog branch if it does not (a Windows common
    dialog is class `#32770`; its class was not logged).
- **Never clear the selection while the user is picking** (GOTCHAS §51: it crashed SolidWorks).
- **Activate only when an API requires it**, and restore the user's active document afterwards.
- **Status never costs the user anything.** `sw_status`, `status.json` and SW File Manager's status
  reads come from a bridge cache fed by job results and state messages, refreshed by one cheap call
  at most every 5 s, only while a session is connected, and never by walking a feature tree
  (GOTCHAS §54).
- **During the act stage of a document-profile change** the user must not edit the same document.
  **Input is held off** (spike 6, `docs/spikes/06-input-holdoff.md`, 2026-11-19). The mechanisms
  are owned by the worker process, so they end by themselves if the worker dies. Never
  `EnableWindow(false)` on the frame, which would leave SolidWorks dead to input after a bridge
  crash. Spike 6 proved both candidates on SolidWorks 2026. An invisible window over the frame and a
  low-level hook each kept the mouse out for 30 s, left the user's other app alone (for clicks
  under the hook, logged in the re-run's part D), and let
  SolidWorks' own message box be answered. Each vanished when the worker was killed, with input back
  at once. The window does not see keys; the hook blocked them. SolidWorks' frame did become the
  foreground window during a hold-off, so keys must be stopped too.
  - *Mechanism (adopted 2026-11-19, P6-1):* the **window for the mouse** plus a **keyboard-only
    low-level hook**. *Reason:* the window's cursor tells the user why SolidWorks ignores them, it
    needs no system-wide mouse hook, and keys need a hook in any case.
    - The window is layered (alpha 1), a tool window owned by the frame, over the frame's visible
      bounds. It sits directly above the frame and below every other window, and is never
      activated (`WM_MOUSEACTIVATE` → `MA_NOACTIVATEANDEAT`). It shows a "not allowed" cursor, and
      it swallows the wheel too (spike 6 part E: 35 wheel messages, no zoom).
    - A new SolidWorks dialog can open under the window until its next 100 ms tick moves it below
      the dialog (spike 6).
    - The hook swallows key presses while the frame is the foreground window. Key releases,
      modifiers, Alt+Tab, Alt+Esc, Ctrl+Esc and the Windows key pass.
    - Both run on one dedicated hold-off thread with its own message loop, never the STA thread.
      Windows removes a hook that stops answering (`LowLevelHooksTimeout` was 200 ms on the test
      machine).
    - **SolidWorks' own top-level windows are not covered**: its dialogs, so the user can answer
      them, and its tool windows (an undocked FeatureManager, a floating PropertyManager, a
      dimension's Modify box). Whether the FeatureManager can float as its own window at all is
      unverified: the user could not undock it in either run of spike 6's part D. A floating
      CommandManager did stay live: a window of class `swDockingPaneMiniWnd`, owned by the frame,
      titled "Enable CommandManager", above the shield. It is neither a dialog nor `Afx:`, so the
      precheck's clause 1b does not count it as busy. Those tool windows stay live during act.
      That is a gap, listed under "What the precheck cannot see" above, and the
      stamp-and-snapshot diff catches an edit made through them afterwards.
    - Not taken: the hook alone for mouse and keys, also proven. It needs no z-order upkeep, but it
      puts a system-wide hook on every mouse event, and SolidWorks looks frozen under a normal
      cursor. Under it, a click on SolidWorks cannot even bring it to the front, since the hook
      eats the click first (spike 6 part D), so the way out's click step would not work.
  - *The way out (decided 2026-11-19, P6-2; tested in parts D and E of the re-run P6-7 the same
    night, except Stop):*
    1. **Click SolidWorks, then press Esc twice within about 0.5 s.** On the first click the
       hold-off eats over SolidWorks, the hold-off thread brings the frame to the foreground
       (`SetForegroundWindow`, allowed because the worker received that input). The keyboard hook
       then blocks keys at the frame and sees the double Esc. Each Esc is swallowed, and a held key
       does not count: the second press counts only after a key-up, since a held Esc's first
       auto-repeat came 0.51 s after the press in part D, and Windows lets that delay go down to
       about 0.25 s. *Tested (parts D and E, six hold-offs):* one click brought the frame to the
       front within 29–63 ms each time (from another app's focus in all but one). A single Esc, a held
       Esc (its repeats swallowed), two Esc about 2 s apart and two Esc 0.72 s apart left the
       hold-off on. Two Esc 0.14–0.36 s apart ended it each time, and the user could orbit at once.
       No pair between 0.36 s and 0.72 s was tried. **Esc on a SolidWorks dialog** (the spike's box,
       brought to the front by a click on its title bar) closed the box and was not counted: the
       hook passes an Esc that another window gets, and the hold-off stayed on until Esc Esc.
    2. A **Release input** button on the tray notification shown while a hold-off is on (hands-on
       test due in E2). The job normally continues, subject to P6-3. **Stop now** interrupts it (§12.9). The notification says
       "click SolidWorks, then press Esc twice, or click Release input" and shows the time left to act's
       deadline.
    3. The automatic end (P6-4).

    There is no hot-key chord. Ctrl+Alt+Break, which spike 6 planned, cannot be typed on a keyboard
    without a Pause/Break key, and the user's had none.
  - *Adopted 2026-11-19:*
    - **P6-3.** Ending the hold-off ends only the hold-off; cancelling the change is `sw_cancel` or
      **Stop now**. Act carries on, and the diff below reports what the user changed afterwards as
      "changed during the job". The report says how the hold-off ended: act ended, Esc Esc, Release input, or
      the worker's death. It also says if the hold-off could not be put on (window or hook refused),
      in which case act runs without it.
      For the owned-part cleanup and first-save set in SPEC/10 U3b, the next required hold check
      stops the act when input was released. Cleanup keeps the part and its ownership proof
      intact for a retry. The first-save set reports verified saves completed before its stop.
    - **P6-4.** There is no fixed cap: a 60 s cap would leave most long acts unprotected. The
      hold-off lasts the whole act and ends when act ends. It is bounded by act's own deadline
      (§10.2: a snippet's 10 min by default, a script's 30 min), at which the worker is killed and
      the hold-off dies with it. Esc Esc and Release input end it sooner.
    - **P6-5.** Release input reaches the hold-off thread as `holdoff.end` over the bridge ↔ worker pipe
      (§4.1). The worker's pipe thread hands it on directly, as it does `cancel`, never through the
      STA thread, which is busy in act. `holdoff.state` reports each change back.
  - `CommandInProgress` is a performance hint, not an input lock (spike 6; P6-6, adopted: it blocks
    nothing, so it stays in `Kit.Batch` with its journal reset). Set alone, it blocked nothing the
    user did: click, rename, sketch, Ctrl+B, Ctrl+S. It stayed true through those edits while its
    setter lived. Set by a worker that was then killed, it still read true 2 s later and false again
    within 33 s. The journal reset (§7.5) stays.
  - *(#60, 2026-12-06, 2026 SP1.1:)* the open-session capture behind every guarded write's bystander proof
    (`ClosedStepAct.CaptureSession`) holds `CommandInProgress` over its reads, journaled the same way, when it was false and no
    entry is unrestored. It is only a speed hint there: a flag it cannot set or restore never fails the capture, and an entry its
    restore left is set back by the next capture or `Kit.Batch` on the same journal. Every open document's full content (features, dimension values, custom properties) is still read and
    compared at every check: the update stamp and save flag do not show a custom property added through the API on a clean part
    (stamp and flag unchanged), nor a rename or an unrebuilt dimension change on a dirty one, so no cheaper witness replaces the
    read. With the flag set the reads return the same content; with 21 parts open a 24-feature walk took 115 to 130 ms instead of
    630 to 750 ms. Evidence: `docs/spikes/e60-session-capture-timing.md`.
  - *(SPEC/12, on by default since 2026-12-25)* the same scope (`CommandInProgressScope`) is held in named read sections around
    a write's other reads, never over SW-Agent's own document writes; `command-in-progress.txt` in the data root switches this
    off, or adds the snippet (`reads+snippet`, not the default). Read jobs hold it over their own reads in short slices, never
    over the script and never while the user is busy (SPEC/12 "CommandInProgress in reads"). SolidWorks counts the flag, so SW-Agent sets it only while it
    reads false and gives back exactly that one (SPEC/12 "The flag is counted"). `Kit.Batch` nests in it (SPEC/12 "CommandInProgress").
- **Known limitation of the stamp** (spike 2): the update stamp does not move on a rename, a
  custom-property change or a dimension change not yet rebuilt, and a custom property set through
  the API (`Add3`) does not even set the save flag (by hand it does: spike 2's user half). So the
  stamp diff behind the hold-off also compares a cheap snapshot taken before and after act (feature names and
  count, a hash of the custom properties, and a hash of the targets' dimension values); the
  snapshot's design is Phase D work. *(Spike 2 re-run, 2026-11-18, added:)* undoing an
  **unrecorded** change (the case closest to the user's own Ctrl+Z) moves the stamp (+10) and sets
  the save flag, also after a save; undoing a step **recorded** through `StartRecordingUndoObject`
  moves no stamp number and, after a save, leaves the flag false while the document differs from its
  file. `ForceRebuild3` dirties a clean document (stamp +30); `EditRebuild3` of a clean one changes
  nothing. (Decided 2026-11-18, P2-4 in `docs/spikes/02-undo.md`: the hash of the targets'
  dimension values in the snapshot is the cheap content check for that remaining blind spot, a step
  an add-in or macro recorded and the user undid after a save; SW-Agent itself records none, P2-1.)
  *(Spike 4, 2026-11-19:)* entering a sketch adds a feature (35 → 36) without moving the stamp, so
  the snapshot's feature count is what sees a sketch the user started during act.
  *(Spike 2 user half, 2026-11-19: hand edits, each on a part freshly opened, clean.)* By hand, the
  stamp moves on suppress (+2), unsuppress (+3), a rebuilt dimension change (+11), a new sketch (+2)
  and Ctrl+Q (+30), not on a rename or a custom property (File > Properties); the feature count only on
  the sketch; the save flag on **every** committed hand edit tried, the property included, and not on
  rotating the view or selecting. An open Edit Feature with a typed, uncommitted value moved the stamp
  +1 and left the flag clean. In the second user run the Modify-box check moved the stamp +11.
  In the fourth run the 20 → 25 mm commit set the flag and left stamp 138. Saving then advanced
  the stamp to 148 and cleared the flag. A single Ctrl+Z restored 20 mm in memory while the
  stamp stayed 148 and the flag stayed false. The saved copy reopened at 25 mm. In the separate
  F2 rename control, one Ctrl+Z before saving left the new name and the dirty flag in place.
  [Spike 2 measurements](spikes/02-undo.md#hand-undo-after-saving-a-dimension)
  - On a clean document, the save flag detects the forward hand edits tried. A hand undo after
    saving can escape both flag and stamp. Compare the target and loaded dependency dimensions
    on full-API reads even when the inputs start and finish clean.
  - on a document already dirty (every target once act has edited it) the flag says nothing: the
    **stamp** sees suppress, unsuppress, a rebuilt dimension change, a new sketch and a rebuild; the
    **feature count** a new sketch or feature; the snapshot's **feature names** and **property hash**
    a rename and a property; the **dimension-value hash** (P2-4) a dimension change whatever the
    stamp does. The user half adds nothing to the planned snapshot and takes nothing out;
  - **any stamp move is a change**, and its size is never read for meaning (the same rebuilt dimension
    change: +10 through the API, +11 by hand; an open Edit Feature: +1);
  - **an uncommitted PropertyManager edit shows only as a stamp move** (+1; flag clean, tree
    unchanged), which the diff reports as a change though nothing is committed; what the user is
    doing then is the precheck's to see (rule 2 above), and once committed it is an ordinary hand
    edit;
  - a hand Ctrl+Q dirties a clean document with no other change and no undo entry; the diff reports
    it as a change.

### 8.5 Several agents

- Sub-agents inside one Claude Code session share its shim and are one MCP session. Agent-team
  panes, a second terminal and a Codex session are separate sessions.
- **One write at a time** (§12.2); reads queue behind it (§10.2).
- **Attribution.** Events, dialogs and `busy` replies name the session (§13.2).
- **Guidance in the skill.** SolidWorks work is serial, so parallel sub-agents driving it gain
  little and add risk. Parallelise the thinking (lookups, reading entries, planning, checking
  results) and let one agent make the SolidWorks calls.
- Not scheduled: a pool of extra hidden SolidWorks instances for large batch jobs. It would give
  real parallelism at a memory cost per instance; check licensing first.

### 8.6 Coexisting with SW File Manager

Until SW File Manager becomes a client (§16) both apps drive SolidWorks, and both toggle the global
`DocumentVisible` flag around hidden opens.

- **Shared mutex** `Local\SwAgent.HiddenOpen.v1`, taken by either app around each hidden-open
  sequence and each `DocumentVisible` toggle, and released as soon as the flag is restored. It is
  acquired and released on the STA thread. Wait at most 10 s, then `sw_busy` naming SW File
  Manager. Log abandonment and recover the original part, assembly and drawing defaults for the
  matching instance. Require a successful read-back before removing its shared recovery record.
  A pending open alone cannot identify which documents the caller actually opened. Recovery
  preserves and reports disputed documents when the worker died before committing its inventory
  ([Phase D recovery rules](../SPEC/04-phaseD-shared-state.md)).
- **Other people's hidden documents.** A loaded document that is invisible, not referenced by any
  visible document, and not opened or dragged in by the bridge belongs to someone else. The bridge
  never writes to it and never closes it (§12.1).

## 9. Paths

- **Inputs.** Every tool and every `Kit` function taking a path accepts, by rule:

  | Form | Translated to |
  |---|---|
  | `C:\…`, `\\server\share\…`, `\\wsl.localhost\<distro>\…` | as is |
  | `<automount>/<drive>/…` from a WSL caller (`/mnt/c/…`) | `<DRIVE>:\…` |
  | any other absolute POSIX path from a WSL caller (`/home/…`) | `\\wsl.localhost\<distro>\…` |
  | `/<drive>/…` from a Windows caller (Git Bash `/c/Users/…`) | `<DRIVE>:\…` |

  Relative paths are refused. The distro and automount root come from the hello.
- **Canonical identity** for every comparison (snapshot, slot, gate): full path,
  case-insensitive, with `subst` drives, junctions and mapped drives ↔ UNC resolved. Resolving
  junctions opens handles, which can block for tens of seconds on a share that does not answer,
  so lookups bound each file-system probe to 1.5 s (on one probe thread; the waiting thread does
  not pump messages). Past that the identity is **incomplete**: drive mappings applied, links not
  resolved; the share that hung (`\\server\share`), or on a drive the parent folder of the path
  that hung, is skipped by lookups for a minute. The parent-folder rule never climbs to the drive
  root: when the parent would be `C:\`, the path that hung is the key itself (`C:\Vault`, a
  junction to a dead share, skips `C:\Vault` and below, never all of `C:`). An `SwPath` works out
  its identity once, on first comparison; its equality never throws.
- **Probe outcomes.** A probe is Found, Missing (only "file not found" or "path not found"),
  Error (any other failure, with its Win32 code: access denied, a share that does not exist or
  refused; a failure with no Win32 code carries its message instead) or Unresponsive. A lookup passes over an Error like a missing name, keeping the lexical
  tail, but the identity is then not verified; neither is one whose walk reaches a root it cannot
  open.
- **Lookup identity versus gate identity** (decided 2026-11-18). `SwPath` identity, complete or
  not, is for lookups and de-duplication only. Any destructive or gated operation (backup,
  replace, close by path; §12) resolves identity again itself with the gate's probe
  (`PathCanonicalizer.ResolveForGate`): every prefix it asks about is probed afresh, ignoring and
  not feeding the lookup skip list, within a total budget of 10 s, in preflight before the write
  slot is taken. It is complete only when a prefix is found and every probe before it said "not
  found"; an Error, an unanswered probe, the budget running out or a root that cannot be opened
  makes it incomplete, and the operation refuses (`preflight_failed` naming the prefix and the
  reason, with the Win32 code); it never acts on an incomplete identity.
- **Outputs.** `Kit.Read` data objects and tool results carry paths as the type `SwPath`. The
  serialiser renders an `SwPath` in the caller's style; free strings are never rewritten. For a
  WSL caller only fixed drives become `<automount>/<drive>/…` (WSL automounts fixed drives, not
  mapped network drives); a mapped drive, a UNC share or another distro stays a Windows path.
- **Names.** Windows-form inputs are normalised exactly as `GetFullPathName` does: a name that is not
  the last loses one trailing period if it ends in exactly one (`a.`; not `a..`, `...` or
  `a `), the last name loses all trailing periods and spaces unless the path ends in a separator.
  `\\?\` inputs are taken verbatim, and a path whose names that normalisation would change keeps
  the `\\?\` form in output, so it always names the same file. A POSIX name that the plain Windows
  form would change (a name ending in a period, the last name ending in a space) is refused; any
  other POSIX name is kept as it is. UNC server and share names are checked (no `.`, `..` or
  reserved characters) and otherwise kept.
- **Snippet and script code.** Path literals inside code are not translated. `Kit` functions accept
  any form above; raw `ISldWorks` calls need Windows paths. The skill says so.
- **Files on the WSL filesystem: refused** (spike 8, `docs/spikes/08-wsl-paths.md`). An assembly
  opened from `\\wsl.localhost\…` loaded its components from same-named files in another folder,
  failed its rebuild, and a save then re-pointed its references there. *(Cause found by the spike 8
  re-run, 2026-11-18: SolidWorks 2026 never resolves a referenced document through a
  `\\wsl.localhost\…` path, in any order and with unique names (`swFileNotFoundError`, components
  left unloaded), and then searches by name elsewhere; `\\wsl$\…` resolved every reference
  correctly in every order.)* Every
  tool that opens, reads or saves a SolidWorks document (part, assembly or drawing) whose path is on
  the WSL filesystem (`\\wsl.localhost\…` or `\\wsl$\…`, which is where a WSL caller's `/home/…`
  translates to), or that saves one there, refuses it: `invalid_argument` from read tools,
  `preflight_failed` from the gate, saying that SolidWorks does not resolve references reliably on the WSL file
  system (through `\\wsl.localhost` not at all) and to copy the files to a Windows drive (for example under `/mnt/c/`). The check sits in `Kit`'s path
  resolution, where a path argument becomes a document (`Kit.Read`, and `IKitRuntime.WithHidden` for
  a closed file), the one place both tools and `sw_query` pass; raw `ISldWorks` calls in snippets
  and scripts are not checked (queries cannot make them, §11.1). Any output SolidWorks writes
  (SaveAs, an export such as STEP or PDF) to a WSL path is refused the same way until tested. The
  translation above still applies, so the refusal names the path the caller gave. (Decided
  2026-11-18: the widest refusal, both host names, reads included, because it is the simplest safe
  rule. **Reason since the spike 8 re-run:** `\\wsl.localhost\…` never resolves references, and
  `\\wsl$\…`, which resolved every reference correctly in the re-run, is untested in the remaining
  cases: the same file open under both spellings at once, exports to `\\wsl$\…`, and SolidWorks
  2024. Kept for Phase A by the coordinator, 2026-11-18; supporting WSL files through `\\wsl$\…`
  (P8-4) is an open option for a later phase, §20 question 3.)
- `sw_status` shows the caller kind and distro the session was registered with.

## 10. Tools

### 10.1 Results

- Every result is JSON: `ok`, `summary` (one line), then tool fields. A failure is `ok:false` with
  a one-line `summary` too and `error: {code, message, …}` using the codes in §10.5.
- **Terse by default.** Tools that can return a lot take `detail: "summary" | "full"` and a cap.
- **Lists are `{columns: […], rows: [[…], …]}`**, not one object per row.
- **Truncation keeps valid JSON.** Past the cap (20,000 characters by default) rows are cut,
  `truncated: true` is set, and the full result is written to `<data root>\results\<jobId>.json`,
  whose path is returned. A result whose bulk is one text (an entry's markdown) is cut at the last
  heading or paragraph boundary before the cap instead, and its `fullResultPath` names a file
  holding the whole text; when that file already exists (an entry in the installed package) its
  own path is returned and no copy is written.
- **The cap is for the agent.** It applies where an agent receives a result. A job result the
  bridge reads itself, such as a write's preflight plan (which carries the exact code) or its act
  receipt, is kept whole until the bridge has read it. A failure or change report over the cap
  keeps its error and every receipt field and leaves out only bulk (a snippet's returned value,
  a log), largest first, then the tail of its receipt lists. A change record keeps its reports,
  with the queue receipt read with them, within the cap (whole report in the results folder). A
  service reply carries that recorded outcome and always fits the 256 KiB service frame.
- **Timing in results.** Scheduled calls report queue and execution times in `queueReceipt`. A
  refusal for contention names what it waited behind in `queueReceipt.blockedBy`, and
  `sw_status.queue` lists each slot's running and queued jobs.
  The log and monitor retain detailed timing (§13). When an efficiency flag fires, one `hint`
  line is added to the result (§13.3).
- Paths are `SwPath` values in the caller's style (§9). Status-like results carry `asOf`.
- **Safety policy.** A change's result and `sw_change` carry its `policy` (§12.7), and `waived: true` when a
  rule was waived (SPEC/11 §9; from S2, since S1 waives nothing). A refusal names the safety rule that refused it
  (SPEC/11 part A, §2.2 item 4).

- `extension_open` keeps the package identity, tool names and fallback instruction when
  it cuts a long skill at a Markdown boundary. The result links to the package's skill file
  through `fullResultPath`.

### 10.2 Jobs

Every call that reaches the worker is a job with an id. A change (§12) is a job that went through
the gate; its id is the `changeId`.

The [two-client interface](concurrent-clients.md) describes queue receipts, measuring a live
part, and carrying its optional state precondition into a subsequent write.

- **Queue wait.** A read waits at most 5 s for the worker, then returns `sw_busy {what, since,
  changeId?}`. A write that finds the write slot taken is refused at once (§12.2).
- **Inline window.** A call returns within 20 s: either the result, or `{pending: true, id,
  stage}`. This holds for reads as well as writes, so a slow open never trips a client timeout
  (the SW-Agent Codex plugin configures 120 s per tool call).
- **`sw_change(id, waitSeconds = 45)`** long-polls any job: it returns when the job finishes or
  changes stage, or after `waitSeconds` with the current stage and the last log lines.
- **Progress.** When a request carries a `progressToken` the bridge sends MCP progress
  notifications: `ctx.Log` lines and a heartbeat while waiting. Claude Code allows a tool call
  about 28 hours of wall clock but drops a stdio call after 30 minutes without a response or
  progress; the inline window and the heartbeat keep every call inside both.
- **Deadlines** are hard (§7.4) and counted per phase:

  | Job | Deadline |
  |---|---|
  | read tool, `sw_query` compute | 30 s by default (`timeoutSeconds` on `sw_query`, at most 300) |
  | opening a document | separate, per open: 10 min by default; never counted against the 30 s |
  | gate preflight, SaveAs copies, verify | 10 min each |
  | packaged script, act stage | its `timeoutMinutes` from `script.json` (30 min if absent) |
  | snippet, act stage | 10 min by default (`timeoutMinutes` argument, at most 120) |
  | confirmation dialog | 10 min, then `not_confirmed`; not counted toward any other deadline |
  | journal replay | 60 s |

  Phase E3 sets bounded deadlines for the study slot's CAD work using the measured rebuild and
  export timings. Sim owns the study lifetime, including the external solver run.

- **Jobs survive disconnects.** A running job continues when its session drops. A change's report
  is in `changes\<id>.json` and reachable through `sw_changes_list` and `sw_change` from any later
  session; a finished read job's result is kept in memory for 1 hour. A dialog still waiting for a
  session that has gone is cancelled (§12.4).
- **`sw_cancel(id)`** is accepted from the owning session and from the tray only (§12.9).

### 10.3 Read-only tools (never gated)

| Tool | Returns |
|---|---|
| `sw_status(detail = "summary" \| "full")` | From the bridge cache (§8.4), instantly, with `asOf`: connection state, SolidWorks version and revision, pinned instance, elevation diagnosis; active document (path, type, configuration, selection count, sketch being edited); open-document count; current write (`changeId`, stage, session, agent, since); caller kind and distro; bridge, protocol, `Kit` and package versions; `health` (§7.3): `ok`, `warning` or `restart_recommended` with the timestamped warnings behind it; `safetyMode` (SPEC/11 §5.1): `mode`, `since`, the classes it `relaxes` in this build and the `relaxedPaths` it runs (`observed-read` in Auto from S3), the `floor` and `floorAsk` rule ids, `unrestrictedSnippets`, `observedReads` and `allowances`; `writeCapabilities.safetyMode` names the mode its `approvalPolicy` values apply in. `full` adds the open documents: path or title, type, active configuration, dirty, visible, opener. |
| `sw_feature_tree(file, filter?, detail)` | Features as name / type / suppressed / error, capped. A thin wrapper over `Kit.Read`. |
| `sw_references(file, traverse = "direct" \| "all", search = false)` | Live `GetDocumentDependencies2` result for one file; `search` applies SolidWorks' search rules. A thin wrapper over `Kit.Read`. |
| `sw_query(code, timeoutSeconds?)` | The read-only query tool (§11.1). |
| `sw_change(id, waitSeconds = 45)` | State or final report of a job or change (§10.2). |
| `sw_changes_list(limit = 10)` | Recent changes from the persisted records: id, tool, summary, stage, outcome, session, started, undo availability. Works after a restart or a context compaction. |
| `db_search(query, k = 5)` | Best-matching entries by BM25: id, title, entry status, majors, the code languages shown, the C# recipe's status, answers. |
| `db_entry(id, section = "recipe" \| "full")` | One entry. `recipe` returns the C# recipe (the entry's `.csx` sidecar) if it has one; otherwise the whole entry marked "no C# recipe; translation needed". `full` returns the entry and its recipe. Past the cap, cut as §10.1. |
| `api_status(member)` | Ledger rows for one API member: call form, status, note, purpose, majors, provenance. A named interface narrows the rows when some carry it (SPEC/03 §12.3). |
| `gotchas_for(members[] \| topic, language = "csharp")` | Gotchas tagged with those members or that topic, filtered by language tag (`csharp` and `all` by default; `pywin32` and `late-bound` on request). `topic: "always"` returns the short always-list. `language: "any"` drops the filter. |
| `scripts_list()` | Packaged scripts: id, title, params, effects, irreversible, status, majors, openTargets. |
| `kit_help(name?)` | The `Kit` reference generated from the assembly's documentation: an index with no argument, one class or member with one. |


### 10.4 Write tools (through the gate, §12)

| Tool | Does |
|---|---|
| `sw_run_script(id, params, dryRun = false)` | Runs a packaged script. |
| `sw_run_snippet(code, purpose, effects, targets = [], outputFolder = null, params = {}, newDocument = null, activeConfiguration = "restore", timeoutMinutes = 10)` | Runs one-off C# with `ctx`, full `Kit` and raw `ISldWorks`. `effects` is `read-only`, `edits-open-document`, `modifies-models` or `writes-new-files`. `ctx.Params` holds `params` plus the role names `targets` and `output` synthesised from the arguments, so a database C# recipe runs unchanged. |
| `sw_undo_change(changeId, route?)` | Takes a change back by the backup route (§12.8; `route: "undo"` is not offered, spike 2). Itself a gated write. |
| `sw_cancel(id)` | Cancels a job or change the caller owns (§12.9). Not gated. |

There is no separate save tool: a script or snippet declares `modifies-models` and saves through
`Kit.Docs.Save` (§12.3). Further dedicated write tools (replace a reference, save as, export) are
added only when a snippet pattern keeps recurring (§17).

The agent-v1 assembly creation route accepts declared, saved native parts. First save can name multiple owned untitled parts in one request. The tray lists every destination, and the worker remaps each document to its verified saved path. The supported assembly workflow saves the parts first, inserts them by path, then saves the assembly in a second approval. The `isolatedAssemblyCreation` and `firstSaveSet` entries in `sw_status.writeCapabilities` report the attached worker's boundaries. [Assembly experiments and installed acceptance](spikes/09-assembly-edits.md)

A first save, single or in a set, to a file that does not exist is not refused because of an open document whose unloaded sub-assemblies were not read: nothing can have loaded a file that is not there. The ownership check stays as it was; only where it would refuse such a save does a stricter proof take its place. In preflight and again just before saving, that proof requires that no document or listed component names the destination or has its file name in another folder, and that no open document holds the unsaved document: as a component's or view's model, through a component without a complete path, or by name in its reference list. A view or reference that cannot be tied to another, existing, saved file refuses, as does a component or view that is not loaded and has no file (an unsaved part has none), and so does an answer from SolidWorks that says neither same nor not same. The receipt states `destinationWasVacant`, names the documents with an unloaded sub-assembly and states that a component of this file name below one could bind to the new file. Not detected: a part mirrored from the unsaved part that also lists a saved reference (the worst case is a wrong link, never an overwritten file). Whether a component below an unloaded sub-assembly takes a new file of its name is unknown (experiment 1c), so the same-name refusal and the receipt's risk text stay. Where the ownership check passes, nothing new refuses: a document that holds or lists another file of the new name is noted in the receipt. Replacing an existing file is checked as before. A component hidden below an unloaded sub-assembly that already points to a missing file of exactly this path will find the new file when it is next loaded, as it would after a save by hand.

A checkpoint's part content records suppressed features instead of refusing them: the feature's row carries a suppressed mark, its dimensions and sketches are compared like any other, and the receipt states how many there are and that nothing more of their definitions was compared. Only the state in the configuration being read is recorded; a change of suppression in another configuration is not noticed. A suppressed feature whose state cannot be read, or a sketch that cannot be verified still refuses. A sketch met after a suppressed feature gets no weaker backup; one met before it keeps the waivable rule it always had. Routes that replay an edit keep refusing suppressed features. SolidWorks does not report a feature below the rollback bar as suppressed (experiment 2b), and such a part is read as before: users leave the bar up on purpose.

For a first-save set, preflight captures each owned part's Exact content and checks that the native solid can be copied. The approval hash binds each part's content digest and body count. The full content stays in the private preflight directory while approval and execution are pending. After approval, the worker checks the planned state and Exact content, then captures and validates an owned checkpoint for every part before the snippet can save any destination. An act-time scope or proof refusal before the snippet reports `set_refused`. Each native part save compares its live source and reopened file against the verified pre-pass baseline. The live comparisons use the canonical Exact rows described below. Only reopened copies contribute to the receipt's curve rebase count. Per-member dispositions, curve rebase counts and stage timings are retained with the change. The receipt also records the worker's dispatched compute deadlines and timing journal entries under `artifactCaptureTimings.preflight` and `artifactCaptureTimings.act` when each phase ran. If that worker exits during the act, the receipt keeps the confirmed saved and verified dispositions and identifies the surviving ownership uncertainty. An external worker exit does not establish that input was held or that an untitled model remains open.

The agent-v1 live assembly edit route targets one open, visible and writable assembly with one observed configuration and direct part occurrences. It describes suppressed occurrences without loading them and reports an explicit load or resolve as a topology change. Declare the saved part paths the snippet will insert. Preflight verifies a reopened native assembly copy with the original external reference paths. It checks supported content and geometry for loaded embedded virtual parts and reports unavailable child evidence. The protected-part reads cover equation-driven curves in every protected component part, including user-owned parts. Converting a face, or offsetting a face or an edge, also makes one sketch relation for which SolidWorks reports no entities. It is compared by its type and suppression; the sketch's segments, points and other relations are compared as ever. The assembly edit reports `sketchRelationNotRead` for each saved or embedded part holding one, and a part or assembly checkpoint lists it as a coverage limit, saying one or more sketch relations without giving a number; the owned-artifact cleanup proof compares them the same way and does not say so. Any other relation without entities, and one with no sibling of its type that has them, is still refused. Whether a sketch's external reference is broken or locked is not noticed. A comparison of that was built and dropped (branch `fix-in-context-sketch-status`): the benefit was small, and locking or breaking a reference whose status also moves when its source is suppressed or unloaded was never tested, so it could fail a good write. The worker reads those parts in place and verifies their Exact content after the edit. The route never keeps a change to a part the assembly loads, in any mode (SPEC/11 §6.4 item 6, #64). A protected part (a saved component, or any declared input the assembly holds after the edit) changed in content, unit preferences, any configuration's material or appearance, or clean before and with unsaved changes after, is refused with `scope.assembly-edit-loaded-part` (`verify_failed`); a part with in-context references to the assembly may turn dirty with unchanged content and is reported as `dirtiedReferencing`, but only when the snippet scan below finds nothing. A change no read sees (other document settings, other configurations' dimensions, per-body materials, display states) is a documented limit, and nothing is reloaded for it. Only a part with a detected change is reloaded from its saved file in place, and read again after one assembly rebuild, and only when that file is provably the version loaded: clean before, loaded writable, loaded writable at preflight with its file refusing a deny-write open there (spike 3: SolidWorks holds a part it loaded writable against other writers; a read-only load is not probed; the probe runs at preflight because at act it would break the act's own oplocks), the file as preflight recorded it, and the save time SolidWorks recorded parsing and matching the file. Otherwise the refusal says the part still holds the change because the file on disk may differ from the version loaded. When the snippet names a call that reaches another document or changes a part from the assembly (a syntax scan), the act keeps a live copy of each loaded part with unsaved changes before the checkpoint and the snippet, in every mode (`backup.assembly-component-copy` refuses when one fails); such a part, if changed, is named as still holding the change, with its copy. Resolve every lightweight occurrence before editing. The worker refuses lightweight inputs before checkpointing. CAM can prompt during the native copy, and successful checkpointing with CAM inactive still needs qualification on both revisions. [Installed occurrence evidence](spikes/09-assembly-edits.md#installed-occurrence-state-checks) [CAM compatibility evidence](spikes/09-assembly-edits.md#lightweight-checkpoint-compatibility-with-solidworks-cam) A later `sw_cleanup_change` of the created objects also closes the component inputs the edit had opened and left open, while they are unchanged and unused, and names any other (SPEC/09).

The worker reports created, removed, changed, moved and returned objects. Use `preserveExisting` with `mayChange` to allow movement of components identified by their exact identities. Use `expectNoNetChange` for the whole edit or `Kit.Assembly.Restoring` for a temporary scope. A caught scope verification failure still fails the change. Suppressing a loaded dirty virtual part can unload it, fail verification, and leave a retained checkpoint for recovery. The tray confirms cleanup of created objects whose dependencies can be verified. It may retain objects when unresolved or virtual occurrences prevent that check. For a saved assembly, cleanup can survive worker replacement while the bridge retains the original native lock identity and verifies the same open document lifetime. [Installed live assembly evidence](spikes/09-assembly-edits.md#installed-x32-qualification)

A verified preserving edit may report `changed.equations: true` with an ordered `addedEquations` list of native equation text and global flags. The Gear client matches those rows to the submitted local globals and dimension links, and binds each link to a uniquely named mate created in the same receipt.

`sw_status.writeCapabilities.liveAssemblyEdit` reports the boundary. Under SPEC/08's open policy, the guarded route is available to an attached worker that advertises it. The receipt distinguishes revisions of a verified major (evidence on 32.5.0, 34.0.0 and 34.1.1 covers every 2024 and 2026 service pack) from other attached revisions. The `equationCurves` fields under `liveAssemblyEdit` and `firstSaveSet` each require the corresponding worker capability and native evidence on the attached SolidWorks major version (§12, revision qualification).

Each Exact read evaluates both reported endpoints of an equation-driven curve. In an identity sketch plane, the shared clamped-knot and endpoint checks establish when either reported range, `[0, kN − k0]` or `[k0, kN]`, spans the entire knot support. The Exact row then stores the knot endpoints `(k0, kN)`, so the serialized rows and content hashes compare exactly. Live Exact rows keep reported ranges for nonidentity model-to-sketch transforms, including tilted bevel sections. Trimmed and otherwise unproven ranges also stay raw. The reopened owned-copy check retains its zero-origin rebase with endpoint checks, native length and the 33-sample proof. Equation text, knots, control points and the other content fields retain exact comparison. [Native rebuild evidence](spikes/10-equation-curve-qualification.md)

### 10.5 Error codes

| Code | Meaning | Agent should |
|---|---|---|
| `bridge_unavailable` | the shim cannot reach a compatible bridge | tell the user; retry later |
| `bridge_restarted` | the bridge went away while this request was in flight | call `sw_changes_list` before retrying a write |
| `sw_not_running` | no usable SolidWorks | ask the user to start it |
| `sw_lost` | SolidWorks exited during the call; for a change, the report says what was restored | check `sw_status`, re-plan |
| `sw_busy` | the worker is occupied or SolidWorks is not responding; carries `what`, `since`, `changeId?` | wait, or do something else |
| `sw_rejected` | SolidWorks kept refusing the call (retry-later) | retry shortly; the user may be mid-command |
| `sw_modal_dialog` | a SolidWorks dialog is holding the call (§7.3), or holds the start of a SolidWorks while nothing is attached (`waiting_on_dialog`, §7.3 startup watch); carries title and text. A dialog the user opened while no call is held gives `user_busy` instead, to calls that need the precheck and to reads that need a hidden open of a closed file (P4-5); reads of already-open documents go on | tell the user; do not retry until it is answered |
| `user_busy` | the user is in a sketch, a command, a PropertyManager page, a dialog or a tool window such as Measure; says which (§8.4) | wait for the user |
| `write_busy` | another change holds the write slot; carries `busy` (§12.2) | wait with `sw_change`, then re-read and re-plan |
| `preflight_failed` | a preflight check failed; lists the checks | fix the cause |
| `set_refused` | an approved first-save set failed its act-time scope or part proof before the snippet ran | inspect the named prerequisite and submit a fresh request if the scope changes |
| `not_confirmed` | the user cancelled or did not answer within 10 min | do not retry unasked |
| `cancelled` | cancelled by its owner or from the tray | — |
| `timeout` | hard deadline passed; the worker was restarted | read the report: it says what was restored |
| `verify_failed` | verification found a problem; names it | say so plainly; decide on `sw_undo_change` |
| `verify_incomplete` | the act finished but verification was interrupted; nothing was restored | check the result yourself; decide on `sw_undo_change` |
| `stale_change` | reserved for `route: "undo"`, which is not offered (§12.8); not returned today | — |
| `compile_error` | the code did not compile; diagnostics with lines | fix the code |
| `rejected_symbol` | `sw_query` used something outside the allowlist; names it | use allowed members, or `sw_run_snippet` |
| `query_failed` | the query threw at run time; the message carries the exception type and message, and no stack frames beyond the query's own | fix the query |
| `invalid_argument` | an argument was refused, such as a relative path (§9); names it and says why | fix the argument |
| `not_owner` | cancel or undo of another session's running change | — |
| `not_found` | unknown id, entry, script or member | — |
| `sw_faulted` | SolidWorks failed inside the call (`RPC_E_SERVERFAULT`, 0x80010105) and keeps running, possibly damaged; not a lost SolidWorks. It outranks `cancelled` for a call cancelled while it faulted. `sw_status.health` says `restart_recommended` for that SolidWorks from then on (§7.3); a job that reports such a fault under its own code (a write's `preflight_failed` or `verify_failed`) carries a `solidWorksFaulted` finding instead, with the same effect; a fault a job caught and carried on past is a `solidWorksFaultCaught` finding and only a health warning | stop changing models; tell the user to save and restart SolidWorks |
| `extension_failed` | The worker library failed to load or its entry failed during execution. |
| `extension_disabled` | An extension is disabled or quarantined and cannot accept jobs. |
| `extension_unavailable` | The front end could not start, exited, or returned a reply the bridge could not use. |
| `extension_invalid` | The installed extension or its advertised tools disagree with the accepted package. |
| `extension_timeout` | A routed tool exceeded the deadline in its declaration. |

SPEC/11 adds no error code. A refusal (`preflight_failed`, `verify_failed`, `not_confirmed`, a capability refusal)
carries the refusing rule's fields in `error` (SPEC/11 part A, §2.2 item 4).


### 10.6 Extension catalogue

| Tool | Does |
|---|---|
| `extension_open(name)` | Starts the enabled extension if needed, exposes its tools for this session and returns its identity, tool names and skill. Its description lists enabled extensions by id, with `extension_tools()` for overflow. |
| `extension_close(name)` | Removes the extension's tools from this session. |
| `extension_tools(name?)` | Lists installed extensions with availability reasons, or reads one extension's tool names, descriptions and schemas from its package. |
| `extension_call(name, tool, args)` | Routes the named tool without opening it. It uses the same schema, grant, deadline, progress and result as a call by the opened tool's name. |

A call by a tool's own name requires the session to open the installed package. `extension_call`
can bypass agent rules bound to specific tool names. Users relying on those rules can deny
`extension_call` in their agent and use opened tools. SolidWorks approvals apply to both routes.
A disconnected shim serves the shared list and the saved catalogue, with calls returning
`bridge_unavailable` until the bridge connects. Extension API 1 returns extension skill text
through `extension_open` while the generated plugins carry the shared `sw-agent` skill.

## 11. Query tool, script host and `Kit`

### 11.1 `sw_query(code)`

The agent writes one C# query; the worker compiles it, checks it, runs it on the STA thread and
returns only its value. One call replaces a chain of read tools.

```csharp
// "Which open assemblies reference a part that no longer exists?"
Read.OpenDocuments()
    .Where(d => d.Type == DocType.Assembly)
    .Select(d => new { d.Path, Missing = Read.References(d.Path).Where(r => !r.Exists).Select(r => r.Path) })
    .Where(x => x.Missing.Any())
```

- **Form.** The code becomes the body of `static object Run()` in a generated class with fixed
  `using`s. A single expression is wrapped as `return (…);`; otherwise it is statements ending in
  `return`.
- **Compilation.** A regular `CSharpCompilation` (not Roslyn scripting), loaded into a collectible
  `AssemblyLoadContext` and kept in an LRU cache keyed by code hash **and `Kit` version**. The
  code is parsed as a regular file, where `#r` and `#load` are errors, and the metadata and source
  resolvers are null as well. Roslyn is warmed at worker start.
- **Read-only is enforced by a member-level allowlist.** A walk over the semantic model rejects any
  symbol not listed by exact type and member. The list is a checked-in file, not namespace
  prefixes:
  - allowed: `Kit.Read` and its data types (plain data, never COM objects), `System.Linq.Enumerable`,
    the common collections, tuples and anonymous types, primitives, `string`, `Math`, `Regex`;
  - excluded by name: `ParallelEnumerable` / `AsParallel`, `Queryable`, `System.Linq.Expressions`,
    `GetType`, `typeof`, all reflection, `dynamic`, tasks and threads, `System.IO`, processes,
    interop, `unsafe`, P/Invoke.
  The refusal is `rejected_symbol`, names the symbol and points to `sw_run_snippet`. The walk
  fails closed (operation kinds it does not know are refused), and the list never holds a type a
  query could use to corrupt state shared with the rest of the worker (pooled buffers such as
  `DefaultInterpolatedStringHandler`'s, process-wide tables such as the string intern pool);
  SPEC/01 §8.2 has the details.
- **Everything runs on the STA thread inside the deadline:** the query, the materialisation of
  lazy sequences and the serialisation. `Regex` runs with a default match timeout set
  process-wide in the worker.
- **Limits.** Cooperative cancellation is checked inside every `Read` call; a query that ignores it
  (a tight loop) is ended by the hard deadline, which costs a worker restart and nothing else.
  **Unbounded recursion is treated the same way:** the STA thread has a 256 MiB stack reserve, so
  deep but finite recursion works; a stack overflow cannot be caught and ends the worker, the
  bridge restarts it, and the agent gets an error naming a probable stack overflow. The result
  walker that turns the value into JSON is iterative (or depth-capped) and detects cycles.
  **Compiling happens in the compile server** (§4.1), a child process with a hard memory limit
  (1 GiB) and a hard wall-clock kill (20 s): a query that costs too much to compile gets a
  `compile_error` and a fresh server, and the worker is never restarted for it. Fast checks before
  binding (code length, bracket, lambda and query nesting, a weighted binding cost, constant
  strings, the expanded size of every type) refuse the known costly shapes with a clear reason.
  Compiling never runs on the STA thread. The cache is bounded by count and by bytes. Result cap
  and truncation as §10.1.
- **Description.** The tool description is generated from the `Kit.Read` assembly documentation,
  trimmed to the 2,048-character limit; the full reference is `kit_help` and the skill.

### 11.2 Script host

Packaged scripts and snippets share one host contract. The three scripts in SW-Macro-Database
`scripts/` compile and run under it unchanged; until ported to `Kit.Docs` they are refused open
targets (§12.1, §15).

- **Form.** The code becomes the body of `static void Run(ScriptContext ctx)`; `System`,
  `System.IO`, `System.Linq`, `System.Collections.Generic`, `Kit` and the two SolidWorks interop
  namespaces are imported. `ScriptContext` lives in `SwAgent.Kit`. Same compilation, load context, cache key and null
  resolvers as queries. No allowlist: full trust (§2). Synchronous code only. Scripts run on the
  same STA thread, so the stack rule of §11.1 holds for them too: deep recursion works within the
  256 MiB reserve, and a stack overflow ends the worker and is reported as one. Scripts and
  snippets are compiled like queries, in the compile server (§4.1) and off the STA thread.
- **`ctx`** keeps its existing members. `Kit` is in scope next to it and uses the job's context
  (cancellation, journal, reporting) implicitly:

  | Member | Meaning |
  |---|---|
  | `ctx.Sw` | the worker's `ISldWorks`; scripts never attach or launch |
  | `ctx.Params` | `GetString/GetBool/GetInt/GetNumber/GetFile/GetFiles/GetFolder`; paths arrive as Windows paths |
  | `ctx.DryRun` | write nothing, log what would happen |
| `ctx.Document` | with `newDocument`: the document the worker created for the call |
  | `ctx.Cancel` | a `CancellationToken`; set by `sw_cancel`. `Kit` functions are checkpoints: they throw `OperationCanceledException` once it is set. `ctx.Log` never throws (the packaged scripts log, then stop on their own check of `ctx.Cancel`). Cleanup (`finally`, `Kit` scope disposal) never checks |
  | `ctx.Log(line)` | progress line: to the report, to MCP progress and to `sw_change` |
  | `ctx.Wrote(path)`, `ctx.Modified(path)`, `ctx.Skipped(path, why)`, `ctx.Failed(path, error)` | per-item results; verification compares them with the snapshot diff |

- **Snippets** are compiled the same way with a header synthesised from the tool arguments
  (`effects`, `targets` → role `targets`, `outputFolder` → role `output`, status unverified). A
  successful snippet's result carries `contributable: true`.
- **Rules for script authors** stay as in SW-Macro-Database `CONTRIBUTING.md`: only `ctx.Sw`, never
  close what the script did not open, restore preferences in `finally`, report every file, honour
  `DryRun` and `Cancel`.

- **Observed reads (SPEC/11 §6.1, stage S3; amended 2026-12-06).** A read-only snippet may ask for
  `verification: "observed"` or `"auto"` (default `auto` where the mode allows observed reads, `verified` elsewhere).
  Auto runs observed reads (`mode.observed-read`); Ask runs one after the user allows it in the override review (§12.4,
  stage S5), and Guarded refuses them. A worker without the `observed-read-v1` capability gets verified reads only. `auto` is decided on the worker before anything runs: observed
  for an assembly or drawing target, a closed or invisible target, or a part a visible assembly holds; verified otherwise.
  An observed read skips the verified read scope (`ReadScope`), document events (#51) and disk observation. It snapshots
  the open documents (path, title, visibility, dirty flag, update stamp, configuration, file stamp and, for an assembly, its
  lightweight count), the active document, selections, the `DocumentVisible` defaults and the working directory before
  and after the script, and reports every difference as a finding. A closed target is opened hidden with what is already
  loaded retained (it still lists its dependencies); an invisible one is read under the hidden-open claim; a target or
  dependency held lightweight by any open assembly is refused before any open (`scope.read-lightweight`,
  `preflight_failed`, every mode: opening it resolves the component, S0d). The after snapshot, the comparison and the
  restore of the visibility defaults and working directory run whatever ended the script, cancellation and the deadline
  included. A save during the read withholds the value (`floor.read-saved`, `verify_failed`). An observed read takes no
  write slot and writes no change record; the bridge keeps the last 200 in `observed-reads.json`, listed by
  `sw_changes_list includeReads`. A call queued behind a read the worker reported as observed waits for it, at most to
  the read's own deadline plus 30 s, instead of answering `sw_busy`.

### 11.3 `Kit`

Fresh code should only be the part that is new. `Kit` holds the scaffold every macro repeats and
the proven sequences from the database.

| Part | Does |
|---|---|
| `Kit.Read` | The query surface: open documents and their health (`Health()`: sketch edit, rollback, rebuild state, hidden documents included), references, feature tree, properties, configurations, and `Model`: features, dimensions, bodies and components in one bounded pass (`Kit.Docs.ReadModel` for a model already in hand, for snippets; SPEC/12). Returns plain data with `SwPath` paths; opens closed files hidden for the call (§8.3). A feature's type is `GetTypeName2`'s, except the `ICE` SolidWorks 2026 gives cut-extrudes and later boss-extrudes, which reads `Cut` or `Extrusion`. |
| `Kit.Docs` | Find, open hidden (mutex, read-only unless the gate granted the file), activate only when required and restore, save and save-as with reporting. Never closes what it did not open. |
| `Kit.Units` | mm↔m, deg↔rad (the API is in metres, always). |
| `Kit.Features` | Find by name, rename, folders; reports the type on failure. Handle caches live for one call and are dropped after any configuration add or switch (GOTCHAS §108, §113). |
| `Kit.Batch(doc)` | A `using` scope: `CommandInProgress` set, journaled and restored in `finally`. On the editor of a closed-part copy or of a legacy live edit, model view graphics and FeatureManager updates are turned off as well, journaled by the document's path. `Kit.Batch(ModelDoc2)`, the form agent-v1 and unrestricted snippets use, leaves them on: the document may be untitled, a title cannot identify it after a worker restart, so replay could not turn them back on. One `EditRebuild3` at the end. **Success is the diff of rebuild errors against the baseline**, not `EditRebuild3`'s return value, which is False whenever anything was already in error (GOTCHAS §58). |
| `Kit.Prefs.With(…)` | Change a preference and restore it; journaled. |
| `Kit.Select` | Selection helpers; refuses while the user is picking (§8.4). |

- **Ownership.** One C# project in this repo, built and tested in CI, shipped with the
  bridge and worker. A `Kit` change is a bridge release. `Kit` is also published as a versioned
  reference assembly, attached to each release on the anonymous release feed (§18), so
  SW-Macro-Database CI can compile recipes against it (§15).
- **Status.** Every public function that implements a database entry carries `[Entry(id)]`;
  scaffolding with no entry (`Units`, `Read`) carries none.
  Status is never copied into code: `kit_help` and the `Kit` reference read it from the installed
  manifest, and show "status unknown" for an id the installed package lacks (after a rollback). CI
  fails only when an `[Entry]` id is missing from the pinned manifest.
- **First ports.** The entries behind `Docs`, `Batch`, `Features`, `Select` and `Prefs` are ported
  to C# and verified on SolidWorks up front (Phases D and E1). The rest follow demand: monitor flags
  and the contribution loop (§17).
- **Promotion** touches both repos: code and tests here, the C# recipe and its evidence in
  SW-Macro-Database.

## 12. Change gate

Every write: **preflight → confirm if risky → backup → act → verify → report.** The bridge never
rolls back on its own judgement after a completed act: a failed verification is reported and the
agent decides, with `sw_undo_change` at hand. The one automatic restore is after a change
interrupted inside its act (§12.10).

This section describes Guarded, the default safety mode. In Ask and Auto (SPEC/11) proof, scope and backup checks and
the confirmation dialog can be relaxed, each relaxation recorded as a waiver, while the plumbing and the hard floor
never change. Only the user's safety mode in the tray has that effect; agent-side permission modes do not.

**Revision qualification.** Status, admission and the act-time recheck consult one table in
`SwAgent.Core` (`StepRevisionQualification`, SPEC/08 H1). Evidence on one service pack counts for
every service pack of the same SolidWorks major version (32 for 2024, 34 for 2026), as packaged
scripts already count their verified majors (§12.4). An `open` route runs on any attached revision
and discloses `unverified-revision` only for a major without evidence. A `verified-only` route runs
on any revision of a verified major. A known limit refuses one exact revision, and only with a link to
a recorded failure on that revision; an untested service pack is never refused by default.
A revision refusal names its safety rule (SPEC/11 §4.2): a known limit is `scope.revision-known-limit`, a revision
the worker has not reported is `plumbing.revision-unreported`, and any other refusal is `revision.unverified`.

### 12.1 Profiles, chosen from declared effects and live state

**Export profile:** every change whose `effects` is `writes-new-files`, whatever its targets'
state. Otherwise the profile is decided **from each target's live state at preflight**, not from
what the caller declared, and all targets of one change must land in the same profile; a mix is
refused with `preflight_failed` naming which target is which, and the agent splits the change.

| Target's state | Profile (if not an export) |
|---|---|
| closed in every running SolidWorks, not referenced by any open assembly, and not open visibly anywhere in its own reference closure | **file** |
| closed, but a member of its reference closure is open visibly in the user's session | refused: the save could write the user's live edits ("close Y first") |
| closed, but referenced by an open assembly as a suppressed or lightweight component (detection needs verification) | refused: work through the assembly, or close it |
| open hidden by the bridge (only between calls if the later cache exists) | **file**; released first |
| open and visible in the attached SolidWorks | **document** |
| loaded invisible but referenced by a visible document (a component of the user's open assembly) | **document**: it is the user's |
| untitled (never saved), named `doc:<title>` | **document** |
| loaded invisible, unreferenced by any visible document, not opened or dragged in by the bridge | refused: someone else's (SW File Manager), or the user's own, opened while `DocumentVisible` was off (spike 5; P5-2, confirmed by part D, shows it when it was in the listing read right after the visibility restore, and reports it otherwise) |
| open in a SolidWorks other than the attached one | refused |

| `effects` | Profile | Meaning |
|---|---|---|
| `read-only` | read (below) | read with full `ISldWorks`, change nothing |
| `edits-open-document` | document (a closed target fails preflight) | in-memory edit, nothing saved |
| `modifies-models` | document: edit and **save** (the explicit save path); file: the worker opens, edits, saves and closes | |
| `writes-new-files` | export | read the targets, write only under the output folder |

**Read profile** (`read-only`): for reads that need more than `sw_query`'s allowlist (a database
C# recipe for mass properties or a bounding box). It is a job, not a change: no write slot, no
dialog, no backup, no change record. Open targets are read in place. Apply the full user-busy
precheck to activation or selection and the narrower §8.4 dialog check to hidden opens;
closed ones are opened hidden and read-only and closed after. A full snapshot brackets the job.
A target or dependency change, any observed write to a watched file (even the user's own save),
or a failed restoration yields `verify_failed`. An unrelated document becoming dirty in memory is
listed under `changedDuringJob` and the caller receives the measurement if verification otherwise
succeeds. The worker preserves the user's latest document and selection. If ownership is ambiguous,
it leaves the current state alone and reports a verification failure. Two further changes are
expected, never failures, and are listed in the job's report: a document of the user's that loaded
invisible during the hidden open and was made visible (P5-2, `shownForUser`), and a read-only
document of the read that the user took over and that was made writable (P5-5, `madeWritable`)
(§8.3). Restore worker-owned activation after the show, respecting subsequent user input
([Phase D spec §§3–5](../SPEC/04-phaseD-shared-state.md)).

**Packaged scripts** without `openTargets: true` in their `script.json` are refused any open
target, whatever their profile, with "close X first" (they open and close documents themselves:
`upgrade-file-version` always calls `CloseDoc`). `openTargets: true` means the script uses
`Kit.Docs` and never closes what it did not open. `upgrade-file-version` (`modifies-models`, file
profile) and `split-configurations` (`writes-new-files`, export profile) get it once ported to
`Kit.Docs` (§15); `convert-step` (an export with no model targets) does not need it.

**Targets** are paths, or `doc:<title>` for an untitled document of the attached instance.
`targets = []` is refused except for new-document creation: `writes-new-files` with an output
folder (an export of nothing but new files), or `newDocument: "part" | "assembly" | "drawing"`.
With `newDocument` the worker creates the document visible, from the user's default template for
that type, and hands it to the code as `ctx.Document`; only `edits-open-document` is allowed. Its
baseline is empty, it stays open and visible after the change (the one exception to "leave
nothing behind", noted in the report), and its undo is closing it without saving. It is saved
later by an export with `doc:<title>` as its target: the **first save** of an untitled document
is the one export that may give a target a path, and the record remaps its identity.

Several document-profile targets: one `Kit.Batch` and one baseline per document. A snippet's own
`Kit.Batch` on a document the gate already batches is a no-op. A restore is all or nothing across
the targets, as §12.8 defines.

### 12.2 Write slot

- **One write slot** for the user's SolidWorks (how Phase E3's study slot, whose jobs act only on copies in a
  study's run folder, passes the gate is E3's to specify, §20 item 7), held from preflight to report, including the wait
  for confirmation. There is no write queue and never more than one dialog.
- A second write is refused at once with `write_busy` and `busy: {session, agent, changeId, stage,
  since}`. The refused agent may wait with `sw_change(<that changeId>)`; any session may poll a
  change, only its owner may cancel it. After the wait it re-reads and re-plans.
- `sw_status` and `status.json` show the current write. A read of a file that is a target of the
  current change says so in its result.
- After an interrupted change the slot is held as `needs_recovery` until recovery ends (§12.10),
  and during `left_open` until SolidWorks has been restarted. Reads keep working while SolidWorks
  answers. Changing the pinned instance is refused while the slot is held.
- A write-capable packaged script holds the slot through the dry run's final verification and report.

### 12.3 Stages

All backups are made by the worker inside the change's queue item (§4.1).

**Identity in the gate.** Every path a change acts on (preflight's "targets exist", backup,
replace, close by path, restore) gets its identity from the gate's probe
(`PathCanonicalizer.ResolveForGate`, §9), never from the lookup identity an `SwPath` carries.
The probe runs in preflight under the write slot. It asks the file system afresh for
every prefix it needs (the lookup skip list is neither read nor fed) and has 10 s in total per
path. If it cannot complete (a share does not answer or refuses, access is denied part-way down,
the root cannot be opened), preflight fails with `preflight_failed` naming the prefix and the
reason (with the Win32 code); the gate never falls back to the path's lexical form.

| Stage | File profile | Document profile | Export profile |
|---|---|---|---|
| **Preflight** (worker) | Targets exist, are writable, are file-profile (§12.1), are not someone else's. **No document in a target's reference closure is open and dirty in the user's session.** Output folder creatable; files already under it listed. Script params valid. Free disk space ≥ 2 × estimated backup size. | User not busy (§8.4), else `user_busy`. No target open read-only when the change saves. Lists every **dirty document in each target's loaded reference closure**; for `modifies-models`, one that is not itself a target refuses preflight ("saving X would also save Y, which has unsaved changes"). Baseline per target: dirty flag, feature list, rebuild errors and warnings (one `GetWhatsWrong` call), active configuration, update stamp; and for every open document referencing a target, directly or not: feature count and update stamp. Disk-space check. | Open targets: user not busy (dirty documents allowed). Closed targets: as the file profile, but opened hidden and read-only. Output folder creatable; files already under it listed. Disk-space check. |
| **Confirm** (bridge) | If risky (§12.4); then preflight runs again inside the queue item. | Same rule; most in-memory edits skip it. | Same rule. Always confirm an untitled document's first save. |
| **Backup** (worker) | Targets, their reference closure (saving an assembly can save its components: GOTCHAS §93), and every file already under the output folder (`SaveAs3` overwrites silently: GOTCHAS §34). | Disk files of each target and its loaded reference closure, plus a live copy of every open target and loaded dependency whose live state can be overwritten, including when the save flag is clear. A saved assembly copy can still reference original components. Verify the live and disk baselines independently before enabling the affected operation (SPEC/05 §§6–7). | Files already under the output folder and the targets' disk files. First save also captures the untitled live state (SPEC/05 §6). |
| **Act** (worker) | Full snapshot, then the code under its deadline. Before each save, `Kit.Docs.Save` re-checks the document and its loaded closure: anything the user has opened visibly meanwhile is not saved and is reported `Failed` ("opened by the user during the job"). | In this order (P4-4, adopted 2026-11-19): user input held off (§8.4: the window and a keyboard-only hook, P6-1); the precheck again, in the same STA work item, where a busy user releases the hold-off and ends the change `user_busy` with SolidWorks untouched (the backup stays); the full snapshot; then the code inside **one `Kit.Batch` per target**, with **no undo recording** (decided 2026-11-18: `route: "undo"` is not offered, and in spike 2 a recording made an earlier dimension change impossible to undo). **Never saves** unless the call declared `modifies-models`. The post-change stamp is taken at the end of act. If the hold-off cannot be put on, or the user ends it (Esc twice, the notification's **Release input**), (§8.4, P6-3), act carries on without it, and what the user changed meanwhile is reported as "changed during the job" through the stamp-and-snapshot diff. | Full snapshot, then the code. Open targets keep their path: exports go through `Kit.Docs.Export` (a SaveAs **copy**), except the first save of an untitled document. |
| **Verify** (worker + bridge) | Snapshot diff (§12.6); references of modified files re-read. | Diff against the baseline, using the rebuild `Kit.Batch` ended with (one rebuild in total); snapshot diff. | Snapshot diff; verify each open source's path, disk file and dirty flag. For first save, verify the approved identity transition, destination, resulting saved state and preserved live content (SPEC/05 §6). |
| **Report** (bridge) | Change record finalised (§12.7); slot released. | Same. | Same. |

**The checked agent-v1 act** (SPEC/11, SPEC/12). The act repeats the whole preflight after its
backups and before `Acting`, so drift before or during the backup is refused with nothing changed.
Before the backups, where it only reads the session and saves private copies, it checks only that
the user is not busy and, when the plan targets an open document, that it is still in the state
preflight observed (a request with `expectedState` is refused as stale). A document that no oplock
can observe, opened after preflight, is waived at act time in Auto mode and backed up, and the later
preflight then always refuses the change, because it finds a preflight waiver the plan lacks.
The live assembly edit route has no later preflight, so it repeats the whole preflight at the start
of the act. A checkpoint capture ends by reading the live content again and checking the document
state, the saved file, the copy, the active document and the open inventory. That end of the capture
is its validation before `Acting`; it is not repeated right after.

**No read is repeated where nothing lies between the two** (SPEC/12). Each comparison is against the
same fixed baseline, so the last one before a step with an effect (the snippet, a save, a publish)
and the last one of the write find everything an earlier one would. None of these changes a
baseline, the last check before `Acting`, the last check before a save or publication, or the final
check:

- A bystander check does not read the target's content, which it does not compare.
- A live assembly edit reads, before the snippet, only the inputs the worker opened; an assembly
  creation compares the capture it takes after opening its inputs.
- An export checks the session, the source, the private copies and the checkpoint inside the
  publication, after the snippet, the repeated preflight and the ownership walk; a batch compares
  the session inside each publication, and once on its own when nothing gets that far.
- The repeated preflight does not probe the content of a target the act holds a verified checkpoint
  of, in the state the checkpoint was taken. A change since then is refused by the session
  comparison that follows.
- A first save compares its saved file with the content and geometry its checkpoint capture read;
  the checkpoint is validated just before the save.
- A declared input a live assembly edit opens itself is observed up to SolidWorks' open, compared
  across it (identity, length, content hash and modification time), and observed again once loaded:
  SolidWorks' own open ends an observation, so none can span it (the exception to SPEC/05 §3 the
  owner accepted: unobserved from just before `OpenDoc6` until it is observed again after it). It
  stays observed after the worker closes a part the assembly does not keep. That span is not the
  only one: during a repeated checkpoint capture it is unobserved too, as every watched file then
  is, and compared afterwards (SPEC/12; accepted by the owner 2026-12-30).
- A live assembly edit starts from the repeated preflight's read of the assembly. From that read to
  the checkpoint's own copy, each component's save state and its position to the default tolerance
  must not change, whatever tolerance the edit allows. From the copy to `Acting`, the copy and the
  source are compared with the same read under the edit's tolerance. A failed checkpoint reads the
  assembly once more, to say when the cause is a change since approval.
- **Compute time before the snippet.** A job past its compute limit loses its worker, and after the
  snippet that leaves the edit unverified. So a live assembly edit runs its snippet only with this
  much left, and otherwise refuses before `Acting`: 1.25 times twice its last capture, the protected
  parts' pass and one comparison of the open documents, plus 5 s, plus 5 s for each declared part the
  worker has still to open. The two 5 s are allowances, not measurements. With the default ten
  minutes this begins with acts of about seven minutes. The estimates, and the time from the check to
  the snippet, of the snippet and of the verification, are logged (`assembly.timeCheck`), for failed
  writes too.
- **One repeated capture** (SPEC/12). SolidWorks' first save-copy of a freshly opened assembly moves
  its update stamp by one and turns its save flag on, with nothing else different. Neither change is
  accepted as part of that capture. Where the stamp is first seen moved by exactly one right after
  SW-Agent's save-copy, and the save flag is unchanged or went from off to on, the capture ends there:
  the copy is not opened and the source is not read back from it, since nothing vouches for that copy.
  The virtual parts, which the preflight does not read, and the saved assembly file are compared at
  once. A stamp first seen moved elsewhere gets the full verification first. The live assembly edit
  then requires the other open documents as before, discards the copy, repeats the whole preflight,
  compares the loaded virtual parts with what it read when it began, and captures once more, before
  `Acting`. For that time every watched file is unobserved (accepted by the owner 2026-12-30; SPEC/12). What may differ is the target document's stamp, moved by one,
  and with it its save flag, off just before SW-Agent's save-copy and on just after it. That preflight
  must observe exactly the new stamp and flag and otherwise bind as approved; the evidence is not
  adjusted. This is not a new permission: a second request from the agent approves exactly that state
  today. A second movement, a flag turned off, a flag change without the stamp, either change first
  seen at another step, a flag change in another document, or any other difference refuses. The flag
  cannot be cleared without saving or reloading the assembly, so it stays set even if the change is
  refused or undone, and the receipt says it was first seen on after SW-Agent's save-copy. What the
  receipt says the edit did to the save flag is measured from before that copy. A plan the user confirmed (`discardUnsaved`) is not repeated, since the
  request sent again would ask them again, and neither is one without compute time left for the
  repeat (a preflight, a whole capture and the comparison of the open documents) and for what the
  check before the snippet will then ask, so that a repeat that check would refuse is usually not
  started (a hidden open slower than two preflights can still be refused there, which is safe). A
  capture that ended at its save-copy counts as that plus two preflights for the hidden open and
  read-back it left out. The file
  observation is interrupted for the repeated preflight, before `Acting`: the approved files are
  compared by the preflight, and every watched file's identity, length and modification time across
  the gap. The report names the repeat, the stamps and the step after which the new
  one was first read. A first save that saves an assembly captures it after `Acting` and is not
  repeated.
- When the repeated preflight refuses an export before its publication, the session and checkpoint
  comparison runs first, so a change the snippet made is reported as that.

**Write boundaries.** Two stage changes happen inside the worker's queue item: backup → acting,
before the first effectful operation, and acting → verifying, once the act has ended. Only the
bridge writes the change record, so the worker asks for each one. It sends `writeBoundary` with a
nonce and a decision deadline (`deadlineMs`, 20 s) and blocks its STA until the reply.

- **The bridge decides once.** The decision runs on its own thread, not the thread pool. It
  rechecks the approval, the worker generation, the attachment, that the job is still running and
  the durable stage, then writes the record synchronously. Once the stage is durable the reply is
  committed: a failure after the write (a status listener, a lease note) is logged and never turns
  the answer into a refusal. A request that fails a check is refused, and the record stays at the
  expected stage.
- **The deadline binds acting only.** It starts when the bridge's pipe reader receives the
  request, on the bridge's monotonic clock. For acting, each lock is waited for only for the time
  left, and the deadline is the last check before the durable write: decided at or before it, the
  request is committed however long the write takes; past it, refused, and nothing was touched.
  The verifying request follows an act that has already happened, so refusing it for lateness
  would roll back a correct, approved write under exactly the load that made it late. It waits for
  its locks without a cap and is never refused for time; the job deadline still bounds it.
- **The worker never decides for the bridge.** It has no timer of its own. A job cancellation
  after the request was sent does not end the wait, and the worker goes on only after a committed
  reply. Under load a boundary can be late, but the two sides never disagree. Issue #57 showed the
  old failure: a worker gave up after a fixed 20 s while the bridge committed later, so the record
  said `acting` or `verifying` while the job had failed before that stage.
- **A refusal is a stage not entered.** Before `acting`, nothing was touched. A `verifying`
  refused by a failed check (another worker generation, a store failure) is an uncertain act. The
  record, still at `acting`, recovers it as one (§12.10).
- **Without a reply, the durable record decides.** Only the end of the worker or the bridge ends
  a wait without a reply. If the bridge never answers, its job deadline (§10.2) stops the worker.
  The bridge reads a finished job's stage only after any decision already in progress has been
  written. It refuses every request that arrives after the job has ended. So the record never
  moves past what the worker could have done.
- **Stopping during a boundary.** A worker waiting for a decision reaches no cancellation
  checkpoint, so a cooperative **Stop now** (§12.9) falls back to stopping the worker when the
  cooperative wait ends, and recovery reads the durable record. With worker kills disabled (a development test
  mode), a bridge that never answers leaves the worker waiting until its pipe closes.

The **explicit save path**: a change that declares `modifies-models` on an open document edits
and saves it in the document profile. It always shows the dialog, which says when the save will
also write the user's own unsaved edits to that document, and it always has the disk-file backup.

A write-capable script's `dryRun` skips the dialog, takes the file backup and runs with
`ctx.DryRun` under the write slot through verification and report. The expected diff is empty.

### 12.4 Risk and the dialog

The bridge's dialog is shown when **any** of these holds:

1. The change **saves an open document**: a document-profile target with `modifies-models`, or the first save of an untitled document by export.
2. A file-profile or export change (§12.1) made by a snippet, or by a packaged script that is not
   `verified` or whose majors do not include the running revision major (32 for SolidWorks 2024;
   majors are always revision majors, never years).
3. A packaged script is `irreversible`.
4. More than 20 targets.
5. A target is Sensitive or Critical by SW File Manager's criticality data. This rule is inactive
   until Phase H, so until then a verified script on 20 or fewer critical files runs unconfirmed.
6. `sw_undo_change` by the backup route (§12.8).

**Not shown:** a `read-only` job (§12.1); a document-profile `edits-open-document` change that trips none of 3–5, **from a
snippet or a packaged script alike**; a verified script's file-profile change that trips none of
3–5. The safety net of an unconfirmed in-memory edit is the backup taken anyway and verification,
which fails by name on any save it can tie to the call and on any change to a target's file or its
closure (§12.6).

The dialog is a WPF window from the tray app:

- Content: the session and agent asking; the change (script id and params, or the snippet code and
  its stated purpose, or the accepted extension identity and its preflight summary); the preflight checklist; the steps that follow (backup folder, action,
  verification); `Cancel` and a verb.
- **Topmost but never takes focus** (`ShowActivated = false`). **No default button**; Enter and
  Space do not confirm; the verb button arms about 1.5 s after the window appears.
- Waits up to 10 minutes, then `not_confirmed`. Cancelled when its session ends (after the grace
  period, §6.3) or by `sw_cancel`. Agent-side permission modes and "don't ask again" have no effect; only the user's
  safety mode in the tray (SPEC/11) does.
- The agent's call does not block on it: it returns `{pending, changeId, stage: "confirming"}`
  after the inline window (§10.2).

**Ask mode's override review (SPEC/11 §8, stage S5).** In Ask, a change whose plan carries waivers, an unrestricted
snippet and an observed read are shown in a second tray window, `OverrideReviewWindow`, with the dialog's safety
properties above (topmost without focus, no default button, Enter and Space ignored, the verb arming after 1.5 s,
10 minutes to `not_confirmed`). It shows the session and agent, the purpose, the targets and destinations, each waiver
(the rule's summary, its id and the specific message), the recovery and verification the job will have, the code, and
for a change that also trips this dialog, the write review in the same window: one window per change. Its buttons are
**Cancel** and **Allow once**, with a checkbox **Allow these rules for this agent session**. The approval binds the plan
hash, which covers the preflight waivers. Cancel or expiry ends the change `not_confirmed` with the first waiver's rule and
`declined: true` or `expired: true`; a decline is final in every mode, and the change releases its request key. The change record's
outcome is `not_confirmed` whenever an Ask review ended it (declined, expired, withdrawn), including a confirmation of a change a
session allowance covered; a plain tray confirmation of a change with no waivers that the user declines keeps today's outcome,
`failed`, as in Guarded. An
observed read waits in a read-pending ledger kept apart from the change history, so it never holds the write slot; the
agent polls its `r_` read id with `sw_change`. A session allowance lets later requests of the same session that raise only
allowed rules pass without a window, for 8 hours or until the session ends, the mode changes or the bridge restarts; it
never covers a floor-ask rule or this dialog itself, and `sw_status.safetyMode.allowances` and the tray's Safety mode menu
(with Revoke) list them. Moving to a stricter mode withdraws every open review, and the confirmation of a change an allowance
covered (`withdrawn: true`, `reason: "withdrawn"`, not overridable: the user's decision, like a decline); an answer that arrives
after the switch counts for nothing and grants nothing. The window shows what the change does, the skipped checks by id, the
targets, the recovery and the start of the code first; the verb arms only once the whole review has been in view.

### 12.5 Backup

- `<data root>\backups\<changeId>\` with `manifest.json` mapping each copy to its original
  canonical path and recording size, modified time and hash. SaveAs copies are marked as in-memory
  states. Never auto-deleted.
- The skill tells agents to prefer a new, empty output folder; then the output backup is empty.
- The change record lists every output file the change **newly created**, so a restore can delete
  them.

### 12.6 Verify

- **Full-API reads** follow §12.1 and SPEC/04 §3, including failure on any observed watched-file write.
- **Snapshot diff** (§8.2), for changes through the gate, with attribution:
  - a watched file the call was allowed to write (a `modifies-models` target or its closure, or a
    file under the output folder) is expected;
  - any other watched file changed **by** the job → `verify_failed`, file named
    (`undeclaredWrites`). For a call that declared no disk write (`edits-open-document`, `dryRun`)
    that means any save it can be tied to;
  - a target's or closure file changed in a call not allowed to write it (`edits-open-document`,
    `dryRun`, an export) → `verify_failed` whatever the evidence;
  - other changes without evidence → `changedDuringJob`, not a failure by itself.
  Also checked: documents the call left open; **a user document the call closed** (a failure);
  visibility, active document and preferences not restored (a document's visibility changed by
  P5-2's show and a read-only state changed by P5-5 are expected, reported, never `verify_failed`;
  §8.3, §12.1); `ctx.Wrote` / `ctx.Modified` claims
  that the diff does not bear out.
- **File profile:** references of every modified file are re-read; a reference that resolved
  before and does not now is a failure.
- **Document profile:** compare with the baseline. Failures: a feature in error or warning that was
  not before (a True return from the edit is not success); the active configuration changed and
  was not restored (unless the call passed `activeConfiguration: "leave"`). **Another document
  that became dirty**, neither a target nor a document referencing one, directly or not, is **never
  a failure: it is listed under `changedDuringJob`** (P2-7, below). Open
  documents that reference a target are expected to turn dirty (editing a part marks the
  assemblies using it modified: SW-Macro-Database
  `entries/assemblies/12-rebuild-scope-and-the-save-flag.md`) and are listed under
  `dirtiedReferencing` when their feature count and update stamp match the baseline. On the
  loaded-part edit (SPEC/11 §6.4 item 7), open documents derived from the target (an inserted or
  mirror part, a sub-assembly that holds it, an in-context reference to a referencing assembly)
  count as referencing documents too, rebuilt once in dependency order under the waiver (Ask,
  Auto). In Guarded, a visible part that only derived documents depend on is edited as before and
  its derived documents are left as they are, neither rebuilt nor dirtied (a result that reports
  one as dirtied is refused), reported as `staleReferencing` with a warning. On the live assembly
  edit (SPEC/11 §6.4 item 6), `dirtiedReferencing` lists the parts with in-context references to
  the assembly that the edit dirtied without changing what the read covers, accepted only when the
  snippet names no way to reach a part's document.
  **Loaded-child mate solve (approved 2026-11-21).** For a qualified edit or restore of one
  loaded child, the worker may accept a parent stamp change confined to its own native mate
  solve. Before acting, rehearse that solve on independent native copies and record the stamp
  delta and expected mate geometry. Check the live parent's stamp immediately before the
  solve, then require the exact rehearsed delta immediately afterward. Verify parent structure
  and content, child and sibling state, solved mate positions, and the original saved files
  independently. An unexplained stamp change, a new or removed feature or mate, or a
  mismatch in any of those checks fails verification. A stale change record still requires its
  own preconditions to match before a restore can act.
  *Adopted 2026-11-19 (P2-7, spike 2 user half):* every committed hand edit sets the save
  flag just as the job would, and the user can make hand edits during act even under the input
  hold-off, through SolidWorks' tool windows (§8.4), so the flag cannot tell the user's edit from the
  job's. Trade-off: a script that dirties an unrelated document is listed, not failed.
- A failure is reported in full. Nothing is rolled back automatically.

### 12.7 Report and change record

`changes\<changeId>.json` is written at **every stage transition**, not only at the end, so a crash
of the bridge leaves a record of how far the change got. It holds: id, session and agent, tool, script id or
snippet code and purpose, effects, each target with its profile, stage history with times, baseline, `backupDir`, created outputs, per-item results, `verification`,
post-change stamps, undo availability, outcome, and `evidence` (SolidWorks revision and what was
observed) for the contribution loop.

Stages: `queued`, `preflight`, `confirming`, `backup`, `acting`, `verifying`, `done`, plus
`needs_recovery` and `restore_pending`. Outcomes: `ok`, `preflight_failed`, `not_confirmed`,
`cancelled`, `user_busy` (the precheck found the user busy, at preflight or again under the hold-off
at the start of act, §8.4; nothing in SolidWorks touched), `verify_failed`, `verify_incomplete`, `timeout`, `restored`, `partial` (an undo stopped
or failed part-way, §12.8; or an open document holds a partial edit), `sw_lost`, `left_open`.

The tool result is the record's summary: `changeId`, per-item results, `backupDir`,
`verification`, `undo: "backup" | "none"` (`"undo"` reserved, §12.8), and `contributable`.

Since SPEC/11 the record, its pending and final results and `sw_change` carry `policy: {mode, consent, waivers,
recoveryLevel, verificationLevel}`. `mode` is the safety mode frozen at admission (also `safetyMode` in the frozen
request; Guarded for extension and service changes). `consent` is null until the exact plan is bound for backup, then
`user` (confirmed in the tray) or `not-required` (no confirmation needed), and from SPEC/11 S2 `mode-skipped` or
`allowance`; it stays null for a change refused, declined or expired before that. `waivers` lists each relaxed rule
(`ruleId`, `class`, `targets`, `message`, `foundAt`, `decision`). `recoveryLevel` is the route's own
`recoveryGuarantee` once the plan is bound, or the plan's weaker level when a backup rule is waived (SPEC/11 §6.5:
`disk-backup`, `unverified-copy`, `delete-outputs` or `none`; the unrestricted snippet's own levels from S2), and
`verificationLevel` is `full` once the plan is bound, or `reduced` when the plan names the comparisons it skips (a first
save from an unverified copy compares body count and solid only). A result with waivers also says `waived: true`. `sw_changes_list` has `mode` and `waivers` (a count)
columns; both are null for a record written before SPEC/11 and for an extension read.

A checked write's result can list `unchangedByNotices` (SPEC/12 "clean documents", off by default): for these documents, their content was not
read again after the write; SolidWorks reported no change. `bystandersPreserved: true` beside it still says the comparison
passed, which for the listed documents rests on that report and the cheap reads, not on a second read of their content.

### 12.8 Undo

`sw_undo_change(changeId, route)` is itself a gated write: preflight, a backup of the current
state (including the disk files a restore would replace, so the undo can itself be undone), the
dialog when rule 6 applies, verify, report, and its own change record.

The route is `backup`; `route: "undo"` is not offered (spike 2).

A live edit recorded at `disk-backup` (SPEC/11 §6.5) has no checkpoint to restore. Its undo is the `disk-backup-restore`
route: while the part is closed in every session, it archives the current saved file in the undo's own backup folder, puts
the backed-up file back by a staged move, and verifies its SHA-256. With the part open it refuses; reloading an open part
from the backup is not offered yet.

- **No undo route** (spike 2, `docs/spikes/02-undo.md`). Undoing in memory would have needed two
  things SolidWorks does not give an out-of-process client: the top of the document's undo list,
  to prove the change fresh (no API reads it; the stamp alone cannot prove freshness, since renames,
  custom properties and unrebuilt dimension changes move none of its numbers), and a recording
  (`StartRecordingUndoObject` / `FinishRecordingUndoObject2`) that `EditUndo2` reverts as one
  step (a recorded sketch and boss came back one feature at a time and the sketch not at all; API
  renames and custom properties are not undoable at all). The `route` parameter stays, so the route
  can return without a tool change if a later SolidWorks gives both; until then `route: "undo"` is
  refused with `invalid_argument` naming the backup route. Act records no undo step (§12.3), so the
  report never points the user to SolidWorks' own undo list; the backup route is the way back.
- **`route: "backup"`** (every profile). Always confirmed.
  The dialog lists the files modified since the change, which the restore would overwrite.
  - File profile: preflight as §12.3 (the bridge's own hidden copies are closed first; a target the
    user has opened since refuses with `preflight_failed`, "close it first"), copy the change's
    backups back, delete the outputs the change newly created, verify against the manifest.
  - Export profile: restore overwritten outputs and remove created outputs. The confirmed first
    save of an untitled document also restores its live content and untitled identity. SPEC/05 §6
    requires a verified undo and redo of the destination and live document before enabling first save.
  - Document profile: an explicit, confirmed restore of the open documents (spike 3,
    `docs/spikes/03-saveas-copy-replace.md`, proved both routes below).
    - **What is replaced:** select the required live or disk baseline for each member of the
      restore set. Compare live and disk states independently, including an in-memory-only edit
      to a clean-flagged document. The dialog names the live states it will write to disk and
      the report locates both originals (SPEC/05 §7).
    - **A file loaded only as a component** of a top-level document is **reloaded in place**,
      preferred: the worker makes the component read-only with **`SetReadOnlyState(true)`**, which
      releases the file and keeps a dirty component's unsaved state in memory until the reload
      (decided 2026-11-18, P3-4: spike 3's re-run found `ReloadOrReplace(true, same path, discard)`
      drops it at the release; where `ReloadOrReplace(true, same path, keep changes, …)` is used
      instead, its code 16, `swReadOnlyChanged`, is success), replaces the file, and reloads it
      (`ReloadOrReplace(false, same path, discard, force)`); the user's assembly stays open, then
      rebuilds. Spike 3 did this under an open, dirty assembly with no rebuild errors.
    - **A file open as a top-level document** (or one whose reload fails): **close → replace →
      reopen.** Every top-level document that has the file loaded and cannot be reloaded around it
      closes; the dialog names each document it closes or reloads. Spike 3: referencing
      assemblies and drawings reopened the replaced file with no errors and no rebuild errors.
    - **Parents:** SPEC/05 §7 requires a live-state comparison and preservation for every
      non-target parent the restore or its compensation could close or reload, even with a clear
      save flag. A top-level document that is dirty or untitled, other than the target, and
      would have to close refuses the restore (its unsaved state is not in the backup); the user
      saves or closes it first. One that stays open through a reload stays open and keeps its
      dirty flag (spike 3), *and (spike 3 re-run, 2026-11-18) its own unsaved edits, a mate on the
      reloaded component included, with no error.* *Possible limitation (same re-run, not yet
      settled): that mate seemed to keep its old solution after the component's file changed
      (part-b stayed where the old face was) through `EditRebuild3` and `ForceRebuild3`, and so did a
      saved mate after close → replace → reopen and `EditRebuild3`; nothing reported it. The new face
      was read in the part document only, and the mate's entity suggests the assembly solved against
      stale geometry it caches for the component, so a clean rebuild may not prove the assembly
      reflects the restored files; what verify must check after a restore is an open question for the
      Phase E2 spec (P3-5, §20 question 3).*
    - **Order:** the worker releases every reference it holds to those documents (and collects
      them); the reloads release their files; the closing documents close without saving; the
      files are replaced, never while any SolidWorks document still has one loaded, even read-only
      (decided 2026-11-18: spike 3 found a read-only load does not stop the copy), except the
      component being reloaded, which its release made read-only for exactly this copy; the
      reloads complete and every closed top-level document is reopened.
    - **All or nothing across the targets.** The files of all the change's targets and their
      closure are restored as one unit, whichever route each takes, from the **first release or
      close** on. If any step fails after that (a release, a close, a copy, a reload, a reopen), the
      restore is undone: every file already replaced is put back from this restore's own
      pre-restore backup (taken in its backup stage, above), released components are reloaded
      read-write, and closed documents are reopened from their disk files. The rollback opens
      no backup copy. The restore then fails naming the step that failed, and the change being
      undone is left as it was.
    - **Discarded unsaved state.** Whenever the restore discards a dirty document's in-memory
      state (a target or parent it closes, a component it reloads with discard, or a document the
      rollback reopens from disk), the report and the tray name that document together with the
      path of its pre-restore SaveAs copy as its unsaved state; the copy is never opened or saved
      over anything on the user's behalf. *(Tested by the spike 3 re-run, 2026-11-18, for a reloaded
      component with its own dirty window: the window stays open through release and reload; a
      release with discard drops the unsaved state at once, `SetReadOnlyState(true)` keeps it until
      the reload, and the pre-restore copy held it every time; hence the `SetReadOnlyState(true)`
      release above, P3-4.)*
    - **Partial.** If undoing the restore fails too, or the undo is stopped part-way (the worker
      dies or is killed, **Stop now**), the undo's own change record ends `partial`, listing each
      file's state (replaced, put back, untouched), each document's (open, closed, reloaded
      read-only) and each discarded unsaved state with its copy's path. It is
      **never resumed automatically** (§7.4 step 5, §12.10); the user retries through a new,
      confirmed `sw_undo_change`.
    - The dialog says that the user's earlier unsaved edits are written to disk this way. Never
      part of automatic recovery.

### 12.9 Cancel and deadlines

`sw_cancel(id)` is honoured only from the owning session or the tray. What it does depends on the
stage:

| Stage | Effect |
|---|---|
| `confirming` | the dialog closes; outcome `cancelled`; nothing was touched |
| `preflight`, `backup` | stops at the stage boundary; nothing was touched |
| `acting` | cooperative: `ctx.Cancel` is set and the code stops at its next checkpoint (§11.2). Verify and report then run on what was done; outcome `cancelled`; no automatic restore |
| `verifying` | ignored: verification always completes |

| Tray route | **Stop now** | **Force stop** |
|---|---|---|
| Owned untitled-part cleanup and first-save set | Request cancellation and wait for the act to finish at a checkpoint. A cooperative stop preserves the worker and its ownership records. If the job is still running at the end of the wait, stop the worker and recover (§12.10). | Confirm, then stop the worker without the cooperative wait and recover. |
| Other guarded write acts, including single first save, live edits, STEP export and assembly-edit cleanup | Stop the worker and recover (§12.10). | Confirm, then stop the worker and recover. |
| Other running worker jobs, including queries and preflight | Stop the worker using the existing recovery rules. | Unavailable. |

The desktop acceptance driver opens the registered Explorer tray menu, invokes the stop controls through Windows UI Automation, and records the window DPI and screen bounds for each native capture. The companion evidence PR records the hold notification, tray menu, stopping state, and Force stop confirmation. [Native capture evidence](https://github.com/M0ooBot/SW-Agent/pull/44)

While cooperative stop is pending, the input notification says **Stopping…** and offers
**Force stop**. The tray menu offers **Force stop** during guarded write acts. The confirmation
explains that the worker loses its ownership records and asks the user to close any unsaved
parts and assemblies SW-Agent left open. The menu
closes when the displayed job or worker generation changes. Both Force stop entry points bind
to the displayed job and generation, and recheck that identity after confirmation. A
SolidWorks dialog can stay open during Force stop confirmation. The worker stop waits for the
SolidWorks dialog to close. The reconciled receipt identifies every owned artifact whose proof
was lost with the worker.
Guarded writes snapshot the worker's open untitled ownership registry across all sessions during
preflight and act. Owned cleanup and first-save sets refresh the act snapshot while holding input. The receipt's
`ownedArtifactReconciliation.inventorySource` identifies the act snapshot, the preflight
fallback from the same worker generation, or unavailable evidence. The `ownershipProofLost`
entries omit verified closes and native path remaps. Each entry records that the last verified
inventory showed the artifact open. Its `agentDisposition` separately records whether SW-Agent
left the document to the user, a native mutation remains unconfirmed, or SolidWorks exited.
When only preflight evidence exists,
a fresh worker input hold cannot be verified, or a native close or save was in progress, the entry
reports `open-state-unconfirmed` so the user can check the live document. The guarded input
thread reports its hold every two seconds. A pending release or cancellation, expired hold, or stale clock
invalidates the bridge's evidence.

Owned cleanup and first-save sets use a hang guard for each planned stage of preflight and act.
A member stage uses that member's originating capture cost, and a job-wide stage uses the sum for
its members. Job-wide stages include Recheck, workspace integrity, pre-pass work, the snippet,
manifest writes and the acting and verifying boundaries. The allowance is the rounded-up cost in
milliseconds at 20× for save sets or 16× for cleanup, plus 30 seconds, capped at 600 seconds per
stage. A missing capture measurement or the development measurement mode assigns the full
600 seconds to the affected stage. `JobDeadlines.ComputeMs` accounts for every permitted start,
including repeats, as the sum of each stage's allowance multiplied by its start count. The active
stage controls enforcement and the job has no fixed total ceiling.

After writing a stage's start to the timing journal, the worker sends the job ID, member reference
where applicable, stage and sequence. The bridge validates the stage and its remaining starts
against its own plan and starts the allowance from its capture records. The worker waits for the
refreshed clock acknowledgement before the stage's budget check. The input hold and tray countdown
follow that clock. If a stage hangs, the bridge stops the worker and reconciles owned artifacts
from the available inventory, including when the stop happened during preflight.
[Calibration and measured stage accounting](spikes/10-gear-cleanup-timing.md)

A script's `timeoutMinutes` and a snippet's deadline on the other routes are hard deadlines on the act stage; time
waiting for the dialog does not count. Every other gate step has its own deadline (§10.2).

### 12.10 Interrupted changes

A change is interrupted by a deadline kill, a worker crash, a bridge crash, SolidWorks exiting, or
a worker stop from **Stop now** or **Force stop**. The bridge finds it from the change record (also at start-up: any record not in a
final stage) and runs §7.4 with the slot held as `needs_recovery`.

- **Interrupted before `acting`:** nothing was touched; outcome `timeout` for a deadline kill,
  `sw_lost` if SolidWorks exited, otherwise `cancelled`.
- **Interrupted inside `acting`:**
  - **File edits and exports** restore attributable changes once the affected paths are free.
    Verify the backup hashes and removal of owned outputs. Preserve a later writer's content
    and any ambiguous path. Finish safe independent work, report conflicts and offer a confirmed
    restore. SPEC/05 §4 defines per-file restart behavior and outcomes.
  - **Document-profile targets** are never restored on disk while open. Outcome `partial`: the
    report says the open document holds a partial edit and offers the confirmed restore of §12.8
    (reload in place, or close → replace → reopen). If SolidWorks exited, the report points to
    the SaveAs and disk copies that hold the pre-change state; outcome `sw_lost`.
  - **A document-profile `sw_undo_change`** interrupted part-way is not resumed or rolled back
    automatically: its record ends `partial` with each file's state (§12.8), and the user retries
    through a new confirmed restore.
- **Interrupted after `acting`** (during `verifying` or later): the act completed, so nothing is
  restored; outcome `verify_incomplete`.
- **A write boundary in flight** (§12.3) when the worker or the bridge stops is decided by what
  is durable. A record still at `backup` was interrupted before `acting`. A committed `acting`
  is treated as possibly acted, even if its reply never reached the worker.
- If journal replay could not finish, the outcome is `left_open`. A record with a file restore
  still to do stays `restore_pending`, and the restore resumes after SolidWorks has been restarted.
- **An unrestricted snippet** (SPEC/11 §7.5, Ask and Auto only, from S2) interrupted inside `acting` ends `partial` and is never
  restored automatically: SW-Agent cannot know what it changed. The record lists its live copies and disk backup, and
  the write slot is released once SolidWorks is attached again instead of waiting in `needs_recovery`.

## 13. Speed and live monitor

### 13.1 Speed

Where time goes today, biggest first: model turns (10–30 s each), expensive SolidWorks calls
(`ForceRebuild3` 25 s vs `EditRebuild3` 0.8 s on the same part; tree listings 3.7 s on a
560-feature part), then process start, attach and late-bound cross-process COM.

- **Fewer turns:** `sw_query`, `Kit` and scripts (§11).
- **Fast defaults:** `Kit.Batch` (`CommandInProgress`, one cheap rebuild; updates off where §11.3 says), per-call
  feature-handle caches, activation only when required.
- **No per-call overhead:** the worker stays attached and uses early-bound interop; reads pay a
  cheap stamp, not a snapshot (§8.2).
- **Timing log from Phase A:** every call records queue wait, SolidWorks time, serialisation time
  and result size to `logs\timing-<date>.jsonl`. `SwAgent.Smoke --timing-report` summarises it.
- **Where a write's time goes (SPEC/12).** A write job's line also has `route`, `phases` and `calls`.
  They are optional, so older lines, an older worker or an older bridge still work. Names and
  numbers only: never arguments, code, paths or results.
  - `route`: `agent-v1/<plan route>` (a save set is `agent-v1/FirstSaveSet`), `unrestricted`,
    `cleanup`, each with `/preflight` for its preflight job (`agent-v1/preflight`); other write
    tools by their worker tool name.
  - `phases`: exclusive times that add up to the job's worker time (`workerMs`). A phase inside
    another takes its time out of it. `compile`, `staQueue` (waiting for the STA thread),
    `preflight`, `recheck` (scope checked again), `snapshot`, `backup`,
    `lastLook` (an unrestricted act's looks for late documents before Acting, SPEC/11 §7.3),
    `reopenedCopy` (hidden opens of copies, including their comparison), `fileCheck` (saved files
    unchanged), `inputHold`, `boundary` (the bridge commits the change stage), `ownership`,
    `snippet`, `rebuild`, `save`, `verify`, `snapshotDiff` (the session compared after the
    script), `restoreSession`, `close`, `report`, `serialise`, and `unattributed`, the rest. A
    write route that calls none of these reports mostly `unattributed`.
  - Regions of an act (not cleanup, which runs no script): from the Acting boundary to the
    script's first line `beforeSnippet`, the script `snippet`, from its last line to the Verifying
    boundary `afterSnippet`. A region's own entry is its time outside any phase; a phase inside it
    is `region/phase`, so a region's entries add up to the time spent in it. `snippet` is the
    agent's code with its raw SolidWorks calls; `snippet/kit` is time in Kit calls, and
    `snippet/save`, `snippet/rebuild` and `snippet/reopenedCopy` are SW-Agent's work they start.
    A callback the script passes to Kit counts as `snippet/kit`.
  - `openDocuments`: how many documents were open when the job first listed them.
  - `calls`: the ten SolidWorks and Kit members the script spent the most time in, with call
    count and self time, and `(other)` for the rest. Time inside a nested timed call counts for
    that call only. The worker's compile server rewrites each such call instruction of a compiled
    script to a generated method with the same stack signature that calls the member in a
    `try`/`finally`, so arguments, `ref`/`out`, COM identity, exceptions and line numbers are
    unchanged. Chosen over wrapping COM objects, which would change identity, casts and what
    SolidWorks receives back, and over rewriting source, which would have to reproduce C#'s COM
    rules (omitted `ref`, indexed properties, evaluation order). Not timed: `dynamic` and
    reflection calls, delegates made from a member, calls inside generic code (and calls that pass
    a type parameter on), and calls the worker makes itself (those are in phases). Packaged extensions are compiled elsewhere and are not rewritten. Measured overhead: 43 ns a
    call in a Release build (1 ns for the same call uninstrumented), against tens of microseconds or more for a cross-process COM call.
  - Rewritten methods are prepared (JIT-compiled, which runs nothing) before the job reaches the
    STA thread. If the runtime rejects one, the script is compiled again without timing, so a bad
    rewrite cannot fail in the middle of a write. A failed or oversized rewrite also leaves the
    script as compiled.
  - Each capture of the open documents' state adds one line to the worker log
    (`job.capture <job> ms= documents= dirty=`); the same switch turns it off.
  - Switch, for development: while `script-call-timing.off` exists in the data root, scripts run as
    compiled. It is read at each compile, and the two modes are cached apart. The worker log's
    `script.calls` line says which mode each script ran in.
  - A write the worker never answered (killed, or died) still gets a line with its `route` and no
    `phases`; the report counts those per route, outside the medians.
  - The script path is warmed by the worker in the background once it has sent `ready`, so that
    ready is not delayed; a script arriving meanwhile waits for that one compilation at most.
  - `--timing-report` prints, per route, the median and p90 of each phase, and the members with
    the most total time.
- **Targets** (to confirm once measured): a read tool adds < 50 ms over the SolidWorks work
  itself; a cached query adds < 20 ms; first query after start < 1 s.
- **Later, only if the log shows it** (Phase I): running chatty walks in-process. SolidWorks loads
  add-ins under .NET Framework, so this needs a separate .NET Framework build of the in-process
  part, not the .NET 10 `Kit` as is; the job dispatch between bridge and worker is the seam that
  stays. Whether an add-in can be registered per user (HKCU) or an in-process macro through
  `RunMacro2` avoids admin rights needs verification.

### 13.2 Live monitor

A constantly updating view of every tool call, for the user. It costs no tokens.

**Event sources**, merged by the bridge into one stream:

- **Bridge events:** one per call: the timing record (queue wait, SolidWorks time, serialisation
  time, result size and estimated tokens), session, tool, outcome, flags. Calls through `Kit` also
  record which SolidWorks members took the time; raw `ISldWorks` calls in a snippet count only in
  its total.
- **No monitor hooks for now.** Claude Code hooks could add model time per turn and name agents,
  but only by matching hook events to MCP requests by arguments and time, and every prompt in
  every session would start a process. They are deferred until Claude Code passes a session or
  agent id to MCP servers (needs verification). Until then: events name the session; a **turn** is
  a run of one session's bridge calls with no gap over 2 minutes; the gaps between those calls give
  the model's time per step. The direct-COM warning hook (§2) is separate and stays. If hooks are
  added later, `--hook` strips payloads to metadata (no prompts, no tool input or output) and the
  hooks are `async` and matched to the bridge's tool prefix.
- **Codex** sessions are treated the same way.
- Token counts are estimates (about 4 characters per token): good for spotting outliers, not for
  billing. OpenTelemetry export from the engines is a possible later source of real counts.

**Views**

- **`SwAgent.Monitor`**: a text UI in a WezTerm side pane, connected to the pipe with role
  `monitor` and subscribed to the event stream: connection state, current write, a rolling table
  of recent calls with their timings and flags, and per-turn model vs tool time. Below the session
  and flag counts it shows the day's SPEC/11 measures (§13.3): direct-COM advisories, waived
  changes and observed reads, with the relaxed rules by id. Layout and keys are in the Phase F spec.
- **`status.json`**: rewritten by the bridge on every event by atomic replace (retried when a
  reader has it open). Holds `asOf`, connection state, SolidWorks version, active document,
  pending confirmation, current write, last-call time, flag count and the safety mode
  (`safetyMode: {mode, since}`, SPEC/11). Like tool results, it names
  sessions by their `s-` label (`session`, `service.initiatingSession`), never by session id. The WezTerm
  profile and the Claude Code status line (`~/.claude/statusline.py`) read the file directly; no
  process is started per refresh.

### 13.3 Flags and hints

Defaults; thresholds are configurable in `monitor.json` and will need tuning.

| Flag | Fires when | Hint to the agent |
|---|---|---|
| slow SolidWorks call | one call's SolidWorks time > 2 s; names known slow members (`ForceRebuild3`, tree walks) when `Kit` recorded them | yes: a `Kit` fast default or a different API call |
| big result | estimated result > 5k tokens | yes: `detail: "summary"`, a filter, or a query |
| repeated reads | the same read tool 3+ times in a row in one turn | yes: one `sw_query` |
| many small steps | in one turn, model time > 3× tool time with 5+ tool calls | yes: a query, a script or a `Kit` function |
| retry loop | the same tool fails and is retried 2+ times | yes: read the error; check the database |
| direct COM | the shell hook showed the agent a direct-COM advisory: a raw-COM write warning, or the once-per-session reminder (§2) | yes, through the hook's own output |
| queue wait | waiting for the worker > 1 s | no |
| waiting on you | a confirmation dialog open > 30 s | no |

- A hint is one line appended to the tool result that raised the flag, at most once per flag per
  turn per session.
- Flags are saved with the timing log, so `--timing-report` lists the most frequent ones; that
  list drives which `Kit` functions, scripts and tool changes come next.
- **Safety-mode measures (SPEC/11 §9 item 4).** The timing log also gets one `safety` line for
  each change whose act ran with a waived rule (`waived_change`) and each observed read that ran
  (`observed_read`), with the change or read id and the relaxed rule ids; metadata only. The
  monitor counts the day's lines next to the day's direct-COM advisories, each change, read and
  advisory once, and a bridge restart counts them again from the day's log. `--timing-report`
  prints the same counts over all the logs, by rule id. A change refused, declined, or stopped
  before its first write (`not_confirmed`) relaxed nothing and is not counted. A falling
  direct-COM count after SPEC/11 is the measure of its success.

## 14. Knowledge package and agent setup

### 14.1 Package

The bridge installs and updates the SW-Macro-Database release package under `<data root>\skills\`.

- **First run:** `knowledge.pin` holds the database tag and its asset digest; the bridge downloads
  that asset (or the installer carries it, Phase G) and installs it through the same checks as a
  download. The pinned version is the floor: rollback never goes below it (SPEC/03 §13.5).
- **Check:** shortly after start, every 24 h, and from the tray. `GET …/releases/latest`
  anonymously with the stored ETag. Network failure is silent and logged. A **transient** failure (network,
  rate limit, cut-off download, disk) is retried an hour later and never recorded as a refusal; only
  content that fails the checks below is refused (SPEC/03 §13.2).
- **Verify:** the asset's `digest` must be `sha256:…` and match the bytes. Extract to a temp
  folder; reject any entry with `..`, a rooted path or a drive. `package.json` must list every file
  with a matching hash and nothing unlisted may exist. The package's **minimum `Kit` version** must
  not exceed the running `Kit`; otherwise the package is refused until the bridge updates.
- **Install policy:** if the set of scripts (ids and hashes) is unchanged, install at once with a
  tray note. If any script was added, changed or removed, the update waits for a **review
  dialog**: release notes, one row per script with effects, `irreversible` and status, a source
  viewer, `Later` / `Install`.
- **Install:** move to `skills\<version>\`, build the search index, update `current.json` (keeping
  the previous version), regenerate the plugin folders (§14.3).
- **Rollback** from the tray swaps current and previous; the rolled-back version is not offered
  again until a newer one appears.

### 14.2 Lookup tools

- `db_search` queries a SQLite **FTS5** index (BM25 over title, answers, keywords, api, body), **built at
  install from the manifest**, so the package stays byte-identical. The package ships `search.sql` in
  its skill folder: the table definitions and the ranking queries with their weights, which the
  stand-alone `lookup.py` runs too, so both rank the same; `search-tests.json` holds the match-text
  vectors and test questions both must pass. Gotcha metadata comes from the package's `gotchas.json`
  (SPEC/03 §5).
- `db_entry` returns the C# recipe when there is one, else the whole entry (§10.3), cut past the
  result cap with the entry's file as `fullResultPath` (§10.1).
- `gotchas_for` filters by member and language tag. The short **always-list** is in the skill body
  and behind `gotchas_for(topic: "always")`, so sub-agents and compacted contexts can get it again.
  It is not in the server instructions (size limit) and is not tracked per session.

### 14.3 Claude Code plugin

One plugin, `sw-agent`, is the install unit: the MCP server entry (server key `swagent`), the
hooks, and the skills (`sw-agent` from this repo; `sw-macro-database` and `sw-macro-contribute`
from the installed package). The bridge generates it into a **local marketplace** in the data root
and regenerates it on every bridge or package update with a bumped plugin version. **Verified
2026-11-18** (Claude Code documentation, SPEC/01 §10): a plugin with a relative source in a
marketplace added from a local folder is loaded in place from that folder at every session start,
not copied into Claude Code's cache, so a regeneration needs no `claude plugin marketplace update`
or `claude plugin update`: sessions pick it up at their next start (or `/reload-plugins`).

- **Two builds of the one plugin**, same name and content, differing only in command lines:
  `plugin\windows\` (shim exe, `--caller windows`) and `plugin\wsl\` (`sh -c 'exec
  "$HOME/.local/bin/sw-agent-shim"'`, so one build serves every distro and user name). Each side
  registers its own.
- **Tool names** are `mcp__plugin_sw-agent_swagent__<tool>`. Hook matchers and any allow rules use
  that prefix.
- **Hooks in the plugin:**
  - `PreToolUse` on the six file tools `Read|Edit|MultiEdit|Write|NotebookEdit|Grep`: denies paths
    naming a `.sldprt/.sldasm/.slddrw` file, ignoring case. Decided locally from the path; the
    bridge is not contacted. The Windows build runs the shim's `--deny-check`; the WSL build is a
    `sh` script that hands the input to the same Windows shim through interop, so paths are judged
    as Windows opens them, and falls back to an extension check when the shim cannot run (SPEC/01
    §10). (Plugins cannot carry permission rules, so this is a hook.)
  - `PreToolUse` on the shell tools (`Bash`, and `PowerShell` where Windows-native Claude Code has
    it): the direct-COM advisory (§2). The WSL build's script passes the distro's Windows path of
    `/` (`wslpath -w /`) to the shim as `--wsl-root`, so the advisory can read scripts and the
    opt-out file that live in the distro.
- **Server instructions** are a few lines: what the server is, start with `sw_status`, use the
  `sw-agent` skill, how pending results and `sw_change` work.

### 14.4 The `sw-agent` skill

Body, in this order: start with `sw_status`; never drive SolidWorks COM outside the bridge; the
always-list of gotchas (copied from the installed package's `always: true` gotchas when the plugin
is regenerated, so it has one source); look things up with the `db_*` tools before any API work and respect the
C# status; prefer a dedicated tool, then a verified script, then `sw_query` for reads and a snippet
for writes; a short `Kit.Read` reference and `kit_help` for the rest; keep every call
self-contained; pass paths through `Kit`, Windows paths to raw API calls; with sub-agents,
parallelise lookups and planning but keep SolidWorks calls to one agent; explain a write before
calling it; declare effects truthfully and prefer a new, empty output folder; on `pending` poll
with `sw_change`; on `write_busy` wait, then re-read and re-plan; read `verification`, say plainly
if it failed, and decide about `sw_undo_change` with the user; after a restart or compaction call
`sw_changes_list`; offer `sw-macro-contribute` after a write that proved something new.

### 14.5 Agent setup (tray menu)

- **Claude Code, Windows-native:** adds the `plugin\windows` marketplace and installs the plugin
  through the `claude` CLI.
- **Claude Code in WSL:** per chosen distro, runs the `claude` CLI **inside the distro** with
  `wsl.exe -d <distro> -- bash -lc '…'`. It locates `claude` explicitly (login shell, then an
  interactive shell, then common install paths such as nvm's, since Ubuntu's `.bashrc` stops early
  in non-interactive shells) and reports a clear failure if it cannot. It adds the `plugin\wsl`
  marketplace, installs the plugin, and writes the `~/.local/bin/sw-agent-shim` launcher (a plugin
  loaded in place from a local marketplace has no updates to turn on, §14.3). It never edits `~/.claude.json` itself.
- **Codex, Windows-native and WSL:** the dev install builds local marketplaces in
  `plugin\codex-windows` and `plugin\codex-wsl`. It runs `codex plugin marketplace add` and
  `codex plugin add` on each selected side, using the Windows shim or the distro's WSL launcher.
  The plugin packages the same skill, local MCP server, and a `PreToolUse` guard. The guard blocks
  shell and patch inputs that explicitly name a SolidWorks binary. It lets commands that only read
  metadata name such a file (§2). It gives the same advisory as Claude Code for plausible direct
  COM commands. Globs, variables, script contents, aliases,
  and other sources of indirect paths require the skill's
  rules. Use `/hooks` in Codex CLI or **Settings > Hooks** in the desktop app to review and trust
  the generated guard. In Phase F the tray can use the same registration commands. The current
  Codex CLI installs a cached plugin copy. Refresh it using `codex plugin add sw-agent@sw-agent-codex`
  and open a new session if the generated marketplace source changes (§19 Phase C).
- **WezTerm CAD profile** (`wezterm/sw-agent.lua`): a launch entry that opens Claude Code in the
  chosen folder, a status bar that reads `status.json` in Lua (SolidWorks version, active document,
  pending confirmation, current write), a side pane running `SwAgent.Monitor`, and key bindings for
  common asks.

## 15. What SW-Agent needs from SW-Macro-Database

The work is done in the SW-Macro-Database repo; **how** it gets there is
`docs/SW-MACRO-DATABASE-PLAN.md` (the "plan" below). This section is the contract SW-Agent depends
on. Phase A runs on a schema-1 package (today's format, built from a pinned commit); nothing in the
database blocks Phase A or B.

| # | Contract | Plan | Needed by |
|---|---|---|---|
| 1 | **One entry status plus a C# recipe status** in flat front-matter keys (decided 2026-11-19, SPEC/03 §4: no status per language): the recipe is only a `ctx` + `Kit` recipe in the entry's `.csx` sidecar; existing C# is the `language` value `csharp-standalone`. No status claims more than its source supports. The manifest exposes the entry's and the recipe's status. | SPEC/03 §4; steps 3, 7 | Phase C |
| 2 | **Majors are revision majors** (32 = SolidWorks 2024): written in the front matter (`majors`, set from legacy `verified_on` text at migration and checked against it by `validate`) plus those of passing evidence records for new verifications (`result`, `scope`); the manifest carries the effective list (SPEC/03 §4). | §7; steps 3, 5–7 | Phase C |
| 3 | **Gotchas** one file each, numbers kept, tagged by member and language, with an `always` flag; `GOTCHAS.md` generated. | §5; step 4 | Phase C |
| 4 | **API ledger** as `api-ledger.json` in its real shape (rows per call form, status enum with `fails` and `absent`, notes, provenance). | §6; step 5 | Phase C |
| 5 | `script.json`: explicit status ("verified" needs evidence), `read-only` kept, `edits-open-document` added, `openTargets` (default false) and its direct open/close check. | §8; step 6 | Phase C |
| 6 | Package v2.0.0: manifest schema 2, `search.sql` (table and ranking query), `lookup.py`, `minKit`, asset `sw-macro-database-<version>.zip` (workflow included), rewritten skills. | §10–11; step 7 | Phase C |
| 7 | C# recipes and scripts compile with the shared wrapper template against a **pinned `Kit` reference-assembly version** and the SolidWorks 2024 interop; a required CI check once §20 Q2 is settled, a developer-machine run until then. | §9; step 8 | Phase D |
| 8 | `split-configurations` and `upgrade-file-version` ported to `Kit.Docs`. | §8; step 9 | Phase E2 |
| 9 | C# recipes, with passing SolidWorks 2026 `smoke` evidence, for the entries behind the first `Kit` functions. | step 10 | Phases D–E1 |
| 10 | The manifest is the one source of truth for C# status; this repo's CI checks `Kit`'s `[Entry]` ids against the pinned database tag. | (this repo, against v2.0.0) | Phase D |

Phase D publishes a v0 `Kit` reference assembly (`ScriptContext` and the `Kit.Read` surface) and the
wrapper template on the public release feed, so row 7 can land before `Kit` has write helpers; until
then `kit.version` is only the version string `minKit` is checked against (SPEC/03 §8.7). Pinning runs both ways: this repo's CI pins a database tag; the database's CI
pins a `Kit` version. Neither repo's CI tracks the other's head.

## 16. SW File Manager

**Now** (a small change in the SW File Manager repo, shipped with Phase D):

- Take the shared mutex around hidden-open sequences and `DocumentVisible` toggles (§8.6).
- If the hidden-document cache is ever built (§8.3): read `heldFiles` and hold the named event.
- Separately, and not blocking SW-Agent: move SW File Manager from .NET 8 to .NET 10.

**Later** (Phase H, in the SW File Manager repo):

- SW File Manager stops driving COM and uses the bridge for **all** SolidWorks access, as a plain
  MCP client on the pipe (hello role `app`). Its live polling uses the bridge's cached status, so
  it is never answered `sw_busy` during a batch.
- It exposes its own tools (`app_find_files`, `sw_where_used`, `app_problems`, criticality) as
  **its own MCP server**. Agents register two servers. If SW File Manager ships these as a
  SPEC/09 extension, the bridge can instead expose the package's tools through its session catalogue.
- It publishes criticality as a read-only local data file (SQLite) that the bridge reads for risk
  rule 5 (§12.4).
- Its Ask buttons send a prompt to WezTerm.

## 17. Contribution loop (later phase, lower priority)

Not yet reviewed in detail; build after the team release. The aim is that what agents learn on
real work flows back into SW-Macro-Database without anyone writing it up by hand.

- **Capture, locally and silently.** For each snippet and script run the bridge stores under
  `<data root>\contrib\`: the code, outcome, SolidWorks revision, API members used, COM errors with
  the member that threw, and the verification result. No prompts. Paths and file names are
  scrubbed to placeholders at capture.
- **Detect candidates:**

  | Candidate | Signal |
  |---|---|
  | new evidence | a verified recipe or script ran clean on a revision major not in its majors |
  | C# recipe | a successful C# snippet did what a Python-only entry describes (this drives the per-language migration) |
  | new gotcha | the same COM error repeats, or a workaround followed a failure |
  | API ledger row | a member was used that the ledger does not list |
  | new entry / `Kit` candidate | a pattern recurs N times with no `db_search` match |

- **Review.** A tray **Contributions** window lists candidates. **Draft PR** hands one to an agent
  running `sw-macro-contribute`, which writes it in the database's format, runs `build_manifest`
  and `validate`, and opens the pull request. One PR per suggestion, never auto-merged; the
  database's CI validates it.
- **Teammates** with repo access open PRs the same way; without it they export a bundle for
  someone who has.
- A candidate that becomes a `Kit` function follows the promotion rule in §11.3.

## 18. Distribution

- **Velopack** provides a per-user installer. The tray checks GitHub releases and notifies the user.
  Choosing **Update** downloads the offered version and applies it when both slots are idle. The bridge and worker are
  self-contained on .NET 10, so teammates need nothing else installed. The update feed must be
  reachable anonymously: if this repo stays private, releases go to a public releases-only repo.
- Velopack owns `%LOCALAPPDATA%\SwAgentRelease\`. The standard development binaries use
  `%LOCALAPPDATA%\SwAgent\app\`, so the release installer preserves them before an explicit migration.
  Data, the stable launcher, the shim and the monitor remain in the data root (§5).
  The Run entry and scheduled task (§6.4) start the release through the stable launcher.
- **Uninstall.** Velopack's fast uninstall hook removes the release-owned Run entry and scheduled
  task. The tray's **Remove agent setup** unregisters client plugins and WSL launchers before
  ordinary Windows uninstall. Uninstall leaves the data root, including backups, change history
  and recovery records, in place.
- The Phase G Windows installer and SW Agent binaries ship unsigned. `Kit` ships inside the release.
- Extension API 1 packages ship separately through GitHub Releases or local zip archives. The
  tray verifies each package against its inventory and presents its publisher, hash, front-end
  command and requested effects for review before enabling it.
- Teammates without WSL use Windows-native Claude Code or Codex.
- The bridge never sees or stores an engine's credentials.

## 19. Phases

Each phase gets its own spec under `SPEC/` with the detail; this section fixes the order, the
scope and the acceptance tests. Each phase ends runnable. Acceptance runs on copies of real files,
on **SolidWorks 2026** (34.0, `C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (3)\`), the version the
author works in and where most database evidence comes from. The build target and minimum stay
**2024** (its interop; newer members late-bound, §3), so 2024 joins the test matrix before the
team release (Phase G); other versions join once teammates' versions are known (§20).

### Phase 0 — spikes

Throwaway code, written the way the worker will run: **C#, early-bound, out of process**
(pywin32 results do not transfer). Each spike ends in a finding in `docs/spikes/NN-<name>.md`,
and §7, §8 and §12 are updated where a fallback is taken. The write gate is not finalised before
spikes 1–7 are in.

| # | Spike | Questions | Preferred | Fallback |
|---|---|---|---|---|
| 1 | Kill mid-call | What does SolidWorks do when its COM client is killed during a call; how soon does it answer a new client? Can a new client close a document the dead client still referenced, and how soon (`HiddenDoc.cs` notes SolidWorks will not close a document a client holds)? Does the heartbeat's posted message make `MessagePending` fire reliably while a call is blocked behind a SolidWorks dialog (§4.1)? | Recovery order of §7.4; the dialog refinement of §7.3 | `left_open`, restore after a SolidWorks restart; if the posted message does not make `MessagePending` fire, deadlines are suspended for as long as any dialog is up (§7.3) |
| 2 | Undo | Do `StartRecordingUndoObject` / `FinishRecordingUndoObject` out of process give one named undo step that undo reverts? Does recording survive `Kit.Batch` and `CommandInProgress`? Can the undo list be read out of process? Which user edits move the update stamp, feature count and save flag? Do save, rebuild or a configuration switch clear the undo stack? Can recordings be open on several documents at once? | `route: "undo"` with the freshness rule of §12.8 | Backup route only |
| 3 | SaveAs copy and replace | Does a silent SaveAs copy of a dirty part, assembly, drawing or untitled document leave its path, title, dirty flag and references untouched? Can an open document's file be overwritten or deleted? After close → replace → reopen, do referencing assemblies and drawings accept the replaced file? Can `ReloadOrReplace` with a read-only toggle replace a component's file without closing the user's assembly? | Dirty-document backup and restore (§12.3, §12.8) | Disk-file copy only; the report says the unsaved pre-change state has no backup |
| 4 | User-busy detection | Can an active sketch, a running command (`GetRunningCommandInfo`) and an open PropertyManager page be detected cheaply? Does a hidden open during a user command disturb it? | Precheck of §8.4 | Detect what is possible (active sketch at least); rely on the input hold-off or the stamp diff |
| 5 | Hidden documents and the user | With a file open hidden and read-only: what happens when the user opens it, or an assembly using it; is it read-only for them; does a later close take their window? Are references dragged in by a read-only hidden open read-only for the user? Does a document the user opens from Explorer during a `DocumentVisible(false)` window open invisible? | Settles the `DocumentVisible` race for open-use-close, and is the input for a later cache (§8.3) | Keep the visibility window as short as possible and document the race |
| 6 | Input hold-off | Does a worker-owned input-blocking window, or a low-level hook filtered to SolidWorks windows on its own message-loop thread, keep the user out of SolidWorks during act, leave other apps untouched, let SolidWorks' own dialogs be answered, and vanish when the worker is killed? | Input held off during act (§8.4) | Detect user changes afterwards by stamp diff and report |
| 7 | Bridge start and shim life from WSL | Does a WSL-launched shim start the bridge through the scheduled task, detached, with the right token, without holding the interop call or its stdio? Which trigger works under Native AOT? Does the Windows shim exit when its WSL client dies? | COM trigger from the shim (§6.4) | Detached `schtasks /run`; failing that, Run key only, and `bridge_unavailable` tells the user to start SW-Agent |
| 8 | WSL filesystem paths | Does SolidWorks open and save model files under `\\wsl.localhost\` correctly? | Supported, with the note of §9 | Refused in preflight, with advice to work under a Windows drive |

**Status (2026-11-18; spikes 4, 5 and 6 and spike 2's user half on 2026-11-19)**, findings in `docs/spikes/`; all runs on SolidWorks 2026 (34.0.0),
automatic, with the user's consent (spikes 4, 5 and 6's manual steps, and spike 2's user half, done by the user):

| # | Finding | Outcome |
|---|---|---|
| 1 | `01-kill-mid-call.md`, finished | **Preferred.** A killed client's call runs to completion; its documents close at once (outcome "closes within about a minute"); the heartbeat signal is proven, so §7.3's refinement is the rule |
| 2 | `02-undo.md`, Phase D follow-up complete (2026-11-19) | **Fallback:** backup route only; the undo list cannot be read (2024 nor 2026 interop; SolidWorks shows it on screen only, a recording as one entry that `EditUndo2(1)` does not revert as one) and a recording is not one undoable step (§12.8). The tested forward hand edits set the save flag. Hand undo after saving a dimension can leave the flag clear with a different live value; rename and custom property leave the stamp; the planned snapshot covers them (§8.4, P2-6 adopted); another document turning dirty is listed, never failed (§12.6, P2-7 adopted) |
| 3 | `03-saveas-copy-replace.md`, finished (re-run done 2026-11-18: dirty drawing, dirty component window, parents) | **Preferred,** and `ReloadOrReplace` replaces a component's file without closing the user's assembly (§12.3, §12.8); a mate to a replaced component may keep its old solution (§12.8) |
| 4 | `04-user-busy.md`, finished (re-run P4-7 done 2026-11-19, (d) in a second run the same night; the user did every step); open: a floating layout (before the team release) and a drawing view's sketch with no tool | **Preferred, with more signals.** A running tool, PropertyManager or modal command shows in `GetRunningCommandInfo` (id ≠ -3; an Extrude from a closed sketch too); a sketch with no tool only in `GetActiveSketch2`; Measure, Mass Properties and a Modify box only as windows owned by the frame (Measure an `Afx:` window, the others `#32770` dialogs); a rename and a context menu only in the frame thread's focus and capture; a component edited in context only in `IsEditingSelf` (false); a modal also as a disabled frame. In a drawing `GetActiveSketch2` is non-null even idle. About 9 ms of COM (median, with clause 4) plus about 2 ms at most of Win32, nothing blocked. A hidden open disturbed neither a sketch tool nor the Extrude PropertyManager; during Measure it left the result on screen but Measure stopped measuring the next face (twice, no control). Rule P4-1 adopted (§8.4); adopted after the re-run: P4-8 (its owned-window test narrowed to dialogs and Measure, a GUI-thread clause, a floating-layout check before the team release) and P4-5 (a read's hidden open ends `user_busy` while a dialog or Measure is open). Adopted after (d): P4-9 (a component edited in context is busy, by `IsEditingSelf`) and P4-10 (the active-sketch clause not for drawings); open: a drawing view's sketch with no tool |
| 5 | `05-hidden-docs.md`, finished (part D done 2026-11-19, P5-6) | **Preferred for a user who opens a hidden document or its references:** they get that same document, visible (read-only for the target and for some references, repeatably; the takeover makes it writable with `SetReadOnlyState(false)`, P5-5 adopted after D4), and the visible-target check stops every close of it (§8.3). **The race:** a document the user opens while `DocumentVisible` is off loads invisible and stays invisible. Guard P5-1/P5-2 (live sweep limited to target + `GetDocumentDependencies2`, D2; invisible newcomers in the listing right after the restore made visible, D1, then the user's active document restored) confirmed by part D and to ship; until then the window stays as short as the open and the race is documented. P5-7 and P5-8 proposed |
| 6 | `06-input-holdoff.md`, answered except the release key; P6-1 to P6-6 decided; re-run P6-7 parts D (twice) and E done 2026-11-19 (the way out, the wheel, a floating panel); later [Host trials](spikes/06-input-holdoff.md#2026-11-20-host-owned-hold-off) measured both tray actions, modal stacking, the five-second stall, taskbar focus and a floating PropertyManager edit | **Preferred.** A worker-owned window over the frame and a low-level hook each kept the mouse out of SolidWorks, left the user's other app alone, let SolidWorks' message box be answered, and vanished at once on a worker kill. The window does not see keys; the hook blocked them. Mechanism adopted: the window for the mouse plus a keyboard-only hook (P6-1). Ctrl+Alt+Break was never pressed (the keyboard has no Pause/Break key); the way out decided: click SolidWorks then Esc twice, the tray notification's Stop, the automatic end at act's deadline (P6-2, P6-4). Parts D and E proved the first: the click brought SolidWorks to the front and Esc Esc ended the hold-off, while a single, held, 2 s or 0.72 s pair of Esc did not. Esc on SolidWorks' own box answered it without ending the hold-off. Stop is untested. The window swallows the wheel. Under the hook alone a click cannot even bring SolidWorks to the front. SolidWorks' tool windows stay live (a floating CommandManager started a sketch during a hold-off), and the diff covers what they commit. `CommandInProgress` blocks nothing (§8.4) |
| 7 | `07-bridge-start-wsl.md`, finished (Native AOT run 2026-11-18) | **Preferred.** Both triggers start the bridge correctly from WSL, under JIT and Native AOT; the COM trigger is the shim's, `schtasks /run` the proven fallback; the shim needs no parent-liveness check (§6.3, §6.4) |
| 8 | `08-wsl-paths.md`, finished (re-run 2026-11-18: cause found, `\\wsl.localhost` references never resolve, `\\wsl$` does in every order) | **Fallback:** SolidWorks documents on the WSL filesystem are refused (§9); support through `\\wsl$` (P8-4) kept as an option for a later phase (§20) |

Follow-up re-runs (automatic unless the row says it needs the user):

| Spike | Re-run | When |
|---|---|---|
| 2 | Parts S and T with a rebuilt dimension change as the recorded step, so "save, rebuild or a configuration switch clears the undo stack" and "several documents at once" get real answers (finding 02, P2-3) | **done 2026-11-18**: save and rebuilds keep the step, a configuration switch empties the stack; recordings on several documents work, undo acts on the document it is called on |
| 2 | Reflect over the 2026 interop (`SOLIDWORKS (3)\api\redist`) for undo-list members, since the running 2026's type information could not be read (finding 02) | **done 2026-11-18**: none |
| 2 | Completed the user follow-ups on 2026-11-19. In the final run, Ctrl+Z after Ctrl+S reverted the dimension to 20 mm with stamp 148 and flag false. Disk reopen returned 25 mm. One Ctrl+Z on the F2 rename before saving left the new name. See finding 02 and SPEC/04 §2. | Phase D snapshot evidence complete |
| 3 | A drawing dirtied by a real edit, SaveAs-copied; a component whose own window is open and dirty, then `ReloadOrReplace` (finding 03, P3-3) | **done 2026-11-18**, with a parent's unsaved edits through a reload |
| 4 | **P4-7 (needs the user, looking at SolidWorks):** a hidden open while Measure shows a result (cleared? still measuring?); an Extrude started from a closed sketch; which signal sees Mass Properties, a Modify box, an in-place rename, a context menu; the window list for a floating PropertyManager, Task Pane, toolbars and CommandManager and an undocked FeatureManager (for P4-8); in-context editing in an assembly, and a drawing; whether the polls hide a rubber-band line | **done 2026-11-19** (run `20261119-020514-spike04`): Measure kept its result but stopped measuring the next face, twice (P4-5 revised); a closed-sketch Extrude shows only as command 8; Mass Properties and Modify are `#32770` dialogs owned by the frame, a rename an `Edit` focus, a context menu the capture (P4-8); the polls do not hide the line. **(d) done 2026-11-19** (run `20261119-033751-spike04`): a component edited in context is missed by the rule (command -3, no sketch, no window) but `IsEditingSelf` reads false and `GetEditTargetComponent` names it (P4-9); an idle drawing reads an active sketch, a false alarm (P4-10); Mate (90), a drawing's Line (43) and Smart Dimension (1516) are commands; the drawing's line did not flicker. **Not run:** the floating layouts (the Task Pane step left no window, the toolbar and CommandManager steps were skipped, the PropertyManager and FeatureManager steps dropped; checked before the team release, on a machine where someone floats panels). Optional: a Measure control with no hidden open |
| 5 | **Part D (P5-6; needed the user):** D1 `Visible = true` on a document the user opened inside the window (with and without a model view), and a second File > Open of it; D2 whether every document a hidden open drags in (in-context part, assembly, drawing) is inside target + `GetDocumentDependencies2`; D3 a real hidden `OpenDoc6` as the window, with the user opening a file during it (D1 and D3 settle P5-2's cut-off: which newcomers are shown); D4 `SetReadOnlyState(false)` on a read-only document the user took over, and whether a component's read-only load in part B repeats on fresh files; D5 the assembly's graphics after `QuitDoc` of a part it holds, and the renamed feature's name read before and after | **done 2026-11-19** (run `20261119-012618-spike05`): D2 all in scope; D1 a normal window; D3 no busy open (`OpenDoc6` failed at once while the user's Open box was up: seen once, no control; P5-7); D4 writable in place, saved, and `part.SLDPRT` read-only again on fresh files; D5 the unsaved rename kept in memory, its save flag cleared |
| 6 | **P6-7 (needs the user):** the way out on a keyboard without Pause/Break. ~~From another app's focus, clicking SolidWorks and then pressing Esc Esc ends the hold-off, but a single Esc, a held Esc and two Esc 1 s apart do not~~ (**done 2026-11-19**, part D, run `20261119-013937-spike06`: the click brought the frame to the front, Esc Esc about 150–165 ms apart ended it twice, a single, a held and a 2 s pair did not; and part E: 0.72 s stays on, 0.36 s ends). ~~Esc still answers a SolidWorks dialog~~ (**done**, part E: the box closed, the Esc was not counted, the hold-off stayed on). The tray Stop. ~~The window and the keyboard hook together~~ (**done**, part D). Keys into SolidWorks under the window alone, after its dialog closes and after a taskbar click. A layout where z-order can be judged (SolidWorks maximised, the box raised while the user is in another app). ~~The wheel~~ (**done**, part E: swallowed by the window). A hold-off thread suspended for 5 s (SolidWorks' input, the desktop's mouse, hook removal). When a killed setter's `CommandInProgress` clears. A floating PropertyManager during a hold-off, and an edit committed through a tool window (caught by the diff). Part D's second run (`20261119-025016-spike06`) floated the CommandManager instead: it stayed live, and its Sketch button started a sketch while the model stayed held. The FeatureManager could not be undocked in either run, and it probably cannot float as its own window (unverified). ~~Clicks in another app under the mouse hook~~ (**done**, part D: 67 mouse events other than moves passed outside the frame, buttons and any wheel; under the hook alone a click cannot bring SolidWorks to the front) | before Phase E2 is specced |
| 8 | The cause of the `\\wsl.localhost` failure: unique fixture names, the `C:\` fixtures removed first, the referenced-document search settings logged, each host name run first once (finding 08, P8-3) | **done 2026-11-18**: `\\wsl.localhost` references never resolve; `\\wsl$` works in every order |

### Order

Agents build it. The order puts a usable read-only tool in front of the user first, then adds the
robustness layers one at a time; nothing in this document is dropped, only sequenced.

| Phase | What the user has at the end |
|---|---|
| **A — Thin slice** | Agents query SolidWorks through `sw_query` and look things up in the database, from WSL and Windows |
| **B — Robust core** | The same, surviving hangs, dialogs, crashes and bridge restarts |
| **C — Knowledge package** | The restructured database installs and updates itself |
| **D — Shared state** | Reads that never disturb the user's session; SW File Manager can run alongside |
| **E1 — Gate core** | Writes to closed files and exports, through the gate |
| **E2 — Document profile** | Safe edits of open documents, with undo |
| **E3 — Clients and study instance** | Sim uses the shared client contract to capture live geometry and request CAD variant rebuilds and exports in a bridge-owned hidden SolidWorks (§1) |
| **F — Front end** | Monitor, hints, WezTerm profile, agent setup from the tray |
| **G — Team release** | Unsigned installer and user-approved updates |
| **H — SW File Manager client** | SW File Manager drives SolidWorks only through the bridge |
| **I — In-process** | Only if the timing log asks for it |

**Alongside:** Phase 0 spikes run first and alongside A and B. Each phase that depends on a spike
is specced in detail only after it: A needs spike 1 (for its kill and replay), B needs 1 and 7, D needs 4 and 5, E1 needs 1–3, E2 needs 2–6, and E3 needs spikes of its own (listed under Phase E3). The
SW-Macro-Database restructure (`docs/SW-MACRO-DATABASE-PLAN.md`) runs during A–C; Phase A uses
a schema-1 package built from a pinned commit (today's format), and Phase C installs v2.0.0.

### Phase A — thin slice

- Bridge and worker as §4.1, with hard deadlines that kill and restart the worker, the restart cap
  of §7.4 (three attempts, then a tray error with **Retry**), step 3 of §7.4 (wait for SolidWorks to
  answer before replaying), and the **journal** (§7.5) for the two states a kill can leave in
  Phase A: `DocumentVisible` toggles, and hidden opens, journaled with the set of documents open before
  each, so replay closes every new invisible document no visible one references (dragged-in
  references included). Attach through the ROT with the rewritten connector, the instance ordering
  of §7.2 and the message filter. **Spike 1's outcome** (2026-11-18,
  `docs/spikes/01-kill-mid-call.md`): the preferred one. A killed worker's call runs to completion,
  then SolidWorks answers, and the documents it left close at once, so this recovery stands as
  written; replay retries a failing close within its 60 s deadline, and `left_open` remains only for
  a replay that cannot finish (a hang). Phase A also has the two parts of §7.4 step 3 that do not
  need the watchdog: `recovery {stage: waiting}` sent before the moniker bind (by a worker whose
  predecessor was killed or crashed while running a job or a replay, or that finds journal entries
  matching a ROT entry's PID and start time; not after a failed start), and replay holding while a
  dialog owned by SolidWorks' frame is up (a Win32 check).
- **Jobs for every call:** inline window, `pending`, `sw_change`, `sw_cancel` (progress
  notifications arrive in Phase B).
- AOT shim, relay only: `--caller`, hello with role, protocol and session id; WSL launcher. It
  connects to the pipe once, at start. With no bridge then, it answers `initialize` from a tool
  list built into it and returns `bridge_unavailable` from every tool, rather than exiting. A bridge
  that starts later, or restarts, is reached through `/mcp` → reconnect until Phase B. The bridge starts from
  the Run key, installed with the data root by a dev install script.
- Path translation and `SwPath`, with the refusal of SolidWorks documents on the WSL filesystem
  (§9, spike 8); error codes used so far; timing log (§13.1).
- **Tools:** `sw_status`; `sw_query` with the allowlist, collectible compilation and limits;
  `Kit.Read` for open documents, references, feature tree, properties and configurations;
  `sw_feature_tree`, `sw_references`, `kit_help`. Closed files are read open-use-close through
  `HiddenDoc` (until Phase D, don't run SW File Manager scans at the same time).
- **Knowledge, read-only:** a schema-1 package (today's format, built by the dev install script
  from a pinned SW-Macro-Database commit with that repo's own build script); `db_search`
  (FTS5 with the definition the bridge carries, §14.2), `db_entry` (whole entries),
  `api_status`, `gotchas_for` (text search until tags exist), `scripts_list`.
- Minimal plugin: MCP entry, SolidWorks-file deny hook, skill stub; the dev install script registers
  its marketplace.
- The public releases-only repo (§18) is created, and the v0 `Kit` reference assembly and
  script-wrapper template are published there (§15).

Acceptance:
- Claude Code from WSL **and** Windows-native lists and calls every Phase A tool; each tool has a
  test against SolidWorks 2026 (`db_entry`, `api_status`, `gotchas_for`, `scripts_list` and
  `kit_help` included).
- The §11.1 example runs. Every excluded construct is rejected by name in tests. `while(true){}`
  ends at the deadline and the next query runs; a second session is unaffected. `sw_cancel` on a
  running query stops it.
- A read of a closed file leaves no hidden document. Killing the worker during a hidden open of an
  assembly leaves `DocumentVisible` restored and no hidden document, its references included, after
  replay. Ending `left_open` here is a failure: spike 1 took the preferred outcome, so `left_open`
  is only for a replay that cannot finish for another reason (a hang). A worker that crashes at
  start stops after three attempts with the tray error, and **Retry** starts it again.
- A document that takes minutes to open returns `pending` and completes; a synthetic 3-minute job
  completes under a client with a 60 s tool timeout.
- With no bridge running, a session starts, lists the tools and gets `bridge_unavailable`.
- A fixed set of test questions each finds its entry in the top 5 of `db_search`.
- Memory is flat over 1,000 distinct queries. `Read` of a `.sldprt` is denied. Every path form of
  §9 round-trips in tests. With two SolidWorks 2026 sessions, the ordering of §7.2 picks the right
  one.

### Phase B — robust core

Connection states including `Unresponsive` and `ModalDialog`, watchdog and the dialog rules of §7.3
with the heartbeat's message-only window (§4.1), the full recovery order (§7.4), the rest of the
journal, worker recycle handover, instance pinning and the elevation diagnosis; reconnecting shim
with session grace and `tools.json`; scheduled-task start and `RegisterApplicationRestart`; complete
error codes; `status.json`. **Built per instance slot** (§4.1, decided 2026-11-19): supervisor,
queue, state, watchdog and journal belong to the `user` slot, the only one until Phase E3, and no
code assumes there is only one. Detail in `SPEC/02-phaseB-robust-core.md`.

Acceptance:
- With SolidWorks closed: `sw_not_running`; starting it attaches without a restart; closing it
  gives `Lost`, then a reattach.
- A job blocked in a COM call behind a modal dialog (raised with `ISldWorks.SendMsgToUser2`) is not
  killed, `sw_modal_dialog` is reported, and the job finishes when the box is answered. Spike 1
  proved the signal, so a looping job is killed at its deadline even while a SolidWorks options
  dialog is open.
- A job past its deadline with no dialog gives `Unresponsive`, then recovery.
- Killing the worker with a preference toggled (through a test hook; `Kit.Prefs` arrives later)
  leaves it restored after replay. A recycle never has two workers attached.
- Killing the bridge mid-session: the shim's scheduled-task trigger brings it back, and the session
  works again without a manual reconnect and keeps its session id. With no bridge running a new
  session gets working tools through the scheduled task.
- A pinned instance wins over the ordering. SolidWorks run elevated is reported by `sw_status`.

### Phase C — knowledge package

Package install, update, review and rollback (§14.1) against SW-Macro-Database v2.0.0; minimum
`Kit` check; `db_entry` with C# sidecar recipes; `gotchas_for` with member and language tags;
**plugin regeneration by the bridge** on every package install and rollback, so the rewritten skills
and the always-list reach new sessions with no setup rerun (§14.3; registration from the tray stays in
Phase F). The database restructure (steps 1–7) is part of this phase. Detail in
`SPEC/03-phaseC-knowledge-package.md`.

Acceptance: a release installs with its digest checked; a tampered zip, an unlisted file and a
too-new minimum `Kit` are each refused, and a cut-off download is retried, not refused; a changed
script waits for review and Install installs the version shown; rollback works. The test questions
still find their entries in the top 5, and `lookup.py` ranks them the same. A new session after an
install, or after an automatic update, sees the new skill and the always-list. Lookups answer while
a long job runs.

### Phase D — shared state

Stamp and snapshot (§8.2), the SW File Manager mutex shipped in both apps, `Kit.Select`, `Kit.Read`
breadth, `sw_run_snippet` and `sw_run_script` with the `read-only` effect (§12.1), the first C#
ports behind `Kit.Docs` and `Kit.Features`, and `SwAgent.Smoke` running recipes on SolidWorks 2026
and writing evidence records in the database's format.

Acceptance: bridge and SW File Manager doing hidden opens at once never show a window. A read never
changes the user's active document or selection. Read overhead meets the §13.1 target with a large
assembly open. The first ported recipes compile with the wrapper template and pass `SwAgent.Smoke`, which writes
their evidence records. For a full-API read, a target or dependency change or any observed write
to a watched file fails verification. An unrelated unsaved edit is reported with the result. A
closed part's mass properties can be read with no dialog and no worker-owned document left open.
*Decided (spike 4, P4-5 revised):* a read that needs a hidden open while the user has Measure open
returns `user_busy` naming Measure and opens nothing, and Measure still measures the next face; the
same read during a sketch tool or the Extrude PropertyManager goes ahead and leaves the command
running.
*Decided (spike 5, P5-1/P5-2, confirmed by part D):* a document outside the open's own scope that the user opens
(File > Open, Explorer) while a hidden open runs is never closed by the sweep (one inside the scope
cannot be told from the read's own, P5-1's residual), and ends up visible (it was in the listing read
right after the visibility restore; the user's active document is then restored), or is named to the
user. *Decided (spike 5, P5-5):* a read-only document of the read that the user took over is made
writable, or the user is told why it is not.

### Phase E1 — gate core

The [Phase E specification](../SPEC/05-phaseE-writes-and-clients.md) records the decisions
approved on 2026-11-20, the Windows acceptance cases and the experiments for E2 and E3.
Accept the three deliveries independently.

Change jobs and records, write slot, file profile, dialog, backups, verification, cancel,
interrupted-change recovery, `Kit` write helpers with their C# ports, `sw_run_script`,
`sw_run_snippet` (file profile), `sw_changes_list`, `sw_undo_change` by backup, the direct-COM hook.

Acceptance: a file-profile script backs up, verifies, and undo by backup restores byte-identical
files and deletes created outputs. A dirty document in a target's closure refuses preflight. A
mixed-profile change is refused. A second writer gets `write_busy` at once. The dialog does not
take focus and Enter does not confirm it. A write that waited minutes for confirmation completes
under a 60 s client timeout. A worker kill or **Stop now** mid-act restores attributable changes
and releases the slot after recovery. A later edit or ambiguous file is preserved and reported
as a conflict. Killing the worker during verify reports `verify_incomplete`. A bridge killed
mid-act recovers on restart. A SolidWorks crash reports `sw_lost` with per-file recovery results.
Exercise both verified restore and terminal partial recovery. Disk-space refusal works. A `dryRun` takes a backup and changes
nothing. `upgrade-file-version` on a file the user has open fails preflight with "close it first".
An export of a closed part writes the STEP and backs up an existing file of the same name.

### Phase E2 — document profile

Document profile, user-busy precheck, input hold-off, SaveAs copies, the explicit save path,
`newDocument`, exports from open documents, `sw_undo_change` by the backup route (reload in
place, or close → replace → reopen; spikes 2 and 3).

Acceptance: an in-memory edit on an open part: no dialog; `sw_undo_change` restores the pre-change
state by the backup route, and `route: "undo"` is refused naming it (spike 2). A snippet declared
`edits-open-document` that saves the target, saves an unrelated dirty document, or writes a target's
file fails with `verify_failed` naming it. Saving an assembly whose dirty component is not a target
is refused. The backup route restores a dirty document's pre-change state: a component's file by
reload in place under the user's open assembly, dirty or not, which stays open; a top-level
document's by close → replace → reopen, refused while another dirty document would have to close;
and the restore can itself be undone. A call while the user is in a sketch returns `user_busy` and
changes nothing. So does one while the Extrude or the Mate PropertyManager or Tools > Options is
open; while Measure, Mass Properties or a dimension's Modify box is open, a feature is being renamed
in place or a context menu is up (P4-8); and while a component is edited in context (P4-9). None
does while a floating Task Pane, PropertyManager, toolbar or CommandManager is open, nor with an
idle drawing in front (P4-10). Each `user_busy` names what it saw. Editing a part inside the user's open assembly passes, with the assembly under
`dirtiedReferencing`; a snippet that also adds a mate in that assembly fails. During act the user
cannot click or type into the target's SolidWorks frame, yet can answer a SolidWorks dialog and use
other apps. SolidWorks' tool windows (an undocked FeatureManager, a floating PropertyManager, a
Modify box) stay live, and an edit made through them is reported as "changed during the job".
Starting from another app's focus, clicking SolidWorks and then pressing Esc twice ends the
hold-off, and so does the hold-off notification's **Release input**. Act then carries on and reports what
the user changed. Input is back at once after a worker kill (spike 6).
An export from a dirty open part writes the STEP, backs up an existing file of the same name, and
leaves the part at its path, dirty and unsaved. An edit on two documents is restored all or nothing
(§12.8). `newDocument` creates a visible part that undo closes. Killing the worker mid-act on an
open document ends `partial` with the document left open.

### Phase E3 — clients and the study instance (added 2026-11-19)

Other MCP servers reach SolidWorks through the shared bridge client contract in SPEC/05 §§8–9.
Design a consumer's domain operations when developing that consumer. Sim proves the contract with
an attributed read and dirty-part export and with a Sim-owned job on a copy captured from the
user's live assembly. While the user reads and edits the original, the hidden study slot rebuilds
a dimensioned variant and exports its STEP snapshot and geometry manifest. Verify the exported
geometry, face and feature mapping, instance isolation and hidden dialog recovery on Windows.
Sim owns the study lifetime and runs OpenFOAM after the CAD handoff. E3 depends on E1 and E2.

### Phase F — front end

`SwAgent.Monitor`, flags and hints, `status.json` consumers, WezTerm profile, tray notifications as real Windows toast
notifications that stay in the notification centre (decided 2026-11-19: today's tray balloons vanish after
about 5 s and are kept nowhere, so a warning such as an elevation mismatch is easy to miss), tray agent setup
for the SW-Agent plugin in Claude Code and Codex on WSL and Windows. Phase C owns plugin
regeneration. See [the Phase F spec](../SPEC/06-phaseF-front-end.md).

Acceptance: two sessions appear in the monitor, each named. A scripted run raises each flag, and
its hint reaches the agent once per turn. The WezTerm status bar updates with no process start.
Agent setup on a machine prepared only with the dev install script gives working tools on both
sides. A bridge update that changes the skill reaches a new session on both sides. Thresholds keep being tuned after this phase.

### Phase G — team release

Unsigned Velopack installer, update notifications with explicit user approval, public release feed,
bundled package and uninstall. See the [Phase G spec](../SPEC/07-phaseG-team-release.md).

Acceptance: the Phase A–F acceptance suites also pass on SolidWorks 2024 (the minimum and build
target). install on a clean machine with nothing else installed works. An update with a session
open does not drop it and waits while the write slot is held. Reinstall and uninstall leave the
data root intact; uninstall removes the Run entry and the task, and points to **Remove agent
setup**, which removes the plugin on each side.

### Phase H — SW File Manager client (in that repo, §16)

SW File Manager becomes a client on Phase E3's client interface (it was the first client planned; E3
generalises it to every server of the stack).

Acceptance: SW File Manager makes no COM call of its own; agents see both servers; a Critical
target raises the dialog.

### Phase I — in-process (only if the timing log shows cross-process COM is the bottleneck)

Acceptance: a chatty walk runs in-process (a .NET Framework build, §13.1) and measurably faster,
with the same results as out of process.

### Later — contribution loop (§17)

Acceptance: a captured snippet becomes a draft PR that passes the database's CI, with no path or
file name from the user's machine in it.

## 20. Open questions

1. **Team SolidWorks versions.** Testing runs on SolidWorks 2026 for now, with 2024 (the minimum)
   added before Phase G; which other versions
   teammates run decides what joins the test matrix.
2. **CI access to the interop DLLs — settled 2026-11-18 (Phase A step 1): not committed.**
   Evidence, read on this machine:
   - `api\redist\redist.txt` (identical in the 2024 and 2026 installs) says: "Subject to the
     license terms for the software, you may redistribute the following .DLL files unmodified",
     listing `SolidWorks.Interop.sldworks.dll` and `SolidWorks.Interop.swconst.dll` among others.
   - The license terms themselves do not ship as text: `lang\english\eula.htm` only confirms
     acceptance of the agreement at `https://www.solidworks.com/3dsclosaela` (not reachable from
     here). The published Dassault Systèmes CLOSA (US indirect, V13.1.1) grants use "solely for
     its own internal business use" (§2.1) and, "except as specifically permitted", forbids using
     an offering "to develop software applications for use by or distribution to any third
     party" (§2.2); it has no redistributable-files clause of its own. Which CLOSA variant and OST
     bind this licence was not established.

   So the grant is real but conditional on terms that could not be read in full, which is not the
   "clearly allowed" the spec asked for. **Decision:** the conservative route. The DLLs stay out
   of the repository; projects that need them set `UsesSolidWorksInterop` and reference
   `$(SwInteropDir)` (default: the 2024 `api\redist` folder,
   `C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (2)\api\redist\` on the development machine;
   override with `-p:SwInteropDir=…` or an environment variable). The build fails with a clear
   message when they are missing, and when they are not the 2024 (32.x) interop. GitHub CI builds
   `SwAgent.CI.slnf` (Core, Bridge, Shim, Core.Tests); Kit, Host, Smoke and Host.Tests build on a
   developer machine, or on a self-hosted runner with SolidWorks 2024 if one is added. Revisit if
   the user confirms the licence allows keeping the DLLs in a private repository; the switch is
   one folder and the `SwInteropDir` default. The public database repo's CI still has no
   interop (`docs/SW-MACRO-DATABASE-PLAN.md` §9): the published `Kit` reference assembly does
   not contain the interop, so recipes compiling against it still need the DLLs from an install.
3. **Phase 0 outcomes** (§19): each decides between a preferred design and its fallback. Settled
   2026-11-18: spike 1 (preferred), spike 3 (preferred), spike 8 (fallback), spike 2 (fallback for
   the undo route), spike 7 (its Native AOT half too: both triggers work); status table in
   §19. Still open:
   - **spike 6, answered 2026-11-19** (`06-input-holdoff.md`) except the release key: the hold-off
     is kept (preferred). **Decided** by the coordinator the same day:
     - **P6-1**, the window for the mouse plus a keyboard-only hook, on a dedicated hold-off thread;
     - **P6-2**, the way out: click SolidWorks then press Esc twice within about 0.5 s, a Stop
       button on the hold-off's tray notification, and the automatic end. Ctrl+Alt+Break is
       dropped, since many keyboards have no Pause/Break key;
     - **P6-3**, ending the hold-off ends only the hold-off, and the diff reports what follows;
     - **P6-4**, no fixed cap: the hold-off lasts the act, bounded by act's deadline;
     - **P6-5**, `holdoff.end` and `holdoff.state` on the pipe, never through the STA thread;
     - **P6-6**, `CommandInProgress` stays a hint, with its journal reset.

     **Parts D (twice) and E of the re-run P6-7** (the same night) tested the way out. The click
     brought SolidWorks to the front and Esc Esc ended the hold-off. A single, a held, a 2 s and a
     0.72 s pair of Esc did not. Esc on SolidWorks' own box answered it and left the hold-off on.
     The wheel is swallowed, and a floating CommandManager stays live (a sketch started from it).
     Subsequent Host trials verified both tray actions, input during a five-second hold-off thread
     stall, a committed edit through a floating PropertyManager, taskbar focus, modal stacking
     and keyboard focus immediately after manual modal dismissal. The Dimension PropertyManager
     reported busy during selection and disappeared when cleared. A registered-client standalone
     edit continued after Release input. Stop and the act deadline replaced the worker and
     preserved the independently verified baseline. Remaining measurements include a visible idle
     floating PropertyManager and the idle reset time after killing the `CommandInProgress`
     setter. [Input hold-off trials](spikes/06-input-holdoff.md#registered-client-release-and-interruption)
   - **spike 4, finished** (`04-user-busy.md`, run 2026-11-19; re-run P4-7 the same night, the
     user watching SolidWorks, and its part (d) in a second run): the precheck can see everything §8.4 named, plus modal
     dialogs, Measure, Mass Properties and the Modify box through the window list, and a rename and a
     context menu through the frame thread's focus and capture. **Adopted** by the coordinator the
     same day: **P4-1** (the combined rule, except its owned-window test), **P4-2** (a selection alone
     is not busy), **P4-3** (command events not used), **P4-4** (act: hold-off → precheck → snapshot
     → code, §12.3), **P4-6** (a user's modal is `user_busy`, not `sw_modal_dialog`, §7.1, §7.3).
     **Adopted** by the coordinator after the re-run, the same night:
     - **P4-8**: clause 1b counts only a dialog (`#32770`) or the Measure window (`Afx:`, caption and
       system menu, not a popup, not a tool window) owned by the frame, so a floating panel never
       blocks the user; a new clause 1c counts the frame thread's mouse capture (context menu) or an
       `Edit` focus with a caret (in-place rename). No floating layout was recorded: before the team
       release, record one on a machine where someone floats panels (this user never does), part of
       the adoption;
     - **P4-5, revised**: a read's hidden open of a closed file ends `user_busy` while clause 1a or
       1b holds (checked just before `OpenDoc6`), because during Measure it left the result on
       screen but Measure stopped measuring the next face (twice, no control); the command and
       sketch clauses do not stop reads; reads of already-open documents are never stopped (reason:
       Measure broke two out of two). This also covers P5-7's case.

     **Adopted** by the coordinator after P4-7(d), the same night:
     - **P4-9**: a clause 4, the active document's `IsEditingSelf()` false (a component edited in
       context, which no other clause sees; false in all 10 polls of that state, true in all 240
       others, about 1.3 ms), named through `GetEditTargetComponent`;
     - **P4-10**: clause 3 (an active sketch) not for a drawing, where `GetActiveSketch2` is non-null
       even when the user is idle, so every drawing would read busy; a drawing's sketch tools are
       commands, seen by clause 2.

     **Open:** the floating-layout check above, before the team release; a drawing view's sketch
     edited with no tool running (P4-10's untried case);
   - **spike 5, finished 2026-11-19, part D included** (`05-hidden-docs.md`): the close rules cover a user who
     opens a hidden document or its references; the `DocumentVisible` race is real (§8.3). Decided
     by the coordinator 2026-11-19: **P5-1** (the live sweep limited to the open's scope, as
     replay) and **P5-2** (other documents that appeared invisible are shown, or reported), both
     confirmed by part D the same day and to ship: D2 found nothing outside target +
     `GetDocumentDependencies2`, D1 gave a normal window, and the cut-off is the listing read right
     after the restore; **P5-3** (a unit test pinning the target turning visible) adopted, decoupled: it
     lands now against today's code; **P5-4** (tray hint for a read-only takeover) adopted, now the
     fallback of **P5-5** (`SetReadOnlyState(false)` at takeover), adopted after D4. **P5-6** (part D)
     done. D5: `QuitDoc` of a part a visible assembly holds keeps the user's unsaved edit but clears
     its save flag, so the hard rule of §8.3 stands. **Open:** **P5-7** (a hidden open refused by the
     user's dialog is `user_busy`, its trigger assumed, seen once with no control; covered before
     the open by P4-5, adopted) and
     **P5-8** (the external-reference setting, an automatic run), both proposed. Decided in review
     (2026-11-19): after P5-2's show the read restores the user's active document (`ActivateDoc3`),
     and a shown or made-writable document is an expected change, reported, never `verify_failed`.
     Not run, and no decision waits on them: re-activation after a show, input queued during a
     busy hidden open (D3), a second File > Open of an invisible document, and `SetReadOnlyState(false)`
     on a document only the user's assembly holds;
   - **spike 2's user half, done 2026-11-19** (`02-undo.md`): by hand, every committed edit tried
     sets the save flag (a property through File > Properties too, unlike `Add3`); the stamp misses a
     rename and a property, which the planned snapshot's names and property hash see; an uncommitted
     PropertyManager edit shows only as a stamp move (+1), the open command being the precheck's. **Adopted** by the coordinator the same day: **P2-6**
     (§8.4, change detection per signal; no change to the snapshot's content) and **P2-7** as amended
     (§12.6, another document turning dirty is always `changedDuringJob`, never a failure: hand edits
     through SolidWorks' tool windows stay possible under the hold-off). A second user run the same day
     answered the committed dimension change without Ctrl+B: the Modify box rebuilt the part by itself
     (stamp +11, flag set). A third, on a hand Ctrl+Z after a save, narrowed P2-4: after an F2 rename
     and Ctrl+S, one Ctrl+Z changed nothing (the document stayed clean and matched its file), but a
     rename was also unchanged after one Ctrl+Z before saving in the fourth run. **P2-4 hands-on check complete.** In the dimension case the stamp and flag stayed fixed while memory diverged from the saved file (§8.4).
   - **Decided for Phase D.** An unrelated unsaved edit during a full-API read is reported in
     `changedDuringJob`. A target or dependency change or any observed write to a watched file
     fails verification. A user who selects another face or switches documents keeps their choice.
     The completed undo experiment confirms the live dimension check (§12.1 and SPEC/04 §§2–4).
   - ~~the follow-up re-runs of spikes 2, 3 and 8 listed under §19 Phase 0~~ (done 2026-11-18).
     Decided by the coordinator the same day: **P2-4** (SaveAs copies of every open document)
     adopted, then **reverted** on the API evidence then available. The subsequent hand-undo result requires revisiting the dirty-only backup plan before Phase E2 (§12.3). The dimension-value hash stays in the Phase D snapshot (§8.4). **P3-4 adopted** (§12.8); **P8-4 not adopted now**;
     P3-5 open. Details in the findings;
   - **P8-4, an option for a later phase: support WSL files through `\\wsl$\…`** (§9). The worker
     would translate every WSL path (`/home/…`, `\\wsl.localhost\<distro>\…`) to
     `\\wsl$\<distro>\…` before any SolidWorks call, check after each open that every reference
     loaded from where it points, and keep refusing a document the user has open under
     `\\wsl.localhost\…`. Evidence (spike 8 re-run): `\\wsl$` resolved every reference in every
     order, at 1.0–2.6× the time on `C:\`; `\\wsl.localhost` never resolved one. Preconditions,
     then decide: test the same file open under both spellings at once, exports (STEP, PDF) to
     `\\wsl$\…`, and SolidWorks 2024;
   - **P3-5, for the Phase E2 spec: what verify must check after a restore** (§12.8). Evidence
     (spike 3 re-run, step F): after a component's file was replaced, a mate to its changed face
     seemed to keep its old solution (the mated part did not move), with no error and
     `GetWhatsWrong` empty: for an unsaved and a saved mate after a reload, through `EditRebuild3`,
     `ForceRebuild3(true)` and `ForceRebuild3(false)`, and for the saved mate after close → replace
     → reopen, through `EditRebuild3`. The new face was read in the part document's own geometry
     only, and the mate's entity, back at the old depth after each rebuild, suggests stale component
     geometry cached by the assembly. **Before it is specified, the next spike 3 re-run step:** read
     the face in assembly space (`Component2.GetCorresponding` → `GetClosestPointOn`) and the
     component's suppression / lightweight state after each step. Candidate for verify, if it holds:
     read the positions of components mated to a restored file and report any that did not move. The
     user may check visually, in a visible session, whether the assembly shows the stale position and
     whether Ctrl+Q re-solves it;
   - ~~for the user: install the MSVC linker~~ (installed 2026-11-18; spike 7's Native AOT half
     then ran, and Phase A's AOT shim publishes).
4. **Worker recycle thresholds** (200 scripts, 1.5 GB): defaults proposed, not confirmed.
5. **To verify while building:** whether Claude Code passes a session or agent id to MCP servers,
   which would bring back monitor hooks (§13.2); Claude Code's description limit, 2,048 or 4,096
    (§6.2); updating a local-marketplace plugin through
   the `claude` CLI (§14.3); ~~whether `CommandInProgress` blocks nothing the user
   does~~ (spike 6: it blocks nothing, §8.4); whether `RunMacro2` gives in-process execution without admin rights (§13.1);
   detecting suppressed and lightweight references to a closed target (§12.1). The X6 qualification
   recorded default and experimental tool-refresh behavior for Codex on Windows and Ubuntu WSL (§6.3).
6. **Contribution loop** (§17): design accepted in outline, detailed review still to come.
7. **From the Engineering Harness** (`docs/HANDOFF-SIM-SERVER-AND-CLIENTS.md` §2, merged 2026-11-19;
   §1 "In the Engineering Harness"). Settled direction, open detail, each with the phase that owns it:
   - **Client interface** (E3): the same tools an agent gets over the pipe, or a client protocol;
     how a client's writes pass the gate, share the write slot and are attributed (to the client and
     the agent session behind it); a client's identity in `sw_status`, `status.json` and the
     monitor; and the cost to the user (Plane-Builder polls a change key once a second today; through
     the bridge it must keep §8.4's "status never costs the user anything").
   - **Study slot** (E3). SPEC/05 §§8–9 define bridge-owned launch, idle close, manual closure,
     write preflight (§7.2) and hidden dialog handling (§7.3). Measure CAD rebuild and export
     timings and verify user-slot responsiveness and recovery on Windows.
   - **Exports with face and feature identity** (E3, on E1's exports): loads set on an exported
     part's faces, and hot spots found on them, must map back to SolidWorks faces and features.
   - **Plane-Builder through the bridge** (after E3): its `swbridge` writes and reads (curve insert,
     Boundary Surface, tessellation, closest points, click-to-pick) as packaged scripts, `Kit`
     functions or client calls; its interactive latency against the gate and the write slot;
     click-to-pick against §8.4's "never clear the selection while the user is picking".
   - **Geometry reads for Systems** (the phase that adds them): component positions and mates of
     the user's assembly, in mm in the SolidWorks frame from a fixed datum per plane; how the datum
     is declared.
   - **Agent setup scope** (decided 2026-11-21). Phase F covers SW-Agent alone. Setup for Sim
     and Plane-Builder is deferred to a later phase.
   - **`checked` / `notChecked`** (E1): adopted in the verify report once the harness settles the
     names (CHARTER C1).
   - **Codex**: `list_changed`, initial tool discovery and `sw_status` (§6.3), Windows and WSL plugin setup and hook review (§14.5).
