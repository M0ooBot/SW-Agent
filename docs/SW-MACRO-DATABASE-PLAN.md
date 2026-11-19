# SW-Macro-Database restructure plan

Status: **plan**, 2026-11-18. **Superseded by `SPEC/03-phaseC-knowledge-package.md` §3–§9 where they
differ** (2026-11-19): one branch and PR, one entry status plus a C# recipe status (no status per
language), `gotchas.json`, `lookup.py` requires FTS5, `kit.version` 0.1.0. The work happens in the SW-Macro-Database repo
([MoZ200701/SW-Macro-Database](https://github.com/MoZ200701/SW-Macro-Database), public, v1.0.0
released); it is planned here because SW-Agent is now its main consumer. `DESIGN.md` §15 lists
what SW-Agent needs; this document says how the database gets there.

## 1. Why

The database was built for people and for agents reading files directly, with pywin32 as the main
way to run code; its release package was designed for SW File Manager's assistant plan, which was
never built. SW-Agent changes three things:

- **C# is what runs.** Snippets and scripts are early-bound C# against `Kit`. 62 of 98 entries are
  Python-only, and "verified" was earned in Python.
- **Lookups are tools, not file reads.** `db_search`, `db_entry`, `gotchas_for` and `api_status`
  need structured fields.
- **The database grows from use.** The contribution loop (`DESIGN.md` §17) will open one PR per
  suggestion, so each kind of fact needs a home one small PR can touch without conflicts.

## 2. Constraints

- **Status stays true.** CONTRIBUTING calls status load-bearing. No step may claim a language was
  verified unless that language's code was run; where the data is ambiguous, a person decides.
- **Stays useful without SW-Agent.** Someone with pywin32 and no bridge can still read the repo, run
  the Python recipes and use the stand-alone lookup script.
- **CI stays the gate.** `validate` (Ubuntu, Python 3.12, stdlib only) remains the required check
  on `main`, so every format must be readable by stdlib code.
- **The package stays deterministic and reviewable:** byte-identical builds, every file hashed,
  script changes held for review by the installer (`DESIGN.md` §14.1).
- **Links keep working.** `GOTCHAS §N` is cited throughout; the numbers never change.
- **Steps 1–7 are one branch and one PR** (decided 2026-11-19, SPEC/03 §3); each step still leaves
  `validate` green and updates the docs and templates for the files it changes. **No release is tagged
  between steps 2 and 7.**

## 3. Target layout

```
entries/<category>/NN-slug.md      one question each; front matter schema 2 (§4)
entries/<category>/NN-slug.csx     the entry's C# recipe, when it has one (§4)
gotchas/NNN-slug.md                one gotcha each, numbered as today (§5)
api-ledger.json                    the ledger as data (§6)
evidence/<id>.json                 one new verification each (§7)
scripts/<id>/script.json, .csx     packaged scripts (§8)
code/<language>/…                  longer code entries link to; layout unchanged
kit.version                        the Kit version minKit is checked against (0.1.0; the reference assembly arrives with step 8)
skills/…, tools/…                  §10, §11
GOTCHAS.md, API-LEDGER.md          generated for humans, never edited by hand
INDEX.md                           stays hand-curated ("I want to…" rows); validate checks every entry is linked
```

## 4. Entries: front matter schema 2

> **Superseded** by SPEC/03 §4 (2026-11-19): no status per language. Entries keep one `status` with
> `verified_on`, `majors` and `evidence`, plus `recipe_status`/`recipe_evidence` for the C# sidecar;
> `language` only lists the code shown (`csharp-standalone` for today's C#). The text below is the
> earlier design, kept for the record.

The front matter becomes the structured truth. Keys stay **flat** (scalars and `[a, b]` lists), so
the existing stdlib parser in `tools/build_manifest.py` reads them:

```yaml
---
schema: 2
id: sketches-04-dimensions
title: Add dimensions to a sketch
answers: "How do I dimension sketch entities from code?"
keywords: [dimension, AddDimension2, sketch]
api: [IModelDoc2.AddDimension2]
languages: [csharp, python, vba]
csharp_status: verified
csharp_evidence: [2026-11-25-sketches-04-cs-32]
python_status: verified
python_verified_on: "SolidWorks 2024 SP5 (32.5.0)"
python_majors: [32]
vba_status: unverified
superseded_by: null
---
```

(Illustrative values. Front matter carries no inline `#` comments: the stdlib parser would read
them as part of the value.)

- **Keys per language:** `<lang>_status` for every language in `languages` (`csharp`,
  `standalone_csharp`, `python`, `vba`, `vbscript`, …);
  `<lang>_verified_on` (legacy free text) and `<lang>_majors` (parsed revision majors) for
  verifications made before schema 2; `<lang>_evidence` (ids, §7) for verifications made after.
- **`csharp` means a `ctx` + `Kit` recipe and nothing else.** It lives in a sidecar file
  `NN-slug.csx` next to the entry: a script body (`DESIGN.md` §11.2) that CI compiles (§9) and
  an agent can paste into `sw_run_snippet`. **Invariant, checked by `validate`:** `csharp` is in
  `languages` if and only if the sidecar exists. Every C# that exists today (fragments in entries,
  full programs under `code/csharp/`) is `standalone_csharp`, keeps its own status, and is never
  compiled as a recipe.
- **Recipe inputs.** A sidecar recipe reads its inputs only through `ctx.Params`: the role names
  the snippet host synthesises (`targets`, `output`) and the names it declares in a header comment,
  which an agent passes in `sw_run_snippet`'s `params` (`DESIGN.md` §10.4); `validate` checks
  the header. A recipe that only reads declares `effects: read-only` in the header.
- **Majors are lists of integers**; `build_manifest` converts the parsed strings and `validate`
  rejects anything else.
- **Entries with no code** (today `language: n/a` or `any`) use `languages: []` and one
  `status` key for the entry as a whole.
- **Bodies stay free-form.** No fixed sections are imposed (CONTRIBUTING rule 3: do not tidy). The
  C# recipe is the sidecar; `db_entry(section: "recipe")` returns the sidecar when there is one,
  otherwise the whole entry marked "no C# recipe; translation needed" (`DESIGN.md` §10.3).
- **Entry-level status** in the manifest is derived for stand-alone readers: `superseded` when
  `superseded_by` is set; otherwise the best status among the languages (so an unverified new C#
  recipe never hides a verified Python one); otherwise `status` for entries with no code. Each
  language's status is exposed beside it, and SW-Agent reads the C# one.
- `_TEMPLATE.md`, CONTRIBUTING and AGENTS change in the step that changes the format.

## 5. Gotchas: one file each

`GOTCHAS.md` (116 sections numbered 1–116 with no gaps, about 1,500 lines) is split into
`gotchas/NNN-slug.md`, keeping each number:

```yaml
---
id: G22
title: Opening an older file in a newer SolidWorks makes closing it dangerous
always: false
members: [ISldWorks.CloseDoc]
languages: [all]
---
```

- `languages` is one or more of `all`, `csharp`, `pywin32`, `late-bound`.
- The **always-list** is the gotchas with `always: true`, about ten, chosen by review. It has one
  source, these files: the `sw-macro-database` skill renders it, and SW-Agent copies it into its
  own skill when it regenerates the plugin.
- New gotchas take the next free number; a retired one stays as a stub pointing to its replacement.
- The 130 relative links in `GOTCHAS.md` are written from the repo root (`entries/…`); in
  `gotchas/` they become `../entries/…`, and the generator rewrites them back for `GOTCHAS.md`.
  `check_links` covers both.
- The package ships `gotchas/` (for `gotchas_for`) and the generated `GOTCHAS.md` (for stand-alone
  readers).

## 6. API ledger as data

`API-LEDGER.md` has about 456 table rows in 46 sections, one row per **call form** (several
`SelectByID2(…)` rows), columns Member / Status / Purpose (some sections add `On`), no language
column, about 50 free-form status values, and its provenance in one 81-line document preamble
that rows point to by marker text in the Status cell ("dev runs 2026-09-15"). 28 rows say only
"Verified". `api-ledger.json` keeps that shape instead of inventing data:

- `preamble`: the document-level text, verbatim; `sections[]`: title and optional note.
- `rows[]`: `section`, `interface`, `member`, `form` (the call form as written), `purpose`
  (verbatim; most of the knowledge is here), `on` (where the section has it), `status`
  (`verified`, `partly-verified`, `unverified`, `fails`, `absent`), `note` (the original status
  wording when it says more than the enum, for example "Verified for 1 and 4"), `provenance` (the
  marker parsed from the status cell), `languages` (optional; empty when the row does not say),
  `majors` (parsed), `evidence` (new rows only).
- For `fails` and `absent`, `majors` lists where the failure or absence was observed.
- `API-LEDGER.md` is generated with the same preamble, sections, columns and order; step 5
  checks the generated file against the original before the original is deleted.
- Ambiguous rows, including every "Verified" with no version, go on a review list.

## 7. Evidence

**Major means the revision major** everywhere: 32 for SolidWorks 2024, 33 for 2025, 34 for 2026, as
`RevisionNumber` reports and as CONTRIBUTING rule 8 and connect/05 already use. Years are for
display only. `DESIGN.md` §12.4 compares the running revision major with these lists.

- **Legacy verification stays inline:** the free-text `verified_on` plus `majors`
  parsed from it. Majors come only from the **main clause**: "2026 (34.0.0 and 34.1.1) and 2024 SP5
  (32.5.0)" gives 34 and 32, a bare year gives its major. Text that verifies only part of the
  claim on a version ("…also on SolidWorks 2024 SP5", "for the …", a version after a semicolon) and
  text with no observation ("standard across versions", "documented API surface") go on the review
  list; a person decides which majors the whole claim holds for.
- **New verifications** each get one record, `evidence/<id>.json`:

  ```json
  { "id": "2026-11-25-sketches-04-cs-32", "subject": "sketches-04-section-sketch",
    "language": "csharp", "swRevision": "32.5.0", "major": 32, "date": "2026-11-25",
    "method": "smoke", "result": "pass", "scope": "full",
    "observed": "Closed profile of 4 lines on Front Plane; sketch fully defined." }
  ```

  `swRevision` may be null when only the major is known. `method`: `smoke` (`SwAgent.Smoke`),
  `contribution`, `probe`, `manual`. `result`: `pass` or `fail`; `scope`: `full` or `partial`.
- A subject's majors = its parsed legacy majors plus the majors of its passing evidence.
- `validate` checks records from step 3 on: the schema, that every `evidence` (or `recipe_evidence`) id exists,
  that `verified` has a passing `full` record (or legacy majors), and that `observed` holds no
  absolute Windows or WSL path, user name or file name.

## 8. Packaged scripts

- `script.json` keeps an explicit `status`, with the rule that `verified` needs at least one
  passing evidence record. Today's `evidence` (a string or null) becomes an id list, `verified_on`
  is dropped, and `majors` is derived.
- `effects` gains `edits-open-document`, with its parameter-role rules in `validate`; `read-only`
  stays (SW-Agent runs it in its read profile).
- `openTargets` (default false): when true, `validate` fails a script that calls `OpenDoc6`,
  `OpenDoc7`, `LoadFile4`, `CloseDoc` or `QuitDoc` directly (it must use `Kit.Docs`).
  `CloseAllDocuments` stays forbidden for every script, as today. Scripts with `openTargets: false`
  run in SW-Agent's file profile only, so the check does not apply to them yet.
- `split-configurations` and `upgrade-file-version` are ported to `Kit.Docs` in step 9 and then
  set `openTargets` where safe. `convert-step` imports STEP files (`LoadFile4`) into new files and
  has no model targets; it stays as it is (SW-Agent runs it as an export with no open targets).

## 9. Compiling C# in CI

- `kit.version` pins a `Kit` reference-assembly version. CI downloads that version and the
  script-wrapper template from SW-Agent's public release feed (`DESIGN.md` §18).
- A `compile` job wraps every `entries/**/*.csx` and every `scripts/*/script.csx` in the template
  and compiles it against `Kit` and the SolidWorks 2024 interop. It passes with zero recipes.
- Until CI can get the interop DLLs (`DESIGN.md` §20 Q2) the job is `workflow_dispatch` only and
  compiling happens on a developer machine through `tools/compile_recipes`; after that it runs on
  every PR and becomes a required check. A recipe's `recipe_status` may never
  be `verified` without a passing `smoke` evidence record, which proves it compiled. A
  self-hosted runner with SolidWorks is not used for this public repo (fork PRs would run on it).
- `package.json` carries `minKit` = `kit.version`. `kit.version` arrives in step 7 as `0.1.0`, a version
  string only; the v0 `Kit` reference assembly is published with step 8 (SW-Agent Phase D).

## 10. Skills and docs

- **`sw-macro-database`** becomes knowledge only: how to read status and evidence, the always-list,
  and "with SW-Agent's tools available, use `db_*` and `gotchas_for`; without them, read the files
  and run `lookup.py`". Tool-use guidance lives in SW-Agent's skill.
- **`sw-macro-contribute`** is rewritten for schema 2 (sidecar recipes, gotcha files, ledger rows,
  evidence records). Accepting bundles from the bridge waits for the contribution loop's own review
  (`DESIGN.md` §17).
- `CONTRIBUTING.md` and `AGENTS.md` describe SW-Agent as the host, the `ctx` + `Kit` contract
  and schema 2; `AGENTS.md` and `INDEX.md` point stand-alone agents at `lookup.py` rather than
  reading the whole manifest.

## 11. Tools and package

- **`build_manifest.py`** emits manifest schema 2: entries with their status, effective majors and recipe (SPEC/03 §4.4), and `gotchas.json`.
  Gotchas and the ledger stay in their own files (`gotchas/`, `api-ledger.json`), so
  `manifest.json` does not grow.
- **Search:** the package ships `search.sql`: the FTS5 table definition **and** the ranking query
  with its BM25 weights (weights are query arguments, so both travel together). `db_search` and
  `lookup.py` both run it, so they rank the same. `lookup.py` ships at
  `skills/sw-macro-database/lookup.py` in the package and builds its index **in memory** (98 rows),
  so it never writes into an installed, hashed package folder. **FTS5 is required** (python.org Windows
  Python 3.13 and Ubuntu's 3.12 have it, checked 2026-11-19); without it `lookup.py` says so and exits 2.
  Gotcha metadata is read from the generated `gotchas.json` (SPEC/03 §5).
- **`build_package.py`** produces `sw-macro-database-<version>.zip`; `package.json` schema 2
  adds `minKit`. `render_index()` and `release_notes()` (which read manifest keys and compare with
  the previous tag's schema-1 manifest) are updated in the same step, and `validate` runs
  `release_notes` so a broken tag workflow shows up in CI, not at release. The rename also covers `.github/workflows/release.yml` (which hard-codes
  `dist/swfm-skills-$VERSION.zip`), the docstring and CONTRIBUTING "Releases".
- **Generators** for `GOTCHAS.md` and `API-LEDGER.md`; `validate` fails when one is stale.
- **`tools/migrate.py`** does the conversions of §12, writes the review lists, and is deleted
  after step 5.

## 12. Migration steps

Steps 1–7 are one branch and one PR (SPEC/03 §3); each step keeps `validate` green and updates
`_TEMPLATE.md`, CONTRIBUTING and AGENTS for what it changes. Steps 8–10 are a PR each.

| # | Step | Needed by SW-Agent |
|---|---|---|
| 1 | connect/05: add a cross-reference note that SW-Agent's instance ranking is stated in SW-Agent's `DESIGN.md` §7.2 (the entry's two orderings are deliberate and stay). | — |
| 2 | Tooling: a schema-2 reader beside the schema-1 one, the `GOTCHAS.md` and `API-LEDGER.md` generators (not yet switched on), `INDEX.md` link check. No content change. | — |
| 3 | `migrate.py` converts all 98 entries to schema 2 **as SPEC/03 §4** and `validate` becomes schema-2 only in the same step, with the evidence checks of §7. Each entry keeps its one `status` and `verified_on`; `majors` are parsed from the main clause; partial and no-observation claims go on the review list with the most conservative value (SPEC/03 §4.3), and the user flags disagreements. | Phase C |
| 4 | Split `GOTCHAS.md` into `gotchas/`; members tagged from the API names each mentions, languages and `always` set by review; generator switched on. | Phase C |
| 5 | `API-LEDGER.md` → `api-ledger.json` (§6) with its review list; the generated markdown matches the original before it is replaced; generator switched on; `migrate.py` deleted. | Phase C |
| 6 | `script.json` changes: explicit status rule, `evidence` as a list, `verified_on` dropped, `edits-open-document`, `openTargets` and its check. | Phase C |
| 7 | Manifest schema 2, `search.sql`, `lookup.py`, `kit.version` (0.1.0) and `minKit`, `gotchas.json`, package schema 2 and the asset rename (workflow, `render_index`, `release_notes` included); skills rewritten. Release **v2.0.0**. | Phase C |
| 8 | The wrapper template, `tools/compile_recipes` and the `compile` job (`workflow_dispatch` until §20 Q2 is settled; passes with zero recipes). | Phase D |
| 9 | Port `split-configurations` and `upgrade-file-version` to `Kit.Docs`; set `openTargets` where safe. | Phase E2 |
| 10 | Sidecar C# recipes, each with a passing `smoke` record on SolidWorks 2026 (and 2024 before SW-Agent's Phase G), for the entries behind the first `Kit` functions (`Docs`, `Batch`, `Features`, `Select`, `Prefs`). | Phases D–E1 |

After step 10, C# recipes arrive on demand: SW-Agent's monitor flags and, later, the contribution
loop.

## 13. Acceptance

- v2.0.0 satisfies rows 1–6 of `DESIGN.md` §15 (rows 7–10 belong to Phases D–E2), and SW-Agent pins it.
- No status in v2.0.0 claims more than its source text supports (the review lists are
  empty or resolved).
- A fixed set of test questions finds the right entry in the top 5 through both `db_search` and
  `lookup.py`, with the same ranking.
- The stand-alone path still works: the skill and `lookup.py` answer a question with no SW-Agent
  installed, and the Python recipes and `code/` are where they were.
- `GOTCHAS §N` resolves for every N cited in the entries and in SW-Agent's `DESIGN.md`.
- Building the same commit twice on one machine gives a byte-identical package; the published zip's
  files equal a local build's (SPEC/03 §3).

## 14. Open questions

1. **Interop DLLs in CI** (`DESIGN.md` §20 Q2): whether `compile` can be a required check.
2. **The always-list:** which gotchas earn `always: true` (step 4, by review).
3. **The review lists** of steps 3 and 5 need a person who knows what was actually run.
