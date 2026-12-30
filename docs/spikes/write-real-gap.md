# Why real writes take eight times longer than the benchmark's

Investigation only, 2026-12-25. Logs and change records read; nothing built, run or changed; SolidWorks not touched.
Seconds, median / p90, unless said otherwise.

**How to read the numbers**
- **[M]** measured: from the change records, the timing log or the benchmark's samples.
- **[D]** derived: a fit or subtraction on [M].
- **[P]** projection. Nothing marked [P] has been run.

## 1. Main findings

1. **Both figures measure the same thing.** 20.0 / 74.3 is the time from the request to the final result, with preflight inside. The gap is
   not queueing, approval or parallel writes: together they explain almost nothing (section 2).
2. **The benchmark's writes are too light in three ways:** the scripts do more in real use, the models are far bigger, and real sessions
   hold unsaved documents, which SW-Agent copies before every unrestricted write. The number of open documents is about right.
3. **36 of the 337 "everyday" writes are not everyday snippets:** 18 are batches over 5 to about 100 files, 18 are extension jobs. Without
   them, real everyday writes are **16.8 / 65.9** (301 writes).
4. **For a typical write, the gap is about half script and half SW-Agent.** Giving the 301 writes the benchmark's added time brings the
   median to 10.0; giving them the benchmark's script time brings it to 9.6 [D].
5. **The planned work does not reach the target.** (This projection, 8.9 / 30, is replaced by section 8.) Projected 8.9 / 30 (range 7 to 11 / 26 to 38), with 11 to 20 % of writes at 3 s or less
   and 45 to 61 % at 10 s or less [P]. Even with *no* added time at all, today's scripts alone take 6.0 / 27.4: 33 % within 3 s, 66 %
   within 10 s [M].
6. **One large cost is in no plan yet:** the copy of each unsaved document before an unrestricted write. It costs about 0.4 s per
   document plus 37 ms per MB, so about 17 s for a part of 430 MB, on every write while that part stays unsaved [D].

## 2. Do the two figures measure the same thing?

| Question | Answer |
|---|---|
| Clock | Real: `queued` to `done` in the change record. Benchmark: the client's wall time. For the 328 real writes that also have a client time, both give 20.0 / 74.3; the difference is 0.0 / 2.7 [M] |
| Preflight | Inside both |
| Queue | 10 s in total over 337 writes, at most 0.3 s each [M] |
| Approval | 4 writes waited for a click, 88 s in total, 75 s of it one write [M]. The rest ran without a question |
| Writes in parallel | None of the 337 overlapped another write [M] |
| Refused or stopped writes | Left out: 98 more requests never reached Acting (23 user busy, 18 compile errors, 45 failed checked writes, 12 others). They cost another 408 s, 357 s of it on the failed checked ones [M] |
| Writes that failed after Acting | Included in the real figure: 22 of 337 |
| Weights | Kind by a text match on the script; document count exact for unrestricted writes, assumed for checked ones. From the nearest unrestricted write in the same session, checked writes ran at 51 / 41 / 8 % over the three levels, against 53 / 31 / 16 % assumed [D]. Good enough |
| Writes the benchmark did not run | 9.3 % of the weight, and mostly slow ones. With my estimates for them the benchmark gives 2.4 / **24**, not 2.4 / 10.8 [D]. The p90 of 10.8 is too kind |

## 3. Where the seconds go

The benchmark result still grew while this was written (one more round); the figures below use it and did not move.
Medians cannot be added up, averages can. The average real write took 37.0 s, the average matching benchmark write 7.1 s [D]. The
gap of 29.9 s per write splits like this (337 writes; benchmark cell of the same kind and document count subtracted):

| Part of the gap | Seconds per write | Share | Confidence |
|---|---|---|---|
| Batches counted as everyday (18 writes, 149 / 340 each) | 9.1 | 30 % | High |
| Extension jobs counted as everyday (18 writes) | 0.7 | 2 % | High |
| Scripts that walk the feature tree or the bodies (62 writes) | 5.0 | 17 % | High for the size, low for the cause |
| Drawing scripts (61) | 2.0 | 7 % | High |
| Scripts that open, close or save a file, no walk (72) | 1.6 | 5 % | High |
| SW-Agent's work on checked writes, including its part of the snippet phase (68) | 6.1 | 20 % | High |
| SW-Agent's session reads on unrestricted writes | 2.6 | 9 % | Medium |
| Copies of unsaved documents, unrestricted | 2.4 | 8 % | High (the fit explains 96 % of the spread) |
| Copies of saved files, unrestricted | 0.4 | 1 % | Medium |

