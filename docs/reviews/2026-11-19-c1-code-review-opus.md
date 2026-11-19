# Code review: Phase C batch C1 (opus, 2026-11-19)

Branch `phaseC-c1` at 7c5c7d1, against `origin/phaseC`. Contract: SPEC/03 §8.3–§8.5, §10–§12, §13.1, §18.1, the C1 row of §21. AGENTS.md.

**Verdict: merge after R1. R2–R4 should go in too.** The reader, index, match text and tools follow the spec closely, and the tests are thorough. One test fails on a real step-7 package (R1), so the merge gate "one run against a build of C0's step-7 commit" does not pass yet. The rest are latent bugs and places where C# and `lookup.py` behave differently.

How I checked it:
- Built and tested the worktree on Windows (`check.cmd` on an rsync mirror): build 0 warnings, Core 473, Win32 28, Host 680, Bridge 562 + 9 skipped, Shim 286 + 2 skipped, EndToEnd 18. All passed.
- Built a v2.0.0 zip from `SW-Macro-Database-v2` (branch `v2-restructure`, step 7 = 593df86; HEAD 26ebfc4 when I built) with `tools/build_package.py --out` into a scratch folder. I ran `RealPackageTests` against it with `SWAGENT_KNOWLEDGE_ZIP`: **8 passed, 1 failed (R1)**. The ranking-parity test found a Windows Python with FTS5 and passed: `lookup.py` and `db_search` agree on every question and the 30 extra queries. All match vectors are reproduced. The hard set scores 0 of 8 (a metric, not gating).
- Read C0's `lookup.py`, `search.sql`, `ledger.py` and the real `api-ledger.json`, `gotchas.json` and `manifest.json` to check that the reader is strict in the right places.

## Findings

### C1-R1 (important): `RealPackageTests` fails on the real package because one ledger row has no members
- **Where:** `tests/SwAgent.Bridge.Tests/Knowledge/RealPackageTests.cs:81`, `Assert.All(package.Ledger, r => Assert.NotEmpty(r.Members))`.
- **Evidence:** the run against the step-7 zip fails here:
  "[355]: LedgerRow { Section = IGearMateFeatureData (from IFeature.GetDefinition on a MateGearDim) … Form = Gear mate with one axis on a turning carrier … }", with `Members` empty.
  That row's Member cell names no identifier, and C0's `ledger.py` (`MEMBER` check, lines 121–125) allows an empty list. The spec does not require members either (§6).
