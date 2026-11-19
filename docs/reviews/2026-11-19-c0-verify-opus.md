# C0 verification: review fixes on SW-Macro-Database PR #8 (v2-restructure)

Verifier: fresh opus subagent, 2026-11-19. Fixes `26ebfc4..9d4aa48` (5a788ea, e16899a, bd784d4, 9d4aa48)
in the worktree `~/repos/SW-Macro-Database-v2`. Checked against the review
(`docs/reviews/2026-11-19-c0-db-review-opus.md`) and SPEC/03 §3–§9 as amended. I did not edit the
branch and did not post anything on the PR.

**Verdict: merge after the user's flags.** All eleven findings are fixed. None of the new problems
blocks the merge. N1 is the one worth a decision before the tag. It is the R3 symptom, which survives
through §12.3's query-time carry. The rest are nits, a test-noise issue (N4) and a spec edit for the
main session (N7).

## Findings

| # | Result | Why |
|---|---|---|
| R1 | FIXED | New `tools/textfile.py`. `assemble` refuses a BOM or invalid UTF-8 in every package file, generated ones included. Every `read_text` is now a problem line: build_manifest, gotchas, evidence, ledger, validate and lookup.py. I put a BOM or bad bytes into 12 different files (code .cs, entry, gotcha, search.sql, lookup.py, script.csx, kit.version, README, api-ledger.json, SKILL.template.md, search-tests.json): each gives a named problem line and no crash. A CRLF entry still validates. |
| R2 | FIXED | `passing_majors` counts `pass` + `full` only. That covers entries (build_manifest:271), recipes (:256) and scripts' package.json majors (build_package:176). CONTRIBUTING :158 and :250 are updated. New tests cover a partial pass and a failed run. |
| R3 | FIXED as prescribed; residual N1 | All six fabricated pairs are re-qualified. Each hand interface is the section where the ledger itself lists the call: `IConfigurationManager.AddConfiguration2` (API-LEDGER.md:219), `IModelDoc2.ShowConfiguration2` (:136), `IAssemblyDoc.AddMate5` (:521), `ISelectionMgr.CreateSelectData` (:426). The IBomFeature lists now take ITableAnnotation / IConfiguration. Invoke and DISPATCH_* are dropped. The provenance nits are fixed. No status or majors changed. Of the 26 rows whose members changed, every `Interface.Member` is either the section's interface, written in the cell, or one of the four hand names: nothing is invented. `migrate.py ledger` regenerates api-ledger.json and review-ledger.md byte-identically. |
| R4 | FIXED | connect-02 is `[32, 34]` in the entry and the manifest. The review row states the parallel with connect-05 and the flag that restores 33. |
| R5 | FIXED | `check_refs(..., not_language="csharp")` for an entry's `evidence`, with a test. |
| R6 | FIXED | Both remedies: `fetch-depth: 0` in ci.yml and `ReleaseNotesTests` against a scratch git repo with a schema-1 manifest. CI is green on 9d4aa48. |
| R7 | FIXED | All nine gaps now have tests (71 unit tests, green on 3.14 and 3.12). The out-of-range major is tested at 100 only, not below 20. |
| R8 | FIXED; nits N5, N6 | search.sql and search-tests.json are read from `--root` when that folder has them. `read_blocks` and `has_code` are ported from `SearchSql.Parse` / `HasCode`. A differential run of both real parsers agrees except at U+001C–U+001F (N5). |
| R9 | FIXED | Key order is enforced. All 98 entries and `entries/_TEMPLATE.md` comply, and a test covers it. Rule 5 names lookup.py, :379 says `api-ledger.json`, G21 is `[pywin32, late-bound]`, and validate enforces the binding order. |
| R10 | FIXED | The `𝐀𝐁c x` vector is added. lookup.py's self-test reads 35 vectors, and C1's `Every_match_vector…` passes on it. |
| R11 | FIXED | The template's values are now plainly placeholders (`category-NN-entry-id, or a script id`, `pass or fail`, …). |

## New problems

