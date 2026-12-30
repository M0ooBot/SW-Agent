# Write speed: the fixed set of test writes and its baseline

SPEC/12 step 1. Measured 2026-12-24/25 (local time) on SolidWorks 2026 SP0 (34.0.0), product code as of commit 722f08ed (the
tool's own commits do not change `src/`), a Debug test instance in Auto mode, a disposable SolidWorks. All times are seconds,
median / p90, unless said otherwise.

> **Measured with an extra load: compare nothing new with it.** `explorer.exe` used about 3 cores throughout (a fault, fixed at
> 04:45:47 on 12-25). Compare two builds only by alternating them in one run (docs/spikes/write-speed-after-1.md). The set is also
> about seven times lighter than real writes (docs/spikes/write-real-gap.md), whose everyday figure is 16.8 / 65.9, not the 20.0
> / 74.5 below (18 batches and 18 extension jobs counted as everyday there).

## Result

| Everyday writes, weighted | Total | SW-Agent added (total less Acting to Verifying) |
|---|---|---|
| Benchmark, all document counts | 4.4 / 14.3 | 2.3 / 12.4 |
| 1 document open | 2.4 / 12.6 | 0.4 / 11.1 |
| 15 open | 4.4 / 53.5 | 2.4 / 49.4 |
| 50 open (not every write, see below) | 11.9 / 47.7 | 8.5 / 47.5 |
| Target (SPEC/12) | 3 / 10 | 1 (median) |

The benchmark is **much faster than real use** and its absolute figures must not be read as what a user waits. Real everyday
writes took 20.0 / 74.5 (below). The generated models are small (parts of about ten features and a hundred kilobytes or so;
real files run to hundreds of megabytes) and the test snippets do little (snippet phase 1.9 / 4.6, real 6.9 / 46.2). Use it to
compare a change before and after, per write and per document count.

The share of the everyday figures that is added time is a lower bound: on checked exports, first saves, new parts and assembly
edits part of SW-Agent's own work runs between Acting and Verifying.

## Real writes, 2026-12-07 to 2026-12-23

From the change records that reached Acting and finished (443), times from `queued` to `done`.

**Classification rule**, applied in this order to the snippet code:

1. *Heavy geometry*: calls `InsertNetBlend[2]`, `InsertProtrusionBlend*`, `InsertCutBlend*`, `InsertLoftRefSurface*`,
   `InsertBoundary*`, `InsertProtrusionSwept*`, `InsertCurveFile*`, `LoadFile4` or `GetPackAndGo`.
2. *Many files*: five or more distinct files among the declared targets and the report's saved, opened, closed, written, dirtied
   and changed documents.
3. *Everyday*: everything else.

A heavy build driven from a helper file the snippet reads, or a small edit of a model that is slow to rebuild, is counted as
everyday: the text does not show it.

| Class | Writes | Total | Before Acting | Snippet | After |
|---|---|---|---|---|---|
| Everyday, checked | 86 | 42.5 / 75.2 | 22.9 / 49.4 | 7.6 / 27.5 | 5.4 / 18.7 |
| Everyday, unrestricted | 251 | 14.6 / 72.1 | 3.6 / 23.2 | 6.5 / 60.5 | 0.4 / 3.1 |
| **Everyday, all routes** (with 6 of other routes) | 343 | **20.0 / 74.5** | 5.4 / 35.1 | 6.9 / 46.2 | 1.1 / 7.8 |
| Heavy geometry | 74 | 131.9 / 305.1 | 1.4 / 11.9 | 126.1 / 299.6 | 2.0 / 7.5 |
| Many files | 26 | 41.7 / 149.9 | 6.8 / 18.8 | 32.8 / 136.7 | 1.7 / 4.5 |

As the client saw them (first call to final result, timing log, 330 everyday writes): 20.3 / 74.2.

Everyday writes by kind (first matching pattern; counts checked / unrestricted, with the median total):

| Kind | Checked | Unrestricted |
|---|---|---|
| Drawing edit or export | - | 78 (20.3) |
| Open, close, view | - | 57 (15.8) |
| Save | 23 (67.3) | 31 (6.8) |
| Small edit (value, property, material, visibility, delete) | 16 (14.6) | 21 (16.0) |
| Read-only code through a write tool | 6 (31.7) | 28 (10.7) |
| Create part or assembly | 17 (26.8) | 4 (23.9) |
| Export | 18 (57.4) | 2 (4.0) |
| Feature or sketch edit | 2 (35.2) | 17 (14.7) |
| Assembly edit | 4 (41.6) | 13 (14.6) |

**Documents open**, from the inventory in the approval plan of the 251 unrestricted everyday writes (checked records do not
keep it, so the benchmark assumes the same shares for them):

| Open documents | Share | Real total | Real added | Benchmark level | Level weight |
|---|---|---|---|---|---|
| 0 | 39 % | 10.5 / 95.4 | 0.3 / 3.0 | 1 | 0.53 |
| 1 to 7 | 14 % | 4.6 / 8.7 | 3.0 / 5.5 | 1 | |
| 8 to 29 | 31 % | 21.5 / 74.6 | 10.0 / 25.1 | 15 | 0.31 |
| 30 or more (12 % have 50 or more) | 16 % | 32.7 / 58.7 | 19.5 / 40.1 | 50 | 0.16 |

## The set

| Write | Route | Weight | What it does |
|---|---|---|---|
| u-part-edit-save | unrestricted | 48 | Suppress and unsuppress a cut, change a depth, rebuild, check errors, save |
| u-drawing-edit-pdf | unrestricted | 78 | Open a drawing, move a view, edit a note, rebuild, save, export PDF, close |
| u-open-read-close | unrestricted | 57 | Open a part from disk, read faces, features and mass, close |
| u-assembly-inspect | unrestricted | 28 | Walk components and mates, mass |
| u-assembly-edit-save | unrestricted | 34 | Suppress and resolve a component, rebuild, save (assembly declared as target) |
| c-create-part | checked | 17 | New part with one extrusion |
| c-first-save | checked | 23 | First save of that part |
| c-export-step | checked | 18 | STEP export of a saved part |
| c-part-dimension | checked | 8 | Change a depth of an open part, in memory |
| c-loaded-part-dimension | checked | 8 | The same on a part the open assembly loads |
| c-assembly-suppress | checked | 10 | Suppress one component, in memory |
| h-loft | checked | apart | New part with a three-profile loft |
| b-many-files | unrestricted | apart | Open, set a property, save and close 12 parts in one snippet |

The weights are the kind counts above, shared over the writes that stand for each kind (a judgement, not a measurement: the
checked writes total 84 and the unrestricted 245, against 86 and 251 in the logs). A level's share is split among the writes that
ran at it. At 1 open document only the part writes and open-read-close run. At 15 and 50 there is an assembly with 13 or 48
unique parts (26 or 60 occurrences) and, for first saves, 15 separate part windows. Fixtures are generated by the tool.

Not run at 50: c-create-part and c-first-save (an open assembly refuses a first save, and 50 part windows is not a real
session), c-assembly-suppress and b-many-files.

## Running it

The tool has changed since this baseline was taken. A comparison now installs both builds and alternates them in one run:

```
python3 tools/write-speed-bench.py install --instance wsold --commit <before>
python3 tools/write-speed-bench.py install --instance wsbench --commit <after>
set SWAGENT_SPIKES_ROOT=C:\SwAgentSpikesBench
spikes\run.ps1 -Spike spike11 2026 s4b-session --hold-minutes 600
python3 tools/write-speed-bench.py run --ready '<the run's ready.json>' --instance wsold --instance wsbench --release
python3 tools/write-speed-bench.py compare result-wsold.json result-wsbench.json
```

Each timed round holds `C:\SwAgentBuild\write-speed-measuring.lock` and first waits for running builds and tests. This baseline
is four runs of an earlier version of the tool combined with `merge`: all writes at 1 and 15 (6 rounds, the first discarded);
drawing and assembly save at 15 again (6 rounds, the first discarded), after the assembly save was fixed to declare its target; 50
without a warm-up round (5 rounds); and drawing and assembly save at 50 again (5 rounds). Five measured rounds per write and level,
no failed write in the combined set.

## Noise

Within a run, locked, (max - min) / median per write was about 6 % in the middle and 23 % at worst at 1 and 15 documents, and
17 % and 35 % at 50. Different conditions matter far more: trial rounds without the lock, while other builds and test suites
ran, were 30 to 75 % slower (STEP export 15 to 19 against 11.7 at 1 document; 46 to 57 against 32.6 at 15). Compare only locked
runs.

A CFD run held about 8 of 24 cores throughout, in its WSL machine; Windows total CPU read 99 % (median) in every run, with
`explorer.exe` using about 3 cores, WMI about 3 (partly queries like the tool's own) and Defender about 1. There was no quiet
machine to compare with, so **how much the CFD run slows these figures is not known**. A before and after are comparable only
under the same load.

## Found on the way (product behaviour, not changed here)

1. **An unrestricted write fails preflight while a drawing is open**: "JSON deserialization for type
   'SwAgent.Core.Ipc.AgentDocumentState' was missing required properties including: 'configuration'". A drawing has no active
   configuration, the field is left out when null, and reading it back requires it. Reproduced here by opening a drawing and
   running any further unrestricted write; six real change records of 12-07 and 12-08 carry the same error.
2. A checked first save is refused, without an override, while an unrelated assembly is open ("suppressed, lightweight or
   other indirect ownership was not inspected").
3. Checked writes on a part are refused when it has a suppressed feature ("The live replay profile cannot verify suppressed
   feature").
4. A checked suppression of a mated component fails verification ("Mate 'Coincident7' returned an unresolved endpoint").
5. An unrestricted save of an assembly that a drawing edit had already dirtied is vetoed unless the assembly is a declared
   target (as designed; the snippet sees only "Save 1").
6. SolidWorks crashed while the fixture snippet held 48 part windows open (Windows logged GDIObjectLeak, then heap corruption
   in two of three crashes). The fixtures now load assembly parts without windows.

## The table

| Docs | Write | Route | Weight | Total | Before Acting | Snippet | After | Added | Failed |
|---|---|---|---|---|---|---|---|---|---|
| 1 | u-part-edit-save | unrestricted | 48 | 1.1 / 1.1 | 0.3 / 0.3 | 0.7 / 0.7 | 0.1 / 0.1 | 0.4 / 0.4 | 0/5 |
| 1 | c-export-step | checked | 18 | 11.7 / 13.7 | 6.8 / 7.9 | 4.9 / 5.6 | 0.1 / 0.2 | 6.9 / 8.1 | 0/5 |
| 1 | c-part-dimension | checked | 8 | 11.8 / 12.8 | 11.4 / 12.4 | 0.1 / 0.1 | 0.2 / 0.2 | 11.7 / 12.6 | 0/5 |
| 1 | c-create-part | checked | 17 | 4.5 / 4.6 | 0.6 / 0.6 | 2.6 / 2.6 | 1.3 / 1.3 | 1.9 / 1.9 | 0/5 |
| 1 | c-first-save | checked | 23 | 12.5 / 12.7 | 8.7 / 8.9 | 1.4 / 1.5 | 2.4 / 2.4 | 11.1 / 11.3 | 0/5 |
| 1 | u-open-read-close | unrestricted | 57 | 2.3 / 2.4 | 0.3 / 0.3 | 1.9 / 2.0 | 0.1 / 0.1 | 0.4 / 0.4 | 0/5 |
| 1 | h-loft | checked | loft | 4.8 / 4.9 | 0.6 / 0.6 | 3.0 / 3.1 | 1.2 / 1.3 | 1.8 / 1.9 | 0/5 |
| 1 | **everyday, weighted** | | | 2.4 / 12.6 | 0.3 / 8.8 | 1.8 / 4.6 | 0.1 / 2.3 | 0.4 / 11.1 | |
| 1 | **checked, weighted** | | | 12.3 / 13.1 | 8.1 / 10.8 | 2.5 / 5.3 | 1.3 / 2.4 | 8.3 / 11.4 | |
| 1 | **unrestricted, weighted** | | | 2.2 / 2.4 | 0.3 / 0.3 | 1.8 / 2.0 | 0.1 / 0.1 | 0.4 / 0.4 | |
| 15 | u-part-edit-save | unrestricted | 48 | 2.9 / 3.0 | 1.6 / 1.6 | 0.8 / 0.9 | 0.5 / 0.5 | 2.1 / 2.1 | 0/5 |
| 15 | c-export-step | checked | 18 | 32.6 / 32.6 | 17.3 / 17.4 | 12.5 / 12.9 | 2.8 / 2.8 | 20.1 / 20.1 | 0/5 |
| 15 | c-part-dimension | checked | 8 | 25.2 / 25.7 | 21.8 / 22.3 | 0.2 / 0.2 | 3.2 / 3.3 | 25.0 / 25.5 | 0/5 |
| 15 | c-create-part | checked | 17 | 22.4 / 23.7 | 6.1 / 6.2 | 8.6 / 9.1 | 7.9 / 8.3 | 13.9 / 14.6 | 0/5 |
| 15 | c-first-save | checked | 23 | 53.7 / 55.9 | 37.2 / 39.2 | 4.2 / 4.4 | 12.3 / 12.5 | 49.4 / 51.7 | 0/5 |
| 15 | u-drawing-edit-pdf | unrestricted | 78 | 4.4 / 4.5 | 1.7 / 1.7 | 2.1 / 2.2 | 0.6 / 0.7 | 2.3 / 2.4 | 0/5 |
| 15 | u-open-read-close | unrestricted | 57 | 4.5 / 4.5 | 1.9 / 1.9 | 2.1 / 2.1 | 0.6 / 0.6 | 2.4 / 2.5 | 0/5 |
| 15 | u-assembly-inspect | unrestricted | 28 | 3.0 / 3.0 | 1.9 / 1.9 | 0.7 / 0.8 | 0.5 / 0.5 | 2.3 / 2.4 | 0/5 |
| 15 | u-assembly-edit-save | unrestricted | 34 | 4.4 / 4.5 | 2.3 / 2.3 | 1.5 / 1.6 | 0.5 / 0.6 | 2.8 / 2.9 | 0/5 |
| 15 | c-loaded-part-dimension | checked | 8 | 11.8 / 12.5 | 8.1 / 8.5 | 0.1 / 0.1 | 3.6 / 3.9 | 11.7 / 12.4 | 0/5 |
| 15 | c-assembly-suppress | checked | 10 | 112.3 / 115.1 | 69.1 / 71.3 | 3.5 / 3.5 | 39.7 / 40.2 | 108.8 / 111.6 | 0/5 |
| 15 | b-many-files | unrestricted | batch | 25.6 / 27.1 | 1.6 / 1.6 | 23.4 / 24.8 | 0.6 / 0.7 | 2.2 / 2.3 | 0/5 |
| 15 | **everyday, weighted** | | | 4.4 / 53.5 | 1.9 / 37.1 | 2.1 / 8.5 | 0.6 / 12.2 | 2.4 / 49.4 | |
| 15 | **checked, weighted** | | | 32.6 / 109.8 | 17.4 / 67.3 | 4.3 / 12.5 | 7.9 / 39.2 | 20.1 / 106.5 | |
| 15 | **unrestricted, weighted** | | | 4.4 / 4.5 | 1.7 / 2.3 | 2.1 / 2.2 | 0.5 / 0.6 | 2.3 / 2.8 | |
| 50 | u-part-edit-save | unrestricted | 48 | 7.9 / 8.7 | 5.0 / 5.5 | 1.1 / 1.2 | 1.7 / 1.9 | 6.7 / 7.4 | 0/5 |
| 50 | c-export-step | checked | 18 | 78.9 / 85.8 | 39.7 / 42.7 | 29.9 / 32.5 | 9.9 / 10.6 | 49.4 / 53.4 | 0/5 |
| 50 | c-part-dimension | checked | 8 | 57.4 / 66.1 | 44.0 / 49.8 | 0.3 / 0.4 | 13.2 / 16.0 | 57.1 / 65.8 | 0/5 |
| 50 | u-drawing-edit-pdf | unrestricted | 78 | 12.1 / 12.6 | 6.4 / 6.6 | 3.4 / 3.6 | 2.3 / 2.3 | 8.7 / 8.9 | 0/5 |
| 50 | u-open-read-close | unrestricted | 57 | 9.4 / 11.5 | 5.5 / 6.6 | 2.2 / 2.7 | 1.8 / 2.2 | 7.2 / 8.8 | 0/5 |
| 50 | u-assembly-inspect | unrestricted | 28 | 8.6 / 9.5 | 5.4 / 5.9 | 1.5 / 1.7 | 1.8 / 1.9 | 7.1 / 7.8 | 0/5 |
| 50 | u-assembly-edit-save | unrestricted | 34 | 14.3 / 14.9 | 7.5 / 7.9 | 4.5 / 4.8 | 2.2 / 2.2 | 9.7 / 10.2 | 0/5 |
| 50 | c-loaded-part-dimension | checked | 8 | 45.7 / 49.6 | 30.5 / 32.3 | 0.2 / 0.2 | 15.4 / 17.1 | 45.5 / 49.4 | 0/5 |
| 50 | **everyday, weighted** | | | 11.9 / 47.7 | 6.2 / 31.5 | 3.0 / 4.6 | 2.2 / 9.8 | 8.5 / 47.5 | |
| 50 | **checked, weighted** | | | 77.8 / 88.9 | 39.7 / 44.3 | 29.5 / 33.7 | 10.9 / 15.9 | 49.4 / 57.1 | |
| 50 | **unrestricted, weighted** | | | 11.6 / 14.1 | 6.1 / 7.5 | 3.0 / 4.5 | 2.1 / 2.3 | 8.3 / 9.7 | |
| all | **everyday, weighted** | | | 4.4 / 14.3 | 1.7 / 8.9 | 1.9 / 4.6 | 0.5 / 2.4 | 2.3 / 12.4 | |