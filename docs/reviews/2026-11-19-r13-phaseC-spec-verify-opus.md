# Review r13: SPEC/03 Phase C, verification of the revised spec (opus, 2026-11-19)

I checked `SPEC/03-phaseC-knowledge-package.md` at 619e496, along with the DESIGN.md and
SW-MACRO-DATABASE-PLAN.md edits in the same commit. I compared them with `main` (code, tools, tests,
plugin) and with SW-Macro-Database `main` at ddb14e8. Every check was read-only except one: a throwaway
local marketplace in a scratch `CLAUDE_CONFIG_DIR` to test plugin loading and the plugin version. No
project file was edited except this report.

**Verdict:** the revision fixes nearly all of R12. What remains is a set of new seams, mostly where the
spec meets the dev install and the test harness, plus a few R12 residues. Nothing here blocks C0 or C1.
R13-1, R13-2 and R13-3 should be settled before C2 and C3a start.

## Part 1: R12 findings

| R12 | Verdict | Reason |
|---|---|---|
| 1 | FIXED | §2 and §13.2 gate every GitHub contact on a bridge without `--instance`, or with `--test-knowledge-feed`. Smoke installs its package with `--install-knowledge-zip` (§18.3), and a unit test asserts no HTTP request. One contradiction remains in the dev install for test instances (R13-1), and a smaller one with §13.5 (R13-7). |
| 2 | FIXED | §13.1 adds the named knowledge lock with every writer listed. §16 runs the CLI modes in the stopped-bridge window, and the CLI modes run before the bridge mutex. Using a `Mutex` creates its own problem (R13-3). |
| 3 | FIXED | Batches merge into the `phaseC` integration branch. `ToolDispatcher`, `KnowledgeService` and `ApiIdentifiers` go to C1, the pin and the csproj metadata to C2. C2 waits for C1, v2.0.0 and `phaseB-tray` (still unmerged: `git log main..phaseB-tray` shows 3 commits, `TrayIcon.cs`, `Program.cs`, `BridgeNative.cs` and a new `TrayPresence.cs`). The new C2 ∥ C3a split has a dependency problem of its own (R13-2). |
| 4 | FIXED | Rollback is offered only while `previous` is not older than the pin (§13.4), and D§14.1 says the same. |
| 5 | FIXED | The dialog is bound to (version, `package.json` SHA-256), `release.json` records the hash, Install re-checks it, and the dialog reloads (§13.4, §14). |
| 6 | FIXED | Transient failures are split from refusals, the ETag is stored only at end states, and `retryAfter` is 1 h (§13.2). Step 1 makes a size mismatch transient, so step 2's size check can never fire. That is harmless. |
| 7 | FIXED | `generate.json` carries `dataRoot`, the template's `@DATA_ROOT_WSL@` is filled with `Expand-WslTemplate`'s rules, and the template is published to `app\plugin\wsl-templates\`. How `test-wsl-launcher.sh` reaches the bridge's output is left open (R13-15). |
| 8 | PARTLY | The two no-run entries are proposed `unverified`, and ledger rows get the "no version recorded" note. An **entry** the user flags back to `verified` has no way to pass `validate`: entries have no `note` key, and "every key present, no others" (R13-4). |
| 9 | FIXED | The value is `csharp-standalone` and `csharp` is rejected (§4.1). D§15 row 1 and the plan's §4 banner agree. |
| 10 | PARTLY | §0 was added, and D§5, §10.3, §14.1, §14.2, §15 row 1, the Kit paragraph and §19 C/F were updated. Still stale: **D§15 row 2** ("majors … parsed inline from legacy `verified_on` text", against §4.1's "written in the front matter and the truth"); **P§3** (`kit.version` "the pinned Kit reference-assembly version"); **P§7** (`<lang>_verified_on`, `<lang>_evidence`); **P§9** (`csharp_status`); **P§11** ("entries with per-language status and majors"); **P§12's lead-in** ("Each step is one PR … keeps emitting a manifest that v1 readers understand until step 7", which now contradicts P§2 as edited); and P§12 step 7 ("`kit.version` (v0 `Kit`)"). The banner "superseded where they differ" covers these legally, but R12-10 named P§11 and P§12 explicitly. |
| 11 | FIXED | `gotchas.json` is committed, checked for staleness and packaged. The title comes from the front matter, the preamble lives in the generator, and `_` templates are skipped (§5). The bridge has no front-matter reader (§11). |
| 12 | FIXED | §12.3's narrowing rule and note are in, gotcha `members` follow the same rule, and `interface` is `null` for two-interface or no-interface headings (§6). Counts checked: 456 rows, 58 with a qualified Member cell (398 without), 46 sections. The new columns do not let the agent see which interface a row is for (R13-11). |
| 13 | FIXED | `majors` is written in the front matter and is the truth. `validate` checks it against `verified_on` (revision or year − 1992), and §4.1 lists the validate changes for the new keys. D§15 row 2 still says "parsed" (see R12-10). |
| 14 | FIXED | Whitelist path rule, enforced by `validate`/`build_package` and the bridge. `state: "uploaded"`. Order: tag, then offering, then assets (§13.2). All 179 paths of a package assembled from today's repo match (max 100 characters, max 8 segments). Headroom is tight (R13-12). |
| 15 | FIXED | 10 × 500 ms rename retries, a stale target deleted first, hourly plugin regeneration while stale (§13.1, §15). |
| 16 | PARTLY | Every sub-item is covered except the last. The old `cache\SW-Macro-Database\` clone is to be deleted "when it carries the ownership marker", but `build-knowledge-package.ps1:119-121` makes it with a bare `git clone` and never writes `.sw-agent-dev-install`, so it is never deleted (R13-6). |
| 17 | FIXED | `package.json` `scripts[].majors`, verifier step 5's cross-check, and the dialog reads `script.json`. |
| 18 | FIXED | Dedupe uses ASCII-only lower-casing, with vectors for `ß`/`SS`, `İ`, `ǅ`, `ﬁ`. The Unicode cut-off is worded ambiguously (R13-13). |
| 19 | FIXED | The pinned asset is fetched by its direct URL, and `RealPackageFixture` does the same. |
| 20 | FIXED | `--json` shape and exit codes 0/1/2/3 (§8.6). |
| 21 | FIXED | `0.1.0+8de34d4.k2.0.0`. Checked: `claude plugin validate` (2.1.328) accepts that version and exits 0 even with warnings. |
| 22 | FIXED | `RenderTargetBitmap` at 96/144 DPI, `ShowActivated = false`, UIA patterns only, a `PerMonitorV2` manifest (none exists today, confirmed). The Debug switch is not named (R13-14). |
| 23 | FIXED | The last balloon's action is remembered, and the tray has a status line. Headless tests cannot see that status line (R13-5). |
| 24 | FIXED | Asset URLs on the feed's own origin are accepted (§13.3 step 1). |
| 25 | FIXED | A one-row table holds the `package.json` SHA-256, and the index is rebuilt on mismatch (§13.1). |
| 26 | FIXED | Every item is listed in §3. Recipe-param types and names follow `validate.py:35,43`. Review findings go into a file. |
| 27 | FIXED | Byte identity is required only on one machine, and the published files are compared by hash (§3 step 5, §9, P§13). |
| 28 | FIXED | The column contract now matches `Markdown.WithoutFrontMatter`, apart from lone CR (R13-13). |
| 29 | FIXED | Moved to §18.2 with `test_sleep` 60 s, 20 calls of each tool, 1 s bound. |

## Part 2: new findings

**R13-1. Important — §2 against §16, §18.4 and §20 item 1: a test-instance dev install downloads from GitHub, and §18.4's fake-feed update has no host.**
- *Evidence:*
  - §2: "No test contacts GitHub except" the fixture and the acceptance item. "A bridge started with `--instance` … neither checks for updates nor installs the pin unless `--test-knowledge-feed` names the fake feed." "A test bridge's package comes from the fake feed or from `--install-knowledge-zip` … never from GitHub."
  - §16 has the dev install call `app\SwAgent.Bridge.exe --install-pinned-knowledge` "with `--instance` for test instances". §13.5 says that mode downloads from `github.com/…/releases/download/…`.
  - Test-instance dev installs are routine. Phase B ran `-Instance b5claude` and `-Instance pcheck` for `claude -p` (`docs/phaseB-acceptance-2026-11-19.md:240-299`), and §18.4 runs one again.
  - §18.4 also needs the test instance's bridge to take a "fake-feed update". That bridge is started by its scheduled task, whose arguments come from `-TaskArguments` (`tools/lib/task.ps1:29-40`). The fake feed is C# test code in `tests/Shared` (§13.6). Nothing says which process serves the feed during a manual `claude -p` run, or that the task arguments must carry `--test-commands --test-knowledge-feed <url>`.
  - §20 item 1 ("the real v2.0.0 by `--install-pinned-knowledge` on the development machine, once") does not say whether that is the product data root (forbidden by §2's "No test writes the real data root") or a test instance (forbidden by §2's GitHub rule).
- *Fix:*
  - Give the dev install a `-KnowledgeZip <path>` parameter for test instances. It calls Debug `--install-knowledge-zip --instance <name>`; without it, a test-instance dev install installs no package and says so. Alternatively, state in §2 that `--install-pinned-knowledge --instance` is an allowed GitHub contact (one direct, digest-checked download) and list it beside the fixture.
  - Add a small Debug-only feed host (for example `tests/FakeFeed`, a console app over `TestPackageBuilder`) for §18.4, and spell out the task arguments.
  - Make §20 item 1 explicit: "into a test instance, as the one allowed GitHub contact", or "with the user's real install (§18.4)".

**R13-2. Important — §21: C3a ∥ C2 cannot build or test the dev-install half of C3a, and `phaseC`'s dev install is broken until C3b.**
- *Evidence:*
  - C3a owns "the dev install changes of §16 (calling the CLI modes C2 adds)". §16's sequence needs `--install-pinned-knowledge` (C2, being built in parallel) and `--generate-plugin`, which §21 gives to **C3b**.
  - C3a also deletes the PowerShell generation (§16) and `build-knowledge-package.ps1`, while C2 moves `knowledge.pin` to the `<tag> <digest>` format that the old script cannot read (`build-knowledge-package.ps1:128` treats the pin as a commit).
  - So whichever of C2 and C3a merges first, `phaseC`'s `tools\dev-install.ps1` stops working until C3b lands. C3a's builder and reviewer cannot run the install they changed, and C3a's PowerShell would be written against two command lines that do not exist yet.
- *Fix:* keep C3a to `PluginGenerator` as a library, its golden tests, the skill template, the `app\plugin\` publish items and `generate.json`'s reader. Move all of §16 (dev install, `test-dev-install.ps1`, `build-knowledge-package.ps1` deletion) to C3b, which already depends on C2 and C3a and owns `--generate-plugin`. Update the ownership paragraph to match (C3a then no longer owns `tools/`).

**R13-3. Important — §13.1: the knowledge lock as a named `Mutex` is thread-affine, and the operations it guards are async.**
- *Evidence:*
  - §13.1 makes the lock "a named mutex", held "for its whole operation" by the queue's checks, downloads, installs and plugin regenerations.
  - A .NET `Mutex` must be released on the thread that acquired it. An `async` download (`HttpClient`) resumes on another thread, and `ReleaseMutex` then throws `ApplicationException` ("Object synchronization method was called from an unsynchronized block of code").
  - A CLI process killed while holding the mutex (a dev install interrupted, a crash) leaves it abandoned. The next waiter gets `AbandonedMutexException`, and the spec does not say what to do then.
- *Fix:*
  - Either state that the queue runs every operation on one dedicated thread with synchronous I/O and holds the mutex there, or use a lock file (`<data root>\knowledge.lock` opened `FileShare.None`, retried until the 5-minute limit), which is not thread-affine and is released by the OS when a process dies.
  - Either way, an abandoned or orphaned lock counts as acquired, and the holder runs the start-up repair (§13.4) before its own operation.

**R13-4. Important — §4.1 against §4.3: a user flag that keeps an entry `verified` cannot pass `validate`.**
- *Evidence:*
  - §4.3 proposes `unverified` for `connect-04-attach-vba` ("standard across versions") and `sketches-06-what-the-sketch-api-cannot-do` ("documented API surface as of SW 2026"; both checked in the repo), and "the user … flags only rows they disagree with".
  - §4.1 makes "`status: verified` needs non-empty `majors` or a passing `full` evidence record" a `validate` rule, and says "Every key always present; no others". The second entry's text does name 2026, but it records no run, and the first names no version at all.
  - Ledger rows have the "no version recorded" `note` escape (§4.3); entries have none. A "keep verified" flag therefore either fails CI or forces an invented major.
- *Fix:* either say that a flag on these two rows can only choose between `unverified` and `partly-verified`, or give entries the ledger's escape: an optional reason key such as `verified_note`, always present (null), which `validate` accepts in place of majors and which `db_search` shows.

**R13-5. Important — §17 and §18.2: the Debug pipe commands "call the tray's handlers" and the test checks "the tray status line", but the end-to-end bridge runs headless with no tray.**
- *Evidence:*
  - `Program.cs` creates `TrayIcon` only when `!options.TestHeadless` (`options.TestHeadless ? QuitWhenInputCloses(...) : new TrayIcon(...)`), and §18.2's bridge runs with `--test-headless`.
  - The existing pattern registers handlers in `BridgeHost` (`BridgeHost.cs:97`, `TestCommands` "calls the handler the tray uses").
  - §18.2 asserts "the tray status line and `sw_status` say so", which a headless bridge cannot show.
- *Fix:* the knowledge actions and the status-line text live in a host-level service (for example `KnowledgeUpdater.StatusLine`). The tray renders it, and the pipe commands call the service. §18.2 checks the line through `sw_status`/`status.json`, or a `knowledge-status` pipe command. The real tray text is checked once in the screenshots.

**R13-6. Minor — §10 and §16: the old clone carries no ownership marker, so it is never deleted.**
- *Evidence:* `tools/build-knowledge-package.ps1:119-121` creates `<data root>\cache\SW-Macro-Database` with `git clone --no-checkout` and never writes `.sw-agent-dev-install` (`tools/lib/install.ps1:5`). "Deleted by the dev install when it carries the ownership marker" therefore never fires.
- *Fix:* delete it when it is a git repository whose `origin` is the SW-Macro-Database URL, which is the only way it came to be there. Use `Remove-Item -Recurse -Force`, because `.git\objects` files are read-only on Windows.

**R13-7. Minor — §2 against §13.5: does a feed-enabled test bridge install the pin at start?**
- *Evidence:* §2 says a test bridge does not install the pin "unless `--test-knowledge-feed` names the fake feed", which implies that with a feed it does. §13.5 says "At start (product bridge only)".
- *Fix:* pick one. Suggested: product bridge or a bridge with a feed, so the state tests of §18.2 can cover the start-up floor through the feed's pinned path.

**R13-8. Minor — §9 adopts "P§13 in full", including "v2.0.0 satisfies every row of `DESIGN.md` §15".**
- *Evidence:* D§15 rows 7–10 are needed by Phases D, E1 and E2 (`DESIGN.md:1729-1732`), and v2.0.0 has no recipes, no compile job and no ported scripts.
- *Fix:* "every D§15 row needed by Phase C (rows 1–6)", in §9 and P§13.

**R13-9. Minor — §4.4 and §12.1: is the manifest's `majors` the front matter's or the effective one?**
- *Evidence:* §4.1 defines effective majors as `majors` plus those of passing evidence. §12.1 shows "`majors` (effective, §4.1)". §11's reader does not read `evidence/`. The manifest example shows `"majors": [32], "evidence": []` without saying which it is.
- *Fix:* "the manifest's `majors` (entry and recipe) are effective, computed by `build_manifest`; the front matter keeps only the legacy list."

**R13-10. Minor — §15 and §12.4: the always-list in SW-Agent's skill.**
- *Evidence:*
  - §15 renders `{{ALWAYS}}` "as §8.8", whose lines link to each gotcha file relative to the **database** skill folder. In the plugin, SW-Agent's skill sits at `sw-agent/skills/sw-agent/SKILL.md`, so those links need `../sw-macro-database/gotchas/…`.
  - §12.4 also applies the `language` filter (default `csharp`) to `topic: "always"`, while the skill lists every `always` gotcha. A pywin32-only always-gotcha would be in the skill but not behind `gotchas_for(topic: "always")`, although D§14.2 presents them as the same list.
- *Fix:* say that the link base is rewritten for SW-Agent's skill, and that `topic: "always"` ignores `language`. Alternatively, have the skill render with the same `csharp` filter.

**R13-11. Minor — §12.3: `api_status` columns cannot show which interface a row is for.**
- *Evidence:* the fallback note says the rows are "for <Member> on other or unnamed interfaces", but the columns (`section, form, status, note, purpose, on, majors, provenance`) leave out `interface` and `members`.
- *Fix:* add `interface` and `members` to the columns.

**R13-12. Minor — §8.2: the path-rule limits.**
- *Evidence:*
  - Today's deepest package path already has exactly 8 segments, so any deeper `code/<language>/…` layout fails `validate`.
  - 200 characters plus a data-root prefix such as `C:\Users\<name>\AppData\Local\SwAgentData-<instance>\skills.pending\2.0.0\` (about 75) passes 260. .NET copes with that, but Windows Python without `LongPathsEnabled` (`lookup.py`) and tools reading the plugin copy may not.
  - Today's longest path is 100 characters.
- *Fix:* 12 segments and 150 characters, for example.

**R13-13. Minor — §8.3 and §8.4: parity details.**
- *Evidence:*
  - `Markdown.WithoutFrontMatter` turns lone CR into LF as well (`Markdown.cs:15-16`). It also cuts the front matter only when `\n---\n` follows, so a file ending right after its closing `---` keeps its front matter. The contract says only "CRLF normalised to LF", and `lookup.py` must match both behaviours.
  - "No character assigned after Unicode 15" is ambiguous. Python 3.12 (database CI) ships 15.0, Python 3.13 (Windows) 15.1, and this WSL's Python 3.14 has `unicodedata.unidata_version` 16.0.0 (checked).
- *Fix:* "CRLF and lone CR to LF; a closing `---` at end of file counts", and "no character assigned after Unicode 15.0".

**R13-14. Minor — §21: pieces with no batch.**
- *Evidence:*
  - `--test-kit-version` (§18.2) and the Debug switch behind `ShowActivated = false` (§18.2) have no batch.
  - `RealPackageFixture` "verifies … with the bridge's verifier" (C2), yet C1 owns the reader tests and uses `SWAGENT_KNOWLEDGE_ZIP`. Today's `RealPackageTests` reads `SWAGENT_KNOWLEDGE_SKILLS` (`RealPackageTests.cs:17`).
  - C2's "Debug pipe commands" include `knowledge-review` and `generate-plugin`, whose actions are C3b's.
  - Moving `tests/knowledge-questions.json` to the database (§8.5) and deleting SW-Agent's copy has no batch.
  - `PluginTests` live in `tests/SwAgent.Shim.Tests/PluginTests.cs`, which is in no ownership list.
  - `BridgeVersions` is built once at host construction (`BridgeHost.cs:70`), so `versions.package` (§17) must become live. Say so in C2.
- *Fix:* assign each one in the table.

**R13-15. Minor — §15 and §16: the test-script statements do not match the scripts.**
- *Evidence:*
  - `tools/test-dev-install.ps1` has no plugin-generation checks to drop. It tests helpers, including `Expand-WslTemplate`, which stays for the launcher, so a builder following §16 might delete those checks.
  - `tools/test-wsl-launcher.sh` runs in WSL on the source template in a scratch folder (`test-wsl-launcher.sh:9-14`). "Checks the generated `deny-check.sh`" needs a file produced on Windows, and the spec does not say where it comes from (for example a golden output committed by `PluginTests`, or a path argument).
- *Fix:* reword §16's line, and name how the WSL script gets the generated file.

**R13-16. Minor — §13.3 and §13.4: small state gaps.**
- *Evidence:*
  - Step 4's "`version` equals the tag's" has no tag under `--install-knowledge-zip`.
  - "If the set of scripts equals `current`'s, install at once" is undefined when there is no `current`: a fresh root whose start-up pin install keeps failing, while a check finds a newer release.
  - "`current` unusable … fall back to `previous`" does not say whether `current.json` is rewritten.
- *Fix:* the zip's own `package.json` version stands in for the tag. Checks wait until a `current` exists, or a missing `current` counts as "every script added", which makes the release pending. A fallback rewrites `current.json`, with the unusable version in `skipped`.

**R13-17. Minor — §21 C1 ∥ C0: the real-package run.**
- *Evidence:* C1 "tests run against a package built from C0's branch", but `search.sql`, `gotchas.json` and `api-ledger.json` exist on that branch only after steps 4, 5 and 7. C1 can be done before them.
- *Fix:* C1 merges after one run against a build of C0's step-7 commit, or states that its review runs on `TestPackageBuilder` alone and the real package first meets the reader in C2.

**Minor nit — csproj in two parallel batches.** C2 (pin, Kit metadata) and C3a (publish items) both edit `SwAgent.Bridge.csproj`. Different blocks, so a merge conflict is unlikely, but the ownership paragraph should say both may touch it.

## Checked and found sound

- **Plugin loading in place** (D§14.3, A§10): in a scratch `CLAUDE_CONFIG_DIR` with Claude Code 2.1.328, `claude plugin install` from a local marketplace does write a copy under `plugins/cache/<marketplace>/<plugin>/<version with + as ->`. After the source was edited, `claude plugin list` still reported "Read from: <the marketplace folder>", so regeneration in place is right. §18.4's `claude -p` run is still the real proof and should stay.
- **`claude plugin validate`** accepts `0.1.0+abc1234.k2.0.0` and exits 0 with only warnings.
- **Python `sqlite3`** binds `$q` and `$k` from a dict in an FTS5 `MATCH … ORDER BY bm25(…) LIMIT $k` query (Python 3.14, SQLite 3.46.1). CPython's Windows build has enabled FTS5 since before 2020, so "Python 3.9 or later" is fair.
- **Counts:** 98 entries, 19 multi-language, `n/a`/`any` on 5, 85/11/2 statuses; 2 no-run entries; 456 ledger rows, 28 bare "Verified", 398 unqualified; 116 gotchas; 33 gating questions; `SwAgentKitVersion` 0.1.0; scripts hashed as `script.json + script.csx` (`build_package.py:96`); no zip directory entries; the release workflow builds from the previous `v*` tag.
- **Dev install:** the stopped-bridge window (`dev-install.ps1:505-531`, `finally` at 534) can hold the new CLI calls. `Invoke-Process` redirects stdout and stderr, so a WinExe's stderr message is captured, as `--write-tools-json` already relies on.
- **DESIGN §5, §10.3, §14.1–14.3, §15 row 1, §19 C/F** agree with the spec, apart from the R12-10 residue above.

## Disposition (main session, 2026-11-19)

All adopted. R12-8 residue / R13-4: the user's flag on the two no-run entries chooses `unverified` or
`partly-verified` only (no `verified_note` key). R12-10 residue: D§15 row 2 and P§3, P§7, P§9, P§11, P§12
lead-in, step 7 and P§13 reworded. R12-16 residue / R13-6: the old clone is recognised by its `origin`.
R13-1: `-KnowledgeZip` for test-instance dev installs, `tests/SwAgent.FakeFeed` for §18.4, §20 item 1
reworded. R13-2: all of §16 moved to C3b; C3a is the generator library only. R13-3: the lock is a file
held open with `FileShare.None`; every holder runs the repair first. R13-5: `KnowledgeUpdater` owns the
actions and the status line; `knowledge-status` pipe command. R13-7: a test bridge with a feed also
installs the pin at start. R13-12: 12 segments, 150 characters. R13-14: every piece assigned in §21.
R13-15: golden outputs under `tests/SwAgent.Bridge.Tests/Plugin/golden/`. R13-17: C1 merges after one run
on a build of C0's step-7 commit.
