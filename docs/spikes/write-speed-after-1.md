# Write speed after the first round of changes: e100b571 against 722f08ed

## Read this first: what these figures can and cannot say

**This set is about seven times lighter than real writes, so it says nothing about whether the 3 s / 10 s target is met.** The old
build gives 2.4 / 11.0 on it; real everyday writes took 16.8 / 65.9 (docs/spikes/write-real-gap.md): real scripts do more, models
are far larger, and real sessions hold unsaved documents and many visible windows. The set compares two builds on the same
writes, nothing more. The 9 % of real writes it does not run are mostly slow ones, so its p90 is also too kind.

The stored baseline (docs/spikes/write-speed-baseline.*) was measured while `explorer.exe` used about 3 cores (a fault, fixed
by restarting it at 04:45:47 on 12-25). **Do not compare these runs with it.** Every comparison here is between the two builds
alternating, round by round, in one SolidWorks session under the same conditions.

## What was compared

- **Old:** 722f08ed. **New:** e100b571 (timing, guidance, unrestricted and checked changes). Both built by
  `write-speed-bench.py install` from a fresh export of the commit, as Debug test instances; the hashes of the installed bridge,
  host and Kit are in each result file. SolidWorks 2026 SP0, Auto mode, a disposable session, fixtures of its own per build.
- The drawing-open fix (2a0042e6 on write-speed) is **not** in the tested code.
- Times are seconds, median / p90, as the client sees them. Added = total less the Acting to Verifying phase.
- 07:31 to 08:59 on 12-25, nothing else of ours building, testing or using SolidWorks. Five measured rounds per write, build
  and document count, no warm-up rounds, no failed write, no sample overlapped by a build. A change is called only when all five
  paired rounds move the same way by more than 0.2 s and 5 %; anything else is "within noise".
- Files: write-speed-after-1-old.json and -new.json (compare them with `write-speed-bench.py compare`).

## Result, weighted everyday writes

| Documents open | Total old → new | Added old → new | Verdict |
|---|---|---|---|
| 1 | 1.5 / 9.3 → 1.5 / 8.0 | 0.3 / 8.1 → 0.2 / 5.8 | within noise |
| 15 | 3.5 / 25.0 → 2.9 / 23.4 | 1.9 / 19.1 → 1.4 / 16.0 | faster |
| 50 | 7.0 / 35.3 → 5.3 / 33.7 | 4.9 / 33.3 → 3.1 / 31.4 | faster |
| all | 2.4 / 11.0 → 2.0 / 10.6 | 1.7 / 9.9 → 1.3 / 10.0 | faster (median) |

Weights are by kind and document count (tools/classify-real-writes.py); 90.7 % of real everyday writes are covered. Not run:
suppression at 1 and 50 documents, loaded-part dimension, assembly edit and inspect at 1, first save and new part at 50. The p90
did not move by more than the spread between writes: it is set by checked writes, which gained least in proportion.

**Faster:** every unrestricted write at 15 and 50 documents (0.3 to 1.8 s); checked first save (1 and 15: 9.3 → 8.1,
37.2 → 33.2), STEP export (1 and 15: 9.2 → 8.3, 24.4 → 22.9) and part dimension (1, 15, 50: 8.8 → 6.8, 19.0 → 15.9,
39.5 → 36.5). **Within noise:** component suppression at 15 (82.8 → 83.5), loaded-part dimension at 15 (9.7 → 10.2), new part,
loft, the 12-file batch, the unrestricted writes at 1 document, and STEP export's total at 50 (57.9 → 54.0; its added time did
improve). **No write became slower** beyond the limit. Two are close to it: new part at 15 was slower in all five rounds by about 2 % (16.8 →
17.1), under the 5 % limit; loaded-part dimension at 50 is only just over it (5 % faster).

### Per write

"Slower" or "faster" by the rule above; b-many-files is the batch and h-loft the loft, neither in the weighted figures.

