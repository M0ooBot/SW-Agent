I found one blocker and nine major issues. The phase reorder mostly holds together and the renumbering is clean. The database plan will not work against the real repo as written: step 3 calls its migration "mechanical", but the repo's data doesn't support that. Nothing was edited.

## Blocker

**1. Step 3 would put false status claims into the database.** SW-MACRO-DATABASE-PLAN.md:191 (step 3), with §4 at :63-87.
- **Problem:** step 3 builds `recipes.<language>` from today's `language` list and the one entry-level `status`. That doesn't fit the real data in three ways:
  - 19 entries list more than one language but carry one status. Their own `verified_on` text often says only one language was run. For files-01 it says "the VBA macro … was not run end to end". For sketches-03/04 it says "the VBA listings were not run". Copying the status to every language marks code verified that never ran.
  - 12 entries list `csharp`, 5 of them `verified`. Their C# is fragments (reading/09 uses an undeclared `doc`) or full programs under `code/csharp/` (SwInspect.cs and others). Plan §4 says a C# recipe is a `ctx` + `Kit` script body that compiles and pastes into `sw_run_snippet` unchanged.
  - 5 entries have `language: n/a` or `any`, so there is no recipe key to map, and "entry status = best recipe status" (§4, :84) leaves them with no status.
- **Failure:** `db_search` reports C# status `verified` for reading-09. `db_entry` returns a fragment that fails with `compile_error`. Or the step-8 compile job extracts it and CI goes red, breaking "passes with zero C# recipes". In a public repo whose CONTRIBUTING says status is "load-bearing", this is silent corruption.
- **Fix:** reserve the `csharp` key for `ctx` + `Kit` bodies only. Migrate existing C# under a separate key such as `csharp-standalone`. Set per-language status by hand for the 19 multi-language entries; step 3 produces that review list. Define a status field for entries with no code.

## Major

**2. The stdlib front-matter parser can't read schema 2.** Plan :56-72 and :190.
- **Problem:** `tools/build_manifest.py` `parse_frontmatter` handles only scalars and `[a, b]` lists. Its key regex `^([A-Za-z_]+):` skips indented lines, so `recipes:` parses as `None` and `csharp: status:` is dropped. CI is stdlib-only, so PyYAML isn't available.
- **Failure:** step 2 "accepts schema 2" while reading every recipe as missing.
- **Fix:** use flat keys (`csharp_status`, `csharp_evidence: [..]`, `python_status`, …), or have step 2 specify and test a small nested parser. Flat keys are simpler.

