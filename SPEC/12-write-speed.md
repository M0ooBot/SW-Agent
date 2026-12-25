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
- Every speed claim compares the same fixed set of writes before and after, on the same SolidWorks revision.
- Test writes run on disposable copies, never on the owner's files. A live SolidWorks session needs the owner's OK first.

## Steps

1. **See inside a write.** Record the time of each phase of a write, and of the calls inside the snippet, in the timing
   log. Build a fixed set of test writes modelled on real ones, and take the baseline.
2. **Cut the largest cost,** measure again, repeat.
3. **Report** against the target, with the evidence for anything that misses it.