| Docs | Write | Total median | Total p90 | Range before | Range after | Total | Added median | Added p90 | Added |
|---|---|---|---|---|---|---|---|---|---|
| 1 | c-create-part | 3.8 → 3.7 | 3.8 → 3.9 | 3.6 to 3.9 | 3.7 to 3.9 | within noise | 1.5 → 1.4 | 1.5 → 1.5 | within noise |
| 1 | c-export-step | 9.2 → 8.3 | 10.9 → 8.5 | 8.6 to 11.0 | 7.8 to 8.6 | faster | 5.5 → 4.6 | 6.4 → 4.7 | faster |
| 1 | c-first-save | 9.3 → 8.1 | 10.4 → 8.4 | 9.2 to 10.7 | 8.0 to 8.4 | faster | 8.1 → 6.9 | 9.2 → 7.3 | faster |
| 1 | c-part-dimension | 8.8 → 6.8 | 9.8 → 7.1 | 7.5 to 9.8 | 5.9 to 7.1 | faster | 8.7 → 6.6 | 9.6 → 6.9 | faster |
| 1 | h-loft | 4.2 → 4.1 | 4.2 → 4.2 | 4.0 to 4.2 | 4.1 to 4.2 | within noise | 1.5 → 1.4 | 1.5 → 1.5 | within noise |
| 1 | u-drawing-edit-pdf | 1.5 → 1.5 | 1.6 → 1.5 | 1.4 to 1.6 | 1.5 to 1.5 | within noise | 0.1 → 0.1 | 0.1 → 0.1 | within noise |
| 1 | u-open-read-close | 2.0 → 1.9 | 2.0 → 2.0 | 2.0 to 2.0 | 1.9 to 2.0 | within noise | 0.3 → 0.3 | 0.3 → 0.3 | within noise |
| 1 | u-part-edit-save | 0.9 → 0.9 | 1.0 → 1.0 | 0.9 to 1.0 | 0.8 to 1.0 | within noise | 0.3 → 0.3 | 0.3 → 0.3 | within noise |
| 15 | b-many-files | 23.6 → 23.0 | 23.9 → 23.5 | 22.7 to 24.0 | 22.7 to 23.7 | within noise | 1.6 → 1.1 | 1.7 → 1.1 | faster |
| 15 | c-assembly-suppress | 82.8 → 83.5 | 84.7 → 86.1 | 82.1 to 84.7 | 82.8 to 87.8 | within noise | 79.6 → 80.6 | 81.7 → 83.2 | within noise |
| 15 | c-create-part | 16.8 → 17.1 | 16.9 → 17.2 | 16.5 to 16.9 | 16.8 to 17.2 | within noise | 10.2 → 10.3 | 10.3 → 10.4 | within noise |
| 15 | c-export-step | 24.4 → 22.9 | 24.8 → 23.3 | 23.7 to 25.0 | 22.5 to 23.4 | faster | 14.5 → 13.0 | 14.6 → 13.3 | faster |
| 15 | c-first-save | 37.2 → 33.2 | 37.4 → 33.7 | 36.1 to 37.4 | 31.5 to 33.9 | faster | 34.0 → 30.0 | 34.5 → 30.6 | faster |
| 15 | c-loaded-part-dimension | 9.7 → 10.2 | 10.5 → 10.6 | 9.6 to 10.8 | 9.8 to 10.6 | within noise | 9.6 → 10.1 | 10.4 → 10.5 | within noise |
| 15 | c-part-dimension | 19.0 → 15.9 | 19.2 → 16.2 | 18.8 to 19.2 | 15.8 to 16.2 | faster | 18.9 → 15.7 | 19.0 → 16.0 | faster |
| 15 | u-assembly-edit-save | 3.3 → 2.7 | 3.4 → 2.8 | 3.2 to 3.5 | 2.6 to 2.9 | faster | 1.9 → 1.4 | 2.0 → 1.4 | faster |
| 15 | u-assembly-inspect | 2.4 → 1.8 | 2.4 → 1.9 | 2.3 to 2.4 | 1.7 to 2.0 | faster | 1.9 → 1.3 | 1.9 → 1.4 | faster |
| 15 | u-drawing-edit-pdf | 3.5 → 3.0 | 3.5 → 3.1 | 3.4 to 3.5 | 2.9 to 3.1 | faster | 1.6 → 1.1 | 1.6 → 1.2 | faster |
| 15 | u-open-read-close | 3.7 → 3.4 | 4.0 → 3.4 | 3.6 to 4.1 | 3.3 to 3.5 | faster | 1.9 → 1.5 | 2.1 → 1.6 | faster |
| 15 | u-part-edit-save | 2.3 → 1.8 | 2.4 → 1.9 | 2.3 to 2.4 | 1.7 to 1.9 | faster | 1.6 → 1.1 | 1.7 → 1.1 | faster |
| 50 | c-export-step | 57.9 → 54.0 | 59.1 → 56.7 | 54.4 to 59.8 | 53.1 to 57.5 | within noise | 35.7 → 32.0 | 36.3 → 33.7 | faster |
| 50 | c-loaded-part-dimension | 32.1 → 30.2 | 34.2 → 32.6 | 30.7 to 35.3 | 28.1 to 33.7 | faster | 32.0 → 30.1 | 34.0 → 32.5 | faster |
| 50 | c-part-dimension | 39.5 → 36.5 | 42.0 → 38.7 | 39.3 to 43.6 | 36.1 to 39.5 | faster | 39.3 → 36.3 | 41.8 → 38.5 | faster |
| 50 | u-assembly-edit-save | 8.3 → 6.5 | 8.4 → 6.6 | 8.0 to 8.4 | 6.1 to 6.6 | faster | 5.0 → 3.3 | 5.3 → 3.4 | faster |
| 50 | u-assembly-inspect | 5.7 → 4.1 | 6.0 → 4.2 | 5.4 to 6.1 | 4.0 to 4.3 | faster | 4.8 → 3.1 | 5.0 → 3.2 | faster |
| 50 | u-drawing-edit-pdf | 7.1 → 5.3 | 7.2 → 5.5 | 6.8 to 7.3 | 5.3 to 5.6 | faster | 4.4 → 2.8 | 4.7 → 3.0 | faster |
| 50 | u-open-read-close | 6.9 → 5.3 | 7.0 → 5.4 | 6.7 to 7.0 | 5.0 to 5.4 | faster | 4.9 → 3.3 | 5.0 → 3.4 | faster |
| 50 | u-part-edit-save | 5.4 → 3.7 | 5.8 → 3.9 | 5.0 to 5.8 | 3.6 to 3.9 | faster | 4.6 → 2.8 | 4.9 → 3.0 | faster |

