# Verification — C3a review fixes (opus, 2026-11-19)

Branch `phaseC-c3a` at a24919f (fixes da6a303..a24919f: d4738cb experiment, 7b4040b Host test, a24919f
generation folders). Checked against the review `2026-11-19-c3a-code-review-opus.md` (findings R1–R9), the
experiment `2026-11-19-c3a-source-switch-experiment.md` and SPEC/03 §15 as amended on this branch.

**Verdict: merge.** Every finding that had to be fixed is fixed, and the generation-folder design holds up.
I found no High or Medium problem. Seven Low/Nit points follow (V1–V7). V1 is a test gap worth closing
soon. V2–V7 can go with C3b. The C3b items at the end are required.

## What I ran

- `check.cmd` on the mirror `C:\SwAgentBuild\phaseC-c3a`: build exit 0, **0 warnings**. Core 477, Win32 28,
  Host 680, Bridge 715 passed with 10 skipped (the 9 RealPackage tests and the tray live test, so
  `claude plugin validate` ran on the generated sides), Shim 283 passed with 2 skipped, EndToEnd 18
  skipped (no SolidWorks). Every project exit 0.
- **The Host test fixed in 7b4040b**, run 40 times in a row while the whole Bridge suite ran beside it as
  load: 40/40 passed.
- **Seven throwaway probes** (`VerifyProbeTests`, only in the mirror; deleted afterwards, and the mirror was
  rebuilt clean). They used the branch's own `PluginScratch` on real NTFS. Results are quoted below as P1–P7.

## 1. The review's findings

| Finding | Status | Why |
|---|---|---|
| R1 failed delete loses the marker | **FIXED** | The side folder is never renamed or deleted, so its marker is written once and never removed. Generations are deleted by `TryRemove`: a rename to `.deleting` first (atomic; fails whole while a handle is open), then the delete, and `SweepDeleting` picks up what is left. `.old-*`/staging folders no longer exist. One small crash window remains in `EnsureOwned`, see V2. |
| R2 open handle blocks the swap | **FIXED (design)** | Generation folders plus a one-file switch of `marketplace.json`. The experiment shows that Claude Code 2.1.329 (WSL) and 2.1.293 (Windows) follow a changed `source` with no command. A held old generation no longer blocks anything (test `A_session_holding_the_old_generation_never_blocks…`). A running session's behaviour is still unproven; that is C3b's live check. |
| R3 stamp lacks package identity | **FIXED** | `packageSha256` is in `PluginStamp`, the stamp file, `ReadStamp` and the comparison. Format is 2, and a format-1 stamp reads as null, so stale. The stale test covers a rebuilt same-version package. §15 is amended. |
| R4 side missing for about 5 s | **FIXED (moot)** | No folder rename any more. `marketplace.json` is replaced by `File.Move(overwrite: true)` (MoveFileEx replace-existing), so it is never missing, and a reader sees either the old file or the new one whole. |
| R5 phaseC dev install between C3a and C3b | **NOT FIXED (needs a note only)** | No HANDOFF or merge note was added. It still applies: the old `New-Marketplace` would install the raw `{{PACKAGE}}` template. Put it in the merge note. |
| R6 `ArgumentException` escapes | **FIXED** | `PluginVersion` throws `PluginGenerationException`, and `GenerateSide` calls it before touching disk. A test shows both sides **Failed**, with no folder made. |
| R7 `SWAGENT_UPDATE_GOLDEN` passes silently | **FIXED** | After a rewrite the test now calls `Assert.Fail`, the switch is refused when `CI` is set, and the class comment covers the mirror. |
| R8 mirror builds stamp `0.1.0` | **NOT FIXED (optional, deferred)** | No change and no comment was added. It is still harmless while the dev install generates explicitly. Leave it to C3b. |
| R9 skill wording | **FIXED** | Line 32 now reads "no SW-Agent tool runs them". Line 8 is reworded to "none of them changes a model"; it is still a line Phase D must change, so list it in the Phase D spec. |

## 2. New code: what I checked

**Generation numbering.**
- `^sw-agent-([1-9][0-9]{0,8})$` plus `int.TryParse` (no sign, no leading zero, at most 999,999,999) is
  sound. The legacy `sw-agent` folder counts as 0. The next number is the highest existing one plus 1.
- Gaps are harmless. A number is reused only when the folder the marketplace names has gone, and then
  nobody can be reading it: P7 shows stale=1, and `sw-agent-3` is made again.
- See V3/V4 for stray folder names.

**Crash points.** Each was traced against what the next run sees.