Load on the PC and the SolidWorks version are inside these rows, not beside them (section 3.4).

By route, without batches and extension jobs [M]:

| | Writes | Total | Before Acting | Snippet phase | After | Benchmark, same mix [D] |
|---|---|---|---|---|---|---|
| Checked | 68 | 57.2 / 80.1 | 32.0 / 53.9 | 7.1 / 24.4 | 4.9 / 19.1 | 19.1 / 37.2 |
| Unrestricted | 233 | 13.6 / 50.4 | 4.0 / 23.7 | 5.4 / 28.0 | 0.7 / 3.3 | 2.3 / 6.9 |

### 3.1 Scripts that do more

Snippet phase of all 337: a quarter take under 2.1 s, half under 6.9, three quarters under 20.3, 90 % under 47 [M]. **The longest quarter holds
81 % of all snippet time.** What those 82 do (patterns overlap) [M, text match]:

| Pattern | Of the longest 82 | Of the other 249 |
|---|---|---|
| Opens files | 48 | 93 |
| Walks the tree | 26 (14 of them with three or more walks in the text) | 43 |
| `ForceRebuild3` | 25 | 54 |
| Drawing views | 22 | 49 |
| `ActivateDoc3` | 19 | 56 |
| `CommandInProgress` | 0 | 0 |
| `Kit.Batch` | 1 | 19 |

Without batches and extension jobs, unrestricted scripts by type [M]:

| Type | Writes | Snippet phase | Total seconds | Benchmark, same cells |
|---|---|---|---|---|
| Tree or body walk | 62 | 11.1 / 75.4 | 1,784 | 84 |
| Drawing | 61 | 9.9 / 24.7 | 764 | 92 |
| Opens, closes or saves a file | 72 | 3.2 / 13.5 | 616 | 84 |
| Other | 38 | 0.7 / 2.2 | 52 | 47 |

- **Walks.** The typical long one dumps every feature, sub-feature and dimension plus the mass of every body, deletes or changes something,
  force-rebuilds, and dumps again, several times per call. The longest took 250 s.
- **The new guidance would help here most.** The flag made feature walks 5 times faster in #60 and one walk replaces several. Projected
  saving 40 to 75 % of this group [P]. No real script set the flag or used the new bulk read.
- **Batches** opened, checked or saved 14 to 26 drawings and assemblies, one after another. One assembly file took 1 to 32 s to open.
  Better scripts cannot remove that; opening fewer files can. Several runs went over nearly the same twenty files.

### 3.2 Bigger models

| | Benchmark | Real |
|---|---|---|
| Largest open file, unrestricted writes with a file list | about 0.1 MB | 13.8 / 433 MB; 53 of 162 writes had one of 300 MB or more [M] |
| Drawing opened with nothing else open | of one small part | mostly of an assembly of up to 87 documents |
| Part saved or exported | 5 to 12 features | about 100 profile and guide sketches for the parts whose build record I read; 5 to 38 MB |

- **Drawings show it best.** 53 real writes edited one drawing with nothing else open, and 42 of them exported a PDF: the same steps as the
  benchmark's. Their snippet phase took 10.0 / 25.3 against 1.4 [M], about 7 times. The model behind the
  drawing is the most likely reason; these writes also ran on SolidWorks 2024.
- **Checked writes show it for our own reads.** With under 8 documents open, a first save took 70 s and an export 60 s, against 9.3 and 9.1 [M].
  With *one* part open they took 70 and 40 s. So it is the target's own content, read many times, and not the other documents.
- Where the target was simple, the benchmark was right: eight edits of a part loaded by a 10-document assembly took 9.2 to 10.8 s against
  9.7 [M]. At 33 documents the same kind of edit took about twice the benchmark's time.
- A script that did nothing but open one part of about 400 MB took 7.1 s [M]. Such a write cannot reach 3 s.

### 3.3 Documents

