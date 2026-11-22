# Phase E live part capture

On 2026-11-20, SolidWorks 2026 SP0, revision 34.0.0, started with no documents open. A pinned Phase D debug worker prepared a disposable copy of the Spike 02 part and opened it as `dimension.SLDPRT` in `C:\SwAgentSpikes\fixtures\phaseD-undo-69a3dcfe2b7b4acaa6ab6d60f816bdca`. All programmatic model reads ran through a SolidWorks Host worker. The user performed the edit, save, undo and Save As in SolidWorks.

| Original part, Default configuration | `D1@Boss-Extrude1` | Update stamp | Save flag |
| --- | ---: | ---: | --- |
| Fresh disposable copy | 20 mm | 138 | Clear |
| User changed the depth and saved | 25 mm | 148 | Clear |
| User pressed Ctrl+Z once | 20 mm | 148 | Clear |
| User used Save as copy and continue | 20 mm | 158 | Set |

The original remained at its path. Its length (113,295 bytes) and last write time (2026-11-20 10:11:20.0601451 UTC) matched the 25 mm save at both later samples. The change in stamp and save flag occurred between the post-undo sample and the post-copy sample. This UI route did not preserve the original's clear save flag.

The user opened `live-20.SLDPRT` in SolidWorks after saving the copy. A verified read snippet measured 20 mm in both open parts by path. Solid body measurements after copying returned the same volume (0.00011483517687777564 m³) and center of mass (−0.0027019486317721654, −0.00040278196994042085, 0.0107937006765996312 m) in both models. The approximate model box also matched, spanning 35 mm along Z. The run did not measure solid geometry between the undo and the Save As action, so these measurements cannot establish when the body geometry first reflected the undone dimension.

After the user closed the copy, the worker confirmed the disposable original was the only open document, closed it without saving and reopened it read-only. The original disk file measured 25 mm, Default configuration, stamp 148 and a clear save flag, with the same file metadata as at the save. A separate scoped read of the closed file measured a volume of 0.00013989579662823846 m³ and center of mass (−0.00241450645072853, −0.00037432332821828586, 0.0128907459922965267 m). Its approximate bounds matched the 20 mm models. The direct depth and solid measurements distinguish the copy's saved model from the original disk model. The final SolidWorks inventory contained zero open documents.

## Silent worker capture