| Stopped… | The next run sees | The next run does |
|---|---|---|
| in `Fill` | a part-built `sw-agent-n+1`; the marketplace still names n | builds n+2. n+1 is above `previous` = n, so it counts as abandoned and is deleted at once. |
| after `marketplace.json.new` was written | a leftover `.new` file | overwrites it. |
| after the switch, before the stamp | the old stamp, so the side is stale | builds n+2. n+1 was current, so it gets the 7-day grace. That is correct. |
| after the stamp | old generations still there | deletes them at the next generation. |

A stamp *write failure* (not a crash) after the switch reports the side **Failed** even though the plugin
did change (V5).

**The `marketplace.json` replace on Windows.**
- A reader without `FILE_SHARE_DELETE` makes the replace fail. It is retried 10 × 500 ms (§13.1). After
  that the side is **Failed**, the new generation is removed, the old marketplace is unchanged and no
  `.new` is left behind; a test covers this.
- Node/libuv opens files with share-delete, so Claude Code's own reads do not block it.
- The bridge's own read (`CurrentGenerationFolder`) happens earlier, on the same thread.

**The 7-day sweep.**
- It uses `Directory.GetCreationTimeUtc` of the next *kept* generation, compared with the
  `TimeProvider` clock.
- A clock in the past, or a folder stamped in the future, keeps generations longer. That is safe.
- A clock that jumps forward deletes them early, but only when not in use. In WSL, a session that outlives
  its generation then gets `sh: cannot open …deny-check.sh`. I checked that dash exits **2** for that,
  which Claude Code treats as a block, so this fails closed.
- Deletions happen only *during* a generation, so a due generation lingers until the next regeneration.
  That is fine, but §15's "deleted when due" is looser than the code.
- The tests do not check the timestamp rule itself; see V1.

**The `.deleting` sweep.**
- It only looks inside an owned side, whose marker now says SW-Agent "may replace or delete what is in this
  folder". A user folder named `*.deleting` there is deleted (P6). That is within the ownership rule.
- `TryRemove` picks a free `.<k>.deleting` name, so it never collides.

**Taking over an empty side.** Correct: an empty folder is taken over; one with content, or a file in the
side's place, is refused (tested). One gap: a run stopped inside `EnsureOwned` leaves a side that is no
longer empty, and it is then refused for good (V2).

**The stale check.** A stamp that is missing, unreadable or different, a marketplace that is missing,
names something other than `./sw-agent[-n]`, or names a folder that is gone: all read as stale. Tested,
including "the generation the marketplace names has gone".

**The WSL deny hook.** The hook runs `sh "${CLAUDE_PLUGIN_ROOT}/hooks/deny-check.sh"`, and the script is
written into each generation (golden `wsl/sw-agent-1/hooks/deny-check.sh`, LF, no BOM, `O'Brien`
escaping unchanged). Whether `CLAUDE_PLUGIN_ROOT` is the generation folder (`readFromFolder`) or the
install-time cache copy (`installPath`, which the experiment shows exists) is **not** established. The
C3b live check must assert it.

**Golden tests.** The four golden trees are renamed to `sw-agent-1/`, with source `./sw-agent-1`, the
stamp holding `packageSha256` and generator 2, and the new marker text. Every other file is byte-identical
to before (pure renames). The Shim test now reads `golden/<side>/sw-agent-1/hooks/hooks.json`.
`PluginTests` resolve the plugin folder through `CurrentGenerationFolder`, so they do not assume
generation 1.

**The Host test fix (7b4040b).** Sound, and it makes the test stronger, not weaker:
- The old `> 2` binds within 300 ms of real time becomes **exactly 15** binds on a `FakeTimeProvider` that
  advances only by each pause between probes, once per bind, after the recovery has started its timed
  wait.
- It depends on the recovery's timer order (the wait's timer before the pause's), so a change there makes
  it fail loudly, not flake.
- Real-time pacing is no longer what this test measures; the recovery's other tests still run on the
  system clock.
- 40/40 under load.

## 3. New findings

### V1 — Low/Medium (tests): the "7 days after its successor appeared" rule is not tested; two tests pin an artefact of the fake clock

The generator ages folders by their **filesystem creation time** (real time) against the **fake** clock.
`A_dev_install_side_is_generation_0_and_goes_after_the_grace` and
`A_session_holding_the_old_generation_…` advance the fake clock by 7 days and then expect
`["sw-agent-2"]` and `["sw-agent-4"]`. Those results come only from the mismatch: the generation retired
seconds earlier (in real time) is deleted at once.

With a real clock, the same sequence keeps it, as §15 says:

- P2: `sw-agent-1` backdated 8 days, then regenerated → `sw-agent-1, sw-agent-2`.
- P2b: the fake-clock path → `sw-agent-3` alone.

