# SPEC/12: write speed

Status: closed (2026-12-30, started 2026-12-24). **Neither target is met**; see Results. The owner dropped the target on
2026-12-30 and settled for the speed reached.

## Target (owner, 2026-12-24)

Start to finish, from the first `sw_run_snippet` call to the final result the client receives:

| | Typical (median) | Slow (p90) |
|---|---|---|
| Everyday write, checked (`agent-v1`) or unrestricted | 3 s | 10 s |
| Time SW-Agent adds (everything but the snippet's own SolidWorks work) | 1 s | not set |

The second row is the coordinator's working target, derived from the first.

A target may be missed only with evidence: measurements that show where the remaining time goes and why it cannot be
cut. "SolidWorks is slow" counts only with the member named, its time measured, and the alternatives that were tried.

Heavy lofts and boundaries, and batches over many files, are reported apart. They still have to meet the added-time
target. Being locked out of SolidWorks during a write is acceptable to the owner, so a second SolidWorks instance is
out of scope.

## Baseline (this PC, timing logs and change records, 2026-12-07 to 2026-12-23)

**Everyday writes, the figure the target is read against** (docs/spikes/write-real-gap.md): **16.8 / 65.9** over 301 writes. Left out
of the 337 writes first counted as everyday, and reported apart: **18 batches** over 5 to about 100 files (149 / 340; the report does
not show a file the script both opened and closed) and **18 extension jobs** (they carry no script). The classification script
(tools/classify-real-writes.py) finds the 18 extension jobs and 16 of the batches by text, which gives 17.4 / 68.0 over 303.

The table below is over all writes, heavy jobs included. Seconds, median / p90.

| | Checked | Unrestricted |
|---|---|---|
| Start to finish | 57.8 / 230.4 (139 writes) | 15.8 / 99.1 (306 writes) |
| Before `Acting` in the act job (setup, backup) | 10.6 / 41.7 | 2.7 / 19.7 |
| `Acting` to `Verifying` (snippet, with any `Kit` saves) | 16.2 / 233.0 | 8.3 / 81.9 |
| `Verifying` to the end | 5.3 / 18.5 | 0.4 / 3.1 |

- Phase rows cover the 120 checked and 305 unrestricted writes with both boundaries logged. Of their total act time,
  the snippet phase is 78%, setup and backup 16%, verify 6%. Queueing, compiling and noticing the result are near zero.
- By a text match on the snippet, 35 of 425 writes used a loft or boundary; they are 38% of the snippet time.
- Snippets that match a rebuild near a loop were not clearly slower than the rest, so repeated rebuilds are not an
  established cause.
- The logs do not say which SolidWorks call inside a snippet took the time. Raw interop calls are only in the total.

## Rules

- Backups, checks, the input hold and recovery keep their guarantees. If a target can only be met by weakening one,
  stop and bring the owner that choice.
- The owner allowed live SolidWorks use as needed for this work (2026-12-24). One agent drives SolidWorks at a time.
- Every speed claim compares the same fixed set of writes before and after, on the same SolidWorks revision.
- Test writes run on disposable copies, never on the owner's files.

## Steps

1. **See inside a write.** Record the time of each phase of a write, and of the calls inside the snippet, in the timing
   log. Build a fixed set of test writes modelled on real ones, and take the baseline.
2. **Cut the largest cost,** measure again, repeat.
3. **Report** against the target, with the evidence for anything that misses it.

## Results (2026-12-28)

### The answer

**3 s median and 10 s p90 cannot be reached by changing SW-Agent alone.** On the real everyday writes, the agent's script by
itself (less SW-Agent's work inside it) takes **5.8 / 28.8 s** (median / p90): 34 % of writes are within 3 s and 66 % within 10 s,
so both targets are missed even if SW-Agent added nothing (docs/spikes/write-real-gap.md, section 8). With the new build's
SW-Agent time the **projection is about 12 / 40 s** (12.6 / 40.4; range 11 to 16 / 35 to 55), against 17.4 / 68.0 as recorded.

Why the script is slow, by what it does (303 real writes, 2026-12-07 to 12-23, text matches, groups overlap):

| Scripts | Writes | Median s | p90 s | Share of script time |
|---|---|---|---|---|
| Open files | 124 | 10.0 | 50.0 | 57 % |
| Force a rebuild | 77 | 10.0 | 49.8 | 37 % |
| Walk features, bodies or components | 132 | 7.7 | 50.4 | 58 % |
| Neither open nor rebuild | 171 | 2.5 | 21.4 | 40 % |

- These are SolidWorks' own members: in the benchmark, opening the large part is 7.5 s of a 10 s write, and its suppression and
  forced rebuild about 100 s each. In the benchmark SolidWorks' own work is 94 % of the new build's seconds (59 % without the large
  dump).
- Tried: holding `CommandInProgress` over the script too (`reads+snippet`) made the touched scripts 2 to 10 % faster at the medians;
  on the projected total that is 12.5 / 40.4 to 11.8 / 39.3 s. It is not the default.
- Lighter scripts would help the middle, not the slow end: those that neither open nor rebuild have a median of 2.5 s and still a
  p90 of 21 s.

### Benchmark, old against new

SolidWorks 2026, quiet PC, 2026-12-26, 7303395 against c50e1e3d, weighted by real counts (docs/spikes/write-speed-final.md). It is
a **stress set**, not the real writes: the old build fails its acceptance test against the real figures.

| Median / p90, s | Old | New |
|---|---|---|
| All | 11.4 / 214.3 | 9.5 / 212.6 |
| Without dump/suppress on the large part (79 %) | 9.7 / 33.1 | 7.3 / 13.0 |
| Checked | 28.7 / 64.7 | 7.2 / 17.9 |
| Unrestricted | 11.1 / 214.3 | 9.7 / 212.6 |
| SW-Agent's own time | 3.0 / 27.8 | 1.9 / 6.1 |

Still SW-Agent's to remove, as measured on c50e1e3d with every document rule off: a component suppression (39 s), a loaded part's
dimension with 33 documents open (17 s) and with 10 (6 s), a first save with 8 windows (9 s). The clean-documents rule (below, off
by default) cuts a checked part edit from 5.8 to 3.9 s at 15 documents and 15.8 to 9.0 s at 50 on 2026, on small fixtures where
every bystander is clean.

### The current head against c50e1e3d

2026-12-28, d5785dbe (with the read changes), SolidWorks 2026, one SolidWorks, four rounds with both builds in turn and the one
going first swapped each round, 48 writes, none failed. The PC was in ordinary use (CPU median about 18 %); no CFD solver was running when it started.
Median seconds, start to finish:

| Write | Documents | c50e1e3d | d5785dbe |
|---|---|---|---|
| Drawing edit and PDF | 1 | 7.9 | 7.8 |
| Drawing edit and PDF, assembly open | 41 | 8.3 | 8.3 |
| Read with unsaved parts | 6 | 2.4 | 2.6 |
| New part (checked) | 1 | 3.5 | 3.6 |
| Dimension of a loaded part (checked) | 10 | 8.1 | 8.2 |
| Dimension of a loaded part (checked) | 33 | 21.0 | 21.4 |

The median of the 24 pair ratios is 1.02 and single pairs scatter from about 0.73 to 1.28, the widest on the 2 s write. No slowing
is shown beyond that noise; four pairs a write cannot show one of a few percent either way.

### Reads

Reads are not what this target is about, but were the slowest part to use: with `CommandInProgress` held over SW-Agent's part of a
read (below, "CommandInProgress in reads"), verified and observed reads with a trivial script take about a quarter of the time or less
(a script that walks a tree gains less). Those figures were
**measured on 2026-12-28 in ordinary use, after the CFD run had ended**, off and on taking turns. In the owner's records reads were 2 % of the worker's time
(docs/spikes/17-read-time.md), so this changes how reads feel and not the write figures above.

On SolidWorks 2024 reads then got slower again by a little, since SW-Agent looks at the session there instead of attaching the
application event sinks that can crash it (SPEC/11; docs/spikes/14-sw2024-mate-close-crash.md): about 0.2 s a read and 0.6 to 1.2 s a
read that borrows a window, measured 2026-12-30 with a CFD run active. A file another program opens, saves and closes during a read
goes unnoticed on 2024.

### What these figures do not show

- SolidWorks 2024 in the benchmark (118 of the 303 real writes ran on it).
- The real writes on the new build: the projection is arithmetic on old records.
- The owner's installed copy is still 7303395.

## CommandInProgress

**`reads` is the default.** The setting below switches it to `off` or to `reads+snippet`.

- **Reads** (`reads`): `CommandInProgress` is held, journaled, only inside named read sections (`JobCommandScope.Reads()`), placed
  in the functions that only read: document inventories, ownership and dependency reads, content, structure, geometry and
  snapshot reads, checkpoint comparison and validation, cleanup inspection, the unrestricted session captures and the rest of the
  unrestricted preflight after its user-busy check. They apply to preflight, act, cleanup and `sw_checkpoint_document` jobs.
  SW-Agent's own writes (new documents, opens and hidden reopens, saves, activations, closes, visibility, rebuilds) are outside
  them, and a call added later is outside unless it is put inside one. Restores, splits and package dry runs are not covered.
- **Snippet** (`reads+snippet`): the flag is also held while the snippet runs, on the unrestricted and `agent-v1` routes, and lifted
  over the writes SW-Agent makes from inside it (`Kit` saves, exports, first saves, hidden reads).
  `Kit.Batch`'s own rebuild stays under it: inside the hold a batch does not touch the flag.
- **Cost:** each read section that is not nested makes five flag calls and two journal writes. Against a stand-in with one
  document, one new part costs 72 extra calls with `reads` and 77 with `reads+snippet`; an unrestricted act 42 and 57, plus 5 in its
  preflight; a checkpoint with its validation 50. (Counted before the holder, assembly feature, protected-setting and assembly
  comparison sections were added.) One section was measured at 4.2 to 4.4 ms.
- **Later, after the A/B:** one journal entry per job, the flag toggled under it, would drop the two journal writes per section.
  Not built: the A/B comes first.
- A flag that was already on is left alone. Only what SW-Agent set is given back (below): a `true` the snippet or an add-in
  set and left stays theirs.
- The result of every act (a snippet's act, an `agent-v1` act, a cleanup) carries a `commandInProgressOn` finding when the flag
  reads true after it, saying whether it was on before, is still to be given back by SW-Agent, or came on and is not SW-Agent's,
  and that restarting SolidWorks clears it. The tray says it once for each SolidWorks session. The two reads behind it are made
  in every mode, are given 300 ms of retries while SolidWorks rejects calls and then count as unknown, and are timed as the
  `commandFlagReceipt` phase. A call SolidWorks accepts and is slow to answer is not bounded.
- Input released by the user ends the hold, not the flag: the STA is in the snippet, so the flag goes back when the snippet ends.
  Likewise a SolidWorks dialog raised inside a snippet keeps the flag on until it is answered. The flag blocks no user input
  (spike 6).
- **Setting:** the file `command-in-progress.txt` in the data root (`%LOCALAPPDATA%\SwAgentData`, or a test instance's), holding
  `off` or `reads` (any case), or, in a test instance only, `reads+snippet`, which a normal install logs and treats as `reads`.
  No file is `reads`. A file that is empty, unreadable or holds anything else is
  `off`, since someone set out to change the default. The worker reads it once, so preflight and act cannot differ; restart the
  worker to change it. `off` leaves the open-session capture's own hold (#60) and `Kit.Batch`'s.
- **Logs:** `job.commandInProgress <job> <tool> <mode>` for each write job and, in a test instance,
  `job.commandInProgressSnippet <job> <mode> start=<flag> end=<flag>` around each snippet. An A/B run discards a write whose flags do
  not match its mode. The time spent switching the flag (its calls and journal writes) is the `commandFlag` phase of a write's
  timing.

A part becomes the default only after a live test shows the same results with it, and that the save veto, the change notices,
the user-busy check, the dialog watchdog, screenshots and UI commands behave as without it.

**Where `reads` stands (2026-12-25).** The code's default is `reads`. `tools/s12-reads-default-live-check.py` passed in full on
SolidWorks 2026 and 2024, and the counted-flag check passed on both in all three modes. The two-minute check by hand in
`docs/spikes/reads-default-hand-check.md` **has not been done**; the owner approved the install on 2026-12-30 without it.

What the live check covers. The one thing `reads` adds is that the flag is held during SW-Agent's read sections, and it is
always given back before the snippet. So the weight is on change notices: a part's and an assembly's notices for a rename, a
dimension change, a new property, a selection, a save and a close made by a second process, with the flag false and held true
(set from outside, standing in for a read section), window visible and minimised. They matched on every step. SolidWorks raised
no `RenameItemNotify` or `DimensionChangeNotify` for these API changes in either case. The window showed each change without
a forced redraw. The save veto, the user-busy check (also with a command, sketch or dialog begun under a held flag), the dialog
watchdog and UI commands behaved the same in `off` and `reads`.

Median seconds of three writes on the check's small files:

| | 2026 off | 2026 reads | 2024 off | 2024 reads |
|---|---|---|---|---|
| part dimension, window visible | 4.14 | 2.30 | 9.84 | 3.73 |
| part dimension, minimised | 3.02 | 1.96 | 7.87 | 3.34 |
| first save, window visible | 5.99 | 3.67 | 13.67 | 5.38 |
| first save, minimised | 4.61 | 3.16 | 11.68 | 4.85 |

`reads+snippet` is not the default and a normal install does not offer it.

### The flag is counted

**Confirmed on SolidWorks 2026 and 2024** (2026-12-25, disposable sessions, the flag set and read from outside SW-Agent).
SolidWorks does not keep a boolean:

- `True`, `True`, `False` reads `True`; a second `False` reads `False`. Three `True` need three `False`.
- `False` while already `False` does not go below zero: `False`, `False`, one `True` reads `True`, one `False` reads `False`.
- The stuck state cleared with one `False` every time: the count was 1.
- In `reads+snippet` at ad228056 it happened after every write with `batch=True` (part dimension 7 of 7, loaded-part dimension,
  component suppress) and after no others. It did not clear by itself in 12 minutes idle, or across worker restarts.
- A killed holder's flag stays on: it read `True` for the full 61 s it was read, on 2026 and on 2024, and one `False` from
  outside cleared it on 2026. A new worker's replay gives it back.
- Set and read it through `IDispatch` from PowerShell (`[System.__ComObject].InvokeMember`): `$sw.CommandInProgress` reads
  nothing there and its assignment is dropped without an error.

The cause: `Kit.Batch` inside the snippet's hold set `true` over `true` twice, the hold gave back one `false` and one retry,
the flag stayed on for every later job and worker, and the journal entry was dropped.

The rule, everywhere SW-Agent touches the flag:

- set `true` only while it reads false; give back exactly one `false` for it; never set `false` for anything else;
- the journal entry, keyed by the SolidWorks process and start time, is the debt. A `false` that fails (a rejected call) leaves
  it, and it is given at the next read section or batch, at the start and end of a job, on the idle status tick, or by the next
  worker's replay. The idle tick tries for as long as the `false` is owed, waiting 5 s after a failure and twice as long after
  each further one, up to a minute; each try gives a rejected call 300 ms. A dialog may stay up for hours;
- a `true` that SolidWorks refused (`RPC_E_CALL_REJECTED`, `SERVERCALL_RETRYLATER`) never ran: its entry goes and nothing is
  given back;
- a `false` that returns is given, whatever the flag reads afterwards, and is not given again by that worker when only the
  removal of its entry failed. Still true means another holder; setting `false` again
  would take theirs (`journal.commandInProgressStillOn`). A SolidWorks that silently ignored a `false` would look the same and
  is not retried: none has been seen, and the receipt says the flag is on;
- a flag that reads false owes nothing;
- every retry is independent of the mode. On a normal install the holders are the read sections (`reads`, the default),
  `Kit.Batch` and the open-session capture;
- `Kit.Batch` an unrestricted snippet never disposes is restored when the snippet ends (`batchLeftOpen`).

Two small windows are accepted, each of which can give a second `false` and so take another holder's count: a `false` that
SolidWorks ran but that still reported a failure is given again; and a worker killed, or unable to write its journal, between
the `false` and the removal of the entry leaves an entry that the next worker gives once more.

A snippet's own `var old = app.CommandInProgress; app.CommandInProgress = true; …; app.CommandInProgress = old;` leaks one
count whenever `old` was true, which under `reads+snippet` it is. SW-Agent cannot tell that count from an add-in's, so it
reports it and does not clear it. Snippets should not touch the flag.

Versions before this change, including the installed `7303395` and `main`: the open-session capture's hold (#60) and
`Kit.Batch` each set `true` only over `false` and give back one, so their ordinary path leaves nothing behind. They **can** leave
the flag on:

- when SolidWorks rejects the restoring `false`: the journal entry stays and nothing is retried until a new worker replays it;
- when a snippet sets it without a matching `false` (the pattern above inside `Kit.Batch`, for one);
- when an unrestricted snippet leaves `Kit.Batch` undisposed, until a later worker replays the journal.

**Live check** (`tools/s12-command-flag-live-check.py`: its own disposable SolidWorks and test instance, the flag read and set
from outside through the running object table). Cases:

1. `counted`: `True`, `True`, `False` reads true and a second `False` false; three need three; `False`, `False`, then `True` reads
   true, and one `False` false (the count does not go below zero).
2. `writes`, in each of `off`, `reads` and `reads+snippet`: an `agent-v1` dimension edit inside `Kit.Batch`, a STEP export, a
   first save, a component suppression inside `Kit.Batch`, and an unrestricted snippet with `Kit.Batch` and a `Kit` save inside it,
   followed by a second batch on another target. After each the flag reads false, no result has a `commandInProgressOn`
   finding, the worker log has no `journal.commandInProgress*` line, its `job.commandInProgressSnippet` line names the mode
   (`start=True` only in `reads+snippet`) and `job.commandInProgressAfter` reads `before=False after=False`.
3. `left`, in `off` and `reads+snippet`: an unrestricted snippet that never disposes its batch reads false afterwards, with
   `batchLeftOpen`.
4. `outside`, in `off` and `reads+snippet`: an outside holder's `True` survives a full write, which says it was already on, and
   its own `False` clears it.
5. `killed`: the worker is killed while its snippet holds the flag. Without a replay (the bridge is stopped first) the flag is
   read for 60 s: does SolidWorks let go by itself? A new worker proves a recovery only when the flag reads false and its log
   says `replay.commandInProgress set back to False`.

A check that the run could not show either way ends `unknown`, and the run is then not passed.

Run it for SolidWorks 2024 too if installed.

## CommandInProgress in reads

Built on branch `reads-command-flag` (steps 1 and 2 of `docs/spikes/17-read-time.md`).

A read job (`sw_query`, a read-only snippet, an extension read, `sw_feature_tree`) holds the flag over SW-Agent's own part of the
read and over Kit's feature-tree walks, never over the agent's script (a walk the script asks for through Kit is Kit's own).
Unlike a write, a read does not hold the user's input, so the owner may be working in SolidWorks:

- **Where:** a verified read's baseline and each comparison pass, ending before the script and before the pass compares the
  notice epoch and reads the notices; an observed read's choice between verified and observed, its two snapshots; Kit's feature
  walks. Outside it: the script, hidden opens and closes, the working-directory restore, preference restores, the disk
  observation's reading of file details, temporary UI.
- **User busy:** not set while the user-busy check (`InteractivePrecheck`: a running command, a sketch, a component edited in
  context, a dialog) says so; repeated at most every 100 ms at the loops' safe points, and the flag is given back when it does.
  A user found busy is taken to stay so for 750 ms, since each check costs several SolidWorks calls without the flag. A check that
  fails counts as busy.
- **Slices:** a flag held 300 ms is given back and taken again at the next safe point (a document, a dependency, a feature). One
  SolidWorks call, or one document's or feature's work, can take a slice past that.
- **Counted, journaled and replayed** as for writes: set only while it reads false, one `false` for it; another holder's `true`
  is left as it is.
- **Setting:** `command-in-progress-reads.txt` in the data root, `on` or `off`; no file is `on`, anything else `off`.
  `command-in-progress.txt` set to `off` turns this off too. Read once per worker.
- **Log:** `job.readCommandFlag <job> slices=<n> longestMs=<n> totalMs=<n> busy=<n>`.

Check: `tools/s12-reads-flag-live-check.py`.

Measured 2026-12-28 in ordinary use (the CFD run had ended at 01:24, before these runs), off and on alternating in one session, median of two, seconds. 50 documents are 17 open
ones and an assembly of 33 parts.

| Read | 2026 16 off | on | 2026 50 off | on | 2024 16 off | on | 2024 50 off | on |
|---|---|---|---|---|---|---|---|---|
| verified, trivial | 7.54 | 1.34 | 19.32 | 3.12 | 14.38 | 2.08 | 32.88 | 4.65 |
| observed, trivial | 1.92 | 0.44 | 6.06 | 1.13 | 3.48 | 0.68 | 8.76 | 1.76 |
| observed, script walks a 60-feature part | 5.65 | 4.17 | 9.87 | 4.92 | 11.13 | 8.13 | 15.77 | 8.80 |
| `sw_feature_tree`, that part | 1.81 | 0.35 | | | 5.00 | 0.50 | | |

The longest one hold was 334 ms. A second process's edit, save, close, open, window switch and selection, made while a read
stood at points inside and outside the hold, were reported in the same words off and on, on 2026 and 2024. A killed worker's hold
was given back by its replacement. A second program's sketch or command, begun
during a verified or observed read, took the flag off at the next safe point (13 to 25 ms after the read went on), it stayed off
until the sketch or command ended, the worker's log counted the busy user, and the outcome was worded as with the flag off (2026
and 2024). With a sketch or command open throughout and 16 documents, a read with the setting on took 0 to 7 % longer than off.
The bridge's deadline ended a worker stopped inside a hold (a verified read's preflight, 600 s) and the flag was off after its
replacement; with the setting off the deadline and the replacement were the same. A read job's preflight and comparison run
under that 600 s phase deadline, not the request's `timeoutMinutes`, which covers only the script. **Not tested:** a person's own
pick, drag or command by hand while a read holds the flag.

## Cheaper reads with the same proof

From docs/spikes/assembly-edit-time.md, section 10. No compared value is dropped or rounded, and every read stays between the
same two effects. Two readers replace one each, and each is on only once the comparison below has passed live on 2024 and 2026.
**On by default: `one-walk` and `sketch-arrays`** (passed on both by 2026-12-26).

**Over SolidWorks' sample files** (2026-12-26) both readers were also run on 30 parts: part files, two imported neutral files,
and the parts a drawing and three small assemblies load. Where both read, they matched. **12 of the 30 were refused by both
readers**, which shows only that both refuse alike. Read and compared: weldments, one with a cut list, parts with surface bodies,
imported bodies and a multibody part. **No mould part was read**: the one sample (`telephone.sldprt`) was refused. The 2024 run
was complete. The 2026 run was stopped by hand before its coverage check (its kinds were counted from its records afterwards),
and the larger sample assemblies were then dropped from the list.

**Removed: a mate source table** for the assembly read (the planes, origin and faces of each mate end's source document found
once per read). It agreed with the old reader on every generated document of 2024 and 2026, also with every face end sent to
the part's face list by the comparison job, but it saved little: in the comparison job's paired reads of one assembly, about
0.05 s of 0.6 to 0.8 s with 16 plane mates, about 0.2 s of 1.3 to 1.6 s with mates on faces, so about 0.3 to 2 s a write
(derived), against about 8 to 9 s projected. No live fixture ever made SolidWorks refuse a face translation, so its face list
never ran on its natural path.

**Removed: a feature-list reader for the captures** (`GetFeatures(true)` for the top level of the tree). It matched the walk on
the generated documents of 2024 and 2026 and gave no measurable gain (2026-12-26, 2026, two rounds beside other load, default
readers without it and with it): large suppression 54.6 and 55.1 s against 57.9 and 55.2 s; suppression in a two-part assembly
6.6 and 6.3 against 6.3 and 6.5; loaded-part dimension with 33 documents 19.1 and 19.1 against 18.5 and 19.1; first save with
8 windows 7.6 and 5.6 against 7.9 and 7.2.

| Name | What it replaces | With it |
|---|---|---|
| `sketch-arrays` | A protected part's sketch geometry read one value per call | `GetLines2`, `GetArcs2`, `GetUserPoints2`, and each segment's kind and construction flag. Relations as before. A sketch is read as before when it is 3D, holds a segment that is neither line nor arc, has lines (or arcs and circles) that differ in the construction flag, has a count that does not match, or has a sketch point that is not an end, a centre or a user point. A part that already has unsaved changes, and one with in-context references, is read as before |
| `one-walk` | Two tree walks for a part's checkpoint content | One. Same JSON; a refusal falls back to the two walks, which name it |

The arrays carry no construction flag, and nothing says they are in the order of the segments, which do. They are used only
where one flag holds for every entity of an array, so each row carries the right flag whatever either order is, and the rows of
each kind are sorted. `sketch-arrays` rows are in another form than the object reading's, so every later read of a protected
part reads as its first one did. The radius of an arc or circle is not a row of its own: it is the distance from its centre to
its start, both recorded.

Before a reader goes on, the live comparison must also show equal rows between an unsaved part and its saved copy, across a
real `ReloadOrReplace`, after suppress and unsuppress, and one checked write with a checkpoint of a part with an equation
curve.

The read sections of a protected pass, of the session comparison after the active window is restored, and of a part binding
each cover the whole step. None spans an open, close, save, rebuild, activation, visibility change or snippet.

A Debug test instance names the set in use, or `none`, with `cheaper-reads.txt` in its data root (the names above); it is read
as each write job starts. The test job `cheapReads` reads every open document both ways and reports each difference and both times;
`tools/s12-assembly-reads-live-check.py` runs it on generated files.

## The file watch during a repeated assembly capture (accepted by the owner, 2026-12-30)

Where a live assembly edit's checkpoint capture is run once more because SolidWorks' save-copy moved the assembly's update stamp
(DESIGN.md "One repeated capture"), the preflight is repeated, and it reads the saved files in ways that would break their
observations. So every watched file, and an input the act opens itself, goes unobserved for that time and is compared afterwards:
by identity, length and content hash for the assembly, its components and the declared inputs, and by identity, length and
modification time for the other open documents. This came with the repeated capture (9215b03a), not with the input watch.
SolidWorks' first save-copy of a freshly opened assembly moves the stamp, so it is common.

## Clean documents (built, off by default, awaiting the owner's decision)

A checked agent-v1 write reads every open document's full content before it starts and reads it again, usually twice, to prove
the documents it did not target untouched. docs/spikes/12-change-notices.md (branch `write-speed-notices`) measured a rule
under which the later reads of a document that was clean at the start can be left out. **The owner has not switched it on; the
default is `off`.**

**Live runs on the merged code (2026-12-27).** `tools/s12-clean-documents-live-check.py`, cases `edits` and `parts`, on a Debug
test instance built from `write-speed` 7a891fd2, SolidWorks 2026 and 2024, each write with the rule off and on. The evidence is the
same outcome and the same error text, off and on: no case was answered differently. Every run with the rule on logged `mode=on`. Its
`disagreements=0` shows nothing, since a read that is left out is never compared. The rule's dependency branch ran
(`shows-written`) for a saved drawing of the edited assembly and for an assembly two levels above it.

**A miss these runs showed, since fixed.** In "tamper: units" the write also changes another open part's units. It succeeded and
said `bystandersPreserved`, with the rule off as well as on. The session read now holds every document's unit settings:
the unit system and the other settings of that page that can change on their own, 24 in all (length, dual length, angle, mass
property, force, energy, power and time units, their decimals and fraction settings, and decimal rounding; `DocumentUnits`, the
same reads as the assembly edit's protected parts), so such a write is refused and names the document.

**Shadow, `on` and timed runs (2026-12-27), the same build.** Cases `tamper`, `assembly`, `creation`, `referencing`, `sizes`
and `on`, 2026 and 2024, all passed. In shadow no write logged a disagreement. All 13 tampers were refused, in shadow and, in the
same words, off and on.

**Closes of the mated assembly and its drawing** (the close that crashed 2024 while an application event sink was advised). Both
are saved before each write and read as saved, so all four documents are subscribed (both arms on a build of `write-speed`
d6ad9e41); an earlier round that did not save the
assembly left it unsubscribed and is not counted. The log says `clean=3` of 4, since it never counts the written document.

- `closes`: the close comes after a shadow write, whose subscriptions have all ended. SolidWorks survived 20 of 20 on each release.
  It shows that having subscribed and unsubscribed these documents does not make a later close crash. It does not close anything
  under a live subscription.
- `closes_live`: another process closes the drawing and then the assembly during the write, while the subscriptions are active
  (the snippet waits after its change). SolidWorks survived 10 of 10 on each release. Every
  such write failed as `sw_lost`, "SolidWorks exited or its connection broke", although SolidWorks was alive: the closed
  document's disconnect is taken for a lost SolidWorks, and the check starts a new bridge before going on. That `sw_lost` is not the rule's: a follow-up on 2026 (`tools/s12-closed-document-probe.py`, beside a CFD run) got it with the
  rule off and on 7303395, and also when the snippet closed its own target, or an unrestricted snippet read a document after
  closing it. The files on disk were unchanged. With only the drawing closed, the write failed as `verify_failed` and left the
  target changed in memory. Fixed since (DESIGN.md §7.1): on that disconnect the application is asked, and a SolidWorks that
  answers is kept; the write still fails and says a document was closed. Four earlier tries of this arm are not counted: one found all 10 closes outside the write, one
  stopped on a fault in the check's own script, and two stopped at the first close, on that same `sw_lost`, before the bridge had
  attached again; none saw SolidWorks crash.

Seconds from a checked part edit's queueing to its last stage, median of 3, from the change records:

| Open documents | 2026 off | 2026 shadow | 2026 on | 2024 off | 2024 shadow | 2024 on |
|---|---|---|---|---|---|---|
| 15 | 5.8 | 6.2 | 3.9 | 9.7 | 10.3 | 6.6 |
| 50 | 15.8 | 17.3 | 9.0 | 28.2 | 30.1 | 16.6 |

The modes ran in the order off, shadow, on, in one SolidWorks per release. Shadow's extra time is the rule's own checks, about
10 ms (2026) or 16 ms (2024) per document and later read. Only 15 and 50 open documents were timed.
The fixtures are small generated parts, all clean bystanders: the best case for the rule. Unit suites of other work ran on the PC at
times during the day; none is known to have overlapped these timed runs.

**What these runs do not show.**

- Merged since the build: the unrestricted receipt's treatment of a save reported as a copy (c330f4ed to 89e15aef). It does not
  touch a checked write. Both close arms ran with it, on the same installed worker (`d6ad9e41`); nothing else here did.
- A write that declares a closed part as input to an assembly was refused, off and on in the same words ("Continuous saved-file
  observation ended without a verified change."): the input fix was not merged then. Those three cases showed nothing about the
  rule. With the fix they must succeed (`s12-clean-documents-live-check.py`, "edits") and are to be run again on merged code.
- No derived part was read for depending on a written document. A part edit lists every open document derived from its target as
  expected to change (`AgentWriteAct.Act`, `loadedPart.Dependents`), so the case "edit of a part another is derived from" logs
  `clean=0`. An assembly edit lists the target, its direct holders and the parts with in-context references to it
  (`inContextPaths` in `AgentWriteAct.EditAssembly`). A part derived from one of those in-context parts is not listed, but the
  dependency check (`shows-written`, at all levels) should read it in full. There is no live fixture: the live assembly edit refuses
  an assembly that holds an `InContextFeature` (docs/spikes/15-sketch-links.md), which is how such a part comes to refer to it.
- Changes made by hand in SolidWorks: every change in these cases is made by a snippet or by another process.
- Real files: every document is a small generated fixture.
- Releases other than 2024 and 2026.

The setting is the file `clean-documents.txt` in the data root, holding `off` (the default, also without the file), `shadow` or
`on`; anything else is `off`. With `off` nothing is subscribed or computed and no write logs a line. A value that is none of the
three, or a file that cannot be read, is logged once by each worker. The worker reads it once. The rule reads each document's own
notices, and nothing is subscribed on the application (`docs/spikes/14-sw2024-mate-close-crash.md`). In `shadow` the full reads run and
decide as before and the rule only says what it would have done; `on` leaves out the reads the rule answers for. Both ask one
function, so what shadow runs show holds for `on`.

A document is taken as untouched at a later read only when all of these hold:

- Its save flag was false at the write's first read, under the input hold, with its events already subscribed
  (`ReadSessionNotices.Track` with all model items, both reload events and `UnitsChangeNotify`). The order is: subscribe, take
  the document's notice count, read. That first read included the content.
- At the later read, the cheap values first and the notice count last: the save flag is still false, and the update stamp,
  active configuration, visibility, selection and path are unchanged; no notice arrived on the document; no event delivery
  failed or overflowed anywhere; a cheap read that fails means a full read.
- The input hold is still on; the active document is unchanged; the set of open documents changed only by what the write itself
  opened or closed. A document opened during the write is subscribed and read first, and asked about from then on.
- The write is not expected to change it: its target, an assembly referencing an edited part, a part with in-context references
  to an edited assembly and a created document keep today's comparison.
- It does not depend, at any depth, on a document the write edits or rebuilds: a drawing shows its model's dimensions and a
  derived part holds its base's, which can change with no flag, stamp or notice of its own. The dependencies are read at the
  first read (`GetDependencies`, all levels); where they cannot be read (a drawing naming no model among them), and where a
  written document has no path and the document is a drawing or an assembly, it is read in full. A dependency with a written
  document's file name counts as that document whatever its folder, since a copied project's drawing can still list the old
  one; this only adds full reads.

With `on`, the first read stands for a later one that is left out. After the last document of each session read, input,
delivery, the active document and the open documents are looked at again, and where one of them no longer holds, what was left
out is read in full after all. `on` can be stricter than `shadow`: what the write opened or closed is told to the rule after some
session reads, so at the read itself it still counts as unexplained and the documents are read. A write that left something
unread says so: `unchangedByNotices` in its result names the documents whose last read was left out, and a
`documentsJudgedUnchanged` finding does also when it failed.

### What the session read compares, and what tells of a change

| Compared | Told by |
|---|---|
| update stamp, save flag, active configuration, visibility, selection | read again, cheaply |
| feature names and their number | the save flag on a clean document (a rename raises no event); add and delete notices |
| dimension names and values | the save flag; `DimensionChangeNotify` |
| custom properties added or deleted | `AddCustomPropertyNotify`, `DeleteCustomPropertyNotify` (the flag stays false) |
| custom properties changed in value, type or link | the save flag; `ChangeCustomPropertyNotify` |
| the object replaced by a reload | `FileReloadPreNotify`, `FileReloadNotify` |

A custom property is compared as its text, not as the value it evaluates to, so today's read does not see a linked property's
value change either. The unit settings are read for every document at every capture, a document left unread included: a unit change can show in neither
the stamp nor the save flag, and the rule does not rest it on `UnitsChangeNotify`.

This rule covers only the session read. The checks on referencing assemblies and on the components of an assembly creation are
separate and stay.

### Protected parts of an assembly edit (Debug builds only, off by default)

A live assembly edit reads each part it protects twice. `clean-protected-parts.txt` in the data root (`off`, `shadow`, `on`),
read by Debug builds alone, applies the same rule to the second read, with `SketchSolveNotify` subscribed as well (deleting a
sketch relation with no sketch open changes what the read reads and raises nothing else). Only the content read is ever left
out. The settings read (unit preferences, every configuration's material, the appearance) is made as before: a unit-system change
leaves flag and stamp as they were and raises only `UnitsChangeNotify`, and no spike tried materials or appearance. The restore
pass after a failure reads in full. After a `ForceRebuild3` every part raises notices and is read. The result names the parts
left unread in `protectedPartsUnchangedByNotices`; the log line says `protected-parts`.

One worker log line per write (`job.cleanShadow`, or `job.cleanShadow.DISAGREEMENT`) gives the documents and how many were
clean, the later reads, how many were or would have been left out, why the others fell back, every disagreement (the rule said
untouched and the full read differs, by kind; with `on` a read left out is not compared), the time of the later full reads and
of those that could be left out, and the time the cheap checks and the subscriptions took; it ends `mode=on` when on. It names no
document and no path. A rule that cannot work says so in its line, after whatever it had found by then, and leaves nothing
more unread; it never fails a write. A document the rule would have skipped whose full read then failed is a disagreement of
kind `read-failed`. Each subscribed document's COM reference is kept until the subscriptions have ended.
