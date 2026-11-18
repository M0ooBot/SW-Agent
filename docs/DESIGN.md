# SW-Agent design

Status: **draft for review**, 2026-11-17. Once agreed, this becomes `SPEC/00-overview.md` plus one
spec per phase, in the same style as SW File Manager's `SPEC/`.

## 1. What SW-Agent is

A Windows tray app, the **bridge**, that is the only process talking to a running SolidWorks. AI
coding agents (Claude Code, Codex) reach it as an MCP server through a tiny **shim** executable.
It gives agents three things they lack today:

1. **Fewer, bigger steps.** A read-only query tool and a helper library, so a task is one or two
   tool calls instead of fifteen. This is the main fix for both token use and wall-clock time.
2. **Cheap knowledge lookups.** Search tools over the SW-Macro-Database package, so an agent reads
   a few rows instead of ~60k tokens of manifest, gotchas and entries.
3. **Safe writes.** One change gate (preflight → confirm if risky → backup → act → verify →
   report) that the agent's own permission mode cannot skip.

### Goals

- Token-efficient: results are terse by default; agents pull detail only when they ask.
- Fast: the bridge stays attached; no process start, attach or import per call; fast SolidWorks
  patterns are the default, not something each script rediscovers (§9).
- Engine-neutral: everything is plain MCP, so Claude Code and Codex get the same tools.
- Safe on real files: the gate, backups and verification apply to every write.

### Non-goals

- A terminal emulator or chat UI. The front end is WezTerm with a Lua profile (§11).
- The Claude Agent SDK. Its terms forbid offering claude.ai sign-in in third-party products; agents
  are the user's own installed CLIs.
- A file index, where-used graph or criticality data. Those stay in SW File Manager, which plugs in
  as a client (§12).

## 2. Decisions

| Topic | Decision |
|---|---|
| Audience | The author plus a small team. Needs an installer and auto-update; teammates may not have WSL. |
| Agents | Claude Code from WSL first; Windows-native Claude Code and Codex also supported. |
| Lifecycle | One always-on tray bridge per Windows user; agents launch the shim, which relays to the bridge over a named pipe and starts the bridge if needed. |
| SolidWorks | 2024 and newer. Build against the 2024 interop; check for newer members at run time. |
| Platform | C# on **.NET 10** (LTS). .NET 8 left support on 2026-11-10. Self-contained publish. |
| Script language | C# compiled with Roslyn, for queries, snippets and packaged scripts. |
| Front end | WezTerm + a Lua "CAD profile", no fork. Revisit only when a real limit shows up. |

## 3. Components

```
 WSL or Windows                               Windows (next to SolidWorks)
┌─────────────────────┐   stdio    ┌────────────┐   named pipe   ┌──────────────────────────────┐
│ Claude Code / Codex │ ─────────► │ SwAgent    │ ─────────────► │ SwAgent bridge (tray)        │
│ (+ WezTerm profile) │   MCP      │ .Shim.exe  │   per-user ACL │  MCP server per connection   │
└─────────────────────┘            └────────────┘                │  STA thread ─► SolidWorks COM │
                                                                 │  gate dialogs · package mgr  │
 SW File Manager ──────────── named pipe (client) ─────────────► │  timing log                  │
                                                                 └──────────────────────────────┘
```

Projects in one solution:

