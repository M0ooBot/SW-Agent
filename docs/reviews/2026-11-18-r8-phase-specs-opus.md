**Verdict: not ready to merge.** Neither spec is far off. Phase 0 can start once findings 1–5 are fixed: all text edits, no redesign. Phase A needs findings 6–17 settled before an agent can build it without guessing. Over-engineering is not the problem: both specs are lean.

Nothing was edited. I checked claims against DESIGN.md, the reused SW File Manager code, and the SW-Macro-Database `build_package.py`, `manifest.json` (98 entries), `API-LEDGER.md` and `GOTCHAS.md` (116 `## N.` headings).

File abbreviations:
- **P0** = `/home/m0obot/repos/SW-Agent-spec3/SPEC/00-phase0-spikes.md`
- **PA** = `/home/m0obot/repos/SW-Agent-spec3/SPEC/01-phaseA-thin-slice.md`

## Major findings, most severe first

**1. PA:26, PA:310–312, PA:343 — tests can damage the user's SolidWorks session (safety).**
- **Problem:** "tests close them first" means closing the user's running 2025/2026, which can lose unsaved work.
  - The Smoke and acceptance runs go through a real bridge. §7.2 prefers the instance with an active document, which is the user's own 2024 session if one is open.
  - Phase A has no instance pinning (that is Phase B). So kill/replay tests, `DocumentVisible(false)` windows and hidden opens hit the user's live session.
- **Fix:**
  - Never close SolidWorks: refuse to run instead.
  - Smoke refuses to run if any SolidWorks it did not launch is running, unless the user says go.
  - Add a test-only `--sw-pid` override to the worker's attach.

**2. P0:34–35, P0:46–49, P0:54–59 — the spikes act on the user's desktop without asking.**
- **Problem:** "Manual steps" covers only the **(user)** steps. The unattended parts still do things on the user's screen:
  - `Start2024()` launches SolidWorks visible, which can take focus.
  - Spikes 1, 3 and 8 open windows.
  - `Dialogs.Raise` puts a modal box up in front of the user.
  - `BM_CLICK` acts on SolidWorks' windows.
- **Scenario:** the user is typing into SolidWorks when the `SendMsgToUser2` box appears, and their Enter key answers it. That corrupts the spike result and breaks the "ask first" rule.
- **Fix:**
  - Every spike run starts only after asking the user, with a stated time window.
  - Launch minimized and without activation where SolidWorks honours it (needs verification).
  - Startup has a timeout and reports any first-run or licence dialog instead of waiting forever.
  - The harness never touches a SolidWorks process it did not start.

**3. P0:73–77 — spike 1's "long call" is not long.**
- **Problem:** `OpenDoc6` of a three-part fixture assembly finishes in well under a second. Kills at 1 s and 3 s land after the call, so "killed during a call" is mostly not tested.
- **Fix:**
  - Build a calibrated heavy fixture (for example a part with thousands of pattern instances, or use `ForceRebuild3`).
  - Time the call first, then kill at fixed fractions of that time, and log whether each kill landed inside the call.

**4. P0:78–82, P0:91–95 — spike 1's decision misses the likely middle outcome, and the probe can cause what it measures.**
- **Middle outcome:**
  - A dead client's references may only be released by COM's rundown, which can take minutes (my reading, needs verification; the spike measures this).
  - The rule covers "within about a minute" and "never", but not "after 6 minutes".
  - PA:131's 60 s replay deadline would then turn every kill during a hidden open into `left_open`, which needs a SolidWorks restart.
- **Probe:** `QuitDoc` returns nothing, so success has to be checked by looking the document up.
  - `HiddenDoc.cs` (`IsOpen`) releases the lookup's reference at once, because a held reference blocks the close.
  - A probing client that keeps its references open would block the very close it is waiting for.
- **Fix:**
  - Check success with `GetOpenDocumentByName` and release immediately, as `HiddenDoc.IsOpen` does.
  - Add a third outcome: "closes after N minutes", which sets replay's retry window to N plus a margin.

