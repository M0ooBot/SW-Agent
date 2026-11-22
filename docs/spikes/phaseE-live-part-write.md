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

## Attended round trip with separate deadlines

On November 21, 2026, a fresh disposable fixture ran through the public
shim on SOLIDWORKS 2026 SP0. The user authorized both restore actions and
each was confirmed with the tray's **Restore part** button. Before and after
each operation a separate worker call read the visible length, save flag,
configuration and stamp. It copied the current saved bytes for independent
reopen and volume measurement.

| Public change | Visible part in Default | Saved evidence |
|---|---|---|
| In-memory edit `c_01M7YE0HYFVTAJRBZ4FST7AESM` | 22 mm, dirty, stamp 148 | Physical file identity and SHA-256 match the clean 20 mm baseline. The disk copy reopened at 114,835.18 mm³. |
| Restore `c_01M7YE5MKRY3YZ5Z17WW0CBZKJ` | 20 mm, clean, stamp 138 | The independently sampled SHA-256 matches the captured live baseline published by the restore. The disk copy reopened at 114,835.18 mm³. |
| Undo of restore `c_01M7YE7T12ETHCPQJY0QCST28A` | 22 mm, dirty, stamp 148 | The independent SHA-256 matches the exact pre-restore saved bytes. The disk copy reopened at 114,835.18 mm³. |

Both restores returned `restored` and offered their own backup undo. The final
inventory showed one active visible part at its original path. The original
saved file's SHA-256 was
`83E6518D4B775740734CF67B44BD4F1204FDAC5D5F59BDC05B580AB2453B75E3`.
Undoing the restore re-published these bytes under a new physical identity.
See `C:\SwAgentBuild\e2-live-memory-baseline\live-write-corrected-101600.json`.

The actor checks file identity, SHA-256 and modification time on both sides
of the writable `OpenDoc6` call. This interval has sampled coverage. Continuous
file observation resumes before any in-memory replay and remains active
through final verification. This control started with equal clean live and
saved geometry. The generated Undo fixture below covers differing live and saved contents.
The hand-Undo fixture and loaded dependency round trip remain separate
acceptance cases.

## Reproduce the Debug candidate