| Docs | Weighted, over the writes both ran | Median | p90 | Change by rounds |
|---|---|---|---|---|
| 1 | **everyday, weighted, total** | 1.5 → 1.5 | 9.3 → 8.0 | within noise |
| 1 | **everyday, weighted, added** | 0.3 → 0.2 | 8.1 → 5.8 | within noise |
| 15 | **everyday, weighted, total** | 3.5 → 2.9 | 25.0 → 23.4 | faster |
| 15 | **everyday, weighted, added** | 1.9 → 1.4 | 19.1 → 16.0 | faster |
| 50 | **everyday, weighted, total** | 7.0 → 5.3 | 35.3 → 33.7 | faster |
| 50 | **everyday, weighted, added** | 4.9 → 3.1 | 33.3 → 31.4 | faster |
| all | **everyday, weighted, total** | 2.4 → 2.0 | 11.0 → 10.6 | faster |
| all | **everyday, weighted, added** | 1.7 → 1.3 | 9.9 → 10.0 | faster |

## Before and after the Explorer restart

The first alternating run (01:15 to 04:46, 1 and 15 documents) was measured with the extra load, parts of it also under CFD
solves. **Round 2 at both document counts (03:25 to 04:03) ran under a solve and is dropped from the table below**; that leaves
too few rounds for a verdict. The weighted figures agree in direction with the later run:

