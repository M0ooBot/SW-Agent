# Phase E standalone live part edit

The Debug candidate exercised public `sw_run_snippet` through a pinned
SolidWorks 2026 SP0 worker on November 21, 2026. The worker prepared a disposable
`dimension.SLDPRT` and opened it at 20 mm in its Default configuration. Change
`c_01M7YBYPPGN3J43HRJE1KGY58P` applied the reviewed Kit body and verified the
visible document at 22 mm. Independent samples observed the save flag change
from clear to set and the update stamp advance from 138 to 148. The saved
file's physical identity and SHA-256 remained unchanged. Independently reopened
copies of the saved file measured 114,835.18 mm³ before and after the edit.

The first public restore, `c_01M7YC0KPMBQTKE02FFVQT6S9Y`, reached tray
confirmation. The confirmation expired with `not_confirmed`. The final
inventory contained the same visible dirty part. The trial did not execute
either restore.

On the next attended run the operator approved restoring the same fixture.
The visible **Restore part** button submitted change
`c_01M7YDMFBT6KK3Y6YFY2TDCNNK`. The worker replaced the file, reopened the
part, entered verification, and began compensation before its 30-second job
deadline expired. The bridge retained a partial result without an undo receipt.
The original verification failure was unavailable after the worker exited.

A fresh worker found the sole visible part at 20 mm in Default, with stamp
138 and a clear save flag. The file at its original path matched the
pre-restore disk SHA-256 and had a new file identity. A private copy reopened
at 114,835.18 mm³, the 20 mm control volume. The separate pre-restore live
archive reopened at 124,859.42 mm³, the 22 mm control volume. These measurements
establish the live and saved state left by this partial operation. It did not
complete an undo-of-restore. See `live-write-partial-independent.json` and
`live-write-partial-current-pair.json` under `C:\SwAgentBuild\e2-live-memory-baseline`.

The candidate requires both `EnableHoldOffProbe=true` and
`EnableLivePartWriteCandidate=true` for the reproduction driver.
Use [the pinned fixture runner setup](06-input-holdoff.md#reproduce-the-probe)
and run `tools/e2-live-part-write-candidate.py` with the matching Windows Smoke
output path, disposable PID, start ticks, fixture run ID and evidence
destination. The driver pauses before each confirmation.

The release worker withholds this capability. The candidate is limited to one
active, writable, fully rebuilt standalone part in Default. The replay checks
cover sketch geometry, including free construction segments, and reject
suppressed or unmeasurable sketches. Constraint-only edits and metadata such
as appearance are outside the replay comparison, so the candidate does not
establish a general undo route for independently modified dirty parts.