**5. P0:157–158 — spike 5's Explorer test may land in the wrong SolidWorks.**
- **Problem:** with 2024, 2025 and 2026 installed, a double-click goes through the SOLIDWORKS launcher. It may route the file to another version, or start a new instance (needs verification).
- **Fix:** record which PID opened the file and discard runs that missed the test instance. Or set the 2024 association for the run, or use a second route such as File > Open in the test instance.

**6. P0:184 — spike 7's Task Scheduler COM trigger under Native AOT.**
- **Problem:** built-in COM interop is not available under Native AOT.
- **Scenario:** a naive `Schedule.Service` or `[ComImport]` attempt fails, and the spike wrongly concludes "COM trigger impossible", deciding §6.4 on a bad answer.
- **Fix:**
  - Specify `ComWrappers` / `[GeneratedComInterface]` for `ITaskService` → `ITaskFolder.GetTask` → `IRegisteredTask.Run`; the VARIANT argument needs manual handling.
  - For the `schtasks` route, use a P/Invoke `CreateProcess` with handle inheritance off and `DETACHED_PROCESS | CREATE_NO_WINDOW | CREATE_BREAKAWAY_FROM_JOB`. .NET's `Process.Start` cannot guarantee no inherited handles.

**7. PA:215, PA:220, PA:238–239, PA:40 — the §11.1 example (an acceptance test) cannot compile as specified.**
- **Problem:**
  - `DocInfo.Path` is `SwPath?`, but `Read.References` takes `string`.
  - `SwPath` lives in `SwAgent.Core`, and query compilations reference only the framework plus `SwAgent.Kit`, so binding `d.Path` fails with CS0012.
  - The allowlist (PA:245) does not include `SwPath`, `DocType` or `Traverse`.
  - DESIGN's `Kit.Read.X()` spelling does not resolve under the stated usings.
- **Fix:**
  - Give `References`, `FeatureTree`, `Properties` and `Configurations` `SwPath` overloads, or give `SwPath` an implicit conversion to string.
  - Either move `SwPath` into Kit or add Core as a compile reference.
  - Allowlist these types.
  - Add `using SwAgent;` so `Kit.Read` resolves.

**8. PA:40–42, PA:70, PA:227 — the Kit and Host projects depend on each other.**
- **Problem:** `Kit.Read` lives in `SwAgent.Kit`, but `HiddenDoc`, the journal, the connection and the job's cancellation token live in `SwAgent.Host`, and Host references Kit.
  - There is no stated seam, so an agent has to invent one.
  - The v0 Kit reference assembly (finding 14) must not drag Host internals into the public build.
- **Fix:** Kit defines a runtime interface (`ISldWorks`, cancellation token, journal, hidden-open). Host implements it and installs it per job on the STA thread. DESIGN §11.2 ("uses the job's context implicitly") already implies this.

**9. PA:235–250 — holes in the allowlist.**
- **Problem:**
  - **Wrapping is textual.** Code like `return 1; } static class X { … } class Y { static object Z() {` escapes `Run()`. It can then declare types with static constructors, finalizers (which run off the STA thread and outside the deadline), or `[ModuleInitializer]`.
  - **P/Invoke through extern local functions.** C# 9+ accepts `[DllImport("kernel32")] static extern … F();` inside a method body, so the escape is not even needed. If the walk exempts symbols declared in the query's own source (it has to, for lambdas and local functions), this passes. DESIGN excludes P/Invoke by name, but PA:249–250 lists only `dynamic`, `unsafe` and `Expressions`.
  - **`T:` lines.** "Every member allowed" must be judged by the member's declaring type, not the receiver's type. Otherwise `"x".GetType()` passes through `T:System.String`.
  - **What gets walked.** A syntax walk misses implicitly bound members: LINQ query clauses, `foreach` `GetEnumerator`, collection-initializer `Add`, interpolated-string handlers.
