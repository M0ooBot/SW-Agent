# 01 — Phase A: thin slice

Deliverable: agents in Claude Code (WSL and Windows-native) query a running SolidWorks 2024 through
`sw_query` and a few read tools, and look things up in SW-Macro-Database, through a tray bridge and
a worker process. Read-only: nothing in Phase A writes a model file.

`DESIGN.md` is the overview and wins on intent; this spec adds what an agent needs to build Phase A.
Section references (§N) are to `DESIGN.md`.

**Gate:** spike 1 (`SPEC/00-phase0-spikes.md`) is finished, and `DESIGN.md` states its outcome,
before Phase A code that kills workers or replays the journal is merged. Everything else in Phase A
can start at once.

## Out of scope (later phases)

Reconnecting shim, session grace, `tools.json`, scheduled-task start, `RegisterApplicationRestart`
(B); watchdog, `Unresponsive`/`ModalDialog` states and the dialog rules (B); worker recycle (B);
instance pinning and elevation diagnosis (B); `status.json` (B); package install, update, review and
digest checks (C); snapshots, `Kit.Select`, the SW File Manager mutex (D); every write tool (E1+);
monitor, WezTerm profile, tray agent setup (F); installer, signing (G).

## 1. Prerequisites

- **.NET 10 SDK** on Windows (`winget install Microsoft.DotNet.SDK.10`); today only 8.0.425 is there.
- **SolidWorks 2024 SP5** (`C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (2)\`, revision 32.5.0) for
  every SolidWorks test. 2025 and 2026 are installed too; tests close them first or refuse to run.
- **Interop DLLs for the build (`DESIGN.md` §20 Q2), settled as the first task of Phase A.**
  Preferred: if SolidWorks' API redistribution terms allow it (needs verification: read the terms
  that ship with the API SDK), commit `SolidWorks.Interop.sldworks.dll` and `swconst.dll` from the
  2024 `api\redist` folder to `lib/swinterop/32.5/` in this private repo, so CI builds everything.
  Otherwise the projects reference `$(SwInteropDir)` (default: the 2024 `api\redist` folder), CI
  builds only the projects without interop, and a self-hosted runner on this machine builds the
  rest. Record the decision in `DESIGN.md` §20.

## 2. Solution layout

```
SwAgent.sln
Directory.Build.props          net10.0-windows (x64) by default, Nullable, TreatWarningsAsErrors, analyzers
src/SwAgent.Core/              shared: IPC messages, paths and SwPath, error codes, job ids, journal schema (no COM, no UI)
src/SwAgent.Kit/               Kit.Read and its data types, ScriptContext stub; references the interop
src/SwAgent.Host/              the worker: STA runner, connection, HiddenDoc, query compiler, journal
src/SwAgent.Bridge/            WPF tray app: pipe server, MCP sessions, jobs, worker lifecycle, knowledge tools
src/SwAgent.Shim/              Native AOT console (net10.0, win-x64); no interop, no WPF
src/SwAgent.Smoke/             tests and measurements against a live SolidWorks 2024
tests/SwAgent.Core.Tests/      unit tests (xUnit), no SolidWorks
tests/SwAgent.Host.Tests/      unit tests of the query analyzer and compiler, no SolidWorks
plugin/                        Claude Code plugin source (§9)
tools/dev-install.ps1          the dev install script (§10)
```

- All projects that touch the interop reference it with `EmbedInteropTypes = false` (§4.1).
- `SwAgent.Host` is `OutputType = WinExe` with no window, self-contained, **not** single-file and
  **not** trimmed (§4.1 worker build).
- Package choices (pin exact versions in `Directory.Packages.props` when work starts):
  `ModelContextProtocol` (the official MCP C# SDK), `Microsoft.CodeAnalysis.CSharp`,
  `Microsoft.Data.Sqlite` (its bundled SQLite includes FTS5), a reference-assembly package for
  compiling queries against .NET 10 (`Basic.Reference.Assemblies`, or the shared framework's
  reference pack if that package has no .NET 10 build: needs verification), xUnit.

## 3. Reused code

From SW File Manager `src/SwFm.Core/Sw/` and SW-Macro-Database `code/csharp/`, moved to .NET 10 and
the `SwAgent.Host` namespace:

| File | Use | Change |
|---|---|---|
| `StaComRunner.cs` | the worker's STA thread | add the message filter registration (§5) |
| `ComActivation.cs` | ROT enumeration | as is |
| `HiddenDoc.cs` | open-use-close of closed files | journal the visibility toggle and the open (§6) before acting; no `SwConnector` dependency |
| `ReferenceScanner.cs` | `sw_references`, `Read.References` | read paths only; no index database |
| `SwConnector.cs` | — | **rewritten** (§4.2): ROT by moniker only, no ProgID, no launch |

## 4. Bridge and worker

### 4.1 Processes

- **Bridge:** single instance per user (named mutex `Local\SwAgent.Bridge.<SID>`); tray icon with a
  WinForms `NotifyIcon` (WPF has none); menu: one status line, **Retry** (only after the restart
  cap), **Open data folder**, **Quit**. Starts the worker at launch.
- **Worker:** started by the bridge inside a job object with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`,
  with the private pipe name on its command line. Never shows a window.
- **Private pipe:** `\\.\pipe\SwAgent-worker-<guid>`, `PipeOptions.CurrentUserOnly`. Frames are a
  4-byte little-endian length then UTF-8 JSON. Messages are C# records in `SwAgent.Core` serialised
  with System.Text.Json source generation, one `type` field each.

| Message | Phase A fields |
|---|---|
| `ready` | `kitVersion`, `state` |
| `state` | `state` (`NoSolidWorks` / `Attached` / `Lost`), `swPid`, `swStart`, `revision` |
| `run` | `jobId`, `kind` (`tool`, `query`, `replay`), `tool`, `payload` (JSON), `caller` (kind, distro, automount), `deadlines` |
| `cancel` | `jobId` |
| `progress` | `jobId`, `line` |
| `heartbeat` | `jobId?` (every second, from a non-STA thread; `inComCallSince` arrives in Phase B) |
| `phase` | `jobId`, `phase` (`compiling`, `opening-document`, `running`, `serialising`) |
| `result` | `jobId`, `ok`, `value` or `error {code, message}`, `timing` |
| `shutdown` | — |

### 4.2 Connection (worker)

- States `NoSolidWorks`, `Attached`, `Lost` (§7.1); the others arrive in Phase B.
- **Attach:** enumerate the ROT for monikers `SolidWorks_PID_<pid>`, ask each `RevisionNumber`, keep
  majors ≥ 32, rank by §7.2 (an active document first, then highest revision, then longest-running
  process), attach to the first. Poll every 2 s while `NoSolidWorks`.
- **Lost:** watch the attached process (`Process.Exited`) and treat `RPC_E_DISCONNECTED` /
  `RPC_S_SERVER_UNAVAILABLE` as lost. The job in flight gets `sw_lost`; then `sw_not_running`.
- **Message filter** (`IMessageFilter` on the STA): `RetryRejectedCall` retries with backoff for up to
  10 s, then the call fails as `sw_rejected`.

### 4.3 Jobs and queue (bridge)

As §10.2, for reads:

- Every SolidWorks-touching tool call is a job with an id (`j_` + ULID). One job at a time goes to
  the worker; a call that cannot reach the worker within 5 s returns `sw_busy {what, since}`.
- **Inline window 20 s:** the result, or `{ok: true, pending: true, id, stage}`.
- `sw_change(id, waitSeconds = 45)` long-polls a job; finished results are kept in memory 1 hour.
- `sw_cancel(id)`: owning session only; sets the worker's cancellation token.
- **Deadlines:** read tools and `sw_query` compute 30 s (`timeoutSeconds` on `sw_query`, ≤ 300);
  opening a document 10 min per open, counted separately using `phase` messages.
- **Progress:** when a request has a `progressToken`, MCP progress notifications carry `progress`
  lines and a heartbeat every 10 s.

### 4.4 Deadline kill, restart cap, replay

- Past a deadline the bridge kills the worker (`Process.Kill(entireProcessTree: true)`), returns
  `timeout` for that job and starts a new worker. Other queued jobs wait for it.
- **Wait for SolidWorks** (§7.4 step 3): the new worker probes `RevisionNumber` every 250 ms before
  replaying; the tray says so after 2 minutes; after 30 minutes the outcome is `left_open` and the
  tray says "SolidWorks was left with documents open or settings changed; restart SolidWorks".
- **Replay** the journal (§6), with a 60 s deadline; on failure, `left_open`.
- **Restart cap:** three attempts with 2 s, 10 s, 30 s backoff; then the tray shows an error with
  **Retry**, and tools return `sw_busy {what: "worker failed to start"}`.

## 5. Shim

- Native AOT, `win-x64`. Arguments: `--caller wsl --distro <name> --automount <root>` or
  `--caller windows`; without `--caller` it prints usage and exits 2.
- **Session id:** a GUID generated at start.
- **Connect once at start** to `\\.\pipe\SwAgent-<user SID>` (SID from the process token). On
  success it writes the hello as one JSON line, then relays stdin ↔ pipe ↔ stdout byte for byte until
  either side closes:

  ```json
  {"role":"agent","protocol":1,"client":"0.1.0","caller":"wsl","distro":"Ubuntu","automount":"/mnt","sessionId":"…"}
  ```

- **No bridge at start:** the shim serves MCP itself on stdio (newline-delimited JSON-RPC):
  `initialize` answered with the protocol version negotiated against the client's request from the
  versions the bridge supports, `serverInfo`, and instructions saying SW-Agent is not running;
  `tools/list` from a tool list embedded at build time (generated from the bridge's tool
  definitions, so it cannot drift); every `tools/call` returns a tool error `bridge_unavailable`. It
  does not retry; `/mcp` → reconnect starts a new shim.
- Exits when stdin closes.
- **WSL launcher** `~/.local/bin/sw-agent-shim` (written by the dev install script):

  ```sh
  #!/bin/sh
  root=$(sed -n 's/^[[:space:]]*root[[:space:]]*=[[:space:]]*//p' /etc/wsl.conf 2>/dev/null | tail -n1)
  exec "<data root as /mnt path>/bin/SwAgent.Shim.exe" --caller wsl --distro "$WSL_DISTRO_NAME" --automount "${root:-/mnt/}"
  ```

## 6. Journal (Phase A subset)

`<data root>\journal.json`, written by the worker only, before each state change, by writing a
temporary file and replacing. Keyed by SolidWorks PID and start time; entries for another instance
are dropped.

| Entry | Written before | Replay |
|---|---|---|
| `documentVisible {type, old}` | each `DocumentVisible` toggle | set the old value |
| `hiddenOpen {path, openBefore[]}` | each hidden open | close, with `QuitDoc`, every document not in `openBefore` that is invisible and not referenced by a visible document; sweep newest first until a pass closes nothing (as `HiddenDoc.Close`) |

An entry is removed when `HiddenDoc` finishes normally. Replay runs in every new worker before it
reports `ready`. If spike 1 shows a killed client's documents cannot be closed until SolidWorks
restarts, replay ends `left_open` instead of retrying.

## 7. Tools

Results follow §10.1: JSON with `ok`, `summary`, tool fields; lists as `{columns, rows}`; past
20,000 characters the rows are cut, `truncated: true`, and the full result is written to
`<data root>\results\<jobId>.json` with its path returned. Paths are `SwPath` values rendered in the
caller's style (§9). Every tool carries `readOnlyHint: true`. Descriptions stay under 2,048
characters.

| Tool | Input | Output |
|---|---|---|
| `sw_status()` | — | connection state, SolidWorks revision and PID, active document (path, type, configuration), open-document count, caller kind and distro, bridge / protocol / `Kit` / package versions. Answered by the bridge from the last worker `state` and a cheap job when attached. |
| `sw_query(code, timeoutSeconds?)` | C# (§8) | the query's value as JSON |
| `sw_feature_tree(file, filter?, detail = "summary")` | path; `filter` matches name or type | columns name, type, suppressed, error; capped at 500 rows unless `detail: "full"` |
| `sw_references(file, traverse = "direct", search = false)` | path | columns path, type, exists |
| `kit_help(name?)` | — or a type / member | the `Kit.Read` reference from its XML docs |
| `sw_change(id, waitSeconds = 45)` | job id | state or final result |
| `sw_cancel(id)` | job id | `ok` |
| `db_search(query, k = 5)` | text | id, title, status, `verified_on`, answers |
| `db_entry(id)` | entry id | the whole entry markdown, marked "no C# recipe; translation needed" |
| `api_status(member)` | member or `Interface.Member` | ledger rows: section, member (call form), status, purpose |
| `gotchas_for(members[] \| topic)` | — | matching gotchas: number, title, text |
| `scripts_list()` | — | id, title, params, effects, irreversible, status |

Error codes used in Phase A (§10.5): `bridge_unavailable`, `sw_not_running`, `sw_lost`, `sw_busy`,
`sw_rejected`, `timeout`, `cancelled`, `compile_error`, `rejected_symbol`, `not_found`, `not_owner`,
`left_open` (as an outcome in `sw_busy`'s `what`).

## 8. `Kit.Read` and `sw_query`

### 8.1 `Kit.Read`

Static methods returning records (plain data, never COM objects). Paths in any §9 form.

```csharp
public static class Read
{
    IReadOnlyList<DocInfo>     OpenDocuments();
    IReadOnlyList<RefInfo>     References(string path, Traverse traverse = Traverse.Direct, bool search = false);
    IReadOnlyList<FeatureInfo> FeatureTree(string path, string? filter = null);
    IReadOnlyList<PropInfo>    Properties(string path, string? configuration = null);
    IReadOnlyList<ConfigInfo>  Configurations(string path);
}
record DocInfo(SwPath? Path, string Title, DocType Type, bool Visible, bool Dirty, string? ActiveConfiguration, bool IsActive);
record RefInfo(SwPath Path, DocType Type, bool Exists);
record FeatureInfo(string Name, string Type, bool Suppressed, int ErrorCode, int Depth);
record PropInfo(string Name, string Value, string Evaluated, string? Configuration);
record ConfigInfo(string Name, bool IsActive, string? Parent);
```

- A path that is open is read in place; a closed one is opened through `HiddenDoc` for that call
  and closed after (§8.3). `References` on a closed file uses `GetDocumentDependencies2` without
  opening it.
- Every method checks the job's cancellation token before each SolidWorks call.
- XML doc comments on every public member feed `kit_help` and the `sw_query` description.

### 8.2 Compilation

- **Wrapper:** `static object Run()` in a generated class, `using` `System`, `System.Linq`,
  `System.Collections.Generic`, `SwAgent.Kit` and `static SwAgent.Kit.Read`. A single expression is
  wrapped as `return (…);`; otherwise the code is statements ending in `return`.
- **Compile:** `CSharpCompilation` (regular parse, so `#r` and `#load` are errors), references = the
  .NET 10 reference assemblies + `SwAgent.Kit`, no metadata or source resolvers. Emit to memory, load
  into a collectible `AssemblyLoadContext`; LRU cache of 200 keyed by SHA-256 of code + `Kit`
  version; an evicted context is unloaded.
- **Allowlist analyzer:** a walk over every symbol the semantic model binds (invocations, member
  access, object creation, conversions, `foreach` enumerators, lambdas' targets). The allowlist is
  `src/SwAgent.Host/Query/allowlist.txt`, one documentation-comment id per line (`T:` types whose
  every member is allowed, `M:`/`P:` single members). Starting set: `SwAgent.Kit.Read` and its record
  types; `System.Linq.Enumerable`; `List<T>`, `Dictionary<K,V>`, `HashSet<T>`, arrays,
  `IEnumerable<T>`, `KeyValuePair`, tuples, anonymous types; primitives, `string`, `Math`,
  `StringComparison`, `Regex` (instance and static match members only). Anything not listed is
  rejected with `rejected_symbol` naming it; `dynamic`, `unsafe` and `System.Linq.Expressions` are
  rejected before the walk.
- **Run:** on the STA thread; the returned value is materialised (enumerables to lists, recursively)
  and serialised there, inside the deadline. `AppContext` `REGEX_DEFAULT_MATCH_TIMEOUT` is 2 s.

## 9. Knowledge (read-only, schema-1 package)

- **Package:** the dev install script builds the SW-Macro-Database package from a pinned commit with
  that repo's own `tools/build_package.py` (98 entries today; the v1.0.0 release has 77), and
  extracts it to `<data root>\skills\<version>\`. No digest checks or updates until Phase C.
- **Index:** at bridge start, if missing, build `<data root>\index\<version>.db` with Microsoft.Data.Sqlite:

  ```sql
  CREATE VIRTUAL TABLE entries USING fts5(id UNINDEXED, title, answers, keywords, api, body);
  CREATE VIRTUAL TABLE gotchas USING fts5(number UNINDEXED, title, body);
  -- ranking
  SELECT id, bm25(entries, 0, 8.0, 6.0, 4.0, 4.0, 1.0) AS r FROM entries WHERE entries MATCH ? ORDER BY r LIMIT ?;
  ```

  The query text is reduced to word tokens joined with `OR`, each as a prefix match. These weights
  start here and move to the package's `search.sql` in v2.0.0.
- `db_entry` returns the entry file; `scripts_list` reads `scripts/*/script.json`.
- `api_status` parses `API-LEDGER.md`: `##` headings are sections; table rows give member (call
  form), status, purpose (and `On` where present); matching is case-insensitive on the member name,
  with or without its interface.
- `gotchas_for` splits `GOTCHAS.md` on its `## N. Title` headings; `members[]` matches gotchas whose
  text names a member; `topic` searches the `gotchas` table. `topic: "always"` returns `not_found`
  with "the always-list arrives with package v2".

## 10. Plugin and dev install

**Plugin** (`plugin/`), generated into `<data root>\plugin\windows\` and `…\plugin\wsl\`:
`.claude-plugin/plugin.json` (name `sw-agent`), `.mcp.json` (server key `swagent`: the shim with
`--caller windows`, or `sh -c 'exec "$HOME/.local/bin/sw-agent-shim"'`), a `PreToolUse` hook on
`Read|Edit|Write` that denies paths ending `.sldprt`, `.sldasm`, `.slddrw` (a POSIX `sh` script in the
WSL build; the shim's `--deny-check` mode in the Windows build), and a stub `sw-agent` skill (start
with `sw_status`; use `sw_query` for reads; look things up with `db_*` first; keep calls
self-contained; on `pending` poll `sw_change`).

**`tools/dev-install.ps1`** (run on Windows; idempotent):
1. `dotnet publish` bridge, worker (self-contained, not trimmed) and shim (AOT) into the install
   folder `%LOCALAPPDATA%\SwAgent\app\`; copy the shim to `<data root>\bin\`.
2. Create the data root `%LOCALAPPDATA%\SwAgentData\` (§5 of `DESIGN.md`).
3. Build the knowledge package from the pinned SW-Macro-Database commit (`knowledge.pin` in this
   repo) and extract it.
4. Register the `HKCU\…\Run` entry for the bridge; start it.
5. Generate both plugin folders; run `claude plugin marketplace add` and `claude plugin install` on
   Windows, and inside each chosen WSL distro through `wsl.exe -d <distro> -- bash -lc`, locating
   `claude` as §14.5 describes; write the WSL launcher.

## 11. Timing log

One JSON line per call to `<data root>\logs\timing-<date>.jsonl`: time, session, tool, job id, queue
wait, compile, SolidWorks, serialise and total milliseconds, result characters, outcome.
`SwAgent.Smoke --timing-report` prints per-tool medians and the slowest calls.

## 12. Tests

- **Unit (CI):** path translation for every §9 form both ways; message round-trips; the allowlist
  (one test per excluded construct, by name, and the §11.1 example accepted); compilation cache and
  unloading; FTS tokenising; ledger and gotcha parsing on the pinned package.
- **`SwAgent.Smoke` (SolidWorks 2024, this machine):** builds fixtures through the API (as the spike
  harness), then runs every tool through a real bridge and shim, and the kill, cap and replay cases.
  `--acceptance` runs §13 in order and prints a pass/fail table.
- **Questions file** `tests/knowledge-questions.json`: at least 20 questions an agent would ask, each
  with the entry id expected in the top 5.
- **Through Claude Code:** `claude -p` in WSL and in Windows, with the plugin installed, asked to call
  each tool; the run's JSON output is kept as evidence.

## 13. Acceptance

From `DESIGN.md` §19 Phase A, with how each is checked:

1. Claude Code from WSL **and** Windows-native lists and calls every Phase A tool (`claude -p` runs).
2. Each tool has a passing `SwAgent.Smoke` test against SolidWorks 2024.
3. The §11.1 example runs; every excluded construct is rejected by name (unit tests).
   `while(true){}` ends at its deadline and the next query runs; a second session's calls are
   unaffected. `sw_cancel` on a running query stops it.
4. A read of a closed file leaves no hidden document (open documents and `DocumentVisible` equal
   before and after).
5. Killing the worker during a hidden open of the fixture assembly leaves `DocumentVisible` restored
   and no hidden document, its references included, after replay; or, if spike 1 took its fallback,
   ends `left_open` with the tray message.
6. A worker that crashes at start (a test switch) stops after three attempts with the tray error,
   and **Retry** starts it again.
7. A document that takes minutes to open (a large assembly, or a test switch that delays the open)
   returns `pending` and completes; a synthetic 3-minute job completes under a client with a 60 s
   tool timeout.
8. With no bridge running, a session starts, lists the tools and gets `bridge_unavailable`.
9. Every question in the questions file finds its entry in the top 5 of `db_search`.
10. Memory of the worker is flat (within 10%) over 1,000 distinct queries.
11. `Read` of a `.sldprt` is denied by the hook, on both sides.
12. Every path form of §9 round-trips (unit tests).
13. With two SolidWorks 2024 sessions, the §7.2 ordering picks the one with the active document.

## 14. Build order

Each step is one or more PRs, reviewed before merge; `main` stays green.

1. Interop decision (§1); solution skeleton, `Directory.Build.props`, CI.
2. `SwAgent.Core`: paths, `SwPath`, messages, error codes.
3. Worker: STA runner, connection and message filter, `Kit.Read`, `HiddenDoc` with the journal.
4. Query compiler and allowlist analyzer.
5. Bridge: pipe server, MCP sessions, jobs, worker lifecycle, tools, timing log.
6. Shim and the WSL launcher.
7. Knowledge tools and the index.
8. Plugin and `dev-install.ps1`.
9. `SwAgent.Smoke --acceptance`; fix until §13 passes.
