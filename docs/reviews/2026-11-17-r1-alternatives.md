# Design alternatives review: `/home/m0obot/repos/SW-Agent/docs/DESIGN.md`

Read-only review; nothing was modified. Line numbers refer to `docs/DESIGN.md`. Facts marked "verified" were checked against current docs, the related repos, or this machine; the rest are marked "needs verification".

## Ranked alternatives

### 1. Run agent-written code in a disposable worker process (lines 64, 88-91, 199-201)
- **Problem:** one always-on process holds the only STA thread and also runs code an agent just wrote.
- **Spec now:** queries, snippets and scripts run inside the bridge on the STA thread. Timeouts are cooperative ("checked inside every `Read` call"), and a blocked COM call cannot be interrupted.
- **Alternative:** split into a supervisor and a worker.
  - The bridge keeps the tray, pipe, MCP sessions, gate, dialogs, `db_*` tools and backups.
  - A `SwAgent.Host` worker owns the STA thread, COM connection, Roslyn and `Kit`.
  - The bridge kills and restarts the worker on timeout, hang or crash, and recycles it periodically.
  - A watchdog inspects SolidWorks' windows through Win32 (not COM) and reports "SolidWorks is showing dialog X" instead of hanging silently.
- **Why better:**
  - .NET has no thread abort, so `while(true)`, a huge allocation or a catastrophic `Regex` (allowlisted at line 196) wedges every session until the tray app is restarted.
  - Roslyn script assemblies are not unloadable by default, so an always-on bridge leaks memory per distinct query.
  - The allowlist protects integrity but not availability; a process boundary handles both.
- **Trade-offs:**
  - One more process and one IPC hop, negligible next to COM time.
  - The bridge must journal what the worker opened or changed (hidden documents, preferences) so it can clean up after a kill.
  - A kill mid-save relies on the backup.
  - A weaker in-process option is `ControlledExecution.Run`, which aborts managed loops but not a blocked COM call.
- **Confidence:** high on the problem, medium-high on the remedy.

