# SW-Macro-Database restructure plan

Status: **plan**, 2026-11-18. Work happens in the SW-Macro-Database repo
([MoZ200701/SW-Macro-Database](https://github.com/MoZ200701/SW-Macro-Database), public); it is
planned here because SW-Agent is now its main consumer. `DESIGN.md` §15 lists what SW-Agent needs
from it; this document says how the database gets there.

## 1. Why

The database was built for people and for agents reading files directly, with pywin32 as the main
way to run code, and its release package was designed for SW File Manager's assistant plan (never
built). SW-Agent changes three things:

- **C# is what runs.** Snippets and scripts are early-bound C# against `Kit`; 62 of 98 entries are
  Python-only, and "verified" was earned in Python.
- **Lookups are tools, not file reads.** `db_search`, `db_entry`, `gotchas_for` and `api_status`
  need structured fields, not prose to grep.
- **The database grows from use.** The contribution loop (`DESIGN.md` §17) opens one PR per
  suggestion, so each kind of fact needs a home that one small PR can touch without conflicts.

## 2. Constraints

- **Stays useful without SW-Agent.** The repo is public; someone with pywin32 and no bridge must
  still be able to read it, run the Python recipes and use the stand-alone lookup script.
- **CI stays the gate.** `validate` (Ubuntu, Python stdlib) remains the required check on `main`.
- **The package stays deterministic and reviewable:** byte-identical builds, every file hashed,
  script changes held for review by the installer (`DESIGN.md` §14.1).
- **Links keep working.** `GOTCHAS §N` is cited all over the entries and `DESIGN.md`; the
  numbers never change.
- Each migration step is one PR that leaves CI green and the package buildable.

## 3. Target layout

```
entries/<category>/NN-slug.md      one question each; front matter schema 2 (§4)
gotchas/NNN-slug.md                one gotcha each, numbered as today (§5)
api-ledger.json                    one row per API member (§6)
evidence/<id>.json                 one verification each (§7)
scripts/<id>/script.json, .csx     packaged scripts (§8)
code/<language>/…                  longer code an entry links to; unchanged layout
kit.version                        the pinned Kit reference-assembly version (§9)
skills/sw-macro-database/          knowledge skill (§10)
skills/sw-macro-contribute/        contribution skill (§10)
tools/                             build_manifest, validate, build_package, migrate (§11)
GOTCHAS.md, API-LEDGER.md, INDEX.md   generated for humans, never edited by hand
```

`code/` keeps its per-language folders: moving the Python, VBA and VBScript code would break
links for no gain. C# recipes live inside their entries (§4), not under `code/`.

## 4. Entries: front matter schema 2

The front matter becomes the structured truth; the body stays readable markdown.

```yaml
---
schema: 2
id: sketches-04-section-sketch
title: Draw a closed section sketch on a plane
answers: "How do I draw a closed profile on a reference plane from code?"
category: sketches
keywords: [section, profile, closed sketch, InsertSketch]
api: [ISketchManager.CreateLine, IModelDocExtension.SelectByID2]
recipes:
  csharp:
    status: verified            # unverified | partly-verified | verified | superseded
    evidence: [2026-11-25-sketches-04-cs-32.5]
  python:
    status: verified
    evidence: [legacy-sketches-04-py]
superseded_by: null
---
```

- **One recipe per language**, each with its own status and evidence list. `verified_majors` is
  never written by hand: the manifest derives it from the evidence records (§7).
- **Fixed body sections**, in this order: `## What this is for`, `## Recipe (C#)`,
  `## Recipe (Python)` (and any other language present), `## Why it is not obvious`,
  `## What it does not do`, `## Evidence`, `## See also`. `db_entry(section: "recipe")` returns
  the C# recipe when present, else the first other recipe marked "translation needed".
- **A C# recipe is a script body** written against `ScriptContext ctx` and `Kit`, the same wrapper
  as packaged scripts (`DESIGN.md` §11.2), so CI can compile every recipe (§9) and an agent can
  paste it into `sw_run_snippet` unchanged.
- Entry-level `status` in the manifest is derived: the best recipe status, with the C# status
  shown separately.
- `_TEMPLATE.md` is rewritten for schema 2. `validate` accepts schema 1 and 2 during migration
  and only schema 2 afterwards.

## 5. Gotchas: one file each

`GOTCHAS.md` (116 sections, about 1,500 lines) is split into `gotchas/NNN-slug.md`, keeping each
number:

```yaml
---
id: G22
title: Closing a file saved by an older version can ask to rewrite it
always: false
members: [ISldWorks.CloseDoc, IModelDoc2.Save3]
languages: [all]                 # all | csharp | pywin32 | late-bound
entries: [files-03-upgrade-file-version]
---
```

- The **always-list** is the gotchas with `always: true`; target about ten.
- `languages` lets `gotchas_for` drop pywin32-only traps for a C# agent.
- New gotchas take the next free number. Retired ones stay as a stub pointing to their replacement.
- `GOTCHAS.md` is generated from the files in number order, so `GOTCHAS §22` links still land.

## 6. API ledger as data

`API-LEDGER.md` (about 900 lines) becomes `api-ledger.json`: one row per member with interface,
member, status per language, evidence ids and notes. `API-LEDGER.md` is generated from it.
`api_status` reads the JSON; the contribution loop adds or updates rows mechanically.

## 7. Evidence records

Each verification is one file, `evidence/<id>.json`:

```json
{ "id": "2026-11-25-sketches-04-cs-32.5", "subject": "sketches-04-section-sketch",
  "language": "csharp", "swRevision": "32.5.0", "major": 2024, "date": "2026-11-25",
  "method": "smoke", "observed": "Closed profile of 4 lines on Front Plane; sketch fully defined." }
```

- `method`: `smoke` (`SwAgent.Smoke`), `contribution` (the bridge's capture), `probe` (the
  existing probe harness), `manual`, or `legacy` (migrated from today's free-text
  `verified_on`).
- `verified_majors` of a recipe, script or ledger row = the majors of its evidence. The
  "verified on a different major" risk rule (`DESIGN.md` §12.4) reads it from the manifest.
- Records never contain user paths or file names (the contribution capture scrubs them; `validate`
  rejects absolute Windows or WSL paths in `observed`).

## 8. Packaged scripts

- `script.json` drops `status`, `verified_on` and `evidence` in favour of an `evidence` id list
  (status and `verified_majors` derived as for recipes), and gains `openTargets` (default false:
  file profile only, `DESIGN.md` §12.1).
- `effects` gains `edits-open-document`, with its parameter-role rules in `validate`.
- `validate` flags a script that calls `OpenDoc6`, `OpenDoc7`, `CloseDoc` or `CloseAllDocuments`
  directly: scripts open and close through `Kit.Docs`.
- The three current scripts are ported to `Kit.Docs` once `Kit.Docs` exists (SW-Agent Phase D);
  until then they stay file-profile only, which SW-Agent enforces.

## 9. Compiling C# in CI

- `kit.version` pins a `Kit` reference-assembly version. CI downloads that version and the
  script-wrapper template from SW-Agent's public release feed (`DESIGN.md` §18).
- A `compile` job extracts every `## Recipe (C#)` block and every `script.csx`, wraps each in the
  template and compiles it against `Kit` and the SolidWorks 2024 interop. It passes with zero C#
  recipes, so it can land before any recipe is ported.
- How CI gets the interop DLLs is open (`DESIGN.md` §20 Q2). Until settled, `compile` runs on a
  developer machine through `tools/compile_recipes` and is not yet a required check.
- `package.json` carries `minKit`: the highest `Kit` version any recipe or script needs. The
  bridge refuses a package whose `minKit` is newer than its own `Kit`.

## 10. Skills

- **`sw-macro-database`** becomes knowledge only: how to read status and evidence, the always-list,
  and "with SW-Agent's tools available, use `db_*` and `gotchas_for`; without them, read the files
  and run `tools/lookup.py`". Tool-use guidance lives in SW-Agent's own skill.
- **`sw-macro-contribute`** accepts a contribution bundle from the bridge (candidate kind, code,
  evidence, scrubbed context) and writes the matching files: an entry or recipe block, a gotcha
  file, a ledger row, an evidence record. One bundle, one PR.
- `CONTRIBUTING.md` and `AGENTS.md` describe the host as SW-Agent, the `ctx` + `Kit` contract,
  schema 2 and the evidence rules.

## 11. Tools and package

- **`build_manifest.py`** emits manifest schema 2: entries with per-recipe status, derived
  `verified_majors`, api members and tags; gotchas with members, languages and `always`; ledger
  rows; scripts. It also defines the FTS5 schema (`fts-schema.sql`: BM25 over title, answers,
  keywords, api), which consumers build at install; no prebuilt index in the package.
- **`tools/lookup.py`** (stdlib, ships in the package) builds the same index on first use for
  stand-alone agents.
- **`build_package.py`** produces `sw-macro-database-<version>.zip` instead of
  `swfm-skills-<version>.zip`, with `package.json` schema 2 (`minKit`, scripts with hashes as
  today), still deterministic.
- **Generators** for `GOTCHAS.md`, `API-LEDGER.md` and `INDEX.md`; `validate` fails when a
  generated file is stale.
- **`tools/migrate.py`** does the mechanical conversions of §12 and is deleted afterwards.

## 12. Migration steps

Each step is one PR; CI stays green and the package builds after every one.

| # | Step | Needed by SW-Agent |
|---|---|---|
| 1 | Reconcile connect/05's two instance orderings (`DESIGN.md` §15 row 1). | Phase A |
| 2 | Tooling accepts schema 1 and 2; generators for `INDEX.md`; `validate` checks generated files. No content change. | — |
| 3 | `migrate.py` converts all 98 entries to schema 2: `recipes.<language>` from today's `language` and `status`, a `legacy` evidence record per entry from `verified_on`. Free-text `verified_on` that names no revision (for example "a machine carrying SolidWorks 2024, 2025 and 2026") goes on a review list instead of being guessed. | Phase C |
| 4 | Split `GOTCHAS.md` into `gotchas/`; members tagged from the API names each gotcha mentions, languages and `always` set by review; `GOTCHAS.md` generated. | Phase C |
| 5 | `API-LEDGER.md` → `api-ledger.json`; markdown generated. | Phase C |
| 6 | `script.json` schema update, `edits-open-document`, `openTargets`, the direct open/close check. | Phase C |
| 7 | Manifest schema 2, `fts-schema.sql`, `lookup.py`, package schema 2 and the asset rename; skills rewritten (§10). Release **v2.0.0**. | Phase C |
| 8 | `kit.version`, the wrapper template and the `compile` job (passes with zero C# recipes). | Phase D |
| 9 | Port the three scripts to `Kit.Docs`; set `openTargets` where safe. | Phase E2 |
| 10 | C# recipes for the entries behind the first `Kit` functions (`Docs`, `Batch`, `Features`, `Select`, `Prefs`), each with a `smoke` evidence record on SolidWorks 2024. | Phases D–E1 |

After step 10, C# recipes arrive on demand: SW-Agent's monitor flags and the contribution loop.

## 13. Acceptance

- v2.0.0 satisfies every row of `DESIGN.md` §15, and SW-Agent's CI pins it.
- A fixed set of test questions finds the right entry in the top 5 through both `db_search` and
  `lookup.py`.
- The stand-alone path still works: the skill and `lookup.py` answer a question with no SW-Agent
  installed, and the Python recipes are where they were.
- `GOTCHAS §N` links resolve for every N cited in the entries and in SW-Agent's `DESIGN.md`.
- Building the same commit twice gives a byte-identical package.

## 14. Open questions

1. **Interop DLLs in CI** (`DESIGN.md` §20 Q2) decide whether `compile` can be a required check.
2. **The always-list:** which gotchas earn `always: true`. Proposed: settled during step 4 by
   review, about ten.
3. **Entries with unparseable `verified_on`** (step 3): each needs a person to name the revision,
   or the evidence stays `legacy` with no major.