The candidate requires both `EnableHoldOffProbe=true` and
`EnableLivePartWriteCandidate=true` for the reproduction driver.
Use [the pinned fixture runner setup](06-input-holdoff.md#reproduce-the-probe)
and run `tools/e2-live-part-write-candidate.py` with the matching Windows Smoke
output path, disposable PID, start ticks, fixture run ID and evidence
destination. The driver pauses before each confirmation.

The release worker withholds this capability. The candidate is limited to one
active, writable standalone part in Default. The clean pending-rebuild
case requires a verified private rebuild and replay before editing. The replay checks
cover sketch geometry, including free construction segments, and reject
suppressed or unmeasurable sketches. Constraint-only edits and metadata such
as appearance are outside the replay comparison, so the candidate does not
establish a general undo route for independently modified dirty parts.

## Explicit save and restore

The Debug worker also accepts the exact `Kit.Docs.SaveOpenPart` snippet with
`modifies-models` and one existing standalone part path. The worker retains
separate live and disk archives and rehearses replay privately before Save3.
The same disposable SOLIDWORKS 2026 SP0 fixture started at 22 mm dirty in
Default and 20 mm on disk. The operator confirmed both writes in the bridge.

| Public change | Visible part in Default | Independently reopened disk |
|---|---|---|
| Save `c_01M7YFS7EVNK4RPC2MGMRESJ58` | 22 mm, clean, stamp 148 | 22 mm and 124,859.42 mm³. The SHA-256 changed and the file identity remained the same. |
| Restore `c_01M7YFVAY473M85XJ622WPHTV7` | 22 mm, dirty, stamp 148 | 20 mm and 114,835.18 mm³. The SHA-256 exactly matched the pre-save bytes. |

The fixture remained the sole visible document at the approved path.
The pinned repeat saved as `c_01M7YGFVGDBQTH3J14K6KZNMQ2` and restored as
`c_01M7YGHWW6F1DGPFAS1SSNYY0B`. The Windows actor pinned the directory and
original file against rename or replacement through Save3 and readback. The
independent samples reproduced the two rows above and confirmed the saved
file identity remained the same through Save3. Continuous observation covers
the selected file before Save3 and resumes after Save3 through native
readback. The evidence for that repeat is in
`C:\SwAgentBuild\e2-open-save-pinned\explicit-save-pinned.json`.
Replay coverage remains limited to the standalone geometry and state described
above. The previous worker refused the same save request during preflight.
The evidence is in `C:\SwAgentBuild\e2-open-save\explicit-save-trial.json`.
Run `tools/e2-live-part-save-candidate.py` on the verified disposable 22 mm
fixture from the preceding round trip.

For automated confirmation on a disposable Debug instance, start the bridge with
`--instance`, `--test-commands`, `--test-approve-writes`, `--sw-pid`, and the exact matching
`--test-allow PID@UTC_START_TICKS`. Submit the write normally and pass its pending
change ID and the expected action and destination to `tools/approve-dev-write.ps1`
using Windows PowerShell. The bridge's Debug test endpoint dispatches the real
confirmation handler only after its review arms. The test command must match the
pending review's generation, change ID, nonce, plan hash, action and destination.
Poll `sw_change` for the final result. The helper requires a destination under
`C:\SwAgentSpikes` and the bridge must accept the Debug-only test role.

Run `tools/e2-dev-write-approval.py --help` for the pinned Debug round trip. It
checks rejection of an absent instance, a mismatched destination, and a completed
confirmation. The optional Release bridge check verifies it rejects the Debug
instance arguments. The successful commands must return matching plan hashes and
independent samples of the resulting live and saved states.

An earlier Windows UI Automation prototype on November 21 approved Save `c_01M7YJQM35HFPCX2RY25HDY022`
and Restore `c_01M7YJW8N6STRTXSTH1JFKP14T` without pointer input. The
wrong-destination and completed-confirmation requests were refused. The saved
copies independently measured 124,859.42 mm³ after Save and 114,835.18 mm³
after Restore. Restore matched the original saved hash and recovered the 22 mm
dirty live state. The guarded cleanup left no documents open. A Release bridge
rejected the Debug instance arguments and an ordinary Debug bridge without
`--test-commands` rejected the test role. The first Save measurement found a
foreground change. The instrumented Restore measurement saw foreground switch
briefly to the exact confirmation window during its UI Automation invocation.
Evidence is in `dev-approval-first.json` and `dev-approval-first-restore.json`
under `C:\SwAgentBuild\e2-keyboard-after-modal`.

The Debug dispatcher command then approved Save `c_01M7YKJY3BXSJ5T388C8KY6MXH`
and Restore `c_01M7YKM3RR8BXA33NB8FNNQ2QX` on a fresh disposable fixture.
Both requests waited for the actual window to arm. During each invocation,
the same foreground HWND was sampled before and after, and the pointer stayed
fixed. The mismatched destination, completed change, absent instance, and Release
switch checks all refused. The command log redacted approval arguments. The
independently opened disk copies measured 124,859.42 mm³ and 114,835.18 mm³.
The restored file matched the baseline SHA-256, the visible part returned to
22 mm dirty, and the cleanup left zero documents. See
`C:\SwAgentBuild\e2-keyboard-after-modal\dev-approval-dispatcher.json`.

At `0ac58f7`, the Windows Release build and the Debug build with all three
E2 switches enabled finished with zero warnings and errors. All six test
modules ran against that Debug build. There were 2,813 passes, 26 skips and
zero failures. The seven real-bridge tests that had previously timed out on
worker startup passed with the combined capability list.

A separate developer install of that commit registered the Native AOT shim
with a fresh Windows Codex profile. Through the registered plugin, `sw_status`
reported a ready bridge, Kit 0.5.0 and knowledge package 2.1.0. The bridge
was deliberately detached for the registration check. `sw_changes_list`
reported the expected empty history. The receipt is
`C:\SwAgentBuild\e2-registered-0ac58f7\registered-status.json`.


## Clean live Undo state and divergent disk

A disposable SOLIDWORKS 2026 SP0 standalone fixture started at 20 mm with
its save flag clear and stamp 148 after a recorded native Undo. Its saved
file independently reopened at 25 mm and 139,895.80 mm³. The preserving
native copy used `AvoidRebuildOnSave` and returned only save warning 2.
The hidden working copy opened with warning 32. After a private force
rebuild and save, its native bytes reopened with zero warnings.
Before editing the active part, the worker verified its identity, stamp,
save flag and structural inventory and rehearsed the known 25-to-20 mm
change on a disposable copy of the original saved file. The initial
backup records the rebuilt 20 mm geometry from the private copy.

| Public change | Visible part in Default | Independently reopened disk |
|---|---|---|
| Edit `c_01M7YGR5SVA9W7YDQQ6ERCAT32` | 22 mm, dirty, stamp 158 | 25 mm, 139,895.80 mm³, exact original identity and SHA-256. |
| Restore `c_01M7YGSMCW7KG5PA5ER0ZYBZK2` | 20 mm, clean, stamp 178 | 20 mm, 114,835.18 mm³, matching the archived rebuilt bytes. |
| Undo of restore `c_01M7YGVMY8Q6TRTK813R20A0K8` | 22 mm, dirty, stamp 158 | 25 mm, 139,895.80 mm³, exact original SHA-256. |

The actor avoided evaluating the source solid before the edit. The verified
private solid supplied its geometry baseline. The worker retained both live
and disk archives. The trial verified the known driving dimension on the
isolated part. Independent sketch relation and metadata changes remain
outside this comparison. Pass `--recorded-undo` to the same driver to
reproduce this control on a prepared Spike 02 fixture.
See `C:\SwAgentBuild\e2-open-save\divergent-recorded-trial-2.json`.

### Native keyboard Undo through the registered Windows client

A Windows Codex test profile used the developer-installed Debug worker and
Native AOT shim at `0961dbf` on SOLIDWORKS 2026 SP0. The desktop operator
changed the extrusion in the native Modify dialog, saved 25 mm with Ctrl+S,
and pressed Ctrl+Z once. The open part returned to 20 mm with its save flag
clear and its stamp still 168. A private disk copy reopened at 139,895.80 mm³,
the measured 25 mm volume. An earlier control using the Instant3D inline
editor yielded a dirty 20 mm part and a changed stamp after Ctrl+Z.

| Registered-client change | Open part | Independent check at the saved path |
|---|---|---|
| Edit `c_01M7YH8PG4NA3YCNSKFDQACM7Y` | 22 mm, dirty, stamp 178 | Original 25 mm volume, physical file identity and SHA-256. |
| Restore `c_01M7YHAJ1HQZA8524E55SBBNAC` | 20 mm, clean | 114,835.18 mm³, matching the captured 20 mm file. |
| Undo of restore `c_01M7YHM00XNRPDFC8MP5CYCTPW` | 22 mm, dirty, stamp 178, Default | 139,895.80 mm³ and the original 25 mm bytes at the original path, with a new physical file identity. |

The user clicked **Restore part** for each restore. The original and final
saved files had SHA-256 `9C53F3D14598D79AB0A84CDE1EF5E2AC3951A800BAE2F718466C4A6BA5D93D0B`.
The registered responses and independent measurements are under
`C:\SwAgentBuild\e2-hand-undo-registered`.

### Ordinary Release with a clean divergent part

The same registered public request against the ordinary Release Host first
refused a recorded Undo fixture at 20 mm in memory with a clear save flag
and a saved 25 mm part. Change `c_01M7Z6V2JTQPE0230WM7XZ3KP7` stopped
at preflight. An independent sample found the same live dimension, stamp,
configuration, save flag, original file identity and digest.

A subsequent ordinary Release Host used the existing preserving-copy
route on that same window. The raw private copy reopened with warning 32.
The privately rebuilt copy reopened without warnings. The Host compared
strict native state, including sketch relations and document metadata, and
independently reproduced the captured solid by changing only the approved
driving dimension on a copy of the saved file. It then rehearsed the
proposed edit from the rebuilt 20 mm baseline.

| Registered public change | Visible part in Default | Independently reopened saved part |
|---|---|---|
| Edit `c_01M7Z6VFQCABWQB7X54D6AVC7G` | 22 mm, dirty | 25 mm, original physical file and SHA-256 |
| Restore `c_01M7Z6XD76Q92EB17FHXRTNJAE` | 20 mm, clean | 20 mm, independently verified rebuilt live archive |
| Inverse `c_01M7Z6Z528V66SQ61GC41TP4EC` | 22 mm, dirty | 25 mm, exact pre-restore SHA-256 at the original path on a new physical file |

The two restore calls used the ordinary visible **Restore part** action
through the pinned Debug transport's disposable fixture driver. The Release
Host had no test feature enabled. The separate hand-Undo rehearsal also
observed 20 mm live with the same clear flag and stamp 148 after a native
25 mm Modify and Ctrl+S. The full Release round trip above used recorded
Undo. Local traces are `recorded-run.json` and `hand-native-baseline.json`
under `C:\SwAgentBuild\e2-strict-divergent`.

### Fresh confirmation after an interrupted in-memory edit

An isolated test build paused after the native Kit batch changed a clean
20 mm part to 22 mm and before the worker acknowledged verification. The
development driver invoked the installed **Stop now** handler through the
guarded Debug transport. The public change `c_01M7Z78V27G7XCPGC0TZXGYJ60`
recorded `cancelled` and `partial`, retained its two native archives and
offered a conditional backup restore. No recovery write ran at interruption.

A fresh Bridge and ordinary Release Host replayed the partial result. The
registered client found the exact original visible part in Default, dirty,
with the 22 mm volume of 124,859.42 mm³. A new ordinary **Restore part**
confirmation ran as `c_01M7Z7D1JTZ8JV991P4DDHBVG5`. The actor verified the
original physical saved-file fingerprint, separately archived the displaced
dirty part and its disk file, and proved the replay before closing the exact
window. It restored the original saved SHA-256. The registered client measured
114,835.18 mm³ independently in the clean reopened part and the recovery's
saved archive. Final inventory was empty. The trace is
`C:\SwAgentBuild\e2-strict-divergent\recovered-forward-stop.json`.

Fresh recovery requires the original running SolidWorks process, the exact
original saved file and the matching strictly observed dirty result. A
missing or changed manifest gives no restore offer. An interrupted restore
retains its archives and identifies unobserved states when compensation
cannot be verified. Durable restart tests cover `partial`, `verify_incomplete`
and `sw_lost` without treating a lost CAD instance as a live recovery target.

## Independent open part

Before expanding admission, the installed Windows Codex profile refused
the ordinary dimension edit with two separately owned visible standalone
parts. Both stayed clean at 20 mm and stamp 138. The same setup refused
a raw `Save3` request before act. The original trace is
`C:\SwAgentBuild\e2-installed-input\standalone-bystander-red.json`.

The revised Debug worker observed the second part by exact open model
identity and separately watched its live and saved state. The installed
client exercised the edit and both confirmed restores. Independent
queries found both parts open after each operation and the bystander
unchanged at 20 mm, clean, stamp 138.

| Public change | Active target | Saved path evidence |
|---|---|---|
| Edit `c_01M7YP5YENQ2B4C6WM43JHCGWB` | 22 mm, dirty | Original bytes and file identity |
| Restore `c_01M7YP6Z49QWEP7E29Z2R1BV0J` | 20 mm, clean | Verified archived 20 mm model |
| Undo of restore `c_01M7YP8BF983M868DQ1QZQ5B5G` | 22 mm, dirty | Verified original saved bytes |

The raw `Save3` request `c_01M7YP5Y97CSTCX544JRGC1QS7` still refused
before act. The actor reserves this path for the reviewed in-memory
dimension edit and its restores. An observed bystander save or saved
file change carries unknown attribution. If only the final bystander
observation loses coverage, the report records that finding and keeps
the independently verified target receipt and undo route.

In a separate installed run, **Release input** took effect at 09:23:09
UTC while `c_01M7YPMM8RAE8M002DHTEBCTXK` was acting. Desktop automation
switched to the independent part, renamed a selected reference plane
from `x` to `q` at 09:23:46, and returned to the approved part by
09:23:55. The public result verified the target at 22 mm with its
original saved bytes. It listed the independent part under
`changedDuringJob` for its in-memory state, with no save attribution.
An earlier control that returned to the approved part after act resumed
refused the edit with the backup retained.
The restore `c_01M7YPRGGMBJ2P5GRQP4E6T42D` and its inverse
`c_01M7YPSYA8QQXQAN4ZMWBZ13AG` both verified. The target went back to
20 mm clean, then 22 mm dirty. Independent reads confirmed the
bystander stayed open, dirty, and renamed to `q`, with its 20 mm
extrusion and update stamp unchanged across both restores.
The two positive traces are under `C:\SwAgentBuild\e2-live-bystander`
in `standalone-bystander-live.json` and
`standalone-bystander-operated-again.json`.

In the registered Debug client, a native Ctrl+S on the dirty independent
part during released input left the approved target active before
act resumed. The target edit `c_01M7YSKKNVVVX35M591Z5A2YY6` reached
22 mm dirty with unchanged saved bytes. The independent part's dirty
flag cleared, and the job reported the save with unknown initiator
under `changedDuringJob`.

A separate native **Save As** remapped the independent window to
`bystander-remapped.SLDPRT` during released input. The proposed target
edit `c_01M7YSR084FA60HZVX801P805X` refused on the changed inventory
before changing the target. The partial receipt retained its backups,
and independent queries still found the approved part active at
22 mm dirty, stamp 148, with the original saved bytes. After cleanup,
all three saved paths reopened at 114,835.18 mm³ and the inventory was
empty. See `standalone-bystander-save-semantics.json` and
`standalone-release-bystander-save-cleanup.json` in the same directory.

The standalone and paired in-memory edit verifiers distinguish a changed
protected target from an unrelated save. After the durable act boundary,
a change to a target's identity, saved fingerprint or observed file
metadata returns `verify_failed` naming that path under
`protectedFileChanged`. The paired route retains both archives and
avoids reload in this case. An oplock break alone is loss of coverage
and supplies no writer attribution. The native Save notification on a
bystander also supplies no initiator. The installed Ctrl+S control above
therefore reports `changedDuringJob` and retains the verified target
receipt. The Windows regression uses an actual NTFS write to one of two
disposable streams and confirms only the changed path is named. The
registered raw Save3 request refused at preflight. That control did not
execute a save through an admitted in-memory snippet.

In the registered Debug client, Release input took effect after the actor
acknowledged Acting for `c_01M7ZB20JTFFWDR26Q17A6B70R`. Native Ctrl+S
then saved the sole dirty target while the approved 23 mm edit waited at
the test checkpoint. The public result returned `verify_failed` and
named the exact `dimension.SLDPRT` path in `protectedFileChanged`, with
unknown initiator. It retained the backup and supplied no automatic undo.
A fresh native sample found the target clean at 22 mm. Its saved bytes
and independently reopened private native copy shared SHA-256
`39BD5EC5218A3CA2360A5AFBF5F1622CDE41EB28010DFED50449D07649B3CE53`.
The live and private saved models both measured 124,859.42478 mm³.
Closing the clean fixture left an empty public inventory. The trace
`standalone-protected-save-red-01.json` records the edit, release and
saved state. The delayed downstream query returned pending, so
`standalone-protected-save-red-cleanup-02.json` records the independent
native reads and clean teardown without the test delay.

## Release standalone subset

The Release candidate accepts a clean, fully rebuilt standalone part when
its independently reopened saved model matches the visible baseline. It
rehearses the requested driving-length change on a private native copy
before act, and requires its model and solid to match the edited live
part. The original disk bytes remain unchanged during the edit. The
verified manifest identifies the separate saved and live archives,
expected result and expected saved bytes for the inverse.

An automatic restore of a dirty result requires continuous observation
of the exact model in the worker that produced that result. The worker
checks the document identity, update stamp, saved fingerprint, notices
and observed content again before closing the model. A changed or
unobserved dirty result retains the recovery archives. The worker tracks
the most recent dirty result eligible for automatic restore. General
dirty replay and automatic dirty restore after a worker restart remain
outside the Release subset.

In the first registered Release-worker trial, the ordinary edit
`c_01M7YQMXT82M4EG03CV9XVXF4J` verified at 22 mm and preserved the
original saved bytes. Confirmed restore `c_01M7YQP8JGR6GWTPQ4RY3XEW02`
verified at 20 mm clean with the same saved bytes. The confirmed inverse
`c_01M7YQRYYK2B02GXWJQNZ6JG6Z` published and reopened the expected
22 mm dirty state, but the worker reported a partial result after COM
event teardown failed on the previously closed window. Its archives
were retained. Independent queries verified the visible 22 mm state,
the original saved volume of 114,835.18 mm³ and the empty inventory
after cleanup. See `C:\SwAgentBuild\e2-live-bystander` and
`standalone-release-second.json`, `standalone-release-red-cleanup.json`
and `standalone-release-red-final-inventory.json`.

Moving teardown before close exposed a second failure at restore
`c_01M7YRJPJPD9EABNYRKCMGWS63`. The worker refused the window
displacement when detaching from a released model wrapper. The
original target remained open at 22 mm dirty and its saved file still
reopened at 114,835.18 mm³. The observation now owns the model
acquisition until it detaches on the worker STA.

The retained model observer then detected the worker's own native
backup operation before the restore reached the visible window. The
observer now exempts only the exact reserved `swFileSaveAsCopy` path
during the synchronous native copy. It still checks the original disk,
live content, stamp and notices after that copy, and independently
reopens the backup before closing the live target.

The registered Windows client repeated the full cycle on the same
disposable fixture after reopening its saved baseline. Both restores
used the ordinary visible confirmation button, with developer approval
disabled. All three successful receipts retained automatic undo and
the original saved SHA-256.

| Public change | Independently sampled live state |
|---|---|
| Edit `c_01M7YS625B3N3S96VFMCX3WG71` | 22 mm, dirty, stamp 148 |
| Restore `c_01M7YS7FRKZJ7419BT8SK7Y7B1` | 20 mm, clean, stamp 138 |
| Undo of restore `c_01M7YSADZ4VNG5P7RZH0XF0S1D` | 22 mm, dirty, stamp 148 |

A native rename of `Plane1` to `r` on the dirty result did not
change its stamp or drive length. The subsequent restore request
`c_01M7YSEVT0ZME53QHSVS4GAFB0` refused during preflight on the
exact target's content notice. An independent native read confirmed
both the feature name and the dirty 22 mm state. Explicit save and
a direct edit of the dirty result each refused before act. The full
receipt trace is `C:\SwAgentBuild\e2-live-bystander\standalone-release-fifth.json`.

### Confirmed explicit save after releasing input

The original candidate refused a confirmed Save
`c_01M7YTM3TXF1M0D7JK5C69F3RA` when Escape twice released input after
act began. Independent reads found the same 22 mm dirty model and the
original 20 mm saved file. The refusal retained both recovery archives.

Release permits the reviewed `Kit.Docs.SaveOpenPart` request for one
writable standalone part with a continuously observed dirty result
from a verified change in the same worker. Preflight checks its native
content, open model identity and exact saved fingerprint. Save3 uses
the approved path and a pin that excludes file replacement. The
worker stays subscribed through the save and independent verification.
During the native call it exempts only the exact current-path save
notification. The new saved digest is sealed after verification.

The registered Windows client confirmed Save
`c_01M7YV16PKYS8VWPB82K2W1JGJ` in the ordinary dialog. Escape twice
released input at 10:40:27 UTC, before act began at 10:40:36.
The exact file identity remained stable and a separate native open of
the verification copy measured 124,859.42 mm³ at 22 mm, with a clear
save flag in the visible part. Confirmed restore
`c_01M7YV3MMVV8VYAW57A7GEP6W8` recovered the original 20 mm saved
bytes and 22 mm dirty live state. Its inverse
`c_01M7YV6BT9B86JRGRYF6A8XJWF` recovered the exact 22 mm saved bytes
and the clean 22 mm model.

Raw `Save3` refused preflight in `c_01M7YV16BHBH27Z2580FPCVTCP`.
After a separate native plane rename on the clean inverse result,
Save `c_01M7YVAWGZTZ8KTCX7T51HDSY3` refused preflight and preserved
the independently changed feature name and dirty flag. See
`standalone-save-red-timing.json`, `standalone-save-green-first.json`
and `standalone-save-cleanup-green.json` under
`C:\SwAgentBuild\e2-live-bystander`.

## Two standalone edit targets

The installed Windows Codex plugin submitted two distinct standalone parts
to the ordinary Release worker in `c_01M7Z1KJJ0QV6283TCPGTVW7D4`.
The script requested 22 mm and 23 mm in separate Kit batches. Both parts
were visible, clean, saved at 20 mm and independently owned before the
request. Preflight named both paths and refused the request before approval,
backup or act because no two-target recovery route was available.

Independent worker samples confirmed both live depths, viewport handles,
stamps, dirty flags, saved file identities and hashes stayed the same.
The two disposable parts closed cleanly and the final registered query
returned zero documents. The trace is
`C:\SwAgentBuild\e2-open-upgrade-candidate\paired-standalone-release-red.json`.

The held-input native rehearsal sealed independent saved backups for
the exact pair and verified each backup in a hidden read-only reopen.
One trial edited only the inactive first part from 20 mm to 22 mm and
reloaded that part at its unchanged original path. The untouched active
part's entire measured row stayed identical. A second trial ran a
separate Kit batch in each part, leaving the two live depths at 22 mm and
23 mm without saving. Native reloads returned success for the active
and inactive parts in reverse order. Both original 20 mm shapes, clear
save flags, viewport handles, update stamps, original active part and
saved identities and hashes verified. The independently queried final
inventory was empty. The earlier pinning trial stopped before any edit
when sharing denied a strict pin on an already open original. The
successful rehearsal copied the originals through the shared read path
and pinned the independently reopened private copies. Evidence is
`C:\SwAgentBuild\e2-open-upgrade-candidate\paired-standalone-reload-02.json`.

The first registered candidate write `c_01M7Z5RFTG977QVHJ9QXX1EPGV`
used the ordinary two-part approval and independently reopened all four
native baseline archives. It changed the first part to a dirty 22 mm
result, then stopped at endpoint verification. The untouched second
part remained clean at 20 mm. Both saved files retained their exact
identities and hashes. The worker recorded a partial receipt with no
automatic undo and kept all four archives and the pre-act seal. It
preserved the live first part when its calculated geometry hash differed
from its private rehearsal.

An independent native diagnostic captured and reopened the exact dirty
first result, retaining SHA-256
`F0E9DC1E49FC6E225BA6B4D88BA135D4279E1E354D615DEFEE3EFD6C7F7AE3F6`.
The visible first part and private rehearsal had identical feature
names, material, units, appearance and full native structure
measurements. Their native solids had coincident topology and
orientation. The raw mass-property hashes differed between the
visible result and the independently rebuilt copies, and across the
two rehearsals. The retained copy of the actual result matched its visible source. The
diagnostic retained the actual live result before closing either
fixture. Final registered inventory was empty. Evidence is
`public-paired-standalone-01.json` and
`paired-standalone-retained-diagnosis-01.json` under
`C:\SwAgentBuild\e2-open-upgrade-candidate`.

The replacement verifier seals two additional native files, one
independent expected result per member. It compares the original
native body name, solid and sheet inventory, face/edge/vertex counts
and a coincident body with identity transform. It separately compares
strict native content, including the part's feature and sketch
structure, dimensions, material, units and appearance. A restore
checks its current geometry against the predecessor's sealed result,
independently rehearses the desired previous state, and checks the
actual clean reload against the exact saved body before any dirty
dimension replay. Compensation only reloads a member whose current
result is recognized, including its native body.

On the registered Windows client, ordinary approval
`c_01M7Z7WDGKRQVZBTS68GG3QBXV` verified dirty 22 mm and 23 mm
results. Confirmed restore `c_01M7Z83RA89M2WZV7ED71WP891` recovered
20 mm in both original clean windows. Against that diverged native
pair, a stale attempt to restore the first change
`c_01M7Z8BX0KDM3W9DB9H9QJJDGE` refused at preflight and left both
whole rows unchanged. The valid inverse
`c_01M7Z8CGPD9A3TZ4VR11HCW58F` reproduced both original dirty rows
at 22 mm and 23 mm. A second confirmed inverse
`c_01M7Z8MW3KSCQHRM6WHTGW6C8P` restored the exact clean baseline.
The separate fixture samples compared both paths, viewports, active
member, update stamps, dirty flags, native content and saved file
identities and hashes. Two early LF submissions left the clean pair
unchanged because the guarded snippet literal required CRLF. The
paired binder now accepts these two line endings while continuing to
require the exact two reviewed batches.

A separate fresh, guard-registered pair admitted the same LF snippet
through the ordinary dialog in `c_01M7Z91056RMBT23GZF3V8D6DX`. The
worker interrupted after independently verifying exactly the first
member, then reloaded that member in place. The actual receipt was
`compensated` with outcome `restored`, attested both oriented bodies
and retained the six sealed native copies. It offered no automatic
undo. The independently sampled original rows matched exactly. The
untouched second member retained its original window, stamp, shape
and saved file. Both disposable windows closed cleanly. The final
registered open-document query returned an empty list and the
isolated worker and bridge exited normally.

See `public-paired-standalone-04.json` and
`public-paired-standalone-fault-01.json` under
`C:\SwAgentBuild\e2-open-upgrade-candidate`. The injected live
compensation was measured in the original worker.

A separate registered hard-loss trial terminated the exact worker
after its first durable verified member checkpoint in
`c_01M7ZAE4KTKM6DA94XC2E2DWGW`. The outcome was `partial`. Its
historical first member was the attempted, verified 22 mm dirty
result. The second member had never been attempted and its last
verified state was the original clean 20 mm. Both current live and
disk results were reported unobserved. The receipt retained all six
native copies and their manifest seal. After a separate full Bridge
restart, the same receipt was available and an undo request against
the diagnostic build was refused.

A separately attached worker sampled the same two viewports and
saved paths on the original SOLIDWORKS generation. The actual first
member remained dirty at 22 mm without a disk write. The second
member's full measured row matched its earlier snapshot. An
independent zero-warning native reopen verified the retained dirty
first copy, and the prospective private rebuild matched its oriented
body and native content. The disposable pair closed after the
archive verified. The final registered inventory was empty and the
isolated clients exited normally. See
`public-paired-hard-loss-01.json` in the same evidence folder.

The registered Debug worker then reproduced that exact hard prefix in
`c_01M7ZB8HJCE6TQJWBR3W875EYY`. A new worker after a full Bridge
restart re-observed both owned windows, both exact saved files and
both retained oriented bodies on the same SOLIDWORKS process. Its
separate confirmed recovery `c_01M7ZBE7R8ZRAQHGZH7ZWAHRR8` backed up
both live and saved baselines and restored the first part's 20 mm
clean state. Its durable checkpoint recorded an attempt on the
first member only. The independently observed second row and both
saved files stayed exact. A repeat request against the original
interruption refused at preflight after the native first part had
changed (`c_01M7ZBPQ50H6AKS8ZN5MQYAY7Q`).

The separately confirmed inverse `c_01M7ZBQ7SQ1ZVY8TG5HWPV5R84`
reproduced the exact 22 mm dirty first and 20 mm clean second rows
that were observed after worker loss. Its checkpoint again recorded
only the first member attempted. The first part's retained native
copy independently verified before closure. Final registered inventory
was empty and all isolated clients exited normally. The hard-loss,
fresh recovery and inverse were measured using the Debug worker.
Evidence is `public-paired-hard-loss-recovery-01.json` in the same
folder. Both new confirmation headings and buttons have a detached
WPF regression test after correcting the suffix seen in that trial.

### Ordinary Release paired edit and undo

A default Release Host built without opt-in build properties advertised
the paired capability in a framed Ready check with all SOLIDWORKS
attachments disallowed. It reported Kit 0.6.0 and 29 capabilities
with test features disabled. The explicit Release opt-out and default
Debug builds omitted the paired capability.

For the native trial, a Debug worker prepared two guarded disposable
parts and exited. The independently built Release Host ran through a
process-pinned test transport with the ordinary public registered
Windows client and visible confirmations. The transport bound the
SOLIDWORKS process and recorded Release Host SHA-256
`A68F23FF46ADD2315B626F46C76CCDAF56CB942EE687E218E1BD8DC12E80BC72`.
The edit `c_01M7ZCAWHAQE09NC24DS41SVND` verified 22 mm and 23 mm
unsaved in the original windows. Confirmed undo
`c_01M7ZCJFFW5P67TAXJYVJWYSF9` restored both clean 20 mm parts in
place. The independent public read matched both pre-edit rows,
including original paths, viewports, update stamps, active member
and configurations. The receipts verified both oriented bodies and
the unchanged saved identities and hashes. Both parts closed cleanly
and the final registered query showed zero documents. See
`public-paired-ordinary-release-03.json` in the same evidence folder.

The route admits the reviewed dimension Batch on each of two distinct
visible standalone parts with clean, matching live and saved
baselines. It preserves the saved files and the original active
member. Fresh recovery after a worker loss is limited to the exact
durable first-member prefix, unchanged saved files and newly
re-observed original SOLIDWORKS process and native states. Other
interruption states retain their archives and historical observations.
The injected first-member compensation and hard-loss recovery
controls above used Debug fixtures and a Debug worker.
