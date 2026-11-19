# C0 review: SW-Macro-Database v2.0.0 restructure (PR #8)

Reviewer: fresh opus subagent, 2026-11-19. Branch `v2-restructure` at `26ebfc4` (worktree
`~/repos/SW-Macro-Database-v2`), base `main` `ddb14e8`. Contract: SPEC/03 §3–§9 and §11–§12 as of
SW-Agent `01e3010` (which includes the C1 review rulings committed at 13:45, six minutes after the
branch head). Nothing in the branch was edited and nothing was posted on the PR.

**Verdict:** the migration is faithful and the package is sound: no blocker, nothing structural, so no
second review is needed (§3 step 2). Two important findings, both small. R1 is a SPEC/03 rule added
after the branch was built. R2 is a contract rule that lets a partial run widen a claim. Both are cheap
to fold before the merge.

## Findings

### C0-R1 (important): §8.3's encoding rule is not enforced, and invalid UTF-8 crashes validate

SPEC/03 §8.3 (added in `01e3010`, C1 review R5) says every text file in the package is UTF-8 without
a BOM, and `validate` refuses a BOM or invalid UTF-8. The branch does neither:

- **A BOM is accepted wherever no parser trips on it.** A BOM prepended to `code/csharp/StaComRunner.cs`
  in a scratch copy gave `validate: ok`, and the file would ship. In an entry or gotcha file a BOM is
  caught only by accident ("no frontmatter block", a misleading message).
- **Invalid UTF-8 crashes validate.** Two bytes `FF FE` appended to an entry end validate with a
  `UnicodeDecodeError` traceback, not a problem line: `read_text(encoding="utf-8")` is unguarded in
  `tools/build_manifest.py:89` (check_links), `:182` and `:212`, and in gotchas.py and evidence.py.
- The current package complies: none of the 303 files has a BOM, invalid UTF-8 or a NUL byte (checked).
  So the gap is the missing rule, not any file in the package today.

**Fix:** `build_package.assemble` (`tools/build_package.py:337`, before the path check) refuses any
file that starts with `EF BB BF` or fails `bytes.decode("utf-8")` (strict), and adds it to the
BuildError list. Every package file is text today, `.sldcrv` included. That covers `code/`,
`scripts/` and the docs, through validate's package build. Also wrap the `read_text` calls in
build_manifest/gotchas/evidence so that a decode error becomes `<path>: not UTF-8 (…)`, and add a
unit test for each.

### C0-R2 (important): effective majors count *partial* passes, so a partial run widens a claim