- **Fix:**
  - Parse the code alone and assert the tree shape: one class, one method, and the user's code inside its body.
  - Reject `extern`, any attribute, `typeof`, `stackalloc`, function pointers and `__arglist`/`__makeref` before the walk.
  - Walk the IOperation tree.
  - Judge each member by its original definition's containing type.

**10. PA:140–146 — the shim ↔ bridge hello handshake is incomplete.**
- **Problem:**
  - There is no bridge reply, so a refused protocol version (DESIGN §6.2: refuse "with a reason", which the shim reports as `bridge_unavailable`) has no mechanism. The shim is already relaying byte for byte.
  - If the bridge reads the hello with `StreamReader.ReadLine`, it buffers past the newline and swallows the start of the MCP `initialize`, and the session hangs.
- **Fix:**
  - The bridge answers one line: `{"ok":true}` or `{"ok":false,"reason":…}`. On refusal, the shim drops to no-bridge mode.
  - Read the hello byte by byte up to `\n`, or length-prefix it, before handing the stream to the SDK.
  - Give the connect a timeout.
  - Say what the shim does when the pipe drops mid-session: exit, so `/mcp` reconnect works.

**11. PA:148–153 — the no-bridge MCP server is under-specified.**
- **Problem:**
  - "Tool list embedded at build time, generated from the bridge's tool definitions" has no mechanism. The AOT shim cannot reference the WPF bridge, and `sw_query`'s description comes from Kit's XML docs.
  - The MCP rules are missing:
    - answer `ping`;
    - ignore notifications;
    - return -32601 for unknown methods;
    - declare only `tools` capabilities;
    - return the tool error as a `CallToolResult` with `isError: true` and the §10.1 JSON;
    - give the list of protocol versions the shim may negotiate.