- **How many:** the weights are right for unrestricted writes. Real medians per level are 0, 12.5 and 87 against 1, 15 and 50.
- **Unsaved ones: missing from the benchmark.** 126 of 233 unrestricted writes had at least one unsaved document; the benchmark has none or one
  small one. The copies took 798 s, 3.2 / 18.3 per write that made them, and 39 writes lost 5 s or more [D].
- **Windows: also missing.** At the 15-document level real sessions had 9 visible windows, the benchmark one. In a fit over all writes, a document with
  a window costs our after-check about 0.17 s, one without 0.06 s [D]; the benchmark's average is 0.023 to 0.028 [M].
- Together, reading the session before the snippet cost about 0.21 s per open document, against 0.07 to 0.10 in the benchmark [D].

### 3.4 A loaded PC

- **What load can do, measured:** the same build took 1.3 times as long (1.1 to 1.7 by write) with a simulation holding the CPU at 99 % [M].
- **Was the PC that loaded?** Probably not for long. Compiling a script, which uses only the CPU, took 27 to 58 ms (median per hour) in all but two
  of the hours with five or more writes, against 35 ms in the benchmark [M]. In two hours of one night it took 86 and 422 ms; most of the
  batches ran in that night. The CPU load itself was not recorded.
- **Same script again: steady within a session.** One script run four times over 90 minutes had snippet phases of 9.6, 8.3, 8.9 and 10.2 s.
  Two others took 3.5 and 4.5 s, and 2.2 s each four hours later [M].
- **One slow stretch is real but not explained.** With 87 documents open, the after-check took about 20 ms per document one morning and 87 ms that
  evening, while compiling was as fast as before [M]. So it was not the CPU. The evening had three visible windows instead of one; SolidWorks' slow
  mode for outside calls is the likely cause, not proven.
- **Estimate:** load explains between nothing and a quarter of the real time. Low confidence. SolidWorks 2024 ran 147 of the 337 writes, the
  benchmark ran only 2026; that difference is not measured either.

### 3.5 Waiting

Nothing to gain. See section 2. "User busy" answers within 0.1 s, 23 times.

### 3.6 Wrong or missing kinds

- The batch rule counts files in the report. A file opened *and* closed inside the script is not in the report, so batches were missed.
- Extension jobs carry no script text and were sorted by their request only.
- Missing kinds: saving a set of new documents (4 writes, 104 to 192 s in the three slowest), tree and body dumps, drawings of assemblies.

## 4. How well the benchmark predicts real writes

**Good for before and after of one build against another on the same write. Not usable for "what the user waits":** 7 times too low at the median,
and unevenly so. Real over benchmark by cell, median [D]:

| About right (1 to 2 times) | Off by 2 to 5 | Off by 6 to 10 |
|---|---|---|
| Edit of a loaded part, new part, assembly suppression | Assembly edit, open-read-close at 1, export and first save at 15 | Drawing, part edit and save at 15 and 50, open-read-close at 15, first save and export at 1 |

So a gain on a small part or a clean session looks larger in the weighted figure than the user will feel.

### Writes to add

All on generated, disposable files. Weights are the real counts of the 301 corrected writes. The existing writes stay as the "small model" set.

| # | Write | Fixture | Weight | Should take today |
|---|---|---|---|---|
| 1 | Open a drawing, edit a note, move a view and a table, `ForceRebuild3`, save, PDF, close | Assembly of about 80 parts, 3 to 4 views, parts list, balloons; nothing else open, and once in eight with the assembly open | 61 (20 %) | 13 / 48 |
| 2 | Dump features, dimensions and body masses; suppress one feature; force a rebuild; dump again | Part of 300 to 400 MB with about 100 features; 9 windows open | 62 (21 %) | 28 / 102 |
| 3 | Open one large part, read its errors, save or close it | As 2, with one large part unsaved in a third of the runs | 72 (24 %) | 10 / 34 |
| 4 | Read one value, or close one document | 4 to 8 unsaved parts in windows | 38 (13 %) | 6 / 21 |
| 5 | First save, checked | New part with about 100 spline sketches; 1 and 8 windows open | 23 (8 %) | 67 / 117 |
| 6 | STEP export, checked | The saved part of 5 | 18 (6 %) | 57 / 67 |
| 7 | Change a dimension of a loaded part, checked | Assembly with 10 and 33 documents, parts of 10 to 20 MB | 18 (6 %) | 20 / 68 |
| 8 | Existing new-part and assembly-suppress writes | As now | 9 (3 %) | as now |