| Project | Role |
|---|---|
| `SwAgent.Core` | STA runner, SolidWorks connection, tools, query compiler and analyzer, change gate, package manager, path translation, timing log. No UI. |
| `SwAgent.Kit` | The helper library (§8). `Kit.Read` is the query surface; the write helpers are available to snippets and scripts. |
| `SwAgent.Bridge` | WPF tray app: single instance, tray menu, confirmation and review dialogs, status window. Hosts Core. |
| `SwAgent.Shim` | Console exe of a few dozen lines: connect to the pipe (start the bridge and wait if it isn't running), then copy bytes stdin ↔ pipe ↔ stdout. `--status` prints the bridge's status as one JSON line for the WezTerm status bar; `--watch` runs the live monitor (§9); `--hook` forwards a Claude Code hook event to the bridge. |
| `SwAgent.Smoke` | Self-tests and measurements that run without an agent (§14). |

Reused code: `StaComRunner`, `SwConnector` and `ComActivation` from SW File Manager and
SW-Macro-Database `code/csharp/`, moved to .NET 10.

## 4. Transport

- **Agent ↔ shim**: MCP over stdio. Claude Code in WSL launches the Windows shim through WSL
  interop (`/mnt/c/.../SwAgent.Shim.exe`); stdio crosses the boundary with no networking setup.
- **Shim ↔ bridge**: named pipe `\\.\pipe\SwAgent-<user SID>`, ACL'd to the current user only.
  The bridge runs one MCP server session per pipe connection, using the MCP C# SDK's stream
  transport. The pipe ACL replaces SPEC/10's bearer token: there is no network listener.
- **On connect** the shim sends a small hello before relaying: caller kind (`wsl` when
  `WSL_DISTRO_NAME` is set, else `windows`), distro name, shim version. The bridge uses it for path
  translation (§6) and to refuse a shim that is too old.
- **Optional HTTP** (`127.0.0.1`, bearer token) is off by default, for clients that can't spawn a
  process. From WSL it needs `networkingMode=mirrored`.

## 5. SolidWorks ownership

- One SolidWorks connection, one dedicated STA thread, one FIFO call queue. Every call that
  touches SolidWorks (tools, queries, snippets, scripts) runs there, serialised, never
  interleaved. Tools that don't touch SolidWorks (`db_*`, `api_status`, `gotchas_for`,
  `scripts_list`) run off the queue, so lookups never wait behind a long script.
- **Choosing an instance**: attach to a running SolidWorks (2024 or newer) through the Running
  Object Table, using the version-choice rules of SW-Macro-Database connect/05. Never launch
  SolidWorks unless the user asks (tray menu or an explicit tool argument).
- **Never** close a document the bridge did not open; never leave a hidden document behind;
  restore every user preference it changes, in `finally`.
- **Coexisting with SW File Manager** until it becomes a client: both may be attached at once (COM
  serialises calls into SolidWorks), but the bridge refuses writes to a file SW File Manager has
  open hidden, and each app opens hidden documents only through its own code.

### Several agents at once

Sub-agents inside one Claude Code session share that session's shim, so the bridge sees them as one
MCP session. Agent-team teammates in their own panes, a second terminal or a Codex session are
separate sessions. Either way, several agents can drive one SolidWorks at the same time, and
SolidWorks is one shared, single-threaded state: one active document, one selection set, one active
configuration, global preferences, one undo stack. The queue keeps calls from colliding inside COM,
but not from breaking each other's work between calls. Rules:

1. **Every call is self-contained.** No tool depends on state left by an earlier call: tools take
   explicit file paths, never "the active document" implicitly; anything that needs a selection or
   an active document does it inside one query, snippet or script, which runs to completion on the
   queue without another call in between. `Kit.Docs` activates its document explicitly at the
   start of every script.
2. **File leases for writes.** A write tool takes a lease on its targets (and output folder) for the
   whole gate sequence. A second writer on the same file gets `ok:false, busy: <holder>` at once
   rather than waiting behind a confirmation dialog. Reads are not leased, but a read of a leased
   file says so in its result.
3. **Confirmation never holds the queue.** Preflight runs on the queue, the confirmation dialog
   runs off it, then preflight runs again under the lease before acting, so nothing changed while
   the user was deciding. Several pending dialogs are shown one at a time, each naming the session
   and agent that asked.
4. **Attribution.** Every event and dialog names the session and, where Claude Code's hook payload
   identifies it, the sub-agent; the live monitor (§9) can group by agent.
5. **The user is an agent too.** Someone working in the SolidWorks window changes the same shared
   state; preflight already refuses files open in SolidWorks for writes, and rule 1 keeps reads
   from depending on what is active.