- **Fix:** add a build step (for example the bridge's `--dump-tools` writes `tools.json`, embedded as a shim resource, with an ordering note in PA §14), and spell out these rules.

**12. PA:188 — `sw_status` contradicts DESIGN §4.1 and §8.4.**
- **Problem:** "a cheap job when attached" puts `sw_status` in the queue. DESIGN says it never enters the queue and is served from the bridge's cache. As written, during a 3-minute query `sw_status` waits 5 s and returns `sw_busy`, and the skill tells agents to start with `sw_status`.
- **Fix:** the worker pushes a status message (active document, open-document count, `asOf`) after each job and at most every 5 s while idle. `sw_status` answers only from that cache.

**13. PA:128–133, PA:203 — the `left_open` and recovery state is undefined.**
- **Problem:** The spec does not say:
  - what tools return while the new worker waits up to 30 minutes for SolidWorks;
  - whether a worker waiting before `ready` counts toward the restart cap, or when the bridge decides "failed to start";
  - whether `left_open` blocks every read until SolidWorks restarts, and what clears it (a new SolidWorks PID? tray Retry?).
- **Fix:** add a small state table (`recovering` → `sw_busy {what:"waiting for SolidWorks"}`; `left_open` → …; cleared by …) and a ready/start timeout distinct from the wait.

**14. Phase A drops a DESIGN deliverable (missing from PA:14–20 and PA:348–356).**
- **Problem:** DESIGN §19 Phase A, last bullet, and §15 require Phase A to create the public releases-only repo and publish the v0 `Kit` reference assembly (`ScriptContext` plus `Kit.Read`) and the wrapper template. The database plan's step 8 depends on this; review r5 flagged it.
  - PA:41's "ScriptContext stub" is undefined. The v0 reference assembly needs the full `ctx` surface of DESIGN §11.2.
- **Fix:** add the deliverable, a build-order step and an acceptance line.

**15. PA:280–286, PA:340 — the plugin cannot be installed as specified, and the deny hook has gaps.**
- **No marketplace file:**
  - `claude plugin marketplace add <dir>` needs `.claude-plugin/marketplace.json` at the marketplace root, which isn't listed, so dev-install step 5 fails.
  - The hooks file (`hooks/hooks.json`) isn't specified either.
- **Deny hook:**
  - The extension match must ignore case. SolidWorks files are often `.SLDPRT`, and a missed `Write` or `Edit` overwrites a model binary, which breaks CLAUDE.md's hard rule.
  - The hook's output format is unspecified (exit 2 with stderr, or a `permissionDecision: "deny"` JSON).
  - `--deny-check` is not defined in PA §5, and it conflicts with "without `--caller` it … exits 2".
  - The POSIX `sh` version has to parse JSON without `jq`.
- **Fix:** specify these, and test upper-case extensions in acceptance 11.

**16. PA:256–258, PA:288–297 — the dev install script has gaps.**
- **Ordering:** step 1 copies the shim into `<data root>\bin` before step 2 creates the data root.
- **Building the package:**
  - `build_package.py` needs `--version` (what string? for example `0.0.0+<sha>`; its regex allows this) and a checkout. Where does the checkout live, and is the script run with Windows Python or WSL Python?
  - This WSL clone has `core.autocrlf=true`: the index is LF but the working tree is CRLF. A package built from it has CRLF bytes and different script hashes from a CI build.
- **Re-running:** publishing over a running bridge or a running shim (locked exes) fails, so the "idempotent" claim does not hold.
- **Launching from WSL:** starting the bridge from a WSL-launched PowerShell risks the §6.4 problem (it holds the interop call and inherits stdio).
- **Fix:**
  - Fix the step order.
  - Build from `git archive <sha>` with fixed line endings, and specify the `knowledge.pin` format.
  - Quit the bridge and rename-swap the shim before publishing.
  - Start the bridge detached with `Start-Process`.
  - Compute the WSL path with `wslpath`.

**17. PA:227, PA:126 — closing an older-version file can raise a modal dialog with no watchdog.**
- **Problem:** GOTCHAS §22/§100 report that `QuitDoc` on an assembly saved by an older version can raise the CAM add-in's "Save changes?" Yes/No box. It was seen on 2026; whether 2024 with CAM does the same needs verification.
  - Phase A reads closed files through `HiddenDoc`, which closes them with `QuitDoc`, and has no watchdog.
  - The 30 s deadline then kills the worker. The box stays on the user's screen and the probe waits up to 30 minutes, telling the user nothing.
  - "Yes" would at worst rewrite the file; the read-only open probably prevents that (needs verification).
- **Fix:**
  - State that Phase A kills even when a dialog holds the call (DESIGN §7.3's rule arrives in B).
  - Have the 2-minute tray message say a SolidWorks dialog may be waiting and must be answered No.
  - Add an older-version fixture to Smoke.

**18. PA:240, PA:251, PA:339 — the flat-memory test is likely to fail as written.**
- **Problem:**
  - The LRU keeps 200 live load contexts, so memory grows by design up to entry 200. "Within 10%" measured from the start likely fails.
  - Serialising anonymous types with System.Text.Json's reflection serializer and shared options may keep collectible types alive, so their contexts never unload (needs verification).
- **Fix:**
  - Measure the managed heap after a forced GC, comparing query ~300 with query 1,000.
  - Serialise with per-job options, or with a custom walker into `JsonNode`; that walker can also do the `SwPath` rendering and the 20k cut.
  - Say that materialisation does not treat `string` as a sequence.

## Minor findings

- **PA:268, FTS5 query text:**
  - Bare `token*` breaks on the FTS5 keywords `AND`/`OR`/`NOT`/`NEAR` (for example "part OR assembly").
  - Text with no tokens gives `MATCH ''`, which is an error.
  - "Word tokens" must split the same way the index tokenizer does (it treats `_` as a separator).
  - Fix: split on whitespace, strip `"`, emit `"tok"*`, join with OR; empty input returns `[]`. Say how the `keywords` and `api` arrays are joined into text.
- **PA:271–276, parsing the real ledger and gotchas:**
  - Cells contain escaped pipes (`\|`, as in the `VersionHistory` row), several backticked members per cell, and qualifiers ("`CloseDoc(title)` on an **assembly**").
  - `##` headings do not map one-to-one to interfaces ("Geometry interrogation", "INote, IAnnotation and ICenterMark", "ISketchSegment / ISketchPoint").
  - One table has an `On` column (already handled).
  - The files are CRLF in this checkout.
  - Plain substring matching of short member names (`Name`, `Visible`) hits many gotchas.
  - `gotchas_for(members[] | topic)` needs a concrete input schema: two optional parameters, exactly one required.
- **PA:68–72, reused code:**
  - `ReferenceScanner.cs` has no dependency-reading code; `GetDocumentDependencies2` is in `SwConnector.cs:150–190`, which the spec says is rewritten.
  - `HiddenDoc` also needs `OpResult`, `SwFileTypes` and `SwConnector.IsDisconnect`.
  - `StaComRunner` is a `BlockingCollection` loop with no Win32 message pump, while P0:38 assumes a message loop.
  - `HiddenDoc`'s normal close sweeps every new document, not only invisible unreferenced ones, so it is looser than the PA:172 replay rule.
- **PA:48, 49, 68, 70, 189, section references:** these "§N" point at sections of this spec, but PA:8 says §N always means DESIGN.md. For example PA:68's "(§5)" means this spec's shim section, not DESIGN's data root.
- **PA:83–97, PA:116, PA:181, IPC:**
  - No maximum frame size.
  - It doesn't say who writes `results\<jobId>.json`, or the shape of `deadlines`.
  - The `stage` values for pending reads are not listed.
  - `heartbeat` and `progress` have no consumer in Phase A.
- **PA:159, WSL launcher:** the `sed` matches any `root=` key, not only under `[automount]`, and does not strip quotes or comments. `/mnt/` vs `/mnt` needs normalising.
- **Missing DESIGN Phase A details:**
  - the §9 note when a model path is on the WSL filesystem;
  - Roslyn warm-up and the "first query under 1 s" target;
  - pruning `results\` after 7 days;
  - the bridge's server instructions;
  - `asOf`;
  - canonical path identity (subst, junctions, mapped drives) for the "is it open" check.
  - PA:259 puts the index in `index\`, while DESIGN §5 puts it under `skills\`. PA's choice is better, because the package must stay byte-identical; DESIGN §5 should change.
- **PA:315–335, tests:**
  - `claude -p` needs `--allowedTools mcp__plugin_sw-agent_swagent__*`.
  - Windows-native Claude Code is a missing prerequisite.
  - The test switches (crash at start, delayed open, 3-minute job) are unnamed and not restricted to test builds.
  - Acceptance 5 needs a switch to make the kill land inside the hidden open.
  - "A second session is unaffected" needs a definition.
- **Spike details:**
  - The file is `SolidWorks.Interop.swconst.dll`, not `swconst.dll` (PA:29).
  - Fixtures must use the 2024 install's templates explicitly (GOTCHAS §25).
  - Spike 2 should name the candidate undo-list members and the update-off APIs (`IModelView.EnableGraphicsUpdate`, `IFeatureManager.EnableFeatureTree`); if no undo-list member exists, the answer is simply "no".
  - §20 Q5 (does `CommandInProgress` block nothing the user does?) belongs to no spike; add it to spike 6.
  - P0:42–43 ("never copy binaries with generic tools") contradicts spike 3's `File.Copy` replace.
  - P0:217 gates all Phase A merges on spike 1, while PA:10–11 gates only the kill and replay code.
- **DESIGN itself:** §11.1 says descriptions are trimmed to 4,096 characters, §6.2 says 2,048. PA follows 2,048, which is right.

## Over-engineering

Little. Phase A could drop the `heartbeat` and `progress` messages (no consumer until Phase B) and use a smaller LRU. Everything else traces back to DESIGN.

## What must change first

- **Before Phase 0 starts:** findings 2–6 (the spike methods and GUI consent).
- **Before Phase A is built:** findings 1 and 7–18, plus the FTS quoting and ledger-parsing minors, since their unit tests are part of acceptance.