| Docs | Weighted, over the writes both ran | Median | p90 | Change by rounds |
|---|---|---|---|---|
| 1 | **everyday, weighted, total** | 1.7 → 1.9 | 9.4 → 8.6 | too few runs |
| 1 | **everyday, weighted, added** | 0.3 → 0.2 | 7.9 → 7.0 | too few runs |
| 15 | **everyday, weighted, total** | 3.2 → 2.5 | 25.2 → 23.2 | too few runs |
| 15 | **everyday, weighted, added** | 1.9 → 1.3 | 19.5 → 15.3 | too few runs |
| all | **everyday, weighted, total** | 2.3 → 2.5 | 10.9 → 10.6 | too few runs |
| all | **everyday, weighted, added** | 1.6 → 1.1 | 10.8 → 10.3 | too few runs |

No figure combining the two periods is given: they were measured under different load. The after-restart run above is the one to
read. Files: write-speed-after-1-before-boundary-*.json (they still hold round 2; `compare --overlap 03:19-04:03` drops it). Two
of the new build's samples there overlapped a build.

A second run (05:09 to 06:16) overlapped CFD solves and test runs and was stopped for a CFD gap; it is superseded and not used.

## Same results

All 140 paired writes (same write, document count and round) have the same receipt on both builds: outcome, route, recovery
level, verification level and guarantee, skipped comparisons, waivers, saved files and the script's returned values (masses,
counts, dimensions). The files left behind measured the same in all 15 rounds that save parts or export: bodies, faces, features
and volume of the edited and the first-saved part, and the face count of the STEP file. PDF sizes differ by under 100 bytes.
Drawing geometry was not measured.

## Call timing changes no result and no time

The new build with and without `script-call-timing.off`, five alternating rounds, five writes at 15 documents (25 pairs, all
succeeded). Receipts are the same but for the 17th digit of one mass and the size of the PDF. The worker log shows the scripts ran
"Off" in one and "Timed" in the other. Phases add up in both.

| Docs | Write | Total median | Total p90 | Range before | Range after | Total | Added median | Added p90 | Added |
|---|---|---|---|---|---|---|---|---|---|
| 15 | c-export-step | 21.6 → 21.4 | 21.8 → 21.4 | 21.4 to 21.8 | 21.2 to 21.5 | within noise | 12.3 → 12.2 | 12.5 → 12.4 | within noise |
| 15 | c-part-dimension | 15.0 → 15.1 | 15.3 → 15.2 | 14.8 to 15.5 | 14.7 to 15.2 | within noise | 14.8 → 15.0 | 15.2 → 15.1 | within noise |
| 15 | u-assembly-inspect | 1.6 → 1.7 | 1.7 → 1.8 | 1.6 to 1.7 | 1.6 to 1.9 | within noise | 1.2 → 1.2 | 1.3 → 1.3 | within noise |
| 15 | u-drawing-edit-pdf | 2.5 → 2.6 | 2.8 → 2.8 | 2.5 to 2.8 | 2.5 to 3.0 | within noise | 1.1 → 1.1 | 1.2 → 1.2 | within noise |
| 15 | u-part-edit-save | 1.7 → 1.8 | 1.9 → 1.8 | 1.6 to 1.9 | 1.6 to 1.9 | within noise | 1.1 → 1.1 | 1.2 → 1.2 | within noise |



## Where the time goes (new build)

Phases add up: in all 280 worker jobs of the 140 samples, the phases sum to the job's worker time exactly (0 ms difference).
Time outside the worker is 0.04 to 0.09 s. Medians of five; "pre:" is the preflight job.

### Checked writes (the slow ones)

