# Write speed: 7303395 against c50e1e3d on the real set

Measured 2026-12-26 on SolidWorks 2026, Debug test instances in Auto mode, window visible, quiet PC (measuring lock, CPU median about
19 %). Old is 7303395, the version installed when the real writes were made (commit 73033956); new is c50e1e3d. Commits are read from
each instance's installed-build record. Target (owner): 3 s median, 10 s p90. Replaces the 2026-12-25 report, which was partly loaded.

## Read this first

- **This is a stress set, not the owner's real writes.** The old build fails the set's acceptance test against the real figures
  (table below). Old against new on the same write is sound; "what the owner will wait" is not what these figures say.
- Both targets are missed: over all writes the new build takes 9.5 s median and 212.6 s p90; without dump/suppress on the large part
  7.3 s and 13.0 s. Both overall figures were named before the run.
- The shares "within 10 s" are fragile: opening a large part and reading its errors, 16 % of the weight, took 9.4 to 11.5 s on either
  build, right across the line. The old build's 513 s for a component suppression includes a refused first try of about 170 s.
- 4 rounds per case (the request asked for 5; the order of builds and the writes that save only balance in multiples of 4). A change
  under about 10 % in an overall figure is not told from noise.
- Each round, on a SolidWorks of its own with its own temporary folder, every write ran once untimed on both builds, then once timed
  on each, in the order old, old, new, new over the four rounds.
- 52 old/new pairs, no failed write, no failed step, equal receipts in all pairs.
- SolidWorks 2024 was not measured (about 40 % of the real writes ran on it). `reads+snippet` was not measured here.

## Result by kind of write

Weighted by the counts of real writes; old → new.

| Writes | Weight | Median s | p90 s | Within 3 s | Within 10 s |
|---|---|---|---|---|---|
| All | 100 % | 11.4 → 9.5 | 214.3 → 212.6 | 0 → 13 % | 40 → 55 % |
| Without dump/suppress on the large part | 79 % | 9.7 → 7.3 | 33.1 → 13.0 | 0 → 16 % | 50 → 69 % |
| Checked | 23 % | 28.7 → 7.2 | 64.7 → 17.9 | 0 → 0 % | 7 → 63 % |
| Unrestricted | 77 % | 11.1 → 9.7 | 214.3 → 212.6 | 0 → 16 % | 50 → 53 % |
| Drawing | 20 % | 7.1 → 7.0 | 12.6 → 7.4 | 0 → 0 % | 88 → 100 % |
| Part | 72 % | 13.3 → 10.5 | 214.3 → 212.6 | 0 → 17 % | 31 → 44 % |
| Assembly | 7 % | 28.3 → 17.1 | 508.3 → 39.9 | 0 → 0 % | 0 → 40 % |
| 1 to 2 documents open | 53 % | 9.7 → 7.3 | 28.8 → 11.5 | 0 → 0 % | 51 → 70 % |
| 6 to 10 documents | 42 % | 205.1 → 40.8 | 214.5 → 214.0 | 0 → 30 % | 30 → 38 % |
| 33 to 41 documents | 6 % | 28.3 → 17.1 | 28.7 → 18.6 | 0 → 0 % | 0 → 46 % |
| Large part (350 MB) | 45 % | 13.3 → 13.2 | 214.5 → 214.0 | 0 → 0 % | 18 → 18 % |
| Small parts and assemblies of 15 MB parts | 55 % | 8.4 → 7.0 | 34.4 → 10.3 | 0 → 23 % | 57 → 85 % |

SW-Agent's own time over all writes (total less the Acting to Verifying stage): 3.0 / 27.8 → 1.9 / 6.1 (median / p90).

## Each case, and where the new build's time goes

Median seconds. "SolidWorks" is the snippet with its saves and rebuilds, "reads" is SW-Agent reading the session and documents
(preflight, snapshots, comparisons, protected parts), "backup" its copies and their checks. From the new build's phase log; the old
build writes none. Waiting (client and bridge) is 0.1 s or less everywhere.

