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
