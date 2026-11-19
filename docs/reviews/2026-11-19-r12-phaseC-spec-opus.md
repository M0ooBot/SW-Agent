# Review r12 — SPEC/03 Phase C, first draft (opus, 2026-11-19)

Reviewed the uncommitted `SPEC/03-phaseC-knowledge-package.md` (709 lines) against `main` at 21cdfb1 and
SW-Macro-Database `main` at ddb14e8. Read-only: no file edited except this report. Line numbers `S:N` are
the spec's; `D:N` DESIGN.md; `P:N` the plan.

**Verdict:** the shape is right and most of it is buildable, but it is not ready for builders. Three
things would break on the first run or the first parallel batch:

- Every Debug test-instance bridge (all of Phase B's EndToEnd and Smoke runs) would start reaching real
  GitHub two minutes after start, and would install the real pinned package in the background (R12-1).
- The `--install-pinned-knowledge` / `--generate-plugin` processes and a running bridge write the same
  folders without any cross-process lock. The dev install re-enables the task, so a shim can start
  the bridge, before it runs the knowledge step (R12-2).
- The C1 ∥ C2 split does not hold. Shared files have no owner, C2 depends on C1's reader, the pin
  format changes before a v2.0.0 exists, and `main` cannot read its own pinned package between C1 and
  C3 (R12-3).

## Findings

**R12-1. Blocker — §2, §13.2, §13.5, §18.2–18.3.** §2 (S:50) says "No test contacts GitHub except" the
fixture and one acceptance item, and that update tests run "against the fake feed … that a Debug-only switch
points the bridge at". But §13.2 (S:425) checks "2 minutes after bridge start" and §13.5 (S:500) installs
the pin "at start, when `current` is missing … in the background". Neither is gated by instance or
Debug. Phase B's EndToEnd tests and Smoke start Debug test-instance bridges with empty data roots
(B§11.1, B§16: `--instance … --test-headless --sw-pid …`) and no feed switch. Each would download the real release
into `SwAgentData-<name>`. Tests become network-dependent, and the rate limit (60/h anonymous) is shared.
§18.3 also never says how Smoke's test instance gets a package to look things up in.
*Fix:* add to §13.2/§13.5: "A bridge started with `--instance` never contacts GitHub. Without
`--test-knowledge-feed` it neither checks nor installs the pin; its knowledge tools answer `not_found` 'no
package (test instance)'." Smoke and §18.3 install their package explicitly, either from the fake feed or with a
Debug `--install-knowledge-zip <path>` that runs §13.3 steps 2–6 on a local zip. Add a unit test that a
test-instance bridge without the feed switch makes no HTTP request.

**R12-2. Blocker — §13.4 "One operation at a time", §13.5, §15, §16.** The single background queue
(S:483) is per process. `--install-pinned-knowledge` and `--generate-plugin` are separate processes. In
today's dev install the task is re-enabled in the `finally` at `tools/dev-install.ps1:537`, *before* the
knowledge step (:544) and the plugin step (:564). So a session's shim can start the new bridge exactly
then (B§11.2), and its start-up does three things concurrently with the CLI process: the background pinned install
(S:500), the sweep of `skills.staging\` (S:417), and "a `skills\<version>\` it does not name is
deleted" (S:486). The last one deletes the CLI's folder in the window between its rename and its
`current.json` write. The plugin swap races the same way.
*Fix:* (a) one named mutex, `Local\SwAgent.Knowledge.<SID>[-<instance>]` (in `Endpoints`). Every writer of
`skills*`, `index\`, `cache\knowledge-update.json` and `plugin\` holds it for the whole operation: the bridge's queue, both
CLI modes and the start-up repair. A CLI that cannot get it within 5 min exits 1 with "SW-Agent is
installing knowledge; try again". (b) In §16, run both CLI modes inside the dev install's
stopped-bridge window, before the task is re-enabled. (c) Say that both modes run before the bridge
mutex, like `--write-tools-json` (`Program.cs:44-47`).

**R12-3. Blocker — §21 build order and file ownership.**
- **Unowned shared files.** The tool wiring is `src/SwAgent.Bridge/Mcp/ToolDispatcher.cs:153,157`. It
  calls `Knowledge.DbEntry(id, caller)` and `GotchasFor(members, topic)` with no `section`/`language`.
  It is in neither list. `KnowledgeService.cs` (C2's) wraps those signatures (`KnowledgeService.cs:80,89`), so C1
  cannot add `section`/`language` without editing a C2 file. `ApiIdentifiers.cs` (whose
  `TryParseMemberQuery` drops the interface, which §12.3 now needs) and `SwAgent.Bridge.csproj` (the pin
  regex `^[0-9a-f]{40}$` at :55, plus the new Kit-version metadata) are unassigned too.
- **C2 depends on C1.** C2's verifier step 6 runs `KnowledgePackage.Load` (the schema-2 reader C1 is
  rewriting), and C2's tests need `TestPackageBuilder`, which "C1 writes … first" (S:693). In two
  parallel worktrees that is a serial dependency.
- **The pin.** C1 "then switches to the pin" (S:693), but the pin format (`KnowledgePin.cs`, csproj)
  is C2's and the move to v2.0.0 is C3's (S:695). Once C2 changes the csproj check, `knowledge.pin` must
  be in the new format, yet no v2.0.0 may exist yet.
- **`main` broken in between.** After C1 merges, the bridge reads schema 2 only, while `knowledge.pin`
  and the dev install still produce a schema-1 package until C3. Any dev install in that window (the
  user's real one is pending, HANDOFF) leaves knowledge `not_found`.
- **Unmerged `phaseB-tray`** (`git diff --stat main...phaseB-tray`) changes `TrayIcon.cs` (+67/−16) and `Program.cs`, both
  C2 files. HANDOFF says not to touch it.

*Fix:* add a **C0.5** step that the coordinator does before C1/C2: it fixes the tool signatures through
`ToolDispatcher` → `KnowledgeService` → `KnowledgeTools` (stubs), the schema-2 model types and
`TestPackageBuilder`'s happy path, and assigns `ApiIdentifiers.cs` to C1 and the csproj to C2. Or simply
run C1 then C2. Gate C2's merge (pin format) and C1's merge (schema-1 deletion) on v2.0.0 being tagged,
and merge them together with the pin move. Merge or rebase `phaseB-tray` before C2 starts. Delete
"C1 … then switches to the pin".

**R12-4. Important — §13.4 Rollback vs §13.5 pinned floor.** Rollback adds the version to `skipped`
(S:479). But "at start, when `current` is … older than the pin, the bridge does the same" install (S:500),
which ignores `skipped`. Example: pin v2.1.0, current 2.1.0, previous 2.0.0. The user rolls back to 2.0.0, and
the next bridge start re-installs 2.1.0, at every start. Rollback is undone silently.
*Fix:* either offer rollback only while `previous` is not older than the pin, or have the start-up
floor install skip a version in `skipped`, so only the explicit CLI or dev install forces it. Pick the first: the pin is the floor, as §13.5 says.

**R12-5. Important (integrity) — §13.3 end, §13.4, §14 Install.** The pending folder is "replac[ed]"
when another script-changing release arrives (S:465), and checks keep running while the dialog is open
(it may stay open for hours, past the 24 h timer). "Install" then installs whatever is pending
(S:470, S:535), which can be a version the user never saw: they reviewed 2.1.0 and get 2.2.0. The
re-check before Install only compares files against the pending folder's own `package.json`.
*Fix:* the dialog is bound to `(version, package.json sha256)`. Install passes both, and the queue
installs only if `skills.pending` still holds exactly that (else "the pending update changed; reopen
the review"). A replacement of the pending package closes or refreshes an open dialog. Record
`package.json`'s sha256 in `release.json` at verification and re-check it before Install, not only
the listed files.

**R12-6. Important — §13.2/§13.3 transient failures become permanent refusals.** "The first failure
refuses the package … records `refused`" (S:442), and step 1 is the download. So a dropped
connection, a timeout, a full disk or an antivirus lock is recorded as `refused` for this bridge
version, and the release is never offered again until the bridge updates (S:435). Also, the ETag
is stored on the `200`, so the next check gets `304` "nothing new" and never re-evaluates the release.
*Fix:* split outcomes. **Transient** (network, HTTP, timeout, I/O, disk, rename failures) leaves
`refused` alone, does not store the ETag, and retries at the next check (back-off 1 h). **Content
refusal** (digest or size mismatch after a complete download, a zip rule, schema, `minKit`, `files`
mismatch, Load failure) is recorded. Store the ETag only after the release was handled to an end
state.

**R12-7. Important — §15 `generate.json` carries the wrong WSL value.** S:551 gives
`{"wsl": {"shimPath": "/mnt/c/…/SwAgent.Shim.exe"}}`. Nothing in the WSL build uses a shim path. The
`.mcp.json` runs `$HOME/.local/bin/sw-agent-shim[-<name>]` (`plugin/wsl/sw-agent/.mcp.json`), and the deny
template's single placeholder is `@DATA_ROOT_WSL@` (`src/SwAgent.Shim/wsl/sw-agent-deny-check.sh:16`, filled
by `Expand-WslTemplate` with the data root's `wslpath -u`, `tools/lib/install.ps1:179-187`). The template
also ships with the **shim's** publish (`src/SwAgent.Shim/wsl/`), not in `plugin/`, so "published with the
bridge into `app\plugin\`" (S:548) does not cover it.
*Fix:* `{"windows": true, "wsl": {"dataRoot": "<wslpath -u of the data root>"}}`, filled with exactly
`Expand-WslTemplate`'s rules (one occurrence, no BOM, `'` → `'\''`). State that the bridge publish
copies `sw-agent-deny-check.sh` into `app\plugin\wsl-templates\`. Keep `tools/test-wsl-launcher.sh`
checking the bridge's output, not only the source template.

**R12-8. Important — §4.3 copies `status` unchanged, against P§2/P§13 (which §9 adopts "in full").** P§13
(P:265) requires "No … status in v2.0.0 claims more than its source text supports". Two entries are
`verified` with `verified_on` "standard across versions" and "documented API surface as of SW 2026" (python
over `manifest.json`), and 28 ledger rows say only "Verified" (P§6). §4.3 keeps them `verified` with
`majors: []` and lists only `majors` as needing judgment (S:148). P§7's validate rule ("`verified` has
a passing `full` record (or legacy majors)") would then fail them, and the spec does not restate the
rule.
*Fix:* add these rows to `review-entries.md` / `review-ledger.md` with a proposed `status`
(`unverified` for documentation-only text, kept or not by the user's flag). State the schema-2 validate rule
explicitly: `status: verified` needs non-empty `majors` or a passing `full` evidence record, except the
rows the user keeps, which carry a `note`.

**R12-9. Important — §4.1 `language: csharp` now means stand-alone C#, inverting D§15 row 1.** D:1718:
"`csharp` means only a `ctx` + `Kit` recipe …; existing C# is `standalone_csharp`". S:113 makes
`csharp` the stand-alone code (12 entries today), and `db_search` shows `language` beside `recipe`. An agent
seeing `language: ["csharp"], recipe: null` will reasonably think there is C# it can run. The user's
decision was "no status per language", not this rename.
*Fix:* keep D§15's naming. The `language` value for today's C# is `csharp-standalone` (or
`standalone_csharp`), and `csharp` is not a `language` value at all (the recipe is `recipe`).
`validate` rejects `csharp`.

**R12-10. Important — DESIGN.md and the plan are left contradicting the spec.** The spec updates only D§5
(S:421) and says in passing that D§19's dev-install wording is dropped. Still stale after Phase C:
- D§10.3 (D:1043–1047): `db_search` "each language's status", plus the schema-1 fallbacks in `db_entry` and `api_status`.
- D§14.1 "First run" (D:1619).
- D§14.2 (D:1641): "For schema-1 packages … the bridge carries the same definition".
- D§15 row 1 (D:1718), and the paragraph "Phase A publishes a v0 `Kit` reference assembly … on the public release
feed" (D:1729): §8.7 says nothing is published.
- D§19 Phase C acceptance (D:1966–1971), and Phase F's "plugin regeneration and update" (D:2070, added today).
- D§5's `cache\SW-Macro-Database\` and `plugin\` rows.
- The plan: P§2 "every step is one PR" (P:32), P§4 per-language keys, P§9 "`kit.version` … pinned to SW-Agent's v0 `Kit` (published in SW-Agent Phase A)" (P:205), P§11's pure-Python fallback (P:230), P§12 step 3 "Status is copied only to a single-language entry" (P:250), P§13 wording (P:265).
*Fix:* add a §0 "Documents this spec changes", listing each with the new wording, done by the
main session when the spec is committed (spec edits are the main session's). Mark the plan
"superseded by SPEC/03 §3–§9 where they differ".

**R12-11. Important (simplicity and robustness) — §11 a second front-matter parser in C#.** The bridge reads
`gotchas/*.md` front matter itself with a strict reader (S:358–361). The database's parser
(`tools/build_manifest.py:31-56`) is lenient. It silently skips lines that do not match `^key:`, treats
`#` lines as comments, `strip('"\'')`s any quote run, splits lists on every comma, and has no booleans
(`always: true` is the string "true"). So `validate` can pass a gotcha that every bridge then refuses at
step 6, a whole release refused in the field. `lookup.py` needs a third copy. Also unspecified:
- whether a gotcha's title comes from the front matter `title` or "the heading text without the number" (S:192 vs S:358);
- where `GOTCHAS.md`'s preamble ("# Gotchas" + one line, `GOTCHAS.md:1-3`) lives for the generator;
- whether a `_`-prefixed template in `gotchas/` is read.
*Fix:* `build_manifest.py` also writes `gotchas.json` (number, id, title, always, members,
languages, path) next to `manifest.json`. It is committed, and `validate` fails when it is stale (the
`manifest.json` rule), and it is packaged. The bridge and `lookup.py` read metadata from JSON only, and
the body is the file after its front matter. Then §11's front-matter reader goes away. State that
the front matter's `title` is the source, that the body has no `## N.` heading, that the generator writes
`## N. <title>`, and that the preamble is a fixed header in the generator.

**R12-12. Important — §12.3/§12.4 interface matching regresses lookups.** S:385: "when the query names
an interface, the listed member's interface must be the same". In the ledger, 398 of 456 rows have no
qualified identifier in the Member cell (python over `API-LEDGER.md`). Several sections name two interfaces
("IDimension / IDisplayDimension", "ISketchSegment / ISketchPoint", "INote, IAnnotation and ICenterMark") or
none ("Geometry interrogation"). Members are inherited across interfaces (`IPartDoc`/`IModelDoc2`). Today
`IModelDoc2.GetTitle` matches any `GetTitle` (`KnowledgeTools.ApiStatus` via `TryParseMemberQuery`). Under
the new rule, an unqualified or other-interface row would not.
*Fix:* "A listed member with no interface matches on its member part alone. When the query names an
interface and some rows carry that interface, return those; if none do, return the member-part matches
with `note: "no row names <Interface>; rows for <Member> on other or unnamed interfaces"`." Same rule for
gotcha `members`. Define `interface` for multi-interface section headings: `null`, with members qualified
only from the cell.

**R12-13. Important — §4.1 `majors`: stored or parsed?** S:116 says majors are "parsed from
`verified_on`'s main clause", but the example stores `majors: [34]` in the front matter, and §4.3 sets
it by judgment. So it is not derivable. The spec does not say whether `build_manifest` re-parses it, whether `validate`
checks it against `verified_on`, what a contributor writes for a new entry, or the year → major rule
(major = year − 1992; P§7 "a bare year gives its major"). Under the new keys `validate` also needs: `language` may be
empty (`build_manifest.py:21-22` lets only `api` be empty, and `n/a`/`any` become `[]`), `evidence` /
`recipe_evidence` ids exist, each record's `subject` is the entry, and recipe records carry `language:
csharp`.
*Fix:* "`majors` is written in the front matter (by `migrate.py`, then by the contributor) and is the truth.
`validate` checks that every listed major is named in `verified_on` as a revision `NN.` or a year (major =
year − 1992), and that `verified` satisfies R12-8's rule." List the validate changes for the new keys in
§4.1.

**R12-14. Important (security) — §13.3 step 3 zip names: use a whitelist.** The blacklist (S:448–452)
misses Windows-invalid characters (`< > " | ? *`, controls 0–31). It also misses 8.3 short-name aliases: `SKILLS~1/…`
resolves into an existing `skills\` while extracting. `build_package` sorts with Python code-point
order, but C# ordinal is UTF-16 order (S:257 "sorted by path (ordinal)"), which differ for astral
characters. Every path in the database today matches `^[A-Za-z0-9._/-]+$` (find over the repo).
*Fix:* each segment must match `^[A-Za-z0-9_-][A-Za-z0-9._-]*$`, not end in `.`, not be a device name.
Path at most 200 characters, at most 8 segments. `validate`/`build_package` enforce the same rule, so a
release cannot be built that the bridge refuses. Keep the case-collision, symlink, entry-count and
bytes-written checks. Also require each asset's `state == "uploaded"` (the API returns it; it is
`"uploaded"` on v1.0.0). Order §13.2 as: parse `tag_name` → compare with `current`/`skipped`/`refused` → only
then validate the assets. Otherwise today's `latest` (v1.0.0, asset `swfm-skills-1.0.0.zip`) is "refused"
with a balloon at the first check after Phase C ships, before v2.0.0 is tagged.

**R12-15. Important — §13.3/§13.4/§15 renames on Windows need retries and a re-try trigger.**
Freshly extracted files are commonly held for a moment by Defender or the indexer. A WSL session's
running `deny-check.sh` holds a file under `plugin\wsl\` open through drvfs. So
`Directory.Move` of `skills.staging\<v>` and the plugin side swap fail now and then. The spec handles the plugin case
with put-back, then waits for "at start when stale" (S:566). The bridge runs for days, so the
rewritten skill and always-list may not reach sessions for days (acceptance item 6).
*Fix:* every rename in §13.4 and §15 is retried (for example 10 × 500 ms). A plugin regeneration that still
fails is retried at the next check (or every hour) while `.sw-agent-generated.json` is stale, with
one balloon. A staging → `skills\<v>` failure is transient (R12-6).

**R12-16. Important — §13.4 state machine gaps.** Unspecified:
- **Pending older than an install.** A pending `2.1.0` stays after `2.2.0` installs directly (its script set
equals current's); the tray still offers "Review … 2.1.0". *Fix:* any install deletes a pending at or
below the new `current`.
- **Crash between the pending move and the `release.json` write** (S:465). *Fix:* write
`skills.pending\<v>.release.json` first, then rename. At start, a pending folder without its release
file is deleted.
- **Unreadable `current.json`**, or a `current` that fails `KnowledgePackage.Load` or whose `minKit` is above
the running `Kit` (an older bridge build installed over a newer package). *Fix:* treat it like a missing
folder (fall back to previous, then to the pin) and log it.
- **A rename target `skills\<v>\` that already exists** (an old copy whose delete was "skipped, retried
at the next start"). *Fix:* delete it first if it is neither current nor previous.
- **A failed start-up pinned install** (offline at start). *Fix:* retry it on the check schedule, not only at
the next start.
- **"2 minutes after bridge start"** on every start, or only when `lastCheck` is more than 24 h old?
A `lastCheck` in the future (clock change) must not stop checks.
- **Orphaned `index\<v>.db`** of refused or replaced pending versions. *Fix:* sweep indexes not of current,
previous or pending.
- **The old `cache\SW-Macro-Database\` clone** (§10 "Removed"): who deletes it? *Fix:* the dev install, if
it carries the owner marker, otherwise leave it.

**R12-17. Important — §12.5 `scripts_list.majors` has no source; review metadata is not cross-checked.**
v2 `script.json` drops `verified_on`, and P§8 makes `majors` derived from evidence records. But §11 does not
read `evidence/`, and `package.json`'s `scripts[]` has no majors (S:250). Separately, `package.json`'s
`scripts[]` repeats `effects`/`irreversible`/`status`, which the dialog shows in its table, while the
Source tab shows `script.json`. Nothing checks that they agree, so a mismatch could show "Irreversible:
(empty)" over a `script.json` that says `true`.
*Fix:* `build_manifest` (or `build_package`) writes each script's derived `majors` into
`package.json`'s `scripts[]`. Verifier step 5 checks `effects`/`irreversible`/`status` against each
`script.json`, and the dialog reads `script.json`.

**R12-18. Important — §8.4 the match-text dedupe is not one algorithm.** S:293 allows `str.casefold()` in
Python and "`ToUpperInvariant`" in C#. The code actually uses `Distinct(StringComparer.OrdinalIgnoreCase)`
(`FtsQuery.cs:22`), a simple 1:1 mapping. `casefold` is a full folding: `'Straße'.casefold() == 'STRASSE'.casefold()` is
True in Python 3 (checked), while OrdinalIgnoreCase keeps both. A duplicated phrase doubles its BM25
contribution (checked: `"etat"* OR "etat"*` scores twice `"etat"*`), so the two readers rank such
queries differently. "Same answer on the test vectors" is not a contract.
*Fix:* define dedupe as equality after **ASCII-only** lower-casing (`A–Z` → `a–z`, every other code point
compared as is). It is exact and trivial in both languages; non-ASCII case duplicates merely count twice in both.
Add vectors for `ß`/`SS`, `İ`, `ǅ`, and `ﬁ`. Also pin the Unicode version note: C# `Rune` categories and
Python `unicodedata` may differ on newly assigned characters; the vectors avoid them.

**R12-19. Minor — §13.5 the pinned install needs no API call.** The pin already has the digest. The pinned
install and `RealPackageFixture` can fetch
`https://github.com/MoZ200701/SW-Macro-Database/releases/download/<tag>/sw-macro-database-<version>.zip`
directly and check the sha256 against the pin. The API route (`releases/tags`, S:496) adds anonymous
API rate limiting (60/h per IP, shared by GitHub-hosted runners) to CI and to every dev install, for no
added assurance. *Fix:* use the direct URL; keep `releases/tags` only for the fake feed's mirror of the API.

**R12-20. Minor — §8.6 `lookup.py --json` has no shape.** §18.1's parity test parses it, but the format, exit
codes (other than 2 for no FTS5) and `--self-test` output are unspecified. *Fix:* `{"format":1,
"query":…, "results":[{"id","status","title","rank"}]}`, exit 0 found or none, 1 self-test failure, 2 no
FTS5, 3 bad package.

**R12-21. Minor — §15 plugin version is not SemVer.** The bridge's ProductVersion is
`0.1.0+8de34d4471f0…` (strings of `src/SwAgent.Bridge/bin/Release/…/SwAgent.Bridge.dll`), so
`<bridge version>+k<package version>` gives `0.1.0+8de34d4…+k2.0.0`, which has two `+`. *Fix:* `<major.minor.patch>+<sha7>.k<package
version with . kept>`, for example `0.1.0+8de34d4.k2.0.0`. Check it with `claude plugin validate` in `PluginTests`.

**R12-22. Minor — §14/§18.2 screenshots, focus and DPI.** "Screenshots at 100 % and 150 % scaling" does not
say how. Changing the user's display scaling during a test is user-visible. A dialog shown and
driven on the user's desktop steals focus (memory: UI automation steals focus; ask first, guard foreground). "Per-monitor DPI
aware" needs an app manifest the bridge does not have (no `*.manifest` under `src/`), and it also changes how the
WinForms tray menu scales. *Fix:* screenshots by `RenderTargetBitmap` of the window at 96 and 144 DPI,
no display change. The EndToEnd dialog test opens the window with `ShowActivated = false` and drives it
only through UIA patterns (Invoke, SelectionItem), never synthesized input. Name the manifest
(`PerMonitorV2`) and check the tray menu at 150 % once.

**R12-23. Minor — §13.2 balloons as the review prompt.** Balloons vanish after about 5 s and are kept nowhere
(the DESIGN Phase F decision committed today, ab31b98). `NotifyIcon.BalloonTipClicked` is one event for whichever
balloon showed last, so "the balloon … opens the dialog" can open it from the wrong balloon. *Fix:*
remember the last balloon's action and clear it when another balloon shows. The pending state also shows in the
tray status line ("Knowledge 2.0.0, update 2.1.0 waiting for review") and in `sw_status` summary. It is
already in `full`.

**R12-24. Minor — §13.6 vs §13.3 step 1.** The fake feed's `browser_download_url` is `http://localhost…`,
which "over HTTPS (redirects followed only to HTTPS)" refuses. *Fix:* "with `--test-knowledge-feed`,
asset URLs on the feed's own origin are accepted".

**R12-25. Minor — index reuse keyed only by version.** `KnowledgeIndex.IsCurrent` checks `user_version`
and row counts (`KnowledgeIndex.cs:120-142`). A different package with the same version (the fake feed
reusing `2.1.0` across tests in one data root, or a re-published release) reuses a wrong index, and the bridge's
`FormatVersion` cannot track `search.sql` changes. *Fix:* store `package.json`'s sha256 in the index (a
one-row table) and rebuild on mismatch.

**R12-26. Minor — database checklist items the spec does not name.**
- `render_scripts` prints `verified_on` (`build_package.py:140`), which step 6 drops.
- `release_notes` (`build_package.py:330`) must emit the "format change" line §9 requires. Say that it does when the previous manifest's `schema` differs.
- README.md ("The status field is the whole point", "Three of the four languages") is outside P§10's list.
- CONTRIBUTING's front-matter example lists `any | n/a` (CONTRIBUTING.md:169) and the asset name `swfm-skills-X.Y.Z.zip` (:225).
- `entries/_TEMPLATE.md`'s `language: [vba]` default contradicts the new "Python or a C# recipe" rule.
- `.github/ISSUE_TEMPLATE/verification-report.yml` should ask for an evidence record's fields.
- The `gotchas/` template's location in the repo.
- §4.2 recipe-param types omit `int`, and its names allow `_` and uppercase, while `script.json` params allow `int` and require camelCase (`validate.py:35,43`). Align them.
- `required_conversation_resolution` is on for `main` (`gh api …/branches/main/protection`), so review comments posted on the PR must be resolved before the admin merge.

*Fix:* list these in §3 or §8.8.

**R12-27. Minor — §3 step 5 "byte-identical" across machines.** `build_package.write_zip` uses
`ZIP_DEFLATED`. Compressed bytes depend on the zlib build, and a WSL or Windows Python can link a different
zlib (or zlib-ng) than the CI runner. A mismatch would then be a false alarm. *Fix:* compare the extracted files and
`package.json` (every hash), and require byte identity only between two CI builds (P§2's intent).

**R12-28. Minor — §8.3 column contract text.** "the leading `---` block and the line breaks right after it
removed" (S:283) is not what `Markdown.WithoutFrontMatter` does: it removes only the closing `---\n`
(`Markdown.cs:87-94`). That is harmless for tokens, but it is stated as a contract. *Fix:* "everything up to and
including the closing `---` line; the rest as is (CRLF normalised to LF)", and `lookup.py` does exactly
that.

**R12-29. Minor — §18.3 needs no SolidWorks.** "Lookups during a long job" with `busyCall` "running for
30 s" depends on the heavy fixture's rebuild time (B§7.3: sized to outlast its deadline, so it ends in a
kill and recovery). The existing `test_sleep` tool (`ToolDispatcher.cs`, `--test-sleep-job`) holds the worker for a
chosen time with no SolidWorks. *Fix:* move the case to §18.2 with `test_sleep` (60 s). Keep one Smoke run
with `busyCall` if real COM pressure is wanted.

## Checked and found sound

- GitHub API: `releases/latest` returns `assets[].digest` as `sha256:<hex>`, plus `size`, `state`,
  `browser_download_url` and a weak `ETag` (checked on v1.0.0). Anonymous use with `If-None-Match` and
  a `User-Agent` is the documented pattern.
- Python `sqlite3` binds `$q`/`$k` from a dict (checked). FTS5 `bm25()` with per-column weights, an
  `UNINDEXED` id with weight 0, and the `, id` / `, number` tie-breaks give one deterministic order.
  Integers bound into an `UNINDEXED` FTS5 column keep their type.
- `build_package` writes file entries only (no directory entries), mode `0o644 << 16` with
  `create_system = 3`. So the "empty segment" and symlink rules accept the real package, and the
  symlink test must not require `S_IFREG`.
- The DB branch protection has `enforce_admins: false`, so the owner's admin merge works as §3 step 4
  says. The `validate` job name is the required check.
- The plugin folders' ownership marker and staging/put-back pattern match `tools/lib/install.ps1`
  (`Install-Folder`, `.sw-agent-dev-install`). Loading in place from a local marketplace (A§10) makes
  bridge-side regeneration reach new sessions without a CLI call.
- No `{{` occurs in the database's content today, so the `{{ALWAYS}}` substitution is safe if done in one
  pass. Restrict the "`{{` left nowhere" test to SW-Agent's own templated files, not copied package content.
- The counts are right: 98 entries, 19 multi-language, `n/a`/`any` on 5, 116 gotchas numbered 1–116, 46 ledger sections,
  33 gating questions and 8 hard ones. The `SwAgentKitVersion` is 0.1.0 (`Directory.Build.props:34`).
  The bridge already references WPF and WinForms (`SwAgent.Bridge.csproj:11-12`), so a WPF dialog needs no new
  framework.
- Dropping the pure-Python fallback, the fake local feed, schema-2-only reading and the
  tag + digest pin are all executed consistently with the stated decisions (apart from R12-4 and R12-19 on how
  the pin is used).

## Disposition (main session, 2026-11-19)

All 29 findings adopted into SPEC/03, with DESIGN §5, §10.3, §14.1, §14.2, §15, §19 Phase C/F and the plan
updated in the same commit (SPEC/03 §0). Where the fix differs from the proposal:

- **R12-3:** no coordinator-written stubs (the coordinator does not build). Instead the batches merge into
  an integration branch `phaseC`, merged to `main` after C4; C1 runs beside C0, then C2 ∥ C3a (the plugin
  generator as a library, disjoint files), then C3b, C4. C2 waits for v2.0.0 and for `phaseB-tray`.
- **R12-8:** the two documentation-only entries are proposed `unverified`; the 28 bare "Verified" ledger
  rows are proposed `verified` with `note` "no version recorded" (the source claims exactly that), and
  the ledger's rule accepts majors, evidence or that note. The user flags either.
- **R12-9:** the value is `csharp-standalone`; `csharp` is not a `language` value.
- **R12-22:** besides `ShowActivated = false` in tests, the dialog takes focus normally when the user
  opens it.