**3. No step creates the fixed body sections that the tools depend on.** Plan :77-80 and :149.
- **Problem:** `db_entry(section:"recipe")` and the compile job both key on `## Recipe (C#)` / `## Recipe (Python)` headings. Real bodies are free-form: only 35 of 98 have `## The call`, connect/05 spreads six code blocks over seven sections, and 9 use `## Full source`. Step 3 converts front matter only. Rewriting 98 bodies by hand also risks breaking CONTRIBUTING rule 3 ("do not tidy code").
- **Failure:** after v2.0.0, `db_entry` recipe mode finds nothing for any migrated entry.
- **Fix:** mark recipes on the code fence (for example ```` ```csharp recipe ````), or put C# recipes in sidecar files `entries/<cat>/NN-slug.csx` named in front matter. Drop the fixed-section rule. Sidecar files also make compile extraction trivial.

**4. Evidence migration loses data, and the `major` field is ambiguous.** Plan :121-129 and :191; DESIGN.md:791.
- **Lost data:** 40 of the 96 non-null `verified_on` values contain no revision number (22 are just "SolidWorks 2026"). Many name two versions, e.g. "2026 (34.0.0 and 34.1.1) and 2024 SP5 (32.5.0)". "One `legacy` record per entry" with a single `swRevision`/`major` drops the 2024 evidence on exactly the entries verified on the test target. Two "verified" entries have non-observational values: connect-04 says "standard across versions", sketches-06 says "documented API surface as of SW 2026".
- **Ambiguous major:** the example has `"swRevision":"32.5.0","major":2024`. The database's own convention (CONTRIBUTING rule 8, connect/05) and `RevisionNumber` use 32.
- **Failure:** DESIGN §12.4 rule 2 compares the running major (32) with `verified_majors` ([2024]), never matches, and every verified script raises the dialog.
- **Fix:**
  - Define `major` once, as the revision major (32), and show the year only for display. Say so in DESIGN §12.4 and plan §7.
  - Make `swRevision` nullable; a bare year gives the major.
  - Allow several legacy records per entry.
  - Better still: keep legacy verification inline (the `verified_on` text plus parsed majors) and use `evidence/*.json` only for new verifications. That avoids roughly 550 files that would hold only copied free text (98 entries plus 455 ledger rows).

**5. The ledger conversion is not mechanical.** Plan :112-114 and :193.
- **Problem:** API-LEDGER.md has 455 rows under 46 sections. Rows are per call form, not per member (several `SelectByID2(...)` rows, two `AddConfiguration2` rows). There is no language column. About 50 status values are outside any enum ("Verified not to work", "Verified absent", "Observed once", "Verified for 1 and 4"). Section preambles carry the provenance (probe run ids).
- **Failure:** "one row per member, status per language, evidence ids" can't be filled without inventing data. An agent doing step 5 will guess.
- **Fix:**
  - Schema: `rows[]` (several per member) with `form`, a status enum that includes `fails` and `absent`, a free `note`, optional `languages`, and legacy `provenance` text.
  - Keep the section preambles in a hand-written header.
  - Use evidence ids for new rows only.
  - Say what `verified_majors` means for a negative result.

**6. Step 6's open/close check turns CI red until step 9.** Plan :140-143 and :194/:197.
- **Problem:** split-configurations and upgrade-file-version call `OpenDoc6` and `CloseDoc`; convert-step calls `LoadFile4` and `CloseDoc`. They are ported only in step 9 (Phase E2). The check's list also misses `LoadFile4` and `QuitDoc`, and `validate.py` already forbids `CloseAllDocuments`.
- **Failure:** the step-6 PR fails CI, which breaks "CI green after every step". Or the check is left soft and never enforced.
- **Fix:** fail only when `openTargets: true`, which is the real invariant in §12.1, and add `LoadFile4` and `QuitDoc`.
- **Related:** convert-step reads STEP files through `LoadFile4`, and `Kit.Docs` (§11.3) has no import, so step 9 can't port it as specified. Add `Kit.Docs.Import`, or leave convert-step out of step 9; it is an export with no targets anyway.

**7. Script status is "derived", but nothing defines how.** Plan :136-137; DESIGN §15 row 6 (DESIGN.md:1134).
- **Problem:** `script.json` "drops `status` … (status and `verified_majors` derived as for recipes)". But recipes keep an explicit `status` (§4, :66). Evidence records also have no pass/fail or scope field, so neither `verified` vs `partly-verified` nor a failed run can be derived.
- **Fix:** keep an explicit `status` with the rule "verified needs at least one evidence id", and derive only `verified_majors`.

**8. During steps 3-6, CONTRIBUTING.md, AGENTS.md and the contribute skill still describe schema 1, and nothing makes validation schema-2 only.** Plan :86-87, :165-166, :195.
- **Problem:** CONTRIBUTING.md, AGENTS.md, `_TEMPLATE.md` and `sw-macro-contribute` are rewritten only in step 7. Steps 3-5 change the formats, and validate accepts both schemas "during migration". No step switches it to schema 2 only.
- **Failure:** PRs written to CONTRIBUTING in that window add schema-1 entries. `migrate.py` has already run and been deleted, so those entries stay schema 1, and the later switch breaks CI. PRs that edit GOTCHAS.md directly fail as "generated file stale". The installed v1.0.0 contribute skill keeps teaching schema 1.
- **Fix:** each step updates the docs and template for the files it changes. Step 3 converts everything and goes schema-2-only straight away; dual acceptance is needed only inside step 2.

**9. Phase A kills workers but has no journal (Phase B).** DESIGN.md:1257-1259 and :1267-1268, against goals at :29-30.
- **Problem:** `Kit.Read` opens closed files through `HiddenDoc`, which turns `DocumentVisible` off globally. Phase A has hard deadlines that kill the worker, but no write-ahead journal.
- **Failure:** a kill during a long hidden open leaves the user's SolidWorks with `DocumentVisible` false, so files they open afterwards open invisible. The hidden document also stays loaded with no record. That breaks "never leaves SolidWorks in a changed state without a record".
- **Fix:** move the §7.5 journal, at least the `DocumentVisible` and hidden-document entries plus replay at worker start, into Phase A. Also add the restart cap (§7.4), which is trivial and stops a worker that crashes at start from restarting forever.

**10. Phase C depends on Phase F's plugin regeneration.** DESIGN.md:1307-1311, §14.1 install step at :1047-1048, §14.3.
- **Problem:** package install "regenerates the plugin folders". The always-list and the rewritten `sw-macro-database` skill only reach agents through the regenerated plugin and `claude plugin update`, and both are in Phase F.
- **Failure:** Phase C installs v2.0.0, but agents keep the v1 skill until F, so "the always-list in the skill" can't be accepted in C.
- **Fix:** move plugin generation on package install into C (or have C rerun the dev install script), and leave tray setup and update automation in F.

## Minor

1. **DESIGN.md:290-291 and :1129 (contract row 1):** connect/05's two orderings are deliberate. The entry explains that doc-first is "the right call" for a tool reading the open assembly. Phase A shouldn't wait on a database edit: state SW-Agent's ordering in §7.2, and make plan step 1 a cross-reference note.
2. **The asset rename misses the release workflow** (plan step 7, DESIGN.md:1135). `.github/workflows/release.yml` hard-codes `dist/swfm-skills-$VERSION.zip`, so renaming only at `build_package.py:297` (that line reference is correct) makes the v2.0.0 `gh release create` fail. The docstring at `build_package.py:2` and CONTRIBUTING "Releases" also name it.
3. **Step 2's INDEX.md generator** (plan :45 and :190). INDEX.md is hand-curated: 126 "I want to…" rows for 98 entries, with 10 section anchors. Generating it from front matter loses that, which contradicts "No content change". Either keep it hand-written (validate only checks that every entry is linked), or add `tasks:` to front matter in step 3.
4. **Gotchas split** (plan §5). GOTCHAS.md has 130 relative links written from the repo root (`entries/…`, `code/…`). They must be rewritten to `../` in `gotchas/` and back again by the generator, because `check_links` runs on every `.md`. The plan also doesn't say whether the package ships `gotchas/` or only the generated GOTCHAS.md, and `gotchas_for` needs the text.
5. **Search ranking** (plan :172-175; DESIGN.md:1054-1056). BM25 weights are arguments at query time, so `fts-schema.sql` alone can't make `db_search` and `lookup.py` rank the same, which plan §13 requires. Ship the DDL and the ranking query together. Whether Python's `sqlite3` has FTS5 in the python.org Windows builds needs verification. It works on this WSL box (SQLite 3.46.1). A pure-Python BM25 over 98 entries is a safe fallback.
6. **Contribution bundle too early** (plan :162-164, step 7, Phase C). §17 is "not yet reviewed, build after team release", so the bundle format doesn't exist yet. Step 7 should rewrite the contribute skill for schema 2 only.
7. **Contract table cross-references** (DESIGN.md:1130-1139):
   - Row 2 (manifest exposes per-language status) is step 7, not step 3.
   - Row 3 spans steps 3, 5, 6 and 7.
   - Row 11 has no database step: it is SW-Agent CI work satisfied by step 7.
   - Row 8 says "Database CI compiles", but plan :152-153 allows a developer-machine fallback that isn't a required check, while §20 Q2 says "settle before Phase A". Pick one.
8. **Self-hosted runner fallback** (DESIGN.md:1405). A self-hosted runner with SolidWorks on a public repo that takes fork PRs runs strangers' code on that machine. Rule it out for the database repo, or require maintainer approval. Whether the interop DLLs can be redistributed into public CI needs verification.
9. **Manifest growth** (plan :170-172). Putting gotchas and 455 ledger rows into `manifest.json` roughly doubles a file that AGENTS.md tells standalone agents to read whole. Keep them in separate files, or point AGENTS.md at `lookup.py`.
10. **Phase A gaps:**
    - No acceptance test for `db_entry`, `api_status`, `gotchas_for`, `scripts_list`, `kit_help`, `sw_feature_tree` or `sw_references`.
    - What `db_entry(section:"recipe")` returns on schema-1 entries is undefined (suggest the whole entry).
    - Phase A needs a built-in FTS schema, because v1.0.0 doesn't ship one (§14.2 says the package defines it).
    - Shim behaviour when no bridge is running is unspecified. Claude Code skips a failed server for 15 minutes.
    - DESIGN.md:1141 says "empty Kit", but Phase A builds `Kit.Read`.
11. **DESIGN.md:965** says "Timing log from day one", but the timing log is in Phase B (:1293). Move it to A or reword.
12. **Spike gating** (DESIGN.md:1251). Only E1 and E2 wait for spikes. B also needs spikes 1 and 7, and D needs spikes 4 and 5.
13. **Never tested anywhere:**
    - capped restarts and tray **Retry**
    - `Unresponsive` without a dialog
    - instance pinning and the ranking
    - the elevation diagnosis
    - `sw_cancel` on a read

    Also, Phase B's "preference toggled" test needs a test hook, since `Kit.Prefs` arrives only in D/E1. Note that D and E2 both list the user-busy precheck.
14. **Fallback language** (plan :80 vs DESIGN.md:553 and :1058). The plan falls back to "first other recipe", DESIGN to "Python recipe". 13 entries have no Python. Align them.
15. **Recipe inputs** (plan :81-83). A recipe that can be pasted "unchanged" needs a way to get its inputs, for example `ctx.Params` names that match the snippet's synthesised `targets` and `output` roles. Define it.
16. **Releases mid-migration.** No release should be tagged between steps 2 and 6, or the package mixes formats. Steps 3-6 also need a schema-1 manifest emitted from schema-2 entries; say so, or merge step 7's manifest change into step 3.

## Claims checked and correct
- 98 entries (99 files including the template), 62 Python-only.
- GOTCHAS.md: 116 sections numbered 1-116 with no gaps, 1,486 lines. API-LEDGER.md: 885 lines.
- Three scripts, all `unverified` with `evidence` null. `upgrade-file-version` always calls `CloseDoc` (`finally`, line 104).
- `build_package.py:297`, connect/05 lines 84-86 and 133, and `EFFECTS` in validate.py are as stated.
- The required CI job `validate` is Ubuntu with Python 3.12 and stdlib only.
- No repo links point at GOTCHAS.md anchors, so `GOTCHAS §N` links survive generation.
- SW File Manager doesn't consume `swfm-skills-*.zip` (it appears only in SPEC/10).
- Phase letters are renumbered consistently in DESIGN.md, the plan, README.md and CLAUDE.md; I found no stale reference.

## Verdict
Not ready to merge.

- **DESIGN.md:** the reorder can merge once fixes 9 and 10 are in (journal and restart cap in Phase A; plugin generation in Phase C), the §15 row cross-references are corrected (minor 7), and §7.2 states SW-Agent's own instance ordering (minor 1).
- **The plan:** it needs a revision before it is a build spec. Fix 1, 2, 3, 4, 5, 6, 7 and 8 first, since each would make an agent executing it either corrupt status data or turn CI red. The minor items can be folded into the same pass.