So a regression that aged a generation by its *own* creation time, which would delete the generation every
running session was just using, passes every test.

**Fix:** backdate with `Directory.SetCreationTimeUtc` relative to `scratch.Clock` instead of advancing
past real creation times. Assert that the immediate predecessor survives a regeneration made 7+ days after
the one before, and goes once its successor is 7 days old.

### V2 — Low: a crash inside `EnsureOwned` refuses the side for good (the R1 class, much narrower)

`EnsureOwned` creates the folder, then writes the marker through `ReplaceFile`, which first writes
`.sw-agent-dev-install.new`. If the run stops between that write and the move, the folder holds only
`.sw-agent-dev-install.new`: it is not empty and has no marker, so it is **Refused** at every later run
(P1, with the false "was not created by SW-Agent" message).

**Fix:** write the marker directly with `PluginText.WriteFile`, since only its presence counts, or treat a
folder holding nothing but `<marker>.new` as empty.

### V3 — Low: the new generation's folder is not checked to be free (a case-variant stray is adopted)

The pattern is case-sensitive, but NTFS names are not. A stray `SW-AGENT-2` next to `sw-agent-1` is not
counted, so the next generation is `sw-agent-2`. That is the stray folder: the generator writes into it,
and the marketplace then names it with the stranger's files inside (P3: `theirs.txt` ends up in the
current plugin). If `Fill` had failed instead, the catch's `TryRemove` would have deleted that folder.

A *file* named `sw-agent-<n>` makes every run **Failed** until someone moves it.

**Fix:** match generation names case-insensitively. Before `Fill`, fail, or take the next number, when
`generationDir` exists as a folder or a file.

### V4 — Nit: a stray `sw-agent-999999999`, and strays numbered above the current generation

- `sw-agent-999999999` makes the next folder `sw-agent-1000000000`, which `GenerationNumber` does not parse.
  The side is then stale, the run after it self-heals back to `sw-agent-2`, and the 10-digit folder is
  never deleted (P4).
- Any stray `sw-agent-<n>` numbered above the current generation is deleted at once as "abandoned" (P4,
  P6: a user's `sw-agent-50` went). That is within the ownership rule, but the name has to round-trip:
  check `GenerationNumber(generationName) == number` before `Fill`.

### V5 — Nit: a stamp write that fails after the switch reports **Failed**

P5: with the stamp held, the side reports `Failed: Access to the path is denied.` although the marketplace
already names `sw-agent-2`. It is self-healing: the side is stale, so the next run builds `sw-agent-3`.
But C3b's balloon would claim the plugin did not update.

**Fix:** report **Generated** with a note, or log `plugin.stampFailed`.

### V6 — Nit: the abandoned rule trusts the marketplace's `previous`

If the marketplace ever names an *older* generation than one sessions use (a data-root restore, or a manual
edit), every newer folder is deleted at once. That is only reachable from outside. Say so in the
`RemoveOldGenerations` comment.

### V7 — Nit: the Phase B `<side>.staging` and `<side>.old-*` siblings in `plugin\` are no longer swept by anything

C3b's dev install should delete them, only when they carry the marker.

## 4. What C3b must change in the dev install

- **`Register-Plugin`** validates `"$dir/sw-agent"`. On a fresh install there is no such folder, so
  `claude plugin validate` fails and the install stops. It must validate the folder the marketplace names.
  Either have `--generate-plugin` print each side's generation folder, or parse
  `.claude-plugin/marketplace.json`'s `plugins[0].source` the way `CurrentGenerationFolder` does. In WSL,
  map that to the `/mnt/...` path.
- **SPEC/03 §16** says "registration stays as A§10 and B§15 have it". Amend it with the line above.
- **Delete `New-Marketplace`** and its `Install-Folder` swap of the whole `plugin\<side>`. Renaming or
  replacing the side folder brings R2 back, and it would wipe the generations that running sessions use.
- **Drop `<side>.staging`** from `$inTheWay`. Keep `Assert-OwnedOrMissing plugin\<side>` only for a folder
  that is not empty, so it agrees with the generator's take-over of an empty folder.
- **Take the knowledge lock** around `--generate-plugin` and `IsStale`, as the review already said.
- **The live-session check** (R2): with a real `claude` session open on generation n, regenerate and expect
  **Generated**. A new session should load n+1. Assert where `CLAUDE_PLUGIN_ROOT` points (`readFromFolder`
  or the `installPath` cache): if it is the cache copy, the WSL deny hook is never regenerated, and §15's
  grace reasoning changes.
- **R5:** say in the merge note not to run `phaseC`'s dev install until C3b lands.