| Write, documents | Wall | Largest phases, s | Costliest script call | Unattributed |
|---|---|---|---|---|
| suppress component, 15 | 83.5 | pre:preflight 6.6, backup 6.3, reopenedCopy 6.1, recheck 5.9, snapshot 6.7, snapshotDiff 2.2 | SetSuppression2 0.3 | **48.7 (58 %)** |
| first save, 15 | 33.2 | reopenedCopy 8.1, snapshotDiff 5.9, backup 5.1, pre:preflight 2.6, recheck 2.5, snapshot 2.3 | Kit.Docs.FirstSaveOpenPart 3.0 | 5.1 (15 %) |
| first save, 1 | 8.1 | reopenedCopy 2.1, backup 1.7 | Kit.Docs.FirstSaveOpenPart 1.2 | 1.4 (17 %) |
| STEP export, 50 | 54.0 | snapshotDiff 30.6 (two), snapshot 7.5, reopenedCopy 5.2, backup 3.7 | Kit.Docs.Export 2.0 | 0.15 (0 %) |
| STEP export, 15 | 22.9 | snapshotDiff 8.9 (two), reopenedCopy 4.5, backup 2.7, snapshot 2.2 | Kit.Docs.Export 1.9 | 0.1 (0 %) |
| STEP export, 1 | 8.3 | reopenedCopy 3.1, backup 2.4, snippet/save 1.7 | Kit.Docs.Export 1.7 | 0.07 (1 %) |
| part dimension, 50 | 36.5 | snapshotDiff 16.9, snapshot 7.5, backup 4.0, pre:preflight 2.6, reopenedCopy 2.6, recheck 2.4 | none | 0.12 (0 %) |
| part dimension, 15 | 15.9 | snapshotDiff 4.7, backup 3.3, snapshot 2.2, reopenedCopy 1.9 | none | 0.07 (0 %) |
| part dimension, 1 | 6.8 | backup 2.5, reopenedCopy 1.4, recheck 1.2, pre:preflight 1.0 | none | 0.06 (1 %) |
| loaded-part dimension, 50 | 30.2 | snapshotDiff 18.0, snapshot 7.2, pre:preflight 2.0, recheck 1.6 | none | 1.2 (4 %) |
| new part, 15 | 17.1 | snapshotDiff 9.1, ownership 3.0, snapshot 2.2, beforeSnippet 1.7 | CreateCornerRectangle 0.4 | 0.17 (1 %) |

What this says to cut next:

1. **Reading the whole session after and before the script** (`snapshotDiff`, `snapshot`) is the largest cost of checked writes
   with documents open: 38 of 54 s for an export and 24 of 37 s for a dimension change at 50 documents. It grows with the
   documents, not with the edit.
2. **The live assembly edit route is mostly uninstrumented:** 58 % of a suppression is unattributed. It needs phases before it
   can be cut.
3. **reopenedCopy and backup** are what remains at one document (about 4 of 7 to 8 s).
4. The scripts' own SolidWorks calls are 0.3 to 3 s of these writes.

### Unrestricted writes at 50 documents

| Write | Wall | Script (snippet) | Our phases, s | Costliest calls |
|---|---|---|---|---|
| assembly edit and save | 6.5 | 3.1 | snapshotDiff 1.0, pre:preflight 0.6, snapshot 0.6, backup 0.5, recheck 0.5 | ForceRebuild3 1.8, Save3 0.6, SetSuppression2 0.5 |
| drawing edit and PDF | 5.3 | 2.3 | snapshotDiff 1.1, snapshot 0.5, pre:preflight 0.5, recheck 0.5 | OpenDoc6 1.0, Save3 0.5, SaveAs3 0.4 |
| open, read, close | 5.3 | 1.8 | snapshotDiff 1.1, snapshot 0.5, backup 0.5, pre:preflight 0.5, recheck 0.4 | OpenDoc6 1.3, CloseDoc 0.5 |
| assembly inspect | 4.1 | 0.9 | snapshotDiff 0.9, snapshot 0.5, backup 0.5, pre:preflight 0.5, recheck 0.5 | get_Transform2 0.1 (60 calls) |
| part edit and save | 3.7 | 0.6 | snapshotDiff 1.0, snapshot 0.5, recheck 0.5, pre:preflight 0.5 | SetSuppression2 0.1 |

Unattributed is 1 to 2 % on every unrestricted write. About 3 s of each is SW-Agent in those five phases, reading the 50 documents before and after.

## The three refusals, with minimal reproductions (not fixed)

All reproduced on e100b571 with generated files (an assembly of three parts, six occurrences, two of them mated; a plate with
separately cut holes), in Auto mode.

