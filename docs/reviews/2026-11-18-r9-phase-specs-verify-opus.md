**Verdict:** Phase 0 can start now. Phase A needs six text edits before an agent builds it; none is a redesign. Nearly all of r8 is fixed correctly, but two fixes are wrong (#7 and #16) and two are only partly done (#1 and #13). I edited nothing.

PA = `/home/m0obot/repos/SW-Agent-spec3/SPEC/01-phaseA-thin-slice.md`, P0 = `/home/m0obot/repos/SW-Agent-spec3/SPEC/00-phase0-spikes.md`.

## 1. r8 findings not resolved, or resolved wrongly

**A. #7 is resolved wrongly: the D§11.1 example still does not compile (Major, PA:227–228, PA:268–270).**
- `using static SwAgent.Kit.Read;` brings in `Read`'s members, so bare `OpenDocuments()` works. It does not bring in the type name `Read`. The D§11.1 example writes `Read.OpenDocuments()` and `Read.References(...)`, so it fails with CS0103, and acceptance 3 fails.
- The comment at PA:227 ("with `using static`, Read.X()") is wrong in the same way.
- **Fix:** add `using static SwAgent.Kit;` (it imports nested types) to the wrapper usings, alongside the existing one.
- **Same example, PA:236 and PA:244:** `DocInfo.Path` is `SwPath?`, and SwPath is described as "an immutable value". If an agent makes SwPath a struct, `Read.References(d.Path)` is CS1503 (no conversion from `Nullable<SwPath>`).
- **Fix:** state that `SwPath` is a sealed class with value equality (canonical, case-insensitive). State that query compilations do not treat nullable warnings as errors.

**B. #16 is resolved wrongly: `git archive` does not avoid CRLF (Major, PA:300–301).**
- I checked this: in `~/repos/SW-Macro-Database` (`core.autocrlf=true`, no `.gitattributes`), `git archive HEAD API-LEDGER.md` emits `\r\n`. git archive applies the working-tree conversion.
- With `-c core.autocrlf=false` the output is LF.
- Script hashes would therefore still differ from a CI build.
- **Fix:** `git -c core.autocrlf=false -c core.eol=lf archive <sha>`.
- **Also:** say which clone the script archives from (the WSL repo, a Windows clone, or a fetch).

**C. #13 is only partly resolved: the worker cannot tell the bridge about recovery (Major).**
- **Missing messages (PA:112, PA:126):** the `state` message has only `NoSolidWorks`, `Attached` and `Lost`. Nothing carries "probe unanswered", "replaying", "30 min passed" or "replay failed". So the bridge cannot enter `waiting_for_solidworks` or `left_open` (PA:168–169), and cannot exclude the wait from the start timeout "which it reports with `state`" (PA:159–160).
- **Timeout conflict:** replay runs before `ready`, with a retry window of "N plus a margin" minutes (PA:185–188). That exceeds the 60 s start timeout, so a long replay counts as a failed start, and three of them hit the restart cap.
- **Two replay paths:** the `run` message has `kind: replay` (PA:114), while PA:186 says the worker replays by itself. An agent cannot tell which.
- **Fix:**
  - Add `recovery {stage: waiting|replaying|left_open|done, since}` worker→bridge.
  - Exclude both waiting and replaying from the start timeout.
  - Drop `kind: replay` from `run`, or make replay bridge-driven. Pick one.
- **Smaller contradiction:** PA:100 shows **Retry** "only after the restart cap", but the `left_open` row (PA:169) is cleared by tray **Retry**. Say Retry also shows in `left_open`, and what it does there (re-run replay).

**D. #1 is only partly resolved: Smoke cannot get `--sw-pid` or the test switches through a real bridge (Major).**
- **Test hooks:** PA:40–43 and PA:102–103 put `--sw-pid` and the `--test-*` switches on the worker. But the worker is started by the bridge, and the bridge's own command line is never given.
- **Collision with the dev-install bridge:** the bridge is single-instance (mutex PA:99), and the pipe name `SwAgent-<SID>` is fixed (PA:373). A dev-installed bridge started from the Run key therefore blocks Smoke's "real bridge and shim" (PA:423–427), and Smoke would fall back to that bridge, which may be attached to the user's own SolidWorks.
- **Fix:**
  - Give the bridge Debug-only `--sw-pid`, `--test-*` (forwarded to the worker) and `--instance <name>` (suffixes the mutex, the pipe and the data root).
  - Give the shim a matching Debug-only override.
  - Or require Smoke to stop the installed bridge first.
- **Acceptance 13 (PA:459):** this test runs without `--sw-pid`. If the user said "go" beside their own SolidWorks (PA:44), the ordering can pick the user's instance. Acceptance 13 must refuse to run while any foreign SolidWorks is running.

Every other r8 finding is resolved correctly: majors 2–6, 8–12, 14, 15, 17 and 18, and all the minors (FTS quoting, ledger and gotcha parsing, reused-code notes, the D§/§ convention, IPC limits, the awk launcher, the DESIGN detail gaps, the test switches and `allowedTools`, the spike details, and the 4,096 to 2,048 limit).

## 2. New problems introduced by the fixes

**E. The allowlist's starting set is too small under the new "declaring type" rule (Major, PA:280–285).** Judging each member by its declaring type is correct, but the starting set then rejects ordinary queries:

| Member | Declared by |
|---|---|
| `MoveNext` | `System.Collections.IEnumerator`, not `IEnumerator<T>` |
| foreach's `Dispose` | `IDisposable` |
| `.Count` on the `IReadOnlyList<T>` that every `Kit.Read` method returns | `IReadOnlyCollection<T>` |
| the indexer `[i]` | `IReadOnlyList<T>` |
| `g.Key` after `GroupBy` | `IGrouping<,>` |
| foreach over a list or dictionary | the nested `List<T>.Enumerator` / `Dictionary` enumerator types; `dict.Keys` and `Values` are nested collection types too |
| `d.Type.ToString()` | `Enum` |

- **Fix:** add these as `M:`/`P:` entries, and state that `T:` covers nested types.
- The PA:418–419 unit tests should include foreach over a `Kit.Read` result and a `GroupBy`.

**Minor findings:**
- **PA:121–122 vs D§19 (DESIGN.md:1280):** PA defers progress to Phase B, but D§19 Phase A still lists "progress". Edit D§19.
- **PA:248–256, PA:287:**
  - Not stated how Host installs the runtime into Kit. It should be `internal` plus `InternalsVisibleTo("SwAgent.Host")`, so neither queries nor the public reference assembly expose a setter.
  - `CallerContext` has no home. If it lives in Core, Kit's public surface depends on Core, and both the query compilation and the published v0 reference assembly need Core. State that Kit's public surface uses no Core type.
  - PA:58 still says "SwPath re-export", which contradicts PA:73.
- **PA:70, 209, 262:** the bridge references only Core but needs Kit's XML docs for `kit_help` and the `sw_query` description. Say it ships `SwAgent.Kit.xml` as content, with no assembly reference (otherwise the interop gets dragged into the bridge).
- **PA:393–395:** `--dump-tools` must exit before it takes the mutex or starts the worker or tray, because it runs during the build.
- **PA:337–352:** the WSL deny-check `sh` script is not in the plugin layout. Add `sw-agent/hooks/deny-check.sh` and each build's `hooks.json` command (using `${CLAUDE_PLUGIN_ROOT}`).
- **PA:91:** `ComActivation.FindInRunningObjectTable` returns only the first match, but ranking needs every instance. "as is" should read "add enumerate-all".
- **PA:424–425:** an older-version fixture cannot be made, because 2024 is the oldest SolidWorks installed. Say it is skipped and leave GOTCHAS §22 on 2024 as a "needs verification" item.
- **PA:461, 478:** creating the public repo is an outward action. Name the owner and repo, add "ask the user before creating it", and fix the asset name and version format that the database plan's step 8 will pin.
- **PA:377:** no timeout is given for the bridge's hello reply.
- **P0:57–59:** "`BM_CLICK` … no focus change" needs verification, because `BM_CLICK` may activate the window. Sending `WM_COMMAND(IDOK)` to the dialog is the safer choice.

## 3. Blockers

- **(a) Phase 0:** no blocker. P0 is consistent with DESIGN and covers consent, launching minimized, the calibrated kill, the three outcomes, PID checks and the AOT COM method.
- **(b) Phase A:** A, B, C, D and E must change first. All are small text edits to PA (plus one line in D§19). The minors can go in the same pass.

**Do not merge yet.** Merge after A–E; Phase 0 can begin in parallel now.