- **N1 (minor, R3's symptom survives): bare context names still carry the row's interface at query
  time.** The review prescribed leaving `Mark` bare. Under amended §12.3, though, an unqualified
  member carries the row's `interface` and its On-cell interfaces. The C1 code does this too:
  `KnowledgeRecords.cs:102` and `ApiIdentifiers.Match`.
  - `api_status("IComponent2.Mark")` therefore still returns the `Select4 … with CreateSelectData,
    Mark = 1` row as an interface match, with no "no row names" note. `ISelectionMgr.Mark` behaves
    the same.
  - `ArrayData` / `Inverse` in the three Geometry-interrogation rows carry their On cells
    (`IComponent2`, `ISketch`, `IRefPlane`). So `IComponent2.ArrayData` answers too.
  - `IView.ScaleDecimal` also answers this way, but that pair is real.

  Fix: qualify these from the ledger. `IMathTransform` is named at API-LEDGER.md:476, so
  `IMathTransform.ArrayData` / `.Inverse`. For `Mark`, `ISelectData.Mark`. That is the real SW
  API owner but is not written in the ledger, so the user decides. Otherwise accept and say so in
  the list.
- **N2 (nit):** "Every row these rules or a hand edit touched is listed" is not quite true. Four rows
  changed by the new leading-name rule are missing from "Rows whose members need a look":
  `IGearMateFeatureData.Reverse`, `IDrawingDoc.GetFirstView`, `IView.GetFirstDisplayDimension5` and
  `IView.GetFirstCenterMark`. The rule writes no note for a name that takes the section's interface.
  The values are correct, and §12.3's carry already gave the same answers, so behaviour is unchanged.
- **N3 (nit):** `CreateLine`'s provenance (API-LEDGER.md:384) became "2026-11-14". That date belongs
  to the 3D-sketch sub-claim (34.1.1 / 32.5.0). The main claim, which gives `majors: [34]`, is the
  34.0.0 run. `Insert3DSketch` (:379, same date) is plausible for both clauses. The review list shows
  the value, so the user can flag it.
- **N4 (minor, test noise):** the new `test_repo.RepoCopyTests` copy the *live* repo and assert that
  it validates. Validate also runs these tests, so one content problem in a contributor's tree also
  fails 2–8 unit tests, each with a traceback in validate's output:
  - a README BOM gives 6 problems;
  - a SKILL.template.md BOM gives 11, its own line twice.

  The real problem line still comes first, so this is not wrong, only noisy. Fix: give these tests a
  fixed fixture tree, or skip them when the unmodified copy does not validate. Also dedupe
  validate's final problem list.
- **N5 (nit, parser parity):** I built a console app from C1's own `SearchSql.cs` and `Markdown.cs`
  (net10.0) and ran it with lookup.py's `read_blocks` on 4,212 texts. The texts were the shipped
  file, CRLF/CR variants, format and block-name variants, comments before blocks, empty and
  multi-statement blocks, quoted `;`, 20 whitespace characters, and 4,000 random insertions.
  - Results: 1,963 refused by both, 2,220 accepted by both with identical blocks, and 34 differences.
  - Every difference contains U+001C–U+001F. Python's `str.isspace`/`strip` treat those as
    whitespace, and .NET's `Trim`/`IsWhiteSpace` do not.
  - This is unreachable in a real package. For strict parity, strip with .NET's whitespace set in
    Python, or refuse C0 controls in search.sql.
- **N6 (nit):** `test_lookup.BlockTests` still has only the four old refusals. Nothing tests a
  comment outside a block, an empty block, two statements, or quoting in `has_code`. C1's
  KnowledgePackageTests do have these.
- **N7 (spec, main session's edit):** §8.6 says `--root` defaults to "the script's own folder". The
  builder's note is accurate and works:
  - lookup.py falls back to two folders up (the repo layout) when nothing is beside it;
  - it reads search.sql and search-tests.json from the root when present, else from beside the
    script.

  I checked this from /tmp against the repo, from an extracted package, and with `--root` to a
  package (that package's SQL is used). §8.6 should say this. It should also add "no `status`" to
  the gotcha results (review Q3, still unedited).
- **Observation:** the build now refuses any package file that is not UTF-8 text. That is right for
  §8.3 today, when every file is text. A future binary asset (an image) would need a §8.2/§8.3 change
  first.

## Package and reader

- **Build.**
  - validate is ok on Python 3.14.4 and 3.12.14, and CI is green on 9d4aa48.
  - `dist/sw-macro-database-2.0.0.zip` (sha256 `f9b95e2e…e5a8`) equals a fresh build from the
    worktree. Scratch builds without git are identical under 3.12 and 3.14, differing only in
    `builtFrom`.
  - lookup.py's `--self-test` passes: 35 vectors and 33 questions, on 3.14 and 3.12. Exit 3 for a bad
    root and exit 4 for a bad argument.
- **SW-Agent reader:** **9/9 RealPackageTests pass** against that zip. The zip was copied to
  `C:\SwAgentBuild\phaseC-c1-pkg\c0-9d4aa48\`, not over the zip already in that folder, which
  another verifier may be using. Log: `…\c0-9d4aa48\real.log`.
  - I did not rebuild the mirror. Another verifier was looping `HeldCallTests` on it with
    `--no-build` at the time.
  - The existing build (13:59) is from sources byte-identical to SW-Agent-c1 `7749c14`: an
    `rsync -c` dry run listed nothing, and the newest source is from 13:56. So this is a current
    build, run with `--no-build`.
