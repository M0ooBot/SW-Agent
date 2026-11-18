I found 5 major issues and 12 minor ones, and no blockers. Most of review-r6 is fixed, but three fixes left gaps and the latest commit added new problems. Nothing was edited.

## 1. Status of the review-r6 findings

**Fully resolved:**
- Majors 2, 3, 6, 7, 8 and 10.
- Minors 1–3, 5–9, 11, 12, 14 and 16.

**Mostly resolved, with a gap left:**
- **Blocker 1:** the 7 entries whose only language is C# are not mapped clearly (major A2).
- **Major 4:** text naming several versions overstates what ran on 2024 (major A3).
- **Major 5:** the ledger schema drops the Purpose column and misplaces the provenance (major A4).
- **Major 9:** the Phase A journal now depends on spike 1 and misses dragged-in references (major A5).
- **Minor 4:** gotchas are fine; nothing to fix.
- **Minor 10:** `api_status` on v1.0.0 is not specified (minor B6).
- **Minor 13:** the tray **Retry** button is still never tested (minor B12).
- **Minor 15:** the recipe-input rule conflicts with `sw_run_snippet` (major A1).

## 2. Majors

**A1. C# recipes have no ungated route for reads, and their inputs cannot be passed.** Plan :79-85; DESIGN.md:567, :596, :625-629, :663-665.
- **Problem:**
  - A recipe is a `ctx` + `Kit` body pasted into `sw_run_snippet`.
  - That tool only accepts the effects `edits-open-document`, `modifies-models` or `writes-new-files`, and always goes through the gate.
  - `sw_query` cannot run raw `ISldWorks`, because its allowlist covers only `Kit.Read`.
  - About 16 `reading/` entries (bounding box, mass properties, measurement, mates) are reads. Their C# recipes can only run as gated writes. Per §12.4 rule 2, a file-profile snippet always shows the dialog.
  - The plan lets a recipe declare named inputs in a header, but `sw_run_snippet` has no `params` argument. A recipe that declares extra inputs can't be pasted unchanged.
  - `validate.py:34` still allows the effect `read-only` for scripts. SW-Agent has no profile for it.
- **Failure:** an agent reading a closed part's bounding box either declares a false write effect, or gets a confirmation dialog plus a backup for a read.
- **Fix:** add a read-only effect to `sw_run_snippet` and `sw_run_script`: no slot, no backup, targets opened hidden and read-only, and verification requires an empty snapshot diff. Add a `params` object to `sw_run_snippet`, and state that the synthesised parameter names equal the role names. Plan step 6 should then keep `read-only`. Alternatively, rule that read recipes are `sw_query` bodies, which only become possible once `Kit.Read` covers them.

**A2. The mapping for entries whose only language is C# is still ambiguous, and nothing enforces it.** Plan :65-82 and :221.
- **Problem:**
  - Step 3 says "per-language keys from today's `language` list" and "status is copied only to a single-language entry".
  - Seven entries are C#-only: connect-03, files-03 and reading-01/02/03/08/09.
  - Read literally, reading-09 (`[csharp]`, verified) gets `csharp_status: verified`, which is the r6 blocker again. The same row also says existing C# goes to `standalone_csharp` via the review list.
  - The example lists `standalone_csharp_status` while `languages` does not contain `standalone_csharp`. That contradicts :76 ("`<lang>_status` for every language in `languages`").
- **Fix:** map today's `csharp` to `standalone_csharp` mechanically, in `languages` as well. Add a `validate` invariant: `csharp` is in `languages` if and only if `NN-slug.csx` exists.

**A3. Reading several majors from one text overstates what ran on 2024.** Plan :140-142.
- **Problem:** "A text naming several versions gives several majors". But many texts name a second version for only part of the claim:
  - assemblies-02: "failing mates, deleting and renaming also on SolidWorks 2024 SP5"
  - assemblies-04, assemblies-06 and documents-02: similar partial "also on" clauses
  - assemblies-05: the reverse, 2026 for part of the claim
