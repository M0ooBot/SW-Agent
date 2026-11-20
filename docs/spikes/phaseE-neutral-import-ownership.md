# E1 neutral STEP import ownership

On 2026-11-20, disposable SolidWorks 2026 SP0 processes at revision 34.0.0 exercised three Host STA routines. The fixture was a previously verified standalone AP214 part. Open CASCADE measured one valid solid at 114835.17687777565 mm³. Its SHA-256 was `63a40d7515a908d04cd052ab87d2f6a673723a85b32873a63888fa983beaf8c5`.

| Route | Observed result |
|---|---|
| Hidden `LoadFile4` on an independent neutral copy, with saved import preferences restored | Returned one invisible part with an empty `GetPathName()` and a title derived from the private copy. `SaveAs3(Copy)` staged an independent native file. Its reference list was empty, and reopening measured the same volume and one solid. Normal live cleanup closed the exact model returned by the API. The source and preferences matched their initial state. |
| `InsertImportedFeature` into an inactive private saved part copied from the configured template | SolidWorks opened the blank at its exact private disk path and kept it invisible. Import returned error 0, left the blank clean and created a second hidden, dirty part with an empty path. No output was published. |
| Activate the same private template before insertion | Activation made the private part visible. Cleanup encountered a SOLIDWORKS CAM save prompt for that part. No output was published. The preference journal was empty by the time the experiment ended. |

All transfers used only private files and worker-owned SolidWorks processes. For both unsuccessful routes, the test retired only the exact disposable generation. The user's original SolidWorks process survived. The results, transcript and experimental worker patch are under `C:\SwAgentSpikes\e1-neutral-part-import`.

## Interruption constraint

The existing hidden journal recognizes saved paths. The pending-open check in `JournalReplayer.Newcomers` and the stray report in `HiddenDoc.Strays` both require a nonempty path. An interrupted `LoadFile4` can therefore leave a hidden model that neither check sees. A live COM identity proves which object returned while the opening worker survives. Its derived title supplies a diagnostic after worker loss and cannot authorize a close. The saved-template routes above do not remove that ownership problem without violating the visible-session scope.

Keep effectful `convert-step` outside the supported E1 scope for now. Its existing dry-run remains available. The open acceptance case is a zero-native-target write that converts a standalone neutral input and publishes a native output under the declared output folder. No alternate output format was added.

A dedicated write-ahead neutral-open record is a possible follow-up. Record the expected private source, SolidWorks generation, ownership baseline, and visibility and preference state before acting. A successful worker would use the returned COM identity to verify hidden ownership, verify a reference-free native staging file, close the exact imported object, and confirm the session baseline before publishing. Recovery would report any pathless newcomer and keep the change pending with `left_open`. It would only resume after the residual is gone or its SolidWorks generation has exited. This route still needs real worker termination before, during and after import, an overlapping user open, and a successful confirmed restore. Existing saved-path replay rules remain unchanged.

## Guarded standalone import

The separately versioned `convert-step-part` script imports a closed neutral
input and creates one native part with no model targets. Kit 0.5.0 binds its
reviewed body to an existing STEP input, an existing output tree and a vacant
native part filename. The entry documents the 64 MiB AP214 single advanced
BREP subset, including planar and cylindrical faces and line and circle
geometry. Other entity families, externally linked structures, assemblies
and an occupied output are refused in preflight. The released
`convert-step` folder scan remains available as a dry run.

The empty-session requirement gives recovery an explicit baseline.
Immediately before `LoadFile4`, the worker checks the inventory again. It has
already persisted the pending import, original preferences and visibility
settings. It loads a byte-verified private STEP copy. In the same live STA
call, cleanup requires the exact returned COM object, a sole document, a
matching generated title, no saved path and hidden visibility. An
independent reopen checks for one volumetric solid and no references.
Publication happens after cleanup and verification through the existing
output-tree backup and restore transaction. Restoration uses the
confirmed backup route.

The private exact-script probe on SolidWorks 34.0.0 created one solid of
volume 0.00011483517687777564 m³, preserved the source identity and SHA-256,
removed the output on restore, republished the identical native bytes on
undo of restore, and returned to a vacant destination. Two actual worker
kills used the exact same actor on an isolated owned SolidWorks generation.
A kill before `LoadFile4` replayed both preferences and the visibility
settings and returned to ready on that generation. A kill after
`LoadFile4` reported the exact suspected unsaved title in `left_open`.
Replay preserved the document and no output was published. When only that
disposable SolidWorks generation was retired, the same data slot attached
a new empty generation and completed another conversion and restore cycle.
The regular SolidWorks generation was preserved.

The clean database candidate `2.2.0-e1.11` at `7aea4bf` has ZIP SHA-256
`fd3fc4fc2f11eada1a378808f4a16f02c69d876c43f1f7d51759bba85653a729`.
The developer install refused it under Kit 0.4.0. The Windows shim with
Kit 0.5.0 loaded it and ran verified public change
`c_01M7XMCSCXP9RVH5H27EH0A3Q3` on the replacement disposable generation.
It measured the independently reopened part at 0.00011483517687777566 m³,
returned the backup undo route, and finished with zero open documents.
The actual two-part AP214 assembly was refused before load. An attempt to
reuse the published filename was refused before mutation. `kit_help` linked
the import member to the existing STEP conversion entry, which points to
the exact guarded profile in the candidate. All 21 packaged and sidecar
C# bodies compiled against the Kit 0.5.0 reference, the checked script
wrapper and SolidWorks 2024 interop 32.5.0.48.

Local records are under `C:\SwAgentSpikes\e1-neutral-part-import`, including
`public-final`, `left-open-journal.json`, `left-open-worker.log` and
the isolated before/after/restart receipts.