"Should take today" is the measured total of the real writes each one stands for [M]. The fixtures' sizes are my choice. Apart, not weighted: a batch that opens,
checks and closes 20 drawings, and one extension job.

**Test of the benchmark itself:** the old build on this set must give 16.8 / 66 within about a quarter. If it does not, correct the fixtures
before using the set for any claim.

## 5. What the planned work can reach

**The projection in this section (8.9 / 30) is replaced by section 8**, which starts from the records' own step times and the measured new
build.

Planned: repeated reads gone, the fast mode over our reads and the snippet, the notice rule, reuse of the first read, better scripts.
Model [P]: our reads fall to 35 % (range 25 to 50), walk scripts to 40 % (25 to 60), other scripts to 85 % (70 to 100); copies of unsaved
documents unchanged.

| 301 writes | Median / p90 | At most 3 s | At most 10 s |
|---|---|---|---|
| Today [M] | 16.8 / 65.9 | 9 % | 34 % |
| Planned work [P] | 8.9 / 30 (7.3 / 26 to 11.4 / 38) | 13 % (11 to 20) | 53 % (45 to 61) |
| And nine tenths of the unsaved-copy time gone [P] | 7.6 / 26 (5.8 / 19 to 10.1 / 35) | 19 % (16 to 27) | 58 % (50 to 67) |
| No added time at all, scripts as today [M] | 6.0 / 27.4 | 33 % | 66 % |

| By route, planned work [P] | Median / p90 | At most 3 s | At most 10 s |
|---|---|---|---|
| Unrestricted | 7.3 / 30 | 16 % | 61 % |
| Checked | 20 / 29 | 1 % | 26 % |

**What cannot reach it, and why**
- Opening or saving a part of hundreds of MB: about 7 s to open, about 17 s for one saved copy.
- Editing a drawing of a large assembly: SolidWorks loads the assembly, rebuilds and writes the PDF. Which of these takes the 10 s is not known.
- Checked first save and export of a part with about 100 sketches: even at a quarter of today's reads, 14 s is the median for all checked writes.
- Batches: 149 / 340, set by how many files are opened.

So **3 s typical and 10 s slow is realistic for small and medium models in sessions without large unsaved parts, not for the real mix.** The
owner should decide whether the target is meant for the real mix. If so, large files and assembly drawings need their own target.

## 6. What to do next, by seconds saved

Over the 301 writes of the period, 8,865 s in all [P, middle of the range]:

| Rank | Change | Saves | Per write it touches | State |
|---|---|---|---|---|
| 1 | Checked writes: fast mode over all our reads, repeated reads gone, notice rule | 2,200 s | 32 s | Built or in work; prove the fast mode live and switch it on |
| 2 | Tree and body walks: one bulk read (`Kit.Read.Model`), no dump before and after, fast mode over the snippet | 1,070 s (710 to 1,340) | 17 s | Guidance written; not proven that agents follow it |
| 3 | Unrestricted session reads: one inventory, fast mode | 800 s | 3.5 s | Partly in e100b571: before Acting takes 30 to 50 % less at 15 and 50 documents [M] |
| 4 | **Copies of unsaved documents: do not repeat a copy that is still current** | up to 720 s | 7 s | Not planned |
| 5 | Drawings and other scripts: find the slow member first | 215 s, possibly more | 1 s | Needs a measurement |
| 6 | Copies of saved files beside the reads | 95 s | under 1 s | Built |

Apart: the 18 batches took 3,090 s. Saying "check only the files you changed" in the guidance may save more than rank 2; that cannot be
estimated from logs.

**Rank 4 needs the owner.** 75 % of the copied unsaved documents had the same update stamp as at the copy before, but only 41 % of the copy
time was in writes where *every* unsaved document was unchanged [M], so the first step is worth nearer 300 s than 720. The stamp misses some
changes on unsaved documents (renames, values set without a rebuild), so an older copy could lack such a change. These copies are best effort
already. The choice: reuse the last copy when stamp and notices show no change and say so in the receipt, or keep copying every time.

