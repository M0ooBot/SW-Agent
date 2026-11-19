# Verification 2: C1 verify fixes and the recycle join (opus, 2026-11-19)

Branch `phaseC-c1` at 6b2dc2f. I reviewed `git diff 5bb69b0 6b2dc2f` (V1–V4, V6 and the worker-supervisor fix) against
`docs/reviews/2026-11-19-c1-verify-opus.md`, SPEC/03 (§8.3, §12.2, §13.1, §13.3) and SPEC/02 §8. I also checked how the merge 5bb69b0
resolved its `.github/workflows/ci.yml` conflict. I edited no source.

How I checked it:
- **Full check** (`check.cmd` on an rsync mirror): build 0 warnings, 0 errors. All suites pass: Core 477, Win32 28, Host 680,
  Shim 286 + 2 skipped, EndToEnd 18. Bridge: 634 passed, 10 skipped (9 real-package tests with no zip set, and the opt-in live tray
  test), 0 failed.
- **Real package:** I built a fresh v2.0.0 zip from SW-Macro-Database-v2 at 59b2d30 (`git archive`, then `tools/build_package.py`).
  I ran the `SwAgent.Bridge.Tests.Knowledge` namespace with `SWAGENT_KNOWLEDGE_ZIP`: **276 passed, 0 failed, 0 skipped**.
  This shows the stricter load probe (V3) accepts the real package.
- **The new supervisor test** passed 8 of 8 runs alone. On the mirror only, I put back the pre-fix `WorkerSupervisor.cs` (from 5bb69b0)
  and rebuilt. The test then failed 2 of 2 runs with `"the worker is not running and ready (recycling): …"`. So it reproduces the bug
  deterministically. I restored the file, rebuilt, and it passed again.