**How to use sub-agents.** SolidWorks work is serial, so parallel sub-agents driving it gain little
speed and add risk. Parallelise the thinking (database lookups, reading entries, planning, checking
results) and let one agent, or a few on clearly separate files, make the SolidWorks calls. The
`sw-agent` skill (§11) says so.

**Later, for big batch jobs** (converting or re-saving hundreds of files): a pool of extra hidden
SolidWorks instances, one per worker, gives real parallelism at the cost of memory per instance.
Check SolidWorks licensing for several instances on one machine first.

## 6. Paths

- Every tool accepts Windows paths, `/mnt/<drive>/…` and `\\wsl.localhost\<distro>\…` /
  `/home/…` (WSL-side, translated with the distro from the hello). Results come back in the
  caller's style.
- A model file on the WSL ext4 filesystem works but is slow for SolidWorks to read; read tools add
  a one-line note suggesting `/mnt/c/…` (SW-Macro-Database connect/10).

## 7. Tools

Every result is JSON: `ok`, `summary` (one line), tool fields, and `timing` (§9). Results are
**terse by default**; tools that can return a lot take `detail: "summary" | "full"` and a cap.

**Read-only (never gated)**

| Tool | Returns |
|---|---|
| `sw_status` | connected, version/revision, active document, open document count, bridge and package versions |
| `sw_open_documents` | path, type, active configuration, modified flag, hidden-by-whom |
| `sw_active_document` | path, type, configuration, selection count, sketch being edited |
| `sw_feature_tree(file, filter?, detail)` | features as name/type/suppressed/error, capped |
| `sw_references(file)` | live `GetDocumentDependencies2` result for one file |
| `sw_query(code)` | the read-only query tool (§8) |
| `db_search(query, k = 5)` | best-matching manifest rows: id, title, status, verified_on, answers |
| `db_entry(id, section = "recipe" \| "full")` | one entry; the recipe block by default |
| `api_status(member)` | ledger rows for one API member |
| `gotchas_for(members[] \| topic)` | only the gotchas tagged with those members or topic, plus the short "always" list once per session |
| `scripts_list()` | packaged scripts: id, title, params, effects, irreversible, status, verified_on |

**Write (through the gate, §10)**

| Tool | Does |
|---|---|
| `sw_run_script(id, params, dryRun = false)` | runs a packaged script |
| `sw_run_snippet(code, purpose, effects, targets = [], outputFolder = null)` | runs one-off C# with full `Kit` and raw `ISldWorks` |

Further dedicated write tools (replace a reference, save as, export) are added only when a
snippet pattern keeps recurring (§8, promotion).

## 8. Query tool and helper library

### `sw_query(code)`

The agent writes one C# script; the bridge compiles it, checks it, runs it on the STA thread and
returns only its final value as JSON. One call replaces a chain of read tools.

```csharp
// "Which open assemblies reference a part that no longer exists?"
Read.OpenDocuments()
    .Where(d => d.Type == DocType.Assembly)
    .Select(d => new { d.Path, Missing = Read.References(d.Path).Where(r => !r.Exists).Select(r => r.Path) })
    .Where(x => x.Missing.Any())
```

Read-only is **enforced, not promised** (Roslyn scripting is not a sandbox):

- The script sees only `Kit.Read`, which returns plain data objects, never COM objects.
- Before running, a semantic-model walk rejects any symbol outside an allowlist: `Kit.Read` and its
  data types, `System.Linq`, collections, primitives, `string`, `Math`, `Regex`. Rejected: `dynamic`,
  reflection, `System.IO`, processes, threads and tasks, interop, `unsafe`, P/Invoke. The refusal
  names the symbol and says to use `sw_run_snippet`.
- Limits: 30 s default timeout (cancellation checked inside every `Read` call), result capped at
  20,000 characters with a truncation note. Compiled scripts are cached by hash; Roslyn is warmed up
  at bridge start so the first query doesn't pay the compiler's start-up cost.

