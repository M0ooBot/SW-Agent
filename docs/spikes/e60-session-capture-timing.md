# #60: the open-session capture behind guarded write acts

Guarded write acts slowed down as documents accumulated (#60). This records the measurement, the root cause and the change, on
SolidWorks 2026 SP1.1 (34.1.1). Evidence rows (every act's timings and per-call capture times, every tamper case):
`e60-session-capture-timing.jsonl`.

- **Setup**: one disposable SolidWorks 2026 that `spikes/Spike11.Safety` started and held (`s4b-session`, an empty session), the
  installed Debug test instance `perf60` (`tools/dev-install.ps1 -Instance perf60 -SkipTask`), Auto mode. The bridge started with
  `--test-commands`, `--test-approve-writes`, `--sw-pid` and `--test-allow`; the worker wrote one line per session capture and act
  stage to the file in `SWAGENT_SESSION_TRACE` (Debug builds, `SessionTrace`).
- **Driver**: `tools/e60-session-capture-timing.py`: 16 parts created one by one through `sw_run_snippet` (`agent-v1`,
  `newDocument: "part"`; every fourth a gear blank with a fit spline, the others a box), a live edit of the second part, the first
  save of the last one, seven tamper cases, then the cleanup batches.
- **Builds**: before is `spec11/integration` at 1795aa1 with only the Debug trace added; after adds the change below. Two full
  runs of each, in the same SolidWorks session, 2026-12-06 17:16 to 19:00. Other builders' builds and SolidWorks sessions ran on
  the machine throughout, so single numbers vary by up to two times between runs; the paired reads below alternate on the same
  documents at the same moment.

## Root cause

Confirmed, with one correction. `ClosedStepAct.CaptureSession` reads every open document's full content (feature names,
dimension values, custom properties, `full: true`), and an act calls it several times: a part creation four times
(`AgentWriteAct.cs:124`, `:167` and `RequireBystanders` twice), a live edit and a first save three times. Before the change the
captures were 60 to 80 % of a creation act with 7 or more parts open.

The correction: each document's read also gets slower as documents accumulate. SolidWorks serves every call from another process
on its own thread and, while `ISldWorks.CommandInProgress` is false, updates its interface around each one. A box part's full read
took about 320 ms with 2 parts open and 600 to 900 ms with 16 to 22; a cheap call (`GetUpdateStamp`) stayed under 0.5 ms. So an act
does O(n) reads of O(n) cost.

## Why the full read stays

The update stamp and the save flag do not show every change. Through the API, inside an act's own snippet (the tamper cases) and
on a fresh saved part:

| Change to a bystander | Clean part: stamp, save flag | Dirty part: stamp, save flag |
| --- | --- | --- |
| custom property added (`Add3`) | 106 → 106, false → false | 108 → 108, true → true |
| feature renamed (`Feature.Name`) | 106 → 106, false → true | 106 → 106, true → true |
| dimension set without a rebuild (`SetSystemValue3`) | 106 → 106, false → true | 106 → 106, true → true |

A custom property added through the API moves neither, on any part, and on a dirty part (every untitled part SW-Agent creates)
none of the three moves anything. A cheap comparison of stamp, flag and configuration would pass all of these, so every check
still reads and compares every document's full content.

## The change

`CaptureSession` holds `CommandInProgress` true over its reads (`ReadBatchScope`), when the caller passes the worker journal
(every `agent-v1` write act and the closed STEP act do). The flag is journaled before it is set, like `Kit.Batch`'s, so a worker
killed during the reads leaves an entry the next worker's replay sets back. A flag already true, or an unrestored entry another
holder wrote, is left alone; an entry this worker's own scope could not restore is handled as the last section says. What is read
and compared is unchanged.

Paired reads, alternating the flag on the same documents:

| Read | Flag false | Flag true |
| --- | --- | --- |
| one 24-feature part's feature walk, 21 parts open | 705, 751, 638, 631 ms | 128, 122, 115, 119 ms |
| full read of every open part, 28 open | 117.3, 78.9, 52.5 s | 10.6, 12.7, 5.3 s |
| names, dimension values, properties, stamp and save flag of 5 parts | | identical with the flag false and true |

## Before and after

`workerRunMs` of each act (the act job), and the time inside `CaptureSession` during it:

| Step | Open documents | Act before (run 1 / run 2), s | Act after (run 1 / run 2), s | Capture before, s | Capture after, s |
| --- | --- | --- | --- | --- | --- |
| create part 1 | 0 before the act | 27.5 / 5.6 | 4.9 / 5.3 | 1.1 / 0.6 | 0.4 / 0.4 |
| create part 2 | 1 before the act | 10.3 / 6.9 | 5.3 / 5.6 | 2.5 / 1.9 | 1.2 / 1.1 |
| create part 4 | 3 before the act | 11.6 / 9.2 | 7.0 / 7.5 | 4.8 / 4.3 | 2.3 / 2.5 |
| create part 6 | 5 before the act | 13.4 / 12.3 | 9.0 / 9.6 | 7.4 / 7.1 | 3.7 / 3.9 |
| create part 8 | 7 before the act | 18.2 / 16.8 | 10.7 / 12.1 | 11.3 / 10.7 | 5.0 / 5.6 |
| create part 10 | 9 before the act | 57.4 / 26.5 | 13.1 / 15.2 | 37.7 / 19.1 | 6.6 / 7.1 |
| create part 12 | 11 before the act | 31.7 / 32.0 | 19.2 / 28.8 | 23.5 / 23.6 | 9.6 / 12.9 |
| create part 14 | 13 before the act | 51.6 / 53.7 | 21.6 / 38.7 | 39.6 / 42.3 | 11.1 / 21.5 |
| create part 16 | 15 before the act | 46.5 / 81.4 | 20.5 / 31.6 | 36.5 / 59.9 | 10.5 / 19.0 |
| live edit | 16 | 50.1 / 61.1 | 36.1 / 33.2 | 29.9 / 34.2 | 10.0 / 8.5 |
| first save | 16 | refused (runner) / 67.3 | 47.9 / 38.9 | – / 31.6 | 8.8 / 7.8 |
| all 16 creations | | 486.2 / 426.8 | 202.6 / 284.1 | 320.9 / 296.2 | 94.8 / 139.4 |

Creation act time grows by about 1.1 to 1.9 s per open part after the change, against 2.6 to 5.3 s before; the captures in it by
0.7 to 1.3 s against 2.4 to 4.1 s. What remains per act is mostly the reads themselves, the new part's own ownership capture
(1.2 to 3.7 s, not changed here) and the snippet.

The cleanup batch does not use `CaptureSession` and is not changed. Before, 15 parts closed in 310 s (42.5 s preflight, 264 s act;
its content reads, `CleanupStageBudget.ReadContent`, were 3 to 4 s each). No other cleanup in these runs completed, all for
reasons outside this change, each caused by a tamper victim left with a dimension set and not rebuilt:

- The 12-part batches of the second runs both stopped at their first close with "SolidWorks could not prove it closed exactly
  'Part93'" (before, `c_01M96TZG924V6WK41BZG7VJ7WF`) and "… 'Part118'" (after, `c_01M96W4YENX8450JKQRTVE3SN6`). Closing a part makes
  SolidWorks activate another window, and activating a part that waits for a rebuild rebuilds it, so the close proof saw a bystander
  change (#66).
- The timed cleanup of "after 1" (Part55), the cleanup of the rest in "after, tamper cases" (Part77) and the first cleanup of the
  rest in the review run (Part72) refused before closing anything: "'PartN' changed while its unverified copy was saved". Saving a
  copy of the unrebuilt victim rebuilds it.
- The review run's second cleanup of the rest (a second SolidWorks session, so its Part77 is another part) stopped at its first
  close, nothing closed: "SolidWorks could not prove it closed exactly 'Part77'" (`c_01M96ZHG7KRGV557MV1MJ7A4E9`). Its unrebuilt
  victim, Part72, was still open, so this is #66 again.

## Safety

Every tamper case below ran inside a guarded part creation whose snippet also changed another open part. The clean cases each had
their own saved part in the review run ("after, review", 2026-12-06 19:43); before that the runner reused one clean victim, whose
rename hid the dimension the next case looked up.

| Case | Before | After |
| --- | --- | --- |
| custom property added to a dirty bystander | refused (`verify_failed`, a pre-existing document changed) | refused, the same |
| feature renamed on a dirty bystander | refused | refused |
| dimension set without a rebuild on a dirty bystander | refused (run 2, Part92) | refused |
| custom property added to a clean saved bystander (stamp 106 → 106, save flag false → false) | refused (run 2) | refused |
| feature renamed on a clean saved bystander (106 → 106, false → true) | refused (run 2) | refused |
| dimension set without a rebuild on a clean saved bystander (106 → 106, false → true) | not run | refused (review run) |
| custom property added, then the snippet failed | **not reported**: the act failed with the snippet's error and no finding | the snippet's error and `writeScopeUnreconciled` on `(session)` |

The last row was a gap: a created part's failure path compared no bystanders (only the assembly route did). It now runs the same
bystander and saved-file inspection as the assembly route. The same inspection also runs when the success-path bystander check
refuses a creation, so such a refusal now carries a `writeScopeUnreconciled` finding on `(session)` as well (Part117 and Part77
after, Part92 before has none), as the assembly route's refusals already did.

## The flag is only a speed hint

`ReadBatchScope` never fails a capture. A flag it cannot journal, set or read back means the reads go on without it. A restore that
does not take is retried once; an entry still left is this worker's own, and the next capture or `Kit.Batch` on the same journal sets
the flag back and removes it before deciding, so it neither holds the flag nor refuses batches until the worker restarts. Entries it
did not write (a `Kit.Batch`'s, an earlier worker's) are left alone as before.
