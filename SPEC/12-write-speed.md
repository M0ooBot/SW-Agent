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

All writes, heavy jobs included. Seconds, median / p90.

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

Built; not yet measured or proven against SolidWorks.

- **Reads** (on by default): `CommandInProgress` is held, journaled, over each worker job's own reads: preflight (after its user-busy
  check), the act outside the snippet (including the checkpoint's copy and hidden reopen, and the other SolidWorks calls SW-Agent
  makes there), a checked first save's checkpoint validation, cleanup and its preflight, and `sw_checkpoint_document`. Restores,
  splits and package dry runs are not covered.
- **Snippet** (off by default): the flag is also held while the snippet runs, on the unrestricted and `agent-v1` routes.
- A flag that was already on is left alone. A flag SW-Agent found off is off again after the job, also when the snippet set it and
  left it on. A killed worker's journal entry sets it back.
- Input released by the user ends the hold, not the flag: the STA is in the snippet, so the flag goes back when the job ends.
  Likewise a SolidWorks dialog raised inside a snippet keeps the flag on until it is answered. The flag blocks no user input
  (spike 6).
- **Development setting** for the live A/B: the file `command-in-progress.txt` in the worker's data root, holding `off`, `reads` or
  `reads+snippet`, read at the start of each job and logged as `job.commandInProgress`. `off` is the behaviour before this change
  (the open-session capture's own scope of #60 stays).

The snippet part becomes the default only after a live test shows the same results with it, and that the save veto, the change
notices, the user-busy check, the dialog watchdog, screenshots and UI commands behave as without it.