### `Kit`, the helper library

Fresh code should only be the part that is new. `Kit` holds the scaffold every macro repeats and
the proven sequences from the database, each function carrying the status and `verified_on` of the
entry it came from:

- `Kit.Docs`: find, open, activate, keep open between steps; never close what it didn't open.
- `Kit.Units`: mm↔m, deg↔rad (the API is in metres, always).
- `Kit.Features`: find by name with cached handles, rename, folders, report type on failure.
- `Kit.Batch(doc)`: a `using` scope that turns off graphics redraw and FeatureManager updates and
  restores them in `finally`; one `EditRebuild3` at the end.
- `Kit.Prefs.With(...)`: change a preference and restore it.
- `Kit.Select`, `Kit.Report`: selection helpers; `Wrote`/`Modified`/`Skipped`/`Failed` reporting
  that the gate's verification reads.

Snippets and scripts get `Kit` plus raw `ISldWorks`; queries get `Kit.Read` only.

**Promotion loop**: successful snippets come back `contributable: true`. When the same pattern
recurs, it is promoted into a `Kit` function, a packaged script or a dedicated tool, and written
back to SW-Macro-Database with its evidence.

## 9. Speed

Where time goes today, biggest first: model turns (10–30 s each), expensive SolidWorks calls
(`ForceRebuild3` 25 s vs `EditRebuild3` 0.8 s on the same part; tree listings 3.7 s on a
560-feature part), then process start, attach and late-bound cross-process COM (~0.2 s measured for
Windows Python + pywin32 start from WSL, plus attach and per-call overhead).

- **Fewer turns**: `sw_query`, `Kit` and scripts (§8).
- **Fast defaults**: `Kit.Batch`, a single cheap rebuild, cached feature handles, documents kept
  open.
- **No per-call overhead**: the bridge stays attached and uses early-bound C# interop.
- **Timing log from day one**: every call records queue wait, SolidWorks time, serialisation time
  and result size, returned in `timing` and appended to
  `%LOCALAPPDATA%\SwAgent\logs\timing-<date>.jsonl`. `SwAgent.Smoke --timing-report` summarises
  it.
- **Targets** (to confirm once measured): read tools add < 50 ms over the SolidWorks work itself;
  a cached query adds < 20 ms; first query after start < 1 s.
- **Later, only if the log shows it**: a small in-process SolidWorks add-in for very chatty walks
  (every face, every feature), typically 10–100× faster than cross-process calls.

### Live monitor

A constantly updating view of every tool call, so an inefficiency is visible the moment it
happens and work can stop to fix or tune it. It is for the user only: it never enters the model's
context and costs no tokens.

**Event sources**, merged by the bridge into one stream:

- **Bridge events**: one per call, the timing-log record (queue wait, SolidWorks time,
  serialisation time, result size and estimated tokens) plus session, tool, outcome and flags.
  Calls made through `Kit` also record which SolidWorks members took the time; raw `ISldWorks`
  calls inside a snippet count only as the snippet's total.
- **Claude Code hooks**: `UserPromptSubmit`, `PreToolUse`, `PostToolUse` and `Stop` pipe their
  JSON to `SwAgent.Shim --hook`, which forwards it to the bridge and exits. This covers every tool,
  not only the bridge's, and the gaps between events give the model's thinking time per step. Hooks
  are fire-and-forget with a short timeout and `"onFailure": "continue"`, so a missing bridge
  never slows or blocks Claude Code. A bridge call is matched to its `mcp__swagent__*` hook pair by
  tool name and time.
- **Codex** has no equivalent hooks, so its sessions show bridge events only (no model time).

**Views**

- **Watch pane**: `SwAgent.Shim --watch`, a text UI in a WezTerm side pane. Header with session,
  SolidWorks version and active document; a rolling table of recent calls (time, tool, total,
  queue, SolidWorks time, result tokens, flag); per-turn bars for model time vs tool time and tokens
  in; sparklines of SolidWorks time and result size over the last 20 calls. Keys: `p` pause,
  `f` flagged calls only, `Enter` details of the selected call.
