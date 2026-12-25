# SPEC/12: write speed

Status: step 1 in progress (started 2026-12-24).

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

## CommandInProgress

Built; not yet measured or proven against SolidWorks. **Off by default** until the live test passes.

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
- Every write job's result carries a `commandInProgressOn` finding, which the tray also shows, when the flag reads true after
  it, saying whether it was on before, is still to be given back by SW-Agent, or came on and is not SW-Agent's, and that
  restarting SolidWorks clears it.
- Input released by the user ends the hold, not the flag: the STA is in the snippet, so the flag goes back when the snippet ends.
  Likewise a SolidWorks dialog raised inside a snippet keeps the flag on until it is answered. The flag blocks no user input
  (spike 6).
- **Development setting** for the live A/B: the file `command-in-progress.txt` in a **test instance's** data root, holding `off`,
  `reads` or `reads+snippet` (any case). A normal install never reads it. A missing, empty, malformed or unreadable file is
  `off`. The worker reads it once, so preflight and act cannot differ; restart the worker to change it. `off` is the behaviour
  before this change (the open-session capture's own scope of #60 stays).
- **Logs:** `job.commandInProgress <job> <tool> <mode>` for each write job and, in a test instance,
  `job.commandInProgressSnippet <job> <mode> start=<flag> end=<flag>` around each snippet. An A/B run discards a write whose flags do
  not match its mode. The time spent switching the flag (its calls and journal writes) is the `commandFlag` phase of a write's
  timing.

A part becomes the default only after a live test shows the same results with it, and that the save veto, the change notices,
the user-busy check, the dialog watchdog, screenshots and UI commands behave as without it.

### The flag is counted

SolidWorks does not keep a boolean: each `true` set needs its own `false`, and the flag reads true until the last one, also
after the process that set it has ended. Seen on SolidWorks 2026 on 2026-12-25 (the first live run of `reads+snippet`,
change `c-part-dimension`): `Kit.Batch` inside the snippet's hold set `true` over `true` twice, the hold gave back one `false`
and one retry, the flag stayed on for every later job and worker, and the journal entry was dropped. A third party reports the
same on SolidWorks 2023 (github.com/soheil-mp/solidworks-mcp issue 14). The live check below must confirm it.

The rule, everywhere SW-Agent touches the flag:

- set `true` only while it reads false; give back exactly one `false` for it; never set `false` for anything else;
- the journal entry, keyed by the SolidWorks process and start time, is the debt. A `false` that fails (a rejected call) leaves
  it, and it is given at the next read section or batch, at the start and end of a job, on the idle status tick (for 2 minutes
  from the first failure), or by the next worker's replay;
- a `false` that returns is given, whatever the flag reads afterwards. Still true means another holder; setting `false` again
  would take theirs (`journal.commandInProgressStillOn`). A SolidWorks that silently ignored a `false` would look the same and
  is not retried: none has been seen, and the receipt says the flag is on;
- a flag that reads false owes nothing;
- `Kit.Batch` an unrestricted snippet never disposes is restored when the snippet ends (`batchLeftOpen`).

A snippet's own `var old = app.CommandInProgress; app.CommandInProgress = true; …; app.CommandInProgress = old;` leaks one
count whenever `old` was true, which under `reads+snippet` it is. SW-Agent cannot tell that count from an add-in's, so it
reports it and does not clear it. Snippets should not touch the flag.

Versions before this change, including the installed `7303395` and `main`: the open-session capture's hold (#60) and
`Kit.Batch` each set `true` only over `false` and give back one, so neither leaves the flag on by itself. It can stay on there
when a snippet sets it itself without a matching `false` (the pattern above inside `Kit.Batch`, for one), and when an
unrestricted snippet leaves `Kit.Batch` undisposed, until a later worker replays the journal.

**Live check** (a disposable SolidWorks, a test instance, an outside process reading `CommandInProgress`):

1. With SW-Agent idle and the flag false: set `true` twice, `false` once; it must read true. Set `false` once more; it must read
   false.
2. `reads+snippet`: an `agent-v1` dimension edit of a visible part inside `Kit.Batch(ctx.Document!)`, with a checkpoint. After
   the job the outside read is false, the result has no `commandInProgressOn` finding, the worker log has
   `job.commandInProgressAfter … before=False after=False` and no `journal.commandInProgress*` line. Repeat with a STEP export, a
   first save, an assembly suppression in `Kit.Batch`, and an unrestricted snippet that uses `Kit.Batch` and `Kit.Docs.SaveOpenPart`.
3. The same in `reads` and `off`, after restarting the worker.
4. An unrestricted snippet that begins `Kit.Batch` and does not dispose it: false afterwards, with `batchLeftOpen`.
5. Kill the worker during a snippet in `reads+snippet`: the recovering worker leaves it false.
6. Set `true` once from outside, run a write, read true with the "already on" finding; set `false` once from outside, read false.