- **The progress test** (`HeldCallTests.Progress_goes_to_…`) passed 8 of 8 runs alone, and it passed in the full suite.
- **ModelContextProtocol.Core v2.4.0 source** (GitHub tag `v2.4.0`, `src/ModelContextProtocol.Core/McpSessionHandler.cs`):
  - `ProcessMessagesCoreAsync` reads the transport in a loop. For each message it runs `_ = ProcessMessageAsync()` ("Fire and forget
    the message handling to avoid blocking the transport").
  - That method first does `await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding)`, then `HandleMessageAsync`.
    Notifications reach `_notificationHandlers.InvokeHandlers` from there.
  - So each notification is handled on its own thread-pool continuation, and two progress notifications can reach `IProgress.Report`
    out of order. **The builder's claim is true.**
- **Merge 5bb69b0, `ci.yml`:** the resolution keeps both sides. C1's comment line on `SWAGENT_KNOWLEDGE_ZIP` stays, and phaseC's
  tray comment line and `SWAGENT_TRAY_LIVE: "1"` env are added. Nothing from either parent was lost. The merge's other change to
  `WorkerSupervisor.cs` is phaseC's `ElevationNotes` refactor, taken unchanged.
- **origin/phaseC** has moved on to 02d4713 (C0 verify; SPEC/03 §8.6 `lookup.py` wording). `git merge-tree` with 6b2dc2f is clean,
  and nothing in that change affects C1.

**Verdict: merge.** V1–V4 and V6 are fixed. The supervisor fix is correct and keeps SPEC/02 §8. The notes below are nits or
pre-existing issues; none blocks the merge.

## The items

| Item | Verdict | Why |
|---|---|---|
| V1 | FIXED | `ParseObject` refuses any bytes failing `System.Text.Unicode.Utf8.IsValid` with "\<file\>: not valid UTF-8." before `JsonNode.Parse`. That function is strict like Python's `utf-8` codec: it rejects overlongs and encoded surrogates. Both JSON readers go through it: `package.json` (line 114) and `ReadJson`. The theory test puts `0xE9` in a string value and in a key. The fixture has no other `~`, so the byte lands where intended. The wrong comment is gone. |
| V2 | FIXED | `DataRoot.IndexPath(version, sha256)` returns `index\<version>-<sha8>.db`. It lower-cases the 8 hex digits, requires them to be hex, and checks the version through `CheckVersion`, so there is one check. `KnowledgeIndex.PathFor(DataRoot, …)` calls it, and all callers and tests were moved over. Old form and its test are gone. |
| V3 | FIXED | The probe searches with the words of the first entry's title and the first gotcha's title (an OR query). The first row must be a known entry id or gotcha number. "answers nothing" and "answers 'X', which is not …" are refused, naming the block. There are three new cases: `title` for `number`, which SQLite reads as 0; `rowid` for `id`; and an always-false WHERE. The real package passes. |
| V4 | FIXED | The summary now says "does not fit beside the entry". A new test covers an entry whose markdown alone is over the cap: there is no `recipe`, there is `recipePath`, the result is cut, and it stays within the cap. §12.2 was amended in 7ae07e4. |
| V6 | FIXED (claim verified) | Arrival order is no longer asserted. The test waits until the counters are exactly 1..n. The MCP client's concurrent dispatch is confirmed in the v2.4.0 source (above). The bridge's send order is still tested: `JobProgressTests.The_current_stage_goes_at_once_then_each_stage_and_line_with_a_rising_counter` asserts `[(1, queued), (2, running), (3, …), (4, serialising)]` at the sink. |
| Supervisor fix | SOUND | Details below. |

## The supervisor fix (`RecycleAsync` joins a recycle whose new worker is starting)

**What changed:** `starting = _recycleRequested is null && !_recycleQueued && state == Recycling` now counts as a recycle under way.
The caller is added as a waiter of **no worker** (`Of = null`), and no command is written.

**When the new condition is true.** I traced every write of `Recycling`:
- line 1112 sets it only together with a non-null `_recycleRequested`;
- line 768 (loop top) sets it only after a `Recycled` outcome, before the launch;
- the launch (line 902) clears `_recycleRequested` under `_gate`.

So `Recycling` with no request and nothing queued exists only in two windows:
- (a) after the new worker is launched and before `OnReady` sets `Ready`;
- (b) after that new worker fails before ready (failed start, or exit), until the loop sets `Starting` or `Recovering`.

Both windows belong to the recycle that is under way. A ready worker is never in `Recycling` without a request, so no real request
is turned into a no-op.

**"A recycle never has two workers" (SPEC/02 §8) still holds.** A join writes no command, so it cannot start a stop or a launch.
The supervisor's `EnsureNoWorkerBeside` invariant is untouched. The new test asserts `Starts == 2` and waits 1.5 s for any stray
recycle.

**Join versus ready (the race):**
- `OnReady` sets `Ready` under `_gate` (line 1483). `AnswerAtReady` then takes the waiters whose `Of` is not the current worker,
  under `_gate` again. Every `RecycleAsync` holds `_gate` for its whole check-and-add.
- A caller that saw `Recycling` therefore added its `null` waiter before `Ready` was set, and `AnswerAtReady` answers it
  (`null != _worker`).
- A caller that sees `Ready` queues a fresh recycle of the new worker. That is the existing rule for a request after ready, and it is
  not lost: `AnswerAtReady` keeps waiters of the current worker.
- Choosing `Of = null` rather than `_worker` is the key detail. With `_worker`, which is the new worker in window (a), the joined
  caller would have waited for a later recycle that never comes.

**What the joined caller gets if the new worker fails to start.** It gets the same as the caller who started the recycle:
- the next start that reaches ready answers `null` (`AnswerAtReady`, `Of = null`);
- past the restart cap, `start_failed` answers "the new worker failed to start" (`FailRecycleWaiters`, line 855);
- a Stop answers "SW-Agent is shutting down" (`EndWaiters`).

No path leaves a joined waiter hanging while the supervisor runs.

**Other callers of `RecycleAsync`:**
- Tray **Restart worker** goes through `InstanceSlot.RestartWorkerAsync` and `BridgeHost`. The menu item is enabled only in `Ready`,
  so a join needs a click that races the state change, which is exactly the case the fix answers sensibly.
- The `restart-worker` test command now succeeds instead of failing in that window.
- The idle-threshold recycle in `InstanceSlot.OnStatus` requires `State == Ready` and discards the result, so it is unaffected.
- `PhaseBSmoke` uses the test command.

**Observations (none blocks the merge):**
- **N1 (pre-existing, low): a recycle request after the supervisor has stopped can hang.**
  - How: a Stop taken at the loop top right after a `Recycled` outcome (line 771) ends the loop with the state still `recycling` and
    `_recycleRequested` still set. A `RecycleAsync` after that joins as "under way" and is never answered, because `EndWaiters` has
    already run. This was the case before this change too, through the `_recycleRequested is not null` branch. The new `starting` branch
    does not widen it: after a stop, the state is never `recycling` without a request.
  - Fix: `StopNowAsync` already returns `ShuttingDown` when `_stopRequested` is set (line 400). The same one-line check at the top
    of `RecycleAsync` would close this.
- **N2 (behaviour, unchanged): only the `recycling` label joins.** When the old worker was killed, its successor starts recovering.
  Once it reports `waiting_for_solidworks` or `recovering`, a click is still refused with that state. This matches the tray, which
  enables the item only in `ready`.

## Nits

- **SPEC/03 §13.3 step 6** still says the index builds "into `index\<version>.db`". §13.1 says `<version>-<sha8>.db`. This needs a
  one-word spec fix by the coordinator.
- **`KnowledgePackage.ParseObject`:** a blank line separates the new `<summary>` from the method. It is harmless and the build is
  clean, but no other member in the file has one.
- **`KnowledgeIndex.PathFor`** wraps every `ArgumentException` from `IndexPath` as "version '…' cannot name an index file". A bad hash
  would be misreported. That cannot happen, because `PackageJsonSha256` is computed lower-case hex.
- **The V3 probe** assumes the package's `search.sql` finds some row for the first item's own title words. That holds for the §8.3
  statements and the real package. A package whose search deliberately hides its first entry, which §8.3 does not allow today, would be
  refused at load. Keep this in mind if search filtering is ever specified.
- **V6:** `Until` can succeed on a contiguous prefix (for example `{1, 2}`) while a later notification is still in its handler, so
  a gap after that prefix would go unseen. The bridge's own sequence is covered by `JobProgressTests`, so this is acceptable.