- **Status-line segment**: the bridge rewrites `%LOCALAPPDATA%\SwAgent\status.json` on every event;
  the Claude Code status line (`~/.claude/statusline.py`) reads it directly, with no process
  start, and shows a short segment such as `SW 0.4s · ▲1`.

**Flags.** The flags are the point; a wall of numbers stops being read. Defaults, all thresholds
configurable in `%LOCALAPPDATA%\SwAgent\monitor.json`:

| Flag | Fires when | Suggests |
|---|---|---|
| slow SolidWorks call | one call's SolidWorks time > 2 s; names known slow members (`ForceRebuild3`, tree walks) when `Kit` recorded them | a `Kit` fast default, or a different API call |
| big result | estimated result > 5k tokens | `detail: "summary"`, a filter, or a query |
| repeated reads | the same read tool 3+ times in a row in one turn | one `sw_query` |
| many small steps | in one turn, model time > 3× tool time with 5+ tool calls | a query, a script or a `Kit` function |
| queue wait | waiting for the STA thread > 1 s | contention between sessions or a long-running call |
| retry loop | the same tool fails and is retried 2+ times | read the error; check the database |
| waiting on you | a confirmation dialog open > 30 s | answer it |

Thresholds will need tuning: too low and everything turns yellow and gets ignored. Token counts
are estimates (about 4 characters per token): good for spotting outliers, not for billing. Flags
are saved with the timing log, so `--timing-report` also lists the most frequent ones; that list
drives which `Kit` functions, scripts and tool changes come next.

## 10. Change gate

Every write: **preflight → confirm if risky → backup → act → verify → report**.

- **Preflight**: targets exist, are writable, not open in SolidWorks (or open only by the bridge),
  not hidden-open by SW File Manager; output folders creatable; script params valid.
