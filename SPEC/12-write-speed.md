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
  `Kit.Batch`'s own rebuild stays under it. A `Kit` write called inside a `Kit.Batch` leaves the flag off for the rest of the snippet.
- **Cost:** each read section that is not nested makes five flag calls and two journal writes. Against a stand-in with one
  document, one new part costs 72 extra calls with `reads` and 77 with `reads+snippet`; an unrestricted act 42 and 57, plus 5 in its
  preflight; a checkpoint with its validation 50. (Counted before the holder, assembly feature, protected-setting and assembly
  comparison sections were added.) One section was measured at 4.2 to 4.4 ms.
- **Later, after the A/B:** one journal entry per job, the flag toggled under it, would drop the two journal writes per section.
  Not built: the A/B comes first.
- A flag that was already on is left alone. A flag off before the snippet is set off after it, also when the snippet left it on
  (`journal.commandInProgressCleared`). The flag cannot be told apart by who set it, so this also clears one an add-in set during
  the snippet. A killed worker's journal entry sets it back.
- A restore that did not take is retried at the start of the next job and on the idle status tick. A restore whose call took
  more than 2 s (the message filter's own retries of a rejected call) is not retried at once.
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