**Order I recommend:** build writes 1, 2, 5 and 6 of section 4 first, since without them ranks 1 and 2 cannot be judged. Then rank 1, 2, 4.

## 7. What I could not determine

- Which SolidWorks calls take the time inside a real script. The installed version does not log it.
- How much of the script time is model size and how much is more steps. Only the drawings allow a fair comparison.
- The size of an unsaved, never-saved document. Its copy time is known, its size is not.
- The real CPU load during the writes, and why one evening's reads were four times slower.
- How many documents were open during checked writes. Taken from the nearest unrestricted write, up to 47 minutes away.
- Whether agents will write lighter scripts with the new guidance. It did not exist during the period.

**Method notes.** The copy costs come from a weighted fit over the 110 unrestricted writes that list their copied files: 0.36 s, plus 0.21 per
open document, 0.42 per unsaved document, 37 ms per unsaved MB and 3.3 ms per saved MB; it explains 96 % of the spread, with a median error of 0.6 s.
Benchmark cells that were not run were filled from the nearest level. Batches were picked by hand from scripts that name or report five or more files.

## 8. The floor: what the scripts alone take (added 2026-12-26, no new measurement)

The same real everyday writes, split from their own change records into the stretch in which the script runs and everything else. The
filter used here keeps 303 writes where section 1 has 301 (total 17.4 / 68.0 against 16.8 / 65.9). Seconds; medians do not add.