- **Failure:** these get majors [34, 32]. On the test target (32), `db_search` reports a full verification that only part of the claim has. That breaks §13 ("no status claims more than its source text supports") and contract row 1.
- **Fix:** take majors only from the main clause. Send any text with "also on", "for the …", or a semicolon-qualified version to the review list.

**A4. The ledger schema drops the Purpose column and puts the provenance in the wrong place.** Plan :120-130.
- **Lost column:** every one of the 456 table rows I counted (r6 counted 455) has a `Purpose` column holding most of the knowledge, for example "Failed every STEP file with 2097152". The 32 rows in the "Geometry interrogation"-style sections also have an `On` column. The plan's `rows[]` has neither. A generated API-LEDGER.md would silently lose them; the staleness check can't catch that, because the generator becomes the source.
- **Provenance:** it is not in per-section preambles. Only 2 of the 46 sections have any prose. The provenance sits in one 81-line document preamble (API-LEDGER.md:1-81), and rows point to it by marker text in the Status cell ("dev runs 2026-09-15", "tier 7/8 2026-11-13/14").
- **Unversioned rows:** 28 rows say just "Verified" with no version.
- **Fix:** add `purpose` and `on` to `rows[]`. Make `header` a document-level preamble plus optional section notes. Parse the `provenance` marker from the status cell. Put version-less "Verified" rows on the review list explicitly.

**A5. Phase A's journal acceptance depends on spike 1 and on recovery steps Phase A does not have.** DESIGN.md:1260-1263, :1291-1292, :1253-1254, :1226; §7.4 step 3 (:333-338); §8.3 (:413-414).
- **Problem:** Phase A requires "killing the worker during a hidden open leaves `DocumentVisible` restored and no hidden document after replay". That depends on three things Phase A doesn't have:
  - **Spike 1's answer.** Can a new client close a document the dead client still referenced? `HiddenDoc.cs:71-72` says SolidWorks won't. Yet the text lists spike 1 only for B.
  - **§7.4 step 3, waiting for SolidWorks to answer**, which is in Phase B. The killed `OpenDoc6` keeps running inside SolidWorks. A replay that runs at once finds nothing to close, then the open completes and leaves the document hidden.
  - **A record of the dragged-in references.** The journal entry names only the document. `HiddenDoc` closes everything new against its `openBefore` set (HiddenDoc.cs:54-55, :141-151).
- **Failure:** the Phase A test fails, or passes on a single part and fails on an assembly.
- **Fix:**
  - Put "A needs spike 1" in the Alongside paragraph.
  - Bring §7.4 step 3 into Phase A.
  - Journal the set of documents open before each hidden open, so replay closes every new invisible document that no visible one references.
  - Let the acceptance test accept the spike 1 fallback (`left_open`).

## 3. Minors