| Write | Docs | Weight | Total old → new | SolidWorks | Reads | Backup | Largest items, new |
|---|---|---|---|---|---|---|---|
| Drawing edit and PDF | 1 | 53.4 | 7.0 → 7.0 | 6.6 | 0.3 | 0.0 | open 2.6, PDF 1.3 |
| Drawing edit and PDF, assembly open | 41 | 7.6 | 12.8 → 7.5 | 5.4 | 1.8 | 0.0 | PDF 1.2, open 1.2, save 0.8, rebuild 0.6 |
| Dump, suppress, rebuild, large part | 9 | 62 | 214.2 → 211.8 | 209.5 | 1.6 | 0.6 | suppress 100, forced rebuild 100 |
| Open large part, read errors | 1 | 48 | 10.5 → 10.1 | 9.9 | 0.2 | 0.0 | open 7.5, save 0.9 |
| The same, another large part unsaved | 2 | 24 | 11.9 → 12.2 | 9.9 | 0.4 | 1.8 | open 6.8, copy of the unsaved part 1.8 |
| Read with unsaved parts | 6 | 38 | 3.1 → 2.0 | 0.0 | 0.6 | 1.3 | copies 1.3 |
| First save (checked) | 1 | 11.5 | 33.2 → 5.0 | 0.7 | 1.7 | 2.4 | reopened copy 1.4 |
| First save (checked) | 8 | 11.5 | 63.1 → 10.3 | 1.0 | 5.4 | 3.6 | snapshot diff 2.1, reopened copy 2.1 |
| STEP export (checked) | 1 | 18 | 28.3 → 7.2 | 2.3 | 2.7 | 2.0 | export 2.3, backup 1.0 |
| Dimension of a loaded part (checked) | 10 | 9 | 10.6 → 6.7 | 0.7 | 5.5 | 0.1 | snapshot diff 2.9, snapshot 1.3 |
| Dimension of a loaded part (checked) | 33 | 9 | 28.5 → 17.7 | 0.7 | 16.3 | 0.1 | snapshot diff 9.5, snapshot 4.6 |
| New part (checked) | 1 | 4.5 | 5.0 → 3.2 | 1.0 | 2.1 | 0.0 | before the snippet 1.3 |
| Suppress a component (checked) | 10 | 4.5 | 513.1 → 39.9 | 0.5 | 33.0 | 5.3 | protected parts 16.9, recheck 4.1 |

The old build refused the first try of the suppression in all 4 rounds (the stamp change) and passed on the retry; the new one never did.

**Where the targets are lost.** Weighted by time, SolidWorks' own work is 94 % of the new build's seconds (59 % without
dump/suppress), SW-Agent's reads 4 % (27 %), backup 2 % (11 %). The drawing writes and the large-part writes are over 3 s in SolidWorks
alone. What SW-Agent could still remove: suppression (39 s), loaded-part dimension at 33 documents (17 s), first save with 8 windows
(9 s), loaded-part dimension at 10 documents (6 s).

## Acceptance (old build against the real figures, limits frozen before 2026-12-25)

| Write | Old | Should take | Within 1.5 times |
|---|---|---|---|
| Drawing | 10.5 | 13 | yes |
| Dump and suppress, large part | 214.2 | 28 | **no**, far slower |
| Open and read errors / the same unsaved | 10.5 / 11.9 | 10 / 10 | yes |
| Read with unsaved parts | 3.1 | 6 | **no**, faster |
| First save | 47.2 | 67 | yes |
| STEP export | 28.3 | 57 | **no**, faster |
| Loaded dimension | 19.6 | 20 | yes |
| Over all, median / p90 | 11.4 / 214.3 | 16.8 / 65.9 within a quarter | **no** |

Why (from the real change records): the dump fixture is far heavier than what was run (real walk-and-rebuild scripts took about 20 s,
on parts of about 35 MB at the median where known); the export part is about half as heavy as the real ones in both SW-Agent's reads and
the export; the fixture's unsaved documents are tiny. The set was not changed after seeing this.

## The set and its weights

The 301 real everyday writes of 2026-12-07 to 2026-12-23 (docs/spikes/write-real-gap.md, section 4), each standing for the writes of its
kind: the weights above. The large part is 350 MB with 90 cuts of 60 holes, sized by display data of 151 configurations; the part for
first save and export is 96 curves through points and a loft; assemblies of 10 and 33 documents of 15 MB parts; a drawing of an
assembly of 80 components.

## Raw results

`C:\SwAgentBench\series-20261226` on the measuring PC (`compare.md`, `result-wsold.json`, `result-wsnew.json`, `state.json` with
each step's run folder).