| | Median | p90 | At most 3 s | At most 10 s |
|---|---|---|---|---|
| (a) Total | 17.4 | 68.0 | 9 % | 33 % |
| (b) Script stage, acting to verifying | 6.1 | 29.4 | 33 % | 65 % |
| (b') Script stage less SW-Agent's own work in it (estimate) | 5.8 | 28.8 | 34 % | 66 % |
| (c) SW-Agent, total less script stage | 8.8 | 43.7 | 32 % | 55 % |

**With these scripts as written and run as they were, neither target is reachable for this work:** the script alone is over 3 s at the
median and over 10 s at p90. This holds for the installed build's way of running a script. The test-only mode `reads+snippet`
(SPEC/12 "CommandInProgress") holds that flag while the agent's script runs and could lower the floor; it is to be measured, and any
figure that uses it is a projection.

By route, (b'): checked (68 writes) 6.0 / 23.3; unrestricted (235) 5.4 / 32.6.

### What the scripts do

Text matches on each script; the groups overlap. (b') seconds.

| Scripts | Writes | Median | p90 | At most 3 s | At most 10 s | Share of all script time |
|---|---|---|---|---|---|---|
| All | 303 | 5.8 | 28.8 | 34 % | 66 % | 100 % |
| Open files | 124 | 10.0 | 50.0 | 9 % | 50 % | 57 % |
| Force a rebuild | 77 | 10.0 | 49.8 | 6 % | 48 % | 37 % |
| Both | 69 | 10.1 | 50.3 | 4 % | 46 % | 35 % |
| Neither open files nor force a rebuild | 171 | 2.5 | 21.4 | 53 % | 77 % | 40 % |
| Walk features, bodies or components | 132 | 7.7 | 50.4 | 32 % | 60 % | 58 % |
| None of the three | 98 | 1.7 | 20.6 | 56 % | 79 % | 17 % |
| Unrestricted that open, walk or rebuild | 181 | 8.5 | 46.9 | 18 % | 56 % | 80 % |

Scripts that neither open files nor force a rebuild are under 3 s at the median. Their p90 is still about 21 s, so lighter scripts alone
would not bring the slow end under 10 s. This compares different writes with each other, not one write before and after a change, so it
does not say how much any one script would gain by being rewritten.

### Method

- Records: change records of `sw_run_snippet` that reached Acting and finished, 2026-12-07 to 2026-12-23, everyday writes as in section 2
  (batches and extension jobs left out). `tools/classify-real-writes.py` reads them.
- (b) is the time from the `acting` stage to the next of `verifying`, `needs_recovery`, `restore_pending` or `done`. (c) is the rest.
- (b') subtracts, for checked writes only, the SW-Agent work inside that stretch as measured on a newer build with a phase log (export
  1.2 s, new part 1.7 s, save 0.6 s, other kinds 0.8 s).
- `python3 tools/classify-real-writes.py <data root> --floor` prints the tables of this section again.

### How certain, and limits

- **Unrestricted writes (78 %) are clean.** In the installed source the session capture and the copies run before `acting` begins and the
  capture afterwards follows `verifying`, so the stretch is the script itself, with the handlers that veto saves.
- **Checked writes (22 %) are less certain.** The stretch holds SW-Agent's own saves and their checks; the installed build logs no
  phases, so (b') is an estimate.
- `CommandInProgress`: no real script set it. The default `reads` mode sets it around SW-Agent's own reads only, not around the script.
- Waiting is not the cause: queueing is 0 at the median.
- The PC's load on those days was not recorded. 118 of the 303 ran on SolidWorks 2024, which is not split out here.
- The groups are text matches, so a call inside a helper or a branch that did not run is counted too, and some are missed.

### Projection with the new build's SW-Agent time (projection, not a measurement)

**Median about 11 to 16 s, p90 about 35 to 55 s, about 8 to 14 % within 3 s and 32 to 45 % within 10 s**, against 17.4 / 68.0, 9 % and
33 % as recorded. The range is a judgement, not a measured interval. Neither target comes within reach.

It keeps each real record's script stage and scales its SW-Agent time by one ratio of new (c50e1e3d) to old (7303395) SW-Agent time
per kind, from docs/spikes/write-speed-final.md: unrestricted 0.64, drawings 0.46, checked export 0.21, first save 0.15, new part 0.28,
loaded-part dimension and small edits 0.61, assembly edit 0.08.

| 303 real writes | Median | p90 | At most 3 s | At most 10 s |
|---|---|---|---|---|
| As recorded | 17.4 | 68.0 | 9 % | 33 % |
| One ratio per kind | 12.6 | 40.4 | 11 % | 40 % |
| Drawings 1.30 with nothing else open, 0.22 with more open | 12.6 | 40.4 | 11 % | 39 % |
| No gain for unrestricted writes with unsaved copies | 14.4 | 50.0 | 10 % | 37 % |
| Checked scripts faster too | 11.1 | 37.8 | 11 % | 43 % |

Limits:

- One ratio per kind hides wide differences. Drawings were 1.30 with nothing else open and 0.22 with 41 documents open.
- Unrestricted writes beside a large unsaved part gained almost nothing (0.97), which the single unrestricted ratio does not show.
- The gain is assumed to hold for files twice as heavy as the fixtures, and for SolidWorks 2024 (118 of the 303), which was not measured.
- Checked scripts ran faster on the new build too; the first figures ignore that.
- The fixtures behind the ratios are lighter than the real export part and unsaved documents.

### `reads+snippet` against `reads` (added 2026-12-27)

New build (c50e1e3d), SolidWorks 2026, the writes of the set that open files, walk the model or force a rebuild (64.8 % of the
weight). Both modes ran in every hold, in the order reads first, then reads+snippet first. Stopped after 2 of 4 planned rounds, as the
difference was within 10 %, the rule of thumb used here for what two identical builds may differ by (never measured). 10 pairs, no failed write, no write timed beside a build.

| Write | Docs | Total s, reads → reads+snippet | Script s (logged) |
|---|---|---|---|
| Drawing edit and PDF | 1 | 7.5 → 7.1 | 7.1 → 6.7 |
| Drawing edit and PDF, assembly open | 41 | 8.1 → 7.7 | 5.9 → 5.5 |
| Dump, suppress, rebuild, large part | 9 | 210.8 → 206.4 | 208.4 → 203.8 |
| Open large part, read errors | 1 | 10.1 → 9.5 | 9.8 → 9.2 |
| The same, another large part unsaved | 2 | 12.6 → 11.5 | 10.3 → 9.2 |
| Weighted median / p90 | | 11.2 / 211.1 → 10.4 / 206.8 | 10.9 / 208.7 → 10.1 / 204.2 |

- **The gain is small: at the medians the script is 2 to 10 % faster; single pairs run about 2 to 12 %.** All 10 pairs went the same
  way, so it is probably real, but it is not larger than the 10 % rule of thumb. The forced rebuild gains almost nothing (2 %). The
  weighted p90 rests on one kind of write (dump, suppress, rebuild), measured twice per mode.
- Receipts and a digest of what each script read were equal in all 10 pairs. Change notices and vetoed saves of the timed writes did not
  differ. A save of an undeclared unsaved document was vetoed in all 8 checks. **The declared save that followed left the document
  unsaved in 5 of 8 checks**, under both modes: it was recorded as a written copy, not as a save. The cause is the veto, not the mode
  (below).
- No write left the flag set.
- Not covered: the user-busy check, the dialog watchdog, screenshots and UI commands that SPEC/12 asks for before the mode could be
  switched on. With 2 rounds, the saving round of the open-and-read-errors writes ran `reads` first.

**Floor with this factor (projection, not a measurement).** Scaling the script of the 181 real writes the mode could touch:

| 303 real writes, script stage | Median | p90 | At most 3 s | At most 10 s |
|---|---|---|---|---|
| As measured | 5.8 | 28.8 | 34 % | 66 % |
| Times 0.98 | 5.7 | 28.8 | 34 % | 67 % |
| Times 0.94 | 5.6 | 28.1 | 35 % | 67 % |
| Times 0.90 | 5.5 | 27.9 | 35 % | 70 % |

The mode does not change what section 8 says: the scripts alone miss both targets. On the projected total it moves 12.6 / 40.4 s to
between 12.5 / 40.4 s (times 0.98) and 11.8 / 39.3 s (times 0.90).

### After a vetoed save, later saves do not clear the unsaved state (found 2026-12-27)

SolidWorks 2026, small disposable parts, `tools/save-after-veto-probe.py`. Every "declared save" below is `Save3` of a declared
unsaved part by an unrestricted snippet.

| Before the save | Build | Document stayed unsaved |
|---|---|---|
| No refused save in the session | c50e1e3d | 0 of 22 (10 plain, 6 with the notifications read, 6 after another unsaved part was read) |
| No refused save in the session | 7303395 | 0 of 10 |
| A refused save just before each | c50e1e3d | 15 of 16 |
| A refused save just before each (same SolidWorks as the row above's first run) | 7303395 | 9 of 10 |
| One refused save, then 8 freshly opened parts with none | c50e1e3d | 8 of 8 |
| A refused save before each, saving with `swCommands_Save`, in an already affected SolidWorks | c50e1e3d | 8 of 8 |

- "Refused" is SW-Agent's own veto: an undeclared unsaved document's `FileSaveNotify` returns 1 (`floor.save-writes-bystanders`).
- The `swCommands_Save` row ran after the row above it in the same SolidWorks: it shows that the command does not avoid the state, not
  that each of its refused saves caused it.
- **SolidWorks does write the file.** Its time and content changed with the first save in all 40 affected cases whose file was read.
  Reopening showed the change in the 21 cases that were reopened, each after a second save; none was reopened after the first save
  alone. SolidWorks reports the save as
  type 3 (`swFileSaveAsCopy`) instead of 1, and the save flag is still set immediately after `Save3` returns, so nothing made the
  document dirty afterwards. A second save does the same. `Save3` returns true with no error or warning.
- It outlasted the refusing job: one veto, then 16 saves on 8 freshly opened parts. A new SolidWorks was clean. Twice a later save in
  an affected session was normal; why is not known.
- **The receipt does not tell this plainly.** `saved` is empty and the summary says "saved 0"; the user's own path is listed under
  `wroteCopies`; nothing says the file was overwritten or that SolidWorks still shows the document unsaved.
- Not from the write-speed work. The proof is one of 305 unrestricted records of everyday use, of 2026-12-08, before the new build
  existed: the same signature after a veto in the same SolidWorks, four documents "copied" onto their own paths, none "saved". The veto
  code is also the same in both builds. The 7303395 row is weaker: it ran after the new build's vetoes in the same SolidWorks.
- That record is from SolidWorks 2024 (32.5.0), so this has been seen there, though the probe did not test 2024.
- Not tested by the probe: SolidWorks 2024, a save by keyboard, a save by a person with no SW-Agent job running.
- Smallest fix proposed (not made): in the unrestricted act, treat a written copy whose path is the document's own path as a save
  of the file (list it under `saved` with its earlier copies) and, when the flag is still set, warn that the file was written but
  SolidWorks still shows it unsaved until it is restarted. It does not change the veto. Keeping SolidWorks from entering the state
  needs its own spike.