1. **First save while an unrelated assembly is open.** Open the assembly; create a part (`agent-v1`, `newDocument: "part"`); run
   `Kit.Docs.FirstSaveOpenPart` for it (`writes-new-files`, target `doc:<title>`, an output folder). Refused, not overridable:
   `preflight_failed`, "Write preflight could not establish ownership: SolidWorks PID <n>: '...\asm-5.SLDASM': suppressed,
   lightweight or other indirect ownership was not inspected."
2. **A part with a suppressed feature.** Open a part, suppress `Cut-Extrude1`, then change a depth with a checked
   `edits-open-document` write targeting the part. `preflight_failed`: "The live replay profile cannot verify suppressed feature
   'Cut-Extrude1'."
3. **Suppressing a mated component.** Open the assembly; a checked `edits-open-document` write targeting it that calls
   `SetSuppression2(0)` on a component with a coincident mate. On a freshly opened assembly the first attempt stops with
   `preflight_failed` "The live assembly update stamp changed during checkpoint capture (117 to 118)."; the next fails with
   `verify_failed` **"Mate 'Coincident1' returned an unresolved endpoint."** A third attempt is refused at preflight with the same
   text, because the component is left suppressed.

Also reproduced: with a drawing open, any further unrestricted write fails preflight with "JSON deserialization for type
'SwAgent.Core.Ipc.AgentDocumentState' was missing required properties including: 'configuration'." (fixed on write-speed after
e100b571).

## EndToEnd suite on e100b571

SolidWorks closed. First full run: 25 of 26 passed; failed
`KnowledgeUpdateTests.Review_window_uses_UIA_patterns_and_never_activates`: "Assert.True() Failure, Expected: True, Actual: False"
at KnowledgeUpdateTests.cs:137 (the Install button was not enabled right after the review was reloaded). The test alone passed,
and a second full run passed 26 of 26 with none skipped. A race in the test or the window; not looked into further.

## The realistic set (written, not run)

`write-speed-bench.py` has a second set, `--set real`, from section 4 of write-real-gap.md. **It has never been compiled or run
in SolidWorks** and backs nothing until the old build gives about 16.8 / 66 on it within a quarter (the tool prints that verdict).

- **Fixtures**, built once by `real-fixtures` into C:\SwAgentBench\real-fixtures and removed with `real-fixtures --delete`: two
  parts of about 350 MB (90 cut features, configurations added until the size is reached); 32 parts of about 15 MB; 48 small
  parts; an assembly of 80 occurrences with a drawing (four views, parts list, balloons); assemblies with 10 and 33 documents.
  About 1.2 GB, twice with the working copy that is restored before each build's turn. The command refuses with under 40 GB free
  on C: (room also for each instance's retained backups); 725 GB were free on 12-25.
- **Guidance-style work** (`Kit.Docs.ReadModel`, one walk, `EditRebuild3`) in place of the dump and open-and-read writes runs for
  an instance named `<name>:guided` and is reported apart. It is not the same work: it reads less the second time. The old build
  cannot compile it.
- **Expected time:** a guess, since the large sizes have never been generated: about 10 minutes per round and build once the
  fixtures exist.
- **Missing from section 4:** the batch over 20 drawings and the one extension job, both meant to be reported apart. The big part
  has a single body.
- **Order in the real slot** (about 2.5 h if the sizes come out as asked): a smoke run with small sizes (about 15 min:
  `real-fixtures --scale smoke`, `run --set real --scale smoke`); then the full fixtures (one big, one middle and one small part
  generated, the rest copies under new names; 15 min limit for a big part, 3 for a middle one); acceptance on the old build
  alone, 2 rounds, and stop if it fails; then alternating rounds. Fixtures, weights and limits are frozen before the first run and
  every acceptance attempt is recorded. A slow write may be settled after 3 rounds only if every pair moves the same way by more
  than 10 %.
- **Acceptance:** over all within a quarter of 16.8 / 65.9, and each write within a factor of 1.5 of what its real writes took.
- Where it simplifies section 4: six unsaved parts instead of 4 to 8; "read one value or close one document" only reads.