Later on 2026-11-20, the user repeated the 25 mm Modify, Save and hand Undo sequence on a new
disposable `dimension.SLDPRT` in
`C:\SwAgentSpikes\fixtures\phaseD-undo-673c0d1c38724579877e17d942a352c8`. The
[opt-in worker probe](06-input-holdoff.md#reproduce-the-probe) made the
`IModelDocExtension.SaveAs3` call with **Copy** and **Silent**. Capture was the first Host
action after Undo, before any volume read or explicit rebuild.

| Measurement | Source before capture | Source after capture | Saved original reopened read-only |
|---|---:|---:|---:|
| `D1@Boss-Extrude1` | 20 mm | 20 mm | 25 mm |
| Update stamp | 148 | 158 | 148 |
| Save flag | Clear | Set | Clear |

The copy was written to
`live-copy-7da6f044eea34b2cabbecf12e10f048a\live-20.SLDPRT`. After capture, separate
whole-part reads returned the same volume for the copy and live original,
`0.00011483517687777562` m³. The saved original measured `0.0001398957966282384` m³.
Its length (112,508 bytes) and last-write time (2026-11-20 10:26:32.0112661 UTC) matched
the pre-capture samples. The worker reported `sameSourceState: false` because the source
stamp and save flag changed. The final inventory was empty.

Both copy routes captured the divergent live geometry and left the original disk model
at 25 mm. Both also dirtied the live original in the measured clean Undo state. The
[floating PropertyManager trial](06-input-holdoff.md#2026-11-20-host-owned-hold-off)
confirmed 20 mm geometry after hand Undo before any explicit rebuild or copy. The
22 mm restore round trip and loaded-dependency cases remain to be measured.

## Next trial: copy with AvoidRebuildOnSave

The SolidWorks API lists `swSaveAsOptions_AvoidRebuildOnSave` as a native-format
Save As flag. The trial adds only that flag to `SaveAs3(Copy | Silent)` to test
whether the measured save-flag and stamp change can be avoided while still
serializing the rebuilt solid geometry. The SolidWorks API does not establish
that combination's behavior for this part. [SaveAs3 API](https://help.solidworks.com/2026/english/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IModelDocExtension~SaveAs3.html?format=P&value=) · [Save As options](https://help.solidworks.com/2025/english/api/swconst/SolidWorks.Interop.swconst~SolidWorks.Interop.swconst.swSaveAsOptions_e.html?id=2.10.1.702)

1. Use the [opt-in Debug build and pinned runner](06-input-holdoff.md#reproduce-the-probe)
   with a separate, empty disposable SolidWorks 2026 process. Call `fixture("prepare")`
   and `fixture("open", fixture="dimension")`. Check the reported 20 mm Default baseline.
2. In the disposable window, double-click the extrude depth dimension, change
   it to 25 mm in the Modify box, save with Ctrl+S, then press Ctrl+Z once.
3. Immediately run `compare_capture()` in the Python prompt. The capture must
   be the first worker action after Undo. The run records the source depth,
   stamp, save flag, configuration, path and disk fingerprint on both sides of
   the copy call. It measures the copy and live source by volume and reopens the
   original read-only to confirm 25 mm persisted. It closes the original
   without saving and checks the final document inventory is empty. The files
   remain in the disposable directory for inspection. If the final inventory is
   nonempty after an error, close only those disposable windows without saving.
4. For the control, prepare a fresh fixture, repeat the same hand steps and run
   `compare_capture(avoid_rebuild=False)` with the stock options.

The standalone fixture passes only if SaveAs succeeds without errors or warnings, both the live sample and disk fingerprint
are preserved, the two volume measurements match the 20 mm solid, the reopened
original reads 25 mm with the corresponding solid volume, and the session is empty at the end. A pass still requires
the separate dependency and restore proofs in the E2 specification.

An unattended control on SolidWorks 2026 SP0 used a clean 20 mm part with 20 mm
also on disk. The Host applied `Copy | Silent | AvoidRebuildOnSave` (11). The
source stayed at stamp 138 with a clear save flag and the same disk identity and
SHA-256. The copy and source each measured 0.00011483517687777564 m³. The
original reopened at 20 mm and the final inventory was empty. Repeating the
control through `compare_capture()` returned `fixturePassed: false`, as expected
when the original disk file contains 20 mm. This exercised the measurements,
pass condition and cleanup before the attended divergent-state trial.

### Attended hand Undo, November 20

On SolidWorks 2026 SP0 (revision 34.0.0, disposable PID 56632), the user set
`Boss-Extrude1` to 25 mm, saved and pressed Undo once. The first Host action
after Undo passed the clean 20 mm precheck. `Copy | Silent | AvoidRebuildOnSave`
returned error bits 0 and warning 2 (`swFileSaveWarning_NeedsRebuild`). The
probe treated the warning as a failure before taking its post-copy live sample
and disk fingerprint. The runner then reopened the original at 25 mm, Default
configuration, stamp 148 and a clear save flag. The persisted copy measured
0.00011483517687777563 m³ and the original 0.0001398957966282385 m³ in
independent reads. The final open-document count was zero. The measurements
separate the two persisted geometries. The original's live save flag and stamp
immediately after copying remain unknown for this run.

The user repeated the edit, save and Undo on a fresh part in the same process
for the `Copy | Silent` control. Both copy and live source measured
0.00011483517687777563 m³. The source depth stayed at 20 mm, but its update
stamp advanced from 148 to 158 and its save flag changed from clear to set.
The disk fingerprint matched across capture. The original reopened at 25 mm
with stamp 148 and a clear save flag. Cleanup verified zero open documents.

A fresh `AvoidRebuildOnSave` retry stopped at the clean 20 mm precheck, before
`SaveAs3`. The refusal omitted the observed depth and save flag. The original
reopened at 25 mm in Default with stamp 148 and a clear save flag. The runner
retained the refusal and verified an empty inventory. This attempt provides no
post-copy measurement.

On a subsequent fresh part the user kept focus in SolidWorks through the edit,
save and Undo. Before any copy call the worker read 20 mm in Default, stamp
158 and a **set** save flag. The precheck refused the capture. The original
reopened at 25 mm, stamp 148 and a clear flag, and the final inventory was
empty. Undo restored the tested depth. The live part was already dirty when
the worker checked it. The warning-producing run above remains the observation
for the clean divergent baseline.

A fresh attended run in disposable PID 89940 started at 20 mm with a clear save
flag and stamp 138. After the user saved 25 mm and pressed Undo once, the first
worker action measured 20 mm in Default with the save flag set and stamp 159.
The precheck stopped before `SaveAs3`. A read-only reopen measured 25 mm on disk,
stamp 149, with a clear flag. The independent disk volume was
0.00013989579662823852 m³, and the final inventory was empty. This reproduces
the live/disk difference. The clean-flag capture remains unverified.

### Unattended recorded Undo control

Spike 02's recorded API dimension edit, save and `EditUndo2(1)` produced the
same clean 20 mm live and 25 mm disk values. The [opt-in pinned runner](06-input-holdoff.md#reproduce-the-probe)
can generate that state and capture it in one Host call. In an empty disposable
instance, call `fixture("prepare")` and then `recorded_undo_capture_control()`.
Leave the prepared files closed. The Host verifies a separate 20 mm baseline
backup before setting and saving 25 mm. It checks that Undo returns to a clear
20 mm document with the post-save stamp and preserved disk fingerprint before
it captures a copy. The runner measures both solids, independently reopens the
disk file, and checks that the inventory is empty. Repeat on a fresh fixture
with `recorded_undo_capture_control(avoid_rebuild=False)` for the stock flags.
If Save3 returns a different file identity or verification fails, the probe
reports the stage and baseline backup path. It preserves the open window
when it cannot verify the same owned document and disk state for cleanup.
The runner independently measures a verified private copy of the saved disk
file and samples the original on either side of the live-volume read. When ownership
checks pass but the sample or fingerprint differs, the cleanup refusal reports both.
The private copy supplies disk geometry evidence even when the original
remains open.
The report marks this run as `recorded-api-undo`. Its
`generatedControlPassed` result covers the generated fixture. The hand-Undo
acceptance case remains separate.

#### Recorded Undo results on SOLIDWORKS 2026 SP0

All four runs reproduced a clean 20 mm live part after Undo at the same update
stamp (148) as the 25 mm save. The captures occurred on fresh private fixtures.

| Capture and verification | Observation |
|---|---|
| Standard silent copy | The copy measured 20 mm. Copying changed the original's save flag from clear to set and its stamp from 148 to 158. Its disk fingerprint held, it reopened at 25 mm, and cleanup ended with zero documents. |
| Avoid rebuild, first trial | The copy returned warning 2 (`NeedsRebuild`), zero errors, and preserved both immediate source samples and the disk fingerprint. During subsequent verification the original became dirty. The cleanup guard preserved the window. |
| Avoid rebuild, instrumented repeat | The 25 mm disk archive measured 139,895.80 mm³. Immediately before the live-volume read the original was clean at stamp 148. Immediately after, it was dirty at stamp 158. Both samples read 20 mm. The live part and its capture measured 114,835.18 mm³. Physical disk identity, length and SHA-256 matched through cleanup refusal. |
| Avoid rebuild, volumes measured only on private copies | The independent disk archive and captured live copy measured 139,895.80 and 114,835.18 mm³, respectively. The original still read 20 mm, clean at stamp 148 after both measurements. Verified cleanup reopened the original disk path at 25 mm and the final inventory was empty. The copy still returned warning 2. |

The last run isolates the side effect of measuring the original. It omits the
direct live-volume check, so it is a diagnostic control. All warning-bearing
copies remain outside the accepted live-write route. The operator authorized
discarding the unsaved fixture changes in the two retained test windows.

### Private rebuild candidate

In the opt-in pinned runner, start with an empty disposable SolidWorks 2026
session. Run `fixture("prepare")`, leave the fixture closed, then run
`rebuild_undo_capture()`. For the attended variant, call `fixture("prepare")`
and `fixture("open", fixture="dimension")` in the same runner. In that open
window, save a 25 mm edit, press Ctrl+Z once, and run
`rebuild_undo_capture(recorded=False)` as the first worker action after Undo.
The attended probe leaves the original window in place if private
verification fails.

The candidate accepts only a successful capture with zero errors and exactly
`swFileSaveWarning_NeedsRebuild`. It keeps the raw capture and archives the
25 mm disk file. The worker clones the captured file in the same private
directory and opens private parts without showing their windows. It checks the
standalone reference inventory, Default configuration, depth, rebuild status
and per-feature error and warning flags. The first open of the clone allows
the observed load warning `swFileLoadWarning_NeedsRegen` (32). The worker
forces a rebuild on the writable clone, verifies the known volume and centre
of mass, requires a warning-free save, and repeats the geometry and feature
checks after a warning-free read-only reopen.
The only volume reads are on private files. The report includes the source
window and save flag after each private open, inspection and close. The runner
checks the original sample and disk fingerprint through the read-only reopen,
then verifies an empty inventory.

An initial visible-open trial confirmed the capture itself preserved the
original at clean stamp 148 and left the 25 mm disk fingerprint intact. The
original was dirty at stamp 158 after the 25 mm archive inspection and close.
The probe refused cleanup and retained the original window. That trial could
not distinguish the visible open, measurement and close as causes. The hidden
variant records a sample at each of those boundaries.

The first hidden-open trial preserved the clean 20 mm source throughout
inspection of the 25 mm disk archive. It encountered load warning 32 at the
working copy's first open, then closed the private part without modifying it.
The original reopened clean at 25 mm, with an unchanged fingerprint, and the
final inventory was empty.

Allowing the observed initial load warning, the next trial force-rebuilt
the hidden clone from rebuild status 1 to 0. Its save and independent reopen
both returned zero errors and warnings. The reopened clone was clean with
114,835.18 mm³ volume. The independently reopened disk archive held
139,895.80 mm³. The visible source stayed at 20 mm, clean stamp 148. The
report exceeded the bridge's result limit, so the client did not receive the
token to close the original. The compact report retains feature counts,
hashes of the full feature sequences and explicit error and warning details
for flagged features.

After a successful candidate run, `restore_rebuilt_capture_control()` uses
the verified 20 mm artifact as the baseline for the independent standalone
restore trial. The same worker binds that file by identity, length and SHA-256
after the capture cleanup, and verifies it again around the restore trial.

The compact-report run in disposable PID 69404 completed both controls.
The source remained 20 mm in Default with a clear save flag and stamp 148
through private capture verification. The original reopened read-only at
25 mm, clean at stamp 148, with its exact disk fingerprint intact. The
reopened rebuilt clone was clean at stamp 178, with 49 feature rows, zero
feature warnings or errors and 114,835.18 mm³ volume. Its persisted SHA-256
was `612652F43D9D69075AFA1E6E0133BE0C287925836884267029EA60DF977C1F0E`.
The restore control consumed that exact baseline, restored the 20 mm
geometry, and recovered its own pre-restore 25 mm disk bytes and visible
unsaved 22 mm state. Both controls verified empty final inventories.

`privateRebuildPassed` applies to this standalone experiment. The stricter
capture outcomes and public live-write gate keep their original requirements.

#### Attended private rebuild and restore

On November 20, 2026, the user edited `Boss-Extrude1` from 20 to 25 mm,
saved, and pressed Ctrl+Z once in SOLIDWORKS 2026 SP0. The worker sampled
25 mm after the save and 20 mm after Undo. Both samples had a clear save
flag and update stamp 148. Throughout private verification the open part
kept its 20 mm state. Its disk fingerprint was preserved, and the original
reopened clean at 25 mm.

The initial copy returned save warning 2. Its hidden working clone returned
load warning 32 on first open. After a private rebuild, the clone saved and
independently reopened with zero errors and warnings. Its volume was
114,835.18 mm³. The independent 25 mm disk archive measured 139,895.80 mm³.

The separate restore control used the exact rebuilt file from this hand Undo
(SHA-256 `8485553B0264E6163FA26F907B5BD914831B89D4A2B76D9A599ECEEFB530C40A`).
Restore reopened its target at 20 mm. Undo of the restore recovered that
target's exact pre-restore 25 mm disk bytes and the known unsaved 22 mm
edit in its window. A separate document query found zero documents.
The local trace is `C:\SwAgentBuild\e2-component-rebuild-166b139\attended-hand-undo-80760.json`.

## Standalone restore control

The opt-in Debug worker can exercise the restore mechanics using a prepared
20 mm fixture with an empty document inventory. In the same pinned runner,
call `fixture("prepare")` and then `restore_round_trip_control()`. Leave the
prepared files closed. The Host creates a separate `live-restore-*\target.SLDPRT`
under the prepared directory and uses that path throughout the trial.

1. The worker independently reopens the 20 mm baseline and a saved 25 mm
   copy. It puts the 25 mm bytes at the target path, reopens it and edits the
   extrusion to 22 mm in memory. Before closing, it takes a 22 mm SaveAs copy
   and compares the live part and disk fingerprint across capture. It then
   independently reopens the backup and checks its geometry.
2. With the target closed, the worker materializes the 20 mm baseline at that
   same path. It compares the published file hash to the baseline and opens
   the target to check its depth, volume, configuration, references and save
   flag.
3. With the target closed again, the worker puts the exact 25 mm bytes back,
   opens the target visibly and reapplies the known 22 mm dimension. It reads
   the open document and fingerprints the target independently before closing
   the disposable window without saving. The evidence includes the final
   inventory and the retained backups and displaced file paths.

Two runs passed on SOLIDWORKS 2026 SP0, revision 34.0.0, in disposable PID 69444.
The second run used the reviewed worker. The independently reopened 20, 22
and 25 mm copies measured 114,835.18, 124,859.42 and 139,895.80 mm³ respectively.
During capture, the dirty 22 mm source kept its geometry, configuration, save
flag and update stamp (158). Restore reopened 20 mm clean. Undo reproduced
the exact pre-restore 25 mm disk SHA-256
(`4C01CC30CFAC4CBF20EE278A45473C2BA7DA7E58D4BA583D9233C35AC41331CB`)
and the visible dirty 22 mm model at stamp 158. Both runs finished with an
independent empty-inventory check.

The stricter attended capture check also ran on an equal-state control. The
live source, reopened disk file and copy all measured 20 mm geometry, and
the worker preserved the source. The classifier correctly returned
`fixturePassed: false` with all observations present.

`roundTripPassed` covers the generated standalone part and replay of its one
known dimension. The attended trial above also verified the hand-Undo baseline.
Arbitrary unsaved edits and divergent loaded dependencies still need independent evidence. A failure names its stage
and retains the files in the trial directory. The public live restore gate stays closed.

## Open-source STEP export

The original MCP call refused a visible saved part with `preflight_failed`
and named the missing preserving export route. The opt-in control now runs the
actual write preflight and STEP actor on a disposable single-solid part in
`Default`. In the pinned E2 runner, use `fixture("prepare")` and then
`export_open_step_control()` with an initially empty SolidWorks session.

On SolidWorks 2026 SP0, the worker separately opened and measured the persisted
25 mm fixture, opened the same bytes for editing, rebuilt an unsaved 22 mm
extrusion and marked a feature selection. Preflight retained the visible COM
document and a detached solid. The actor rejected an intervening 23 mm live
edit before the write boundary, with an empty output folder and the saved
bytes intact. A fresh 22 mm preflight passed. The isolated native `SaveAs3`
copy reopened hidden and read-only. Its body matched the approved in-memory
solid in place, with the same face, edge and vertex counts. The 25 mm body
failed that comparison. The original path, disk identity and SHA-256, dirty
flag, update stamp, configuration and persistently identified marked
selection matched through publication. The observer found continuous NTFS
coverage, and a separate document query returned zero after cleanup.

The first integrated actor change `c_01M7Y8AA3Y6ASY1TV5N3MY9Y68` published
STEP SHA-256 `DE6955932875A45F0AE8D431DFED3276507A4A0B252A7BAEBE15003A9CD88059`.
Open CASCADE imported that exact output as one valid solid of
124,859.42477796077 mm³. The independently measured 22 mm and 25 mm controls
were 124,859.4247779608 mm³ and 139,895.79662823846 mm³. The actor checks the
native copy's body and the staged and published file bytes. The independent
neutral import is part of the acceptance experiment.

Hashing raw body streams produced different digests for the same unchanged
live solid, with both associated and temporary bodies. The adopted comparison
uses a short-lived worker-held solid and requires the coincidence transform
to be identity. The lease also binds the observed document, saved file and
output scope. [SolidWorks body comparison API](https://help.solidworks.com/2023/english/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IBody2~GetCoincidenceTransform2.html)

Local traces are `C:\SwAgentBuild\e2-component-rebuild-166b139\open-step-exact-gate-01.json`
and `open-step-exact-gate-02.json` in the same directory. The latter includes
the changed-live-source refusal.

The user confirmed **Create STEP** for public `sw_run_snippet` change
`c_01M7Y8RWXCNDF2ENQG4FWRFX7Y` through the tray in an isolated Windows
profile. The job crossed the real bridge write boundaries, published
`dirty-22mm.step` to a new destination and offered backup undo. The worker
reported that input hold-off ended with the operation. A post-job fixture
sample matched the same visible part, dirty flag, 22 mm depth, update stamp
158 and `Default` configuration. The original marked selection matched the
actor's persistent-identity checks. A subsequent independent reopen found
the 25 mm file clean after the probe verified the original disk SHA-256
`A83752B4952736F49561404C44EF657029684C86717BB6B5F7EA6D068ABF2E26`.
The disposable instance finished empty.

Open CASCADE imported the published SHA-256
`D5B68236167F8D6735E71E9F58503B0DC7D0EF9F070FE75D0292101998E8B1A1`
as one valid solid of 124,859.42477796077 mm³. The shim transcript and fixture
samples are in `C:\SwAgentBuild\e2-open-step-proof\attended-02.json`.

### Overwrite and restore while the source stays dirty

On SOLIDWORKS 2026 SP0, an isolated Debug bridge and worker at `176361d`
used the normal confirmation dialog for **Replace** and **Restore**. The
development helper invoked the exact buttons for the approved destination.
Change `c_01M7ZD4N7JBXS04V9XN65E9JDB` backed up the existing 20 mm STEP
and replaced it with the unsaved 22 mm solid. Open CASCADE independently
imported one valid solid from each STEP and measured 114,835.18 mm³ for
the seed and 124,859.42 mm³ for the replacement. The replacement hash
matched the verified publication.

Confirmed restore `c_01M7ZD5DS9GY7V0BZ0T1BF06D8` recovered the exact seed
bytes. The source stayed open and dirty at 22 mm in `Default`, stamp 158,
through both operations. Its saved fingerprint matched the backup, and
guarded cleanup checked the same fingerprint before independently
reopening the clean 25 mm saved part. The final inventory was empty.
The [runner](../../tools/e2-open-step-overwrite.py) uses a pinned disposable
generation, a Windows-local copy of the development approval helper and
Python with the Open CASCADE bindings. The trace and retained publication
are `C:/SwAgentBuild/e2-open-step-overwrite/overwrite-01.json` and
`C:/SwAgentBuild/e2-open-step-overwrite/overwrite-01.step`.