1. **Plan step 8 (:226) vs §9 (:177-179):** step 8 adds "the `compile` job", while §9 runs compile on a developer machine until CI can get the interop DLLs. Taken literally, a job that can't get the DLLs shows red on every PR. Say the job is added only once §20 Q2 is settled, or is `workflow_dispatch` only until then.
2. **Step 7 and the release workflow:** `release_notes()` (build_package.py:330-374) and `render_index()` (:119-130) read `e["status"]`, `category`, `path` and `answers` from the manifest. `validate` builds the package but never runs `release_notes`. A schema-2 manifest that renames these keys passes CI, then fails the v2.0.0 tag workflow, which also compares against the v1.0.0 schema-1 manifest. Step 7 should update both functions and have `validate` run `release_notes`.
3. **`minKit` at v2.0.0:** step 7 adds `minKit`, but `kit.version` only arrives in step 8. Its value is undefined. Set it to the v0 Kit, or define `minKit = kit.version` and move that file into step 7.
4. **Where `lookup.py` ships** (plan :186-187, :200-204): the package has no `tools/`; it ships `skills/sw-macro-database/…` and `scripts/`. "Run `tools/lookup.py`" won't resolve from an installed skill. Give its packaged path. Also have it build the index in memory: it is 98 rows, and a file written into SW-Agent's hashed `skills\<version>\` folder would be an unlisted file.
5. **Evidence validation has no step:** no step adds the evidence record schema check (`<lang>_evidence` ids exist, `verified` needs a passing record, no paths in `observed`). Assign it to step 2 or 3. Also `script.json` already has an `evidence` key as a string or null (validate.py:184-191). Step 6 should say it becomes a list and `verified_on` is dropped.
6. **`api_status` and `db_search` on v1.0.0** (DESIGN.md:1276-1278, :554): Phase A must parse the API-LEDGER.md tables, and v1 has no per-language status. Say so, as was done for `db_entry`.
7. **Two copies of the always-list:** §14.4 (:1096-1097) puts it in the `sw-agent` skill body, which ships with the bridge. Plan §10 and §14.2 put it in the package's `sw-macro-database` skill. Fill one from the package when the plugin is regenerated, or keep it in one place.
8. **Stale script references:** DESIGN.md:642-644 and :734-736 say all three scripts stay file-profile until ported (§15). §15 row 8 now ports only two, and convert-step (plan :168-169) waits for a `Kit.Docs.Import` that §11.3 doesn't list. Also split-configurations and convert-step are `writes-new-files`, which is the export profile (:709), not the file profile (:732, an older inconsistency).
9. **Phase D uses `SwAgent.Smoke` (:1344, plan :152), but no phase builds it** or its evidence-record output. Add it to Phase D's scope.
10. **Plan examples:**
    - The inline `# …` comments at :65, :71 and :106 are not parsed by `parse_frontmatter`: `csharp_status` becomes "verified # the ctx…", which fails the enum check, and `[all] # …` is no longer a list. CONTRIBUTING.md:167-169 already has this problem.
    - `python_majors: [32]` parses as the string `'32'`.
    - The G22 title doesn't match GOTCHAS §22 ("Opening an older file in a newer SolidWorks makes closing it dangerous").
    - Sketches-04's real id is `sketches-04-dimensions`.
11. **Derived entry status** (plan :91-92): once an unverified `.csx` lands, a Python-verified entry's entry-level status flips to unverified for stand-alone readers. `superseded` (CONTRIBUTING rule 10) and `superseded_by` are not part of the rule. State the precedence. INDEX.md:3-4 still sends agents to `manifest.json`.
12. **Shim and plugin wording, and testing:**
    - Phase A shim (:1266-1269): if it answers with no bridge and connects later, say whether it retries the pipe on each call. Otherwise "a bridge restart needs `/mcp` → reconnect" is unclear.
    - "Claude Code skips a failed server for 15 minutes" needs verification. The design holds either way.
    - Phase C (:1327-1329): after an automatic 24-hour package update, nothing runs `claude plugin update` until the dev script is rerun. Say the acceptance includes that rerun.
    - The tray **Retry** button is still never tested.

## 4. Claims I checked and found correct

- **Entries:** 98 entries, 62 Python-only, 19 with several languages, 5 `n/a`/`any`, 12 with C# (7 C#-only).
- **GOTCHAS.md:** 116 gotchas, 1,486 lines, 130 relative links. No links to `GOTCHAS.md#` anchors.
- **Ledger:** 46 sections.
- **INDEX.md:** links every entry, so the step-2 check stays green.
- **Parser:** `parse_frontmatter` handles the flat keys and `[]`.
- **Sidecars:** `.csx` files under `entries/` are packaged by `_tree` and ignored by the manifest and link checks.
- **Asset name:** `swfm-skills` appears in exactly the three places the plan names.
- **Script calls:** `OpenDoc6`, `LoadFile4` and `CloseDoc` appear in the scripts as stated.
- **connect/05:** has both orderings (lines 84-86 and 133). CONTRIBUTING rule 8 uses majors 32/33/34.
- **SW File Manager:** references the interop by `HintPath` into `api\redist`.
- **Docs:** README.md and CLAUDE.md have no stale phase references.

## Verdict

Not ready to merge yet, but close. Majors A1–A5 are all short text edits, and the minors can go in the same pass. A1 and A5 change DESIGN.md (the snippet effect and parameters; Phase A's spike dependency and replay); A2–A4 change the plan's steps 3 and 5. After that the branch can merge to main.