- **Effect:** the C1 merge gate (§21: one run against a build of C0's step 7) fails. From C2 on, so does CI's real-package run.
- **Fix:** drop the assertion. If it should check something, assert that the rows with members are the large majority, or that every non-empty `members` parses (`r.Names.All(n => n.Member.Length > 0)`). Do not ask C0 to invent a member for a form-only row.

### C1-R2 (minor, latent until the first sidecar ships): `db_entry(section: "full")` cuts only the markdown, so a large recipe breaks the cap
- **Where:** `src/SwAgent.Bridge/Knowledge/KnowledgeTools.cs:159-187`. `ResultText.Fit(entry.Markdown, …)` fits the markdown, while `recipe` (line 182-183) is added in full.
- **What:**
  - When the recipe alone is near or over the 20,000-character cap, `Fit` cuts the markdown to nothing and the result is still over the cap.
  - The dispatcher's `ResultCut.Apply` (`ToolDispatcher.cs:171`) then finds no rows to cut. It reduces the result to the summary and `fullResultPath`, which names the entry's `.md`, a file that does not hold the recipe. The agent gets neither text.
  - Even below that size, a recipe that pushes the result over the cap makes the markdown get cut to make room for it.
- **Fix:** in `full`, always add `recipePath` (the sidecar's package path). When the result would be over the cap, leave out `recipe` and say in the summary "the C# recipe is at recipePath; db_entry(section: \"recipe\") returns it". Fit the markdown only after that. Add a test with a 25,000-character sidecar.

### C1-R3 (minor): with `Interface.Member`, the row's interface overrides the member's own qualifier
- **Where:** `src/SwAgent.Bridge/Knowledge/ApiIdentifiers.cs:93-96`.
- **What:** a row "carries" the wanted interface when `rowInterface(r) == wanted` *or* one of its members is qualified with it. The matching member's own qualifier is not consulted when the row's interface matches.
- **Evidence (real ledger):** the `IView (a drawing view)` section (interface `IView`) holds `INote.GetNext` and `ICenterMark.GetNext`. `api_status("IView.GetNext")` returns both as "2 ledger rows for IView.GetNext", with no note, though neither member is on IView. There are 22 such rows: `IDrawingDoc` holds `IModelDoc2.InsertNote`, `IView.GetNextView`, …; `IBomFeature` holds `ITableAnnotation.*`; and so on.
- **Fix:** compare the *effective* interface of the matching member: `m.Interface ?? rowInterface(r)`. A qualified member then answers only to its own interface, and an unqualified one to the section's. Spec §12.3's "(on the member or as the row's `interface`)" reads naturally that way. Add one test row of this shape to `TestPackageBuilder.Standard`.

### C1-R4 (minor): the ledger's `on` column is ignored, so the note is false for the geometry rows (spec question 2)
- **Where:** `KnowledgeTools.ApiStatus` (`KnowledgeTools.cs:221`) passes `r => r.Interface`. `on` plays no part.
- **Evidence (real ledger):** 23 rows of "Geometry interrogation" (`interface: null`, members unqualified) record the interface only in `on`: `GetSurface` on `IFace2`, `GetCurveParams2` on `IEdge`, `Evaluate2` on `ICurve`, …. `api_status("IFace2.GetSurface")` returns that row with the note "no row names IFace2; rows for GetSurface on other or unnamed interfaces", and that note is false. These are exactly the rows where the interface matters most to an agent.
- **Fix (preferred, data):** C0's `ledger.py` qualifies a member from `on` when `on`'s leading text names exactly one interface (`IFace2`, `ICurve`, `IEdge`, …; most of the 23). Leave `IVertex, IRefPoint` and `IEdge, ISketchSegment` unqualified. No reader change is needed then.
- **Fix (reader alternative):** count as carried each `I[A-Z]\w*` name in `on` before any `(`. That gives `IVertex` and `IRefPoint`, `IEntity`, `IRefPlane`, and skips the parenthesised "(from IModelDoc2.ActiveView)".
- Either way, fix the spec text.

### C1-R5 (minor): the reader decodes files differently from `lookup.py` (BOM, invalid UTF-8)
- **Where:** `KnowledgePackage.cs:314-324` (`File.ReadAllText`).
- **What:**
  - `File.ReadAllText` detects and strips a UTF-8 BOM (and UTF-16/32 BOMs), and turns invalid UTF-8 into U+FFFD.
  - `lookup.py` reads with `read_text(encoding="utf-8")`. That keeps a BOM as U+FEFF, so `body_of` sees no `---` first line and indexes the front matter. Invalid UTF-8 raises (exit 3).
  - An entry or gotcha with a BOM therefore ranks differently in the two readers. C0's `validate` does not refuse BOMs (no check in `tools/*.py`). None exist today; the contract (§8.3) is that both readers index the same text.
- **Fix:** read bytes and decode with `new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes)`. That keeps a BOM as U+FEFF, as Python does. Turn `DecoderFallbackException` into a `KnowledgePackageException` naming the file. Ask C0 to make `validate` refuse a BOM in `entries/` and `gotchas/`.

### C1-R6 (minor): `search.sql` parsing differs from `lookup.py`
- **Where:** `SearchSql.cs:98`.
- **What:**
  - (a) C# accepts `--` comment lines before the first block. `lookup.py`'s `read_blocks` refuses any non-blank line there ("text before the first block").
  - (b) "Holds one statement" (§8.3) is not checked. Python's `sqlite3` `execute` refuses a second statement; Microsoft.Data.Sqlite runs them all.
  - Both are caught today because the database's CI runs `lookup.py`, but the two readers should refuse the same files.
- **Fix:**
  - (a) Refuse comments before the first block, as `lookup.py` does, and change `CRLF_comments_and_statements_over_several_lines_are_fine` (`KnowledgePackageTests.cs:305`) accordingly.
  - (b) Optionally refuse a block whose text has a `;` followed by anything but whitespace or comments. Or leave it to the C2 verifier (R8's dry run).

### C1-R7 (minor, a C2 hazard): rebuilding the index at the same version fails while the old index is open
- **Where:** `KnowledgeIndex.cs:35-40` (`Pooling = true` read connections) with `:54` (`File.Move(temp, index, overwrite: true)`) and `:194`.
- **What:** pooled read connections keep `index\<version>.db` open. On Windows, `File.Move` over an open SQLite file fails, because SQLite opens without `FILE_SHARE_DELETE`. `IsCurrent` is then false (the old hash), so the `IOException` propagates. A same-version package with a new hash cannot be indexed while the old `KnowledgeTools` serves lookups.
- **When it bites:** test-instance packages, `--install-knowledge-zip` of a rebuilt dev zip, repair. C2's switch test ("lookups on many threads while installs swap packages, none fails", §18.1) must not dispose the old index while lookups still use it. `Another_package_of_the_same_version_is_reindexed` avoids the problem only by disposing first.
- **Fix:** name the file by package, e.g. `index\<version>-<first 16 hex of the package.json SHA-256>.db`. Keep the one-row hash table as the check. Delete other files for that version once no tools hold them. This needs a one-line change to §13.1's table, so put it to the coordinator before C2 starts. Otherwise C2 must drain lookups before rebuilding.

### C1-R8 (minor): a broken search statement is found only at the first lookup, as an unhandled exception
- **Where:** `KnowledgeIndex.cs:94-109`; `KnowledgeService.cs:120` calls the tool outside the `try`.
- **What:** `SearchSql.Parse` checks only the block structure, and `Build` runs only the two `create` blocks. An `entries.search` that names a missing column, or selects a non-text `id`, loads and indexes cleanly. Every `db_search` then throws `SqliteException` or `InvalidCastException` out of `KnowledgeService`, and the agent gets a protocol-level error instead of `not_found` with the install hint.
- **Fix:** at the end of `Build` (and in `IsCurrent`), run both search blocks once with `$q = '"a"*'` and `$k = 1`, and read the first column as the tool would. Treat a failure as a `KnowledgePackageException` ("search.sql: entries.search fails: …"). C2's verifier then refuses such a package before install for free.

### C1-R9 (nit): the strict reader has two lenient spots (spec question 7)
- **Where:** `KnowledgePackage.cs:274` (`json["params"]?.DeepClone()`: missing `params` becomes null) and `:278` (`openTargets` optional, default false).
- **What:** §7 moves all three `script.json` files to the new shape with `openTargets: false`, and the real files carry both keys. Every other key is "present or refused".
- **Fix:** require both, `params` as an array. Replace `A_script_without_openTargets_does_not_open_targets` with a refusal test.

### C1-R10 (nit): `search-tests.json` "no query" has two spellings (spec question 6)
- **Where:** `RealPackageTests.cs:274` (`string.IsNullOrEmpty(v.Text)`) and `tests/Shared/TestPackageBuilder.cs:140` (`Vector("", "")`).
- **What:** the real file writes `"text": null`, and `lookup.py` compares `got != v["text"]`, so `""` would fail there.
- **Fix:** accept only JSON `null` as "no query" (`""` is then a miss, as in `lookup.py`), and make the builder's vector `null`.

### C1-R11 (nit): the gotcha note can be false after the language filter (spec question 3)
- **Where:** `KnowledgeTools.cs:279-288`.
- **What:** because the language filter runs first, "no gotcha names IFeature" is said even when a gotcha for another binding does name it.
- **Fix:** say "no csharp gotcha names IFeature; …". Pass the language words into `InterfaceUnmatchedNote` (empty for `any`).

## The builder's spec questions

1. **Always-list ignores `language`: agree.** §12.4's "Applies to all three forms" contradicts its own always bullet; the always bullet is the specific rule and has the reason (one list, the skill's). In the real data all 10 always gotchas are `all`, so nothing changes today. Edit §12.4 to read "applies to members and topic".
2. **`on` does not count as carrying an interface: change.** See R4. Prefer qualifying members from a one-interface `on` in C0's `ledger.py`; otherwise count `on`'s leading interface names in the reader. Also apply R3's effective-interface rule.
3. **Language filter before interface narrowing, with a note: agree** with the order: it returns the generic gotcha for that binding rather than nothing. Qualify the note with the language (R11).
4. **Topic with a language: filter the whole ranking, then take the best 5: agree.** Querying with `$k = count` is cheap (116 gotchas), and filtering after a limit of 5 would starve `pywin32` topics.
5. **Superseded only in `db_entry`'s summary: agree.** `db_search`'s `status` already reads `superseded`, and §12.1 and §12.2 list no `superseded_by` field.
6. **Empty or null `text` means no query: change.** Only `null`, as the real file and `lookup.py` do (R10).
7. **Strict reader: agree, with three changes:**
   - `openTargets` and `params` required (R9).
   - Comments before the first `search.sql` block refused, matching `lookup.py` (R6).
   - Unknown `recipe-*` keys refused: agree. This is safe only because C2's verifier must load the package with this same reader before installing (§13.3/§13.4), so a later key is refused at install, never by a running bridge. Say so in C2's brief.
   - Script folders checked for presence only, hashes left to C2's verifier: agree.
8. **Table name `swagent_package`: agree.** It is prefixed, cannot clash with the package's `search.sql` tables, and is checked for exactly one row.
9. **`KnowledgeService` still checks `knowledge.pin`'s version and points at `build-knowledge-package.ps1`: agree for C1**, since `tools/` belongs to C3b and the pin to C2. On `phaseC` between C1 and C2, that hint builds a schema-1 package the bridge then refuses, which is the expected interim (§21). C2 must replace both the version check (with `current.json`) and the hint; add it to C2's checklist.

## Checked and found sound

- **§11 reader:**
  - Schema checks on `package.json`, the manifest and `gotchas.json`, with "schema N is not supported; this bridge reads schema 2".
  - Every key present, messages that name the file, the item number and the field. Paths stay inside the skill folder.
  - Duplicate ids (ignoring case) and numbers are refused, and `scripts/` must match `package.json`'s `scripts` both ways.
  - Metadata comes from JSON only: no front-matter reader remains.
  - Nothing is written into the package. The index test snapshots the package by hash and time stamp.
- **§4.2 recipe header:** exactly one `recipe-effects`; params with camelCase names; no `targets` or `output` (the role names); known types; required or optional; duplicate names refused; the header ends at the first non-header line. Tests cover each rule.
- **§8.3 `search.sql`:** the format line; exactly four blocks (missing, unknown, repeated and empty all refused); CRLF accepted; `$q` and `$k` bound as named.
- **Index:**
  - Rows in manifest and number order; keywords and api joined with one space.
  - The body cut by `WithoutFrontMatter`; `number` stored as an integer (tested with `typeof`).
  - The one-row `swagent_package` table, a rebuild on a hash change at the same version, `FormatVersion` 2.
  - Temporary-file build and sweep; reuse when another process built the index first.
  - Column contents are identical to `lookup.py`'s `Package.index`.
- **§8.4 match text:**
  - `AsciiLower` + `DistinctBy` keeps the first occurrence, as `lookup.py` does.
  - The token categories (`L* N* Co`, marks only once a token has started) match `TOKEN` and `MARK` in `lookup.py`.
  - Lone surrogates separate tokens in both languages: U+FFFD (So) in C#, Cs in Python.
  - The real package's vectors (ß, İ, ǅ, ﬁ, marks, operators, empty) all pass.
- **`Markdown.WithoutFrontMatter`:** character for character the same algorithm as `lookup.py`'s `body_of`, including `---\n---` → `""` and the closing line at end of file. Edge cases are tested (a trailing space on the closing line, a leading space, a lone `---`).
- **Tools (§12):**
  - Columns and order as specified; lists as `columns`/`rows`.
  - `db_entry`'s sections and the error for any other section, `NoRecipeNote`, `fullResultPath` rendered for WSL, the cut at a heading.
  - `api_status`'s note and `not_found`; `gotchas_for`'s exactly-one rule and language validation.
  - `scripts_list`'s majors come from `package.json`.
  - Summaries are one line.
- **Thread safety:**
  - `KnowledgePackage` and `KnowledgeTools` are immutable after construction; dictionaries are filled before they are published.
  - Each search opens its own pooled read-only connection; loading is serialised by `_gate`.
  - For the C2 swap, see R7.
- **Wiring and housekeeping:**
  - `mcp-tools.json`: the new `section` and `language` enums with defaults; every description is under 2,048 characters (longest: `sw_query`, 820).
  - The dispatcher passes the new arguments.
  - The schema-1 code is deleted (`ApiLedger.cs`, `Gotcha.cs`, the fixture package, `tests/knowledge-questions.json`); no references to them remain in `src/`, `tests/`, `tools/` or `.github/`.
  - Line ends follow `.gitattributes` (LF in the index, CRLF in the working tree for `.cs` and `.json`); `git diff --check` is clean.
  - `TestPackageBuilder`'s partial hooks compile away when C2 has not implemented them, and the `TestPackageBuilder*.cs` glob picks up C2's fault file without a csproj edit.
- **§18.1 reader tests for C1 are all present:**
  - `recipe` and `full`, with and without a sidecar.
  - The interface rule: an interface carried, none, a two-interface section.
  - `search.sql` blocks: missing, extra/unknown, unknown format.
  - The same-version rebuild.
  - The real-package contract, and ranking parity (passes against the step-7 zip).