### 2. Add a designed write mode for the open document (lines 125-127, 297-298, 307-308)
- **Problem:** safe writes.
- **Spec now:** the gate is file-centric, inherited from SW File Manager's reference repair. Preflight refuses any target open in SolidWorks, and verification re-reads references.
- **Gap:** most of the database is about modelling inside an open document (sketches, features, curves, surfacing, drawings and assemblies are 60 of 98 entries). As written, such edits are either refused or go through a snippet with `targets=[]` and get no backup and no meaningful verification.
- **Alternative:** a second gate profile for in-memory edits:
  - group the script's changes into one undo step;
  - never save unless asked;
  - verify by the before/after change in feature rebuild errors (`GetErrorCode2`, What's Wrong);
  - roll back by undo or reload.
- **Why better:** it covers the dominant use case with a safety net that fits it, rather than a loophole.
- **Trade-offs:** two profiles to maintain. Whether `StartRecordingUndoObject` / `FinishRecordingUndoObject` work out of process needs verification.
- **Confidence:** high on the gap, medium on the mechanism.

### 3. Give long and confirm-waiting writes a job handle (lines 171, 303-304)
- **Problem:** a write can wait 10 minutes on a dialog or run for up to 120 minutes (`timeoutMinutes` in the packaged scripts).
- **Spec now:** the tool call simply blocks.
- **Verified limits:**
  - Codex's default per-tool MCP timeout is 60 s.
  - Claude Code kills a stdio call after 30 minutes with no response or progress notification.
  - Claude Code's MCP tasks are beta and work only from the main conversation, not sub-agents.
- **Alternative:** write tools return within seconds, either with the result or with `{pending: "confirmation" | "running", job}`. A `sw_job(job, waitSeconds)` tool long-polls, and the bridge also emits progress notifications from `Kit.Report`.
- **Why better:** it behaves the same in both engines and survives a session disconnect during a 2-hour batch.
- **Trade-offs:** a few extra turns while waiting, and job state in the bridge. The cheaper fallback is to have setup write the timeout config and always emit progress.
- **Confidence:** high.

### 4. Close the language gap between knowledge and execution (lines 44, 205-207, 326-329)
- **Problem:** agents should reuse proven sequences.
- **Spec now:** snippets and `Kit` are early-bound C#.
- **Verified:** 62 of 98 manifest entries are Python-only and 12 include C#. A "verified" status was earned with late-bound pywin32, and many gotchas are pywin32-specific.
- **Alternative:** make the planned recipe block a C#-against-`Kit` recipe with its own per-language status. CI compiles every recipe against the interop, and the promotion loop writes C# evidence back.
- **Why better:** the agent stops translating on the fly, and "verified" stays true for the code that actually runs.
- **Trade-offs:** a real database migration; early-bound re-verification needs SolidWorks.
- **Confidence:** high on the mismatch, medium on the remedy.

### 5. Send flags to the agent and keep `timing` out of its context (lines 148, 246-248, 275-291)
- **Problem:** inefficiency should get fixed when it happens.
- **Spec now:** flags go only to a human watching a pane, while every result carries a `timing` object the model does not need.
- **Alternative:** move timing to the log or the result's `_meta`. When a flag fires, append one line to that tool result, for example "slow: ForceRebuild3 25 s; use Kit.Batch" or "3rd identical read; use one sw_query".
- **Why better:** the agent can correct itself mid-task, and normal calls cost fewer tokens.
- **Trade-offs:** hints need rate-limiting. Whether `_meta` stays out of model context needs verification.
- **Confidence:** high.

### 6. Replace file leases and the dialog queue with one write slot (lines 115-122)
- **Problem:** concurrent writers.
- **Spec now:** per-file and output-folder leases plus a queue of pending dialogs.
- **Alternative:** one gated write in flight per SolidWorks instance; any other writer gets `busy: <holder>` at once.
- **Why better:**
  - A script holds the STA queue for its whole run anyway, so leases only buy concurrent confirmation waits.
  - Per-file leases miss the reference closure, since saving an assembly can save its components.
  - Overlap rules and dialog ordering disappear.
- **Trade-offs:** two agents on unrelated files cannot both wait on a confirmation.
- **Confidence:** high.

### 7. Wrap every call in one state snapshot (lines 95-96, 110-114, 307-308)
- **Problem:** "never leave a hidden document", "restore preferences", and "files touched outside targets fail" are conventions, and how touched files are detected is unspecified.
- **Alternative:** before and after every call, snapshot the open documents (path, visibility, dirty flag, file mtime), the active document and the toggled preferences. Then:
  - close leftovers the call opened;
  - restore the active document;
  - treat the diff, plus SolidWorks save events during the call, as the verification's ground truth.
- **Why better:** one mechanism enforces several rules, and it names exact files without scanning the disk.
- **Trade-offs:** a few extra COM calls per call. SW File Manager chose polling over events because sketch events proved unreliable (its SPEC/04), so treat events as a supplement.
- **Confidence:** medium-high.

### 8. Compile scripts as ordinary C# and build `Kit` in CI (lines 44, 181, 200, 372-374)
- **Problem:** scripts and helpers must be trustworthy and updatable.
- **Spec now:** Roslyn scripting, with the write helpers proposed to ship as source and compile in the bridge.
- **Alternative:**
  - Use a regular or script compilation loaded into a collectible `AssemblyLoadContext`, with a reference resolver that rejects `#r` and `#load`.
  - Put the packaged scripts in a real project in SW-Macro-Database that CI builds against the interop.
  - Keep `Kit` as one tested, signed assembly in the bridge's release channel, with status attributes that CI checks against the manifest.
- **Why better:** compile errors surface in CI, not on a teammate's machine. Assemblies unload. The trust split is clear: signed binaries versus reviewed scripts.
- **Trade-offs:** `Kit` changes need a bridge release, which auto-update makes cheap.
- **Confidence:** medium-high.

### 9. Shim hardening (lines 67, 80-82, 352)
Each alternative below fixes a distinct problem with the shim as specified.
- **Caller detection:** `WSL_DISTRO_NAME` does not reach a Windows exe launched from WSL. Verified here: `cmd.exe` saw it unset, and `WSLENV` does not list it. Pass `--caller wsl:<distro>` in the registered command instead.
- **Start-up cost:** publish the shim as Native AOT, since `--hook` runs on every tool event.
- **Update safety:** install the shim outside the updater's swapped folder. Velopack kills processes running inside `current` (per its docs and issue tracker), which would kill live agent sessions.
- **Bridge restarts:** Claude Code does not auto-reconnect stdio servers in interactive sessions (verified). Have the shim reconnect and replay the cached `initialize`.
- **Status bar:** drop `--status`. WezTerm's Lua can read `status.json` directly, with no process spawn per refresh.
- **Size:** move `--watch` out of the shim.
- **Trade-offs:** the shim grows slightly beyond "a few dozen lines".
- **Confidence:** high.

### 10. Monitor event sources (lines 256-262, 266-273)
- **Hook matching:** match hook pairs by `tool_use_id`, which hook payloads carry (verified), instead of tool name and time.
- **Codex:** it now has `PreToolUse`, `PostToolUse`, `UserPromptSubmit` and `Stop` hooks with `async` (verified in its config reference). Whether they run on Windows needs verification.
- **Real numbers:** both engines export OpenTelemetry events. Claude Code's include real token counts, `duration_ms` and `tool_use_id`. That is a better source than 4-characters-per-token estimates, but it needs a local OTLP listener, which WSL in NAT mode cannot reach, so treat it as an optional later source.
- **View:** render the monitor in the existing WPF status window first; make the text UI a second view later.
- **Confidence:** medium-high.

### 11. One lookup implementation and no per-session state (lines 161-164, 324-325)
- **Spec now:** bridge lookup tools plus a separate stand-alone lookup script, with unspecified ranking, and an "always" gotcha list sent once per session.
- **Alternative:**
  - `build_manifest.py` emits a SQLite FTS5 index into the package; both consumers query it with BM25 ranking.
  - Put the "always" list in the MCP server `instructions` or the skill body.
- **Why better:** one ranking and one artifact. "Once per session" is lost after context compaction.
- **Confidence:** medium-high.

### 12. Tool surface and result encoding (lines 148-160, 199-200)
- Fold `sw_open_documents` and `sw_active_document` into `sw_status`.
- Make `sw_feature_tree` and `sw_references` thin aliases of `Kit.Read` calls, or drop them.
- Return lists as columns plus rows, not an object per row; this is far fewer tokens on a 560-feature tree.
- On truncation, write the full result to a file and return the head plus the path.
- Generate the `Kit.Read` reference in the `sw_query` description from the assembly, so the agent learns the API from one source.
- **Confidence:** medium-high.

### 13. Queue behaviour and speed levers (lines 88-91, 113-114, 212-213, 241-242)
- **Busy reply:** a 2-hour script blocks every read. Serve `sw_status` from a cache and return `busy: <what, how long>` after a short wait.
- **Activation:** activate documents only when an API requires it, and restore the user's active document afterwards.
- **`CommandInProgress`:** have `Kit.Batch` set it. A published CodeStack benchmark shows 242 s dropping to 36 s out of process, against 2.6 s in process. It must be reset in `finally`, and by the supervisor after a kill.
- **In-process seam:** that roughly 14× remaining gap suggests designing the executor seam for Phase H now. Add-in registration needs HKLM and admin rights, which conflicts with the per-user installer. An in-process macro via `RunMacro2` might avoid that; needs verification.
- **Confidence:** medium.

### 14. Distribution and setup (lines 330-341, 352)
- Name Velopack for the installer and updates (see item 9 for its caveat).
- Ship MCP registration, hooks and skills as one Claude Code plugin, so it is one install and uninstall unit instead of three config edits.
- Use `PipeOptions.CurrentUserOnly` instead of a hand-built ACL (line 77).
- **Confidence:** medium.

### 15. SW File Manager integration (lines 97-99, 345-348, 378-379)
- Prefer two plain MCP servers over proxying its tools through the bridge; the manager acts as an ordinary MCP client for writes. This avoids a bespoke registration protocol.
- Until then, detect its hidden documents as "invisible and not opened by the bridge", with no cross-app protocol.
- **Trade-offs:** the gate still needs a narrow criticality lookup.
- **Confidence:** medium.

### 16. Query sandbox by construction (lines 192-198)
- **Alternative:** an embedded JavaScript interpreter such as Jint is deny-by-default and has built-in statement, memory and time limits.
- **Trade-offs:** a second language, no compile-time errors for the agent, and no direct path into the promotion loop.
- **Recommendation:** keep C# if item 1 is adopted; reconsider this only if it is not.
- **Confidence:** medium.

## Choices I think are already right
- **Out-of-process tray bridge first, add-in deferred.** The HKLM registration finding supports it.
- **Stdio shim plus named pipe for WSL.** A WSL process cannot reach a Windows pipe or NAT-mode localhost directly.
- **The MCP C# SDK rather than a bespoke protocol.** It is stable at 2.4.0.
- **The bridge's own confirmation dialog.** MCP elicitation can be auto-answered by hooks, so it would not be unskippable.
- **Early-bound C# on .NET 10.**
- **Attaching through the Running Object Table by moniker, and never launching SolidWorks unasked.**
- **Lookup tools off the queue.**
- **A second preflight after confirmation.**
- **Digest-checked release packages with script review.**
- **A JSONL timing log from day one.**
- **WezTerm without a fork, and no Agent SDK.**
- **Not relying on the Document Manager API.** The database already records its licence barrier.