- **Risky** (shows the bridge's dialog): any snippet; a script that is not `verified`, is
  `irreversible`, or was verified on a different SolidWorks major; more than 20 targets; and, once
  SW File Manager is connected, any Sensitive or Critical target by its criticality data.
- **Dialog**: a topmost WPF window from the tray app with the change, the preflight checklist, the
  steps, and `Cancel` / a verb. The tool call waits up to 10 minutes, then returns
  `not confirmed`. Agent permission modes and "don't ask again" do not skip it.
- **Backup**: `%LOCALAPPDATA%\SwAgent\backups\<timestamp>\` with a manifest of original paths.
  Never auto-deleted (a tray-menu cleanup lists them by age).
- **Verify**: re-read references of modified files; any file touched outside the declared
  targets/output folder fails verification and names the file.
- **Report**: per-item results, `backupDir`, `verification`, and `evidence` (SolidWorks revision
  + what was observed) for the contribute skill.

## 11. Knowledge package and agent setup

- **Package**: installs and updates the SW-Macro-Database release package exactly as SW File
  Manager SPEC/10 §Skill package describes (digest check, path checks, auto-install when no script
  changed, review dialog when one did, rollback), stored under `%LOCALAPPDATA%\SwAgent\skills\`.
- **`sw-agent` skill**, shipped with the bridge (the successor of SPEC/10's `sw-live-debug`):
  start with `sw_status`; look things up with the `db_*` tools before any API work and respect
  `status`; prefer a dedicated tool, then a verified script, then `sw_query` for reads and a snippet
  for writes; keep every call self-contained (§5); with sub-agents, parallelise lookups and planning
  but keep SolidWorks calls to one agent or separate files; explain a write before calling it; read
  `verification` and say plainly if it failed; offer `sw-macro-contribute` after a write that proved
  something new.
- **Lookup tools** (§7) read the installed package; the package also carries a small stand-alone
  lookup script for agents used without the bridge.
- **Database-side changes** (separate plan, SW-Macro-Database repo): split GOTCHAS into a short
  "always" list plus member-tagged items; a recipe block at the top of every entry; tags and recipe
  offsets added to `manifest.json` by `tools/build_manifest.py`; `Kit` source and its status kept
  next to the entries it comes from.
- **Agent setup** from the tray menu:
  - Claude Code: register the shim as a user-scope MCP server and install the skills as a plugin,
    for WSL and Windows-native separately (each has its own Claude Code config).
  - Codex: show the exact `config.toml` lines and a Copy button; the bridge does not edit
    Codex's config itself.
  - A plugin `settings.json` denies `Read`/`Edit`/`Write` on `.sldprt/.sldasm/.slddrw`.
- **WezTerm CAD profile** (`wezterm/sw-agent.lua` in this repo): a launch entry that opens
  Claude Code in the chosen folder, a status bar fed by `SwAgent.Shim --status` (SolidWorks
  version, active document, pending confirmation), a side pane running the live monitor
  (`SwAgent.Shim --watch`, §9), and key bindings for common asks.
- **Hooks**: the Claude Code agent setup also installs the live monitor's hooks (§9), for WSL and
  Windows-native separately.

## 12. SW File Manager as a client

Later, in the SW File Manager repo: it stops driving COM for writes and opens a pipe connection to
the bridge, registering its own tools (`app_find_files`, `sw_where_used`, `app_problems`,
criticality) so the bridge serves them to agents alongside its own. Its Ask buttons send a prompt
to WezTerm. Until then the coexistence rule in §5 applies.

## 13. Distribution (small team)

- Per-user installer with auto-update from this repo's GitHub releases; self-contained .NET 10, so
  teammates need nothing else installed. Code signing before the first teammate install.
- Teammates without WSL use Windows-native Claude Code or Codex; the tray menu's setup covers it.
- The bridge never sees or stores an engine's credentials.

## 14. Phases

| Phase | Deliverable (each ends runnable) |
|---|---|
| A — Skeleton | Tray bridge (single instance), STA runner, attach to 2024+, shim + pipe + hello, `sw_status` / `sw_open_documents` / `sw_active_document`, timing log, the monitor's event stream and `status.json`. Claude Code from WSL **and** Windows lists and calls the tools. |
| B — Knowledge | Package install/update/rollback, `db_search`, `db_entry`, `api_status`, `gotchas_for`, `scripts_list`. Needs the database-side manifest changes. |
| C — Query | `Kit.Read`, `sw_query` with the allowlist analyzer, limits, caching, warm-up; `sw_feature_tree`, `sw_references`. |
| D — Writes | Change gate and dialogs, `Kit` write helpers, `sw_run_script`, `sw_run_snippet`, verification, backups, file leases, confirmation off the queue with a second preflight (§5). |
| E — Front end | WezTerm profile, `--status`, agent setup from the tray menu; live monitor: `--watch` pane, `--hook` and the Claude Code hooks, status-line segment, flag rules. Flag thresholds keep being tuned after this phase. |
| F — Team release | Installer, auto-update, signing. |
| G — SW File Manager client | In the SW File Manager repo (§12). |
| H — In-process add-in | Only if the timing log shows cross-process COM is the bottleneck. |

## 15. Open questions

1. **Where `Kit` lives.** Proposal: `Kit.Read` in this repo (it is the query tool's security
   boundary); the write helpers in SW-Macro-Database, shipped in the release package and compiled by
   the bridge, so they carry entry status and update without a bridge release.
2. **Backups** in `%LOCALAPPDATA%` (proposed) or next to each file. Next to the file is easier to
   find on shared drives; `%LOCALAPPDATA%` never pollutes the library.
3. **SW File Manager on .NET 8**, now out of support: move it to .NET 10 when it becomes a client.
4. **Tool surface for SW File Manager's tools**: bridge proxies them (proposed, one MCP server for
   agents) or agents connect to two servers.
5. **Team SolidWorks versions**: confirm which versions teammates run, for the test matrix.
