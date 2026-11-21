# Phase E visible untitled part creation

On 2026-11-21, the public `sw_run_snippet` call with
`effects: "edits-open-document"` and `newDocument: "part"` returned
`preflight_failed` on a pinned SOLIDWORKS 2026 SP0 worker. Change
`c_01M7Y93DDHRR8HT46A98R9JJH1` named the missing verified route for closing
only the created document on restore. Independent queries returned zero open
documents before and after the request.

The first opt-in STA run created a visible untitled part and a separate dirty
untitled decoy from the configured default part template. It renamed the
created part and stopped when the second sketch did not match its expected
geometry. The stage precedes native capture and restore. An independent
query found the two probe windows still open and dirty. The first runner
had exited and released its document identities, so it left both windows
available.

Two fresh process generations registered their SOLIDWORKS PID monikers and
reported revision 34.0.0. They remained in startup while a journal-file
warning awaited acknowledgement. The warning said that Auto Recover
would be unavailable and another SOLIDWORKS session might be running.
The second process's exact dialog was brought to the foreground while
the original probe part and decoy stayed open.

## Standalone recovery control

With the operator's approval, the Host discarded the two original fixture
windows after verifying their specific process generation, live COM identity,
unique title and empty path. An independent inventory query found zero
documents. The control then ran twice on that same SOLIDWORKS 2026 SP0
generation (PID 80760).

The first retry independently reopened the renamed dirty part's native capture.
Saving directly from the untitled source as a template with
`SaveAs3(Copy | Silent)` changed its title to `recover.prtdot`. The probe stopped
before the restore close. Same-worker scoped cleanup verified the retained
fixtures' identities and state and returned to an empty inventory.

The second retry converted a separate read-only native reopen to a part
template. That conversion preserved the native capture's file fingerprint
and the source part's untitled state. A separate open of the native capture
read both 3D sketches at 20 and 35 mm and found no references. The worker
also rehearsed opening the template as a new untitled part before the
restore close.

SOLIDWORKS accepted the request to use the decoy's name, `Part15`, and
assigned `Part151`. This trial exercised name collision through automatic
suffixing. It did not produce two simultaneous identical titles. The
successful rename to `Part16-renamed` retained the same COM identity as
`Part16`. The close removed that identity while the dirty decoy's
observable state remained unchanged. A later part took the exact retired
title and was refused under the retired COM identity.

Recovery using the rehearsed template produced `Part19`, a new visible
part with an empty path and a distinct COM identity. Both sketch lengths
matched, the save flag was set, and the decoy state still matched. The
final independent document inventory was empty. Evidence for the failed
and passing runs is in `C:\SwAgentBuild\e2-created-part-proof\retry-03.txt`
and `retry-04.txt` in the same directory. Use the restore and recovery
observations only for this standalone fixture. Concurrent window
changes, recovery after worker loss and the confirmed public restore
remain unverified.

## Reproduce the disposable fixture trial

Use the [opt-in Debug build and pinned runner](06-input-holdoff.md#reproduce-the-probe)
on a separate disposable and initially empty SOLIDWORKS 2026 generation.
Call `created_part_control()` and inspect its measured result. No prepared
dimension fixture is needed. The control requests two named 3D sketches
on the created model, exercises duplicate-title handling and a rename, and
takes a private native copy of the renamed dirty part. It independently
reopens the copy and checks the reference list and sketch lengths. It
builds a private template from a separate native reopen and rehearses
recovery before closing the captured source. A same-title replacement then
tests rejection of the retired
identity. The final recovery creates a visible untitled model from the
template and checks the recovered geometry and dirty flag.

The lease binds the live COM identity and SolidWorks process generation.
The worker requires an exact inventory of its visible fixtures before
resolving the current title for any close. It explicitly refuses title
ambiguity and verifies the inventory after closing a fixture. On a
retained failure, the runner may return a cleanup token. In the same runner
and with approval to discard those disposable fixtures, call
`created_part_control(cleanup_token=token)`. Cleanup checks the same
generation, identities, titles, paths, update stamps and save flags before
closing. If any fixture differs, it keeps the windows available.

The public creation gate remains closed. This fixture does not exercise a
confirmed public restore, interruption recovery across worker processes,
or assembly and drawing creation.