`evidence.passing_majors` (`tools/evidence.py:141`) takes any record with `result: pass`, whatever its
`scope`. It feeds the entry's effective `majors` (`tools/build_manifest.py:253`), the recipe's
(`:238`) and the script's in `package.json` (`tools/build_package.py:162`). A `verified` entry with
`majors: [34]` plus one `pass`/`partial` record on 32 therefore shows `majors: [32, 34]` in the
manifest and in `db_search`. That says the whole claim ran on 2024, when only part of it did. This
contradicts the repo's own Rule 8 ("`majors` lists the revision majors the *whole* claim was run on
… a part of the claim seen 'also on 2024' does not make 2024 a major", CONTRIBUTING.md). It also
contradicts the migration rule that put only the main clause into `majors`, and D§15 row 2 ("passing
evidence records … (`result`, `scope`)"). §4.1's "plus those of its passing evidence" is ambiguous,
and the branch takes the wider reading. v2.0.0 has no records, so no shipped value is wrong today. The
rule matters because SW-Agent reads it, and contributions will start adding records.

**Fix:** `passing_majors(ids, records)` counts `result == "pass" and scope == "full"` only, for
entries, recipes and scripts. CONTRIBUTING.md:157 and :249–250 then say "passing `full` records".
Add a test with a partial record that does not widen `majors`. SPEC/03 §4.1, §4.4 and §8.2 should
say "passing `full` evidence" (spec edit, the main session's). This is the Q8 answer below.

### C0-R3 (minor): api-ledger.json `members`: fabricated qualifications, wrong carry, pywin32 names

These are all in `api-ledger.json`, which is now the source.

- **Six rows qualify a context name with the section's interface.** The section's interface is applied
  to every bare name in a cell that names no interface, including names that come after prose ("after",
  "with", "by"). This produces Interface.Member pairs that do not exist:
  - `:3763`: `IFeature.AddConfiguration2`
  - `:3935`: `IFeature.AddMate5`
  - `:5819`: `IAssemblyDoc.AddConfiguration2` and `IAssemblyDoc.ShowConfiguration2`
  - `:5951`: `IComponent2.AddConfiguration2` and `IComponent2.ShowConfiguration2`
  - `:6064`: `IComponent2.CreateSelectData` and `IComponent2.Mark`
  - `:6444`: `IMate2.AddMate5`

  `api_status("IFeature.AddMate5")` would answer with a row. None of these six is in the review
  list's "Rows whose members need a look".
- **The IBomFeature section gives the wrong interface to table names.** Under §12.3 as amended (an
  unqualified member carries the row's `interface`), the bare names in "`ITableAnnotation.RowCount`
  / `ColumnCount` / `Text(r, c)`" (`:8082`), `:8139`, `:8159` and "`IConfiguration.AlternateName`,
  `UseAlternateNameInBOM`, …" (`:8179`) all carry `IBomFeature`. `api_status("IBomFeature.ColumnCount")`
  returns a table row, and `ITableAnnotation.ColumnCount` gets the "no row names" note. The review
  list flags the heading (line 160), but the effect on these rows is new with the §12.3 ruling.
- **pywin32 dispatch names are indexed as API members.** `Invoke`, `DISPATCH_METHOD` and
  `DISPATCH_PROPERTYPUT` appear in `members` (`:7567`, `:8100`, `:8325`).
- Nit: `provenance` is the text "through GetDimension2" (`:5565`, `:5583`), which is a qualifier, not a run.
  "Verified, SW 2026 (34.0.0); from a line, dev runs 2026-09-15" and "…; axes and flip, dev runs …" get
  `provenance: null` although they name dev runs.

**Fix:**

1. Edit the rows directly in api-ledger.json. Qualify the context names with their real interfaces, as
   the ledger itself gives them: `IConfigurationManager.AddConfiguration2`,
   `IModelDoc2.ShowConfiguration2`, `IAssemblyDoc.AddMate5` and `ISelectionMgr.CreateSelectData`.
   Under the amended §12.3, a qualified member no longer takes the section's interface. Leave `Mark`
   bare.
2. Qualify the bare names in the four IBomFeature-section lists with the interface the cell writes
   first (`ITableAnnotation.*`, `IConfiguration.*`).
3. Drop `Invoke` and `DISPATCH_*` from `members`.
4. Add all of these to "Rows whose members need a look", and regenerate with
   `python3 tools/migrate.py ledger` or by hand. API-LEDGER.md is unaffected: `members` is not
   rendered.

### C0-R4 (minor): connect-02's majors `[32, 33, 34]` is not the most conservative value

`connect-02-attach-python`'s `verified_on` is "SolidWorks 2024, 2025 and 2026 side by side". It is
the same machine-wide claim as connect-05's "a machine carrying SolidWorks 2024, 2025 and 2026", which
`MAJORS_OVERRIDE` (`tools/migrate.py:68`) cut to `[32, 34]` because the body records no 2025 run.
connect-02's body records 2026 runs ("three development runs on 2026-09-15", line 292) and a 2024 SP5
observation (line 297), and nothing on 2025. connect-05, on that machine, says "Not tried: 2025
(major 33)". The review row (`migration/review-entries.md:31`) explains it as "names each of these
versions for the whole claim", which hides the parallel. "side by side" is even in the PARTIAL regex.

**Fix:** add connect-02 to `MAJORS_OVERRIDE` with `[32, 34]` and the same reasoning as connect-05,
leaving the user's flag to restore 33. At minimum, state the parallel in the row's "why".

### C0-R5 (minor): a C# recipe run can be listed as an entry's evidence

`check_refs(rel, "evidence", …)` (`tools/build_manifest.py:170`) checks the subject but not the language.
A `language: csharp` record, which is a recipe or script run, can sit in an entry's `evidence`. It
then satisfies the entry's `verified` rule and widens the entry's majors, although `csharp` is
deliberately not an entry `language` (D§15 row 1: the recipe has its own status).

**Fix:** refuse a `csharp` record in an entry's `evidence` ("a C# recipe's run goes in
recipe_evidence"), and add a test.

### C0-R6 (minor): CI never exercises the schema 1 → 2 release-notes path

P§11 asks for validate to run `release_notes` so that a broken tag workflow shows in CI. `ci.yml:13` checks
out at depth 1 with no tags. `latest_tag` is therefore `None`, and CI only ever renders the first-release
form. The new "Format change" branch and `_at_ref` (`git show v1.0.0:manifest.json`, the old
scripts) run for the first time at the v2.0.0 tag. I ran it locally (below) and it works. The gap is
the guard.

**Fix:** `fetch-depth: 0` in ci.yml, or a unit test of `release_notes` against a temporary git repo
holding a schema-1 manifest and a script.

### C0-R7 (minor): test gaps for the new rules

The tests cover the happy path and one failure per area. The following have no test:

- an entry's `evidence` id that is missing, or whose record has another subject;
- a `recipe_evidence` record whose language is not `csharp`;
- `recipe_status: verified` without a `smoke` record;
- `status: superseded` refused;
- a major outside 20–99;
- `csharp-standalone` accepted and an unknown language refused;
- the case-only path collision in `assemble`;
- validate's stale check per generated file;
- the format-change notes (R6).

**Fix:** add them to `tools/tests/test_manifest.py` and `test_package.py`. They are each a few lines
on the existing fixtures.

### C0-R8 (nit): lookup.py and the C# reader differ at the edges

- `lookup.py` reads `search.sql` and `search-tests.json` from beside itself (`lookup.py:147`, `:202`),
  not from `--root`. Run from the repo against an installed package, it ranks with the repo's SQL. This
  is fine today. Document it, or read both from `--root` when that folder has them.
- The block readers disagree. `lookup.py:97` refuses any non-blank line before the first block,
  including a `--` comment. C#'s `SearchSql.Parse` accepts `--` comment lines there, refuses an empty
  block, and checks the format by prefix and trim. The shipped file passes both, but §8.3 says "both
  readers run the same text", so they should refuse the same files. Align them, for example by both
  refusing comments outside blocks and both refusing empty blocks.

### C0-R9 (nit): wording and consistency

- CONTRIBUTING.md:210 says "Every key is always present, in this order", but the order is not checked.
  Enforce it, since `check_entry_2` has `KEYS_2`, or drop "in this order".
- CONTRIBUTING.md:379: "INDEX, API-LEDGER, …" should say `api-ledger.json`.
- Rule 5 still says "Read manifest.json and grep"; it could name `lookup.py`.
- `GOTCHA_MEMBERS`/`GOTCHA_LANGUAGES` G21 is `[late-bound, pywin32]` (`tools/migrate.py:234`), while the
  other four double-tagged gotchas are `[pywin32, late-bound]`. Normalise the order, or have validate
  sort it.

### C0-R10 (nit): search-tests.json has no letter outside the BMP

The only astral character among the vectors is the emoji (`search-tests.json:117`), which is a
separator. An astral *letter* is the one place where Python (code points) and a C# reader that
iterated UTF-16 chars would split differently. C1's `FtsQuery` uses `EnumerateRunes`, and a vector
would pin that. **Fix:** add `"𝐀𝐁c x"` → `"\"𝐀𝐁c\"* OR \"x\"*"` (U+1D400, Unicode 3.1, so within
§8.5's Unicode 15.0 limit).

### C0-R11 (nit): `evidence/_TEMPLATE.json` looks like a real passing record

It ships in the skill's data folder (`skills/sw-macro-database/evidence/_TEMPLATE.json`) as a complete,
valid-looking `pass`/`full`/`smoke` record. Its subject is a real entry, `sketches-04-dimensions`
(`evidence/_TEMPLATE.json:3`). `validate` and the bridge skip it, but a stand-alone agent reading
`evidence/*.json` would take it for a verification. `gotchas/_TEMPLATE.md` (`id: G0`) is harmless
by comparison. **Fix:** give the template obviously placeholder values (`"subject": "category-NN-entry-id"`,
`"observed": "What was seen …"`), as `entries/_TEMPLATE.md` does.

Noticed, not counted (pre-existing, outside C0): `validate.py:170` forbids any role param on a
`read-only` script. D§12.1's read profile, however, reads targets, so a read-only script that reads
given files cannot declare them. This is for Phase D/E1's script work.

## The builder's ten questions

1. **`.gitattributes` `* -text`: agree.** Checkout is now byte-exact: 13 CRLF files in `code/` stay
   CRLF and 321 stay LF (`git ls-files --eol`). It costs nothing elsewhere. A CRLF entry or gotcha
   still validates, because Python's universal newlines and both readers' normalisation agree (tried in a
   scratch copy), so Windows contributors are not blocked.
2. **Exit 4 for bad arguments, and `--root`: agree.** argparse's default exit 2 would collide with "no
   FTS5". SPEC/03 §8.6 should list exit 4 and `--root`, and say that search.sql and search-tests.json
   are read beside lookup.py (R8).
3. **Gotcha results `{number, title, rank}` with no status: agree.** Gotchas have no status. Amend §8.6's
   "(gotchas: `number` for `id`)" to "…, no `status`".
4. **No `status: superseded` in front matter: agree.** It matches §4.4 (the manifest derives it) and
   Rule 10 (keep the last status). The error message tells the author what to write instead.
5. **"no version recorded" rows render as "Verified": agree.** The JSON is the contract and keeps the
   note, which `api_status` shows. The MD must stay byte-equal to the source, which said only
   "Verified".
6. **A cell naming its own interface passes none to its other bare names: agree with the principle.** It
   fits §12.3 as amended (an unqualified member carries the row's `interface` at query time, a qualified
   one does not). Two refinements, in R3:
   - a bare name in a `/` or `,` list directly after an `I…`-qualified name takes that interface;
   - the section's interface goes only to the cell's leading names, never to context names after prose.
7. **The blank line before §56: agree.** I regenerated both files: GOTCHAS.md differs from
   `main:GOTCHAS.md` in exactly that one line, and API-LEDGER.md is byte-identical to
   `main:API-LEDGER.md`.
8. - **`edits-open-document` = exactly one `targets`, no `output`: agree.** D§12.1: "a closed target
     fails preflight", "nothing saved", and `targets = []` is allowed only with `newDocument`, which
     scripts lack.
   - **A script's `verified` needs a passing `full` record: agree.** It is consistent with entries and
     P§7.
   - **Effective majors from *any* passing record: disagree.** Count passing `full` records only (R2).
9. **Shipping `gotchas/_TEMPLATE.md` and `evidence/_TEMPLATE.json` in the package: agree it is harmless
   to the bridge**, which reads JSON only, and to lookup.py, which reads gotchas.json. The evidence
   template should stop looking like a real record (R11).
10. **Keeping migrate.py and migration/ until the user has read the lists: agree.** §3 step 3 folds the
    user's flags, and the lists are the input. Nothing else references them (grep is clean), and the PR
    body already says "not for merging". The deletion commit must land before the merge and the tag.

## What I checked and found sound

- **Entries (99 files, 98 entries, plus the template).** I compared every file at `main` and at the
  branch with my own script.
  - Bodies are byte-identical except `entries/_TEMPLATE.md` and connect/05's step-1 note. That note
    matches DESIGN.md §7.2.
  - `id`, `title`, `answers`, `keywords`, `api` and `verified_on` are unchanged.
  - Statuses are unchanged except the two proposed downgrades, connect-04 and sketches-06.
  - `language` is mapped correctly (`csharp` → `csharp-standalone`, `any`/`n/a` → `[]`).
  - Every `majors` equals `majors_named(main clause)`, except connect-05 (justified) and sketches-06 (no
    run).
  - The three review lists cover every entry, every gotcha's members, every binding other than `all`,
    every distinct ledger status cell (all 456 rows reached), and every section's interface. Their
    judgement calls are conservative and clearly argued, except R3 and R4.
- **Ledger statuses.** I read all 83 distinct status cells against the chosen status and majors.
  Partial wordings ("on a line", "read only", "value suspect", "for item 3", "exclusion not
  reproduced") are `partly-verified`. "not to work" is `fails`, and "absent" is `absent`.
  "Verified; crash observed" takes majors `[34]` from the preamble, and that inference is flagged in the
  list. Nothing claims more than its cell.
- **Generated files.** I regenerated them from scratch: `manifest.json`, `gotchas.json`, `GOTCHAS.md`
  and `API-LEDGER.md` equal the committed files. `migrate.parse_ledger(main:API-LEDGER.md)`
  reproduces the committed api-ledger.json exactly.
- **JSON shapes.**
  - `gotchas.json` is `{schema: 1, gotchas}`: 116 gotchas numbered 1–116 with no gaps, keys in §5's
    order, `always` boolean, `number` integer, `id` = G<n>, and every path existing.
  - `api-ledger.json` is `{schema: 1, preamble, sections, rows}`: 456 rows, 46 sections, §6's keys on
    every row, `interface` null for two-interface or no-interface headings, and no `verified` row
    without majors, evidence or the note.
- **Package.** Built twice with Python 3.14 and once with Python 3.12: all three are byte-identical
  (`2ae9203e…7fb0`) and equal the builder's `dist/` zip.
  - 302 files plus `package.json`; `files` is sorted and excludes package.json; every SHA-256 and size
    matches.
  - Every path passes §8.2 (longest 100 characters, at most 8 segments, ASCII only, no directory
    entries). Mode 0644, unix, date 1980-01-01.
  - `package.json` has exactly §8.2's keys. `builtFrom` is 40 hex, `minKit` is `0.1.0` from
    `kit.version`, and each script's sha256 is `sha256(script.json + script.csx)`, with effects,
    irreversibility and status equal to its script.json.
- **search.sql** is character-for-character §8.3's block.
- **search-tests.json.** 34 vectors cover every category §8.5 lists. No character is unassigned in
  Python 3.12's Unicode 15.0. The 33 questions equal SW-Agent's `tests/knowledge-questions.json`
  exactly.
- **lookup.py.**
  - `--self-test` passes on the extracted package with Python 3.12 (34/34, 33/33).
  - `--json` output matches §8.6. `--gotchas`, `--always`, the no-token query (empty results, exit 0),
    bad arguments (exit 4) and an unreadable root (exit 3) behave as specified. It also runs from the
    repo layout.
  - The tokenizer (L*, N*, Co, marks continuing a started token) and the ASCII-only dedupe match §8.4.
  - `body_of` is the same algorithm as C1's `Markdown.WithoutFrontMatter`: normalise newlines; require
    `---\n`; find `"\n---\n"` from index 3, else a trailing `\n---` with length ≥ 7 gives `""`.
  - Rows are inserted in manifest order and gotcha-number order, with `number` as an integer. I checked
    that FTS5 keeps it an integer, so the `, number` tie-break sorts numerically.
- **validate.py.** Green on Python 3.12.14 (CI's version) and 3.14, and CI is green on the PR. The 51
  unit tests pass when run as validate runs them (top level `tools/`). Scratch-copy mutations produced
  clear problem lines for the following (only R1's cases misbehaved):
  - `language: vbscript` (not a list);
  - `majors: [abc]`;
  - `status: superseded`;
  - a gotcha's `members: CloseDoc` and `always: yes`;
  - a sidecar without `recipe_status`;
  - a malformed evidence record;
  - a ledger major written as a string.
- **The §3 checklist.**
  - `render_scripts`: no `verified_on`; majors as package.json has them.
  - `release_notes`: the "Format change: schema 1 → 2" section; statuses read from the entry-level
    `status`.
  - README: the status section, the two languages, the counts 83/11/4, which match `by_status`.
  - CONTRIBUTING: front matter, Rule 11, gotcha files, evidence records, the asset name.
  - `entries/_TEMPLATE.md`: `language: [python]` and every new key.
  - `gotchas/_TEMPLATE.md`.
  - The verification-report issue template asks for the record's fields.
  - `release.yml`'s asset name.
  - The skills: `{{ALWAYS}}` rendered as "**G<n>** [title](gotchas/…)", the full gotcha text dropped,
    and the contribute skill shipping `_GOTCHA_TEMPLATE.md`.
- **Release workflow, simulated.** `PREV=$(git describe --tags --abbrev=0 --match 'v*' HEAD^)` gives
  `v1.0.0`, and `build_package.py --version 2.0.0 --out … --notes-from v1.0.0` writes
  `sw-macro-database-2.0.0.zip` (the name `gh release create` uploads) and release notes. The notes
  have the format-change section, the three changed scripts, 22 new entries, and the status changes,
  connect-04 and sketches-06 included.
- **Stand-alone path.** The skill text points at `lookup.py` beside it, and `code/` is unchanged
  (`git diff --stat main...v2-restructure -- code/` is empty). Every `GOTCHAS §N` cited in the
  entries, gotchas, ledger and DESIGN.md is ≤ 116, and numbers and anchors are unchanged.
- **The PR body** lists each step with its commits and links the three review lists (§3 step 1).
