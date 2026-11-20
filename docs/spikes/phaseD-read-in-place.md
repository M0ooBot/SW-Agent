# Verified read-in-place worker probe

The internal executor brackets a synchronous callback on the worker STA. It requires live
targets, resolves the model-file scope, arms NTFS observation for input files and all saved
open documents, and reconciles the inventory. It compares model content and ordered UI state.
The final pass checks the SolidWorks notification epoch through the disk cutoff and retries
when a notice could invalidate an earlier sample. A job with unresolved evidence withholds
its JSON value. Only the Debug test job uses this executor. The callback receives borrowed
explicit targets and must leave the session UI unchanged.

## Live results

SolidWorks 2026 revision 34.0.0, PID 14944, on Windows build 26300. The worker used an
isolated pinned instance with no documents open before or after the run. Fixtures were
fresh SolidWorks SaveAs copies of the validated Spike 02 part in run
`20261119-031926-spike02`. A new scratch assembly was made on the worker STA from the
default assembly template and saved with a reference to the disposable part. The file
contents were only handled by SolidWorks.

| Worker Debug job case | Result |
|---|---|
| Read the already-open shaft | Default configuration, 49 feature rows, 11 dimension rows, depth 0.020 m. |
| Rename an unrelated open part's extrusion without saving | The same 0.020 m result and one `changedDuringJob` finding naming that part. |
| Rename the already-dirty unrelated extrusion again and save with SolidWorks `Save3` | `verify_failed`, value withheld. The completion fence, file metadata, and `FileSavePostNotify` all supplied evidence for that path. |
| Rename the declared shaft's extrusion without saving | `verify_failed`, value withheld. |
| Read the already-open scratch assembly with a loaded part | Default configuration, 23 feature rows, empty findings. |
| Rename the already-dirty loaded part through a job that declares only its assembly | `verify_failed`, value withheld, naming the loaded dependency. |
| Missing target or closed target | `preflight_failed`, value withheld. The final boundary refused closed targets before invoking a hidden open. |

The log is `C:/SwAgentBuild/phaseD-verification/loaded-dependency-evidence.log`. The
worker's Debug `verifiedReadProbe` accepts `targets` and an optional `holdMs`. Its optional
`editFixture` and `saveFixture` controls accept only part paths prepared by `undoProbe` in
the same worker and instance. The mutation controls are for negative tests.

Reproduce the part cases by starting the Debug worker through Smoke's `WorkerDriver.StartAsync`
against an isolated, empty SolidWorks instance. Send these worker test jobs with
`WorkerDriver.SendTestJobAsync(what, args)` and wait for each result before sending the next.

| `what` | `args` |
|---|---|
| `undoProbe` | `{ action: "prepare", pid, fixtureRun: "20261119-031926-spike02" }` |
| `undoProbe` | `{ action: "open", fixture: "dimension" }`. Use the returned path as `shaft`. |
| `undoProbe` | `{ action: "openAdditional", fixture: "rename" }`. Use the returned path as `bracket`. |
| `verifiedReadProbe` | `{ targets: [shaft] }` |
| `verifiedReadProbe` | `{ targets: [shaft], editFixture: bracket }` |
| `verifiedReadProbe` | `{ targets: [shaft], editFixture: bracket, saveFixture: true }` |
| `verifiedReadProbe` | `{ targets: [shaft], editFixture: shaft }` |
| `undoProbe` | `{ action: "closeFixture", fixture: "rename" }`, then the same action for `dimension`. |
| `verifiedReadProbe` | `{ targets: [shaft] }`. Expect the closed-target refusal. |

The assembly control used the same jobs with a worker-side fixture helper in the Windows
test mirror. The helper called `NewDocument` with the default assembly template,
`AddComponent5` with the open shaft copy, and `SaveAs3` with a fresh destination in the
fixture folder. The two `verifiedReadProbe` requests declared the assembly path alone.
The first omitted `editFixture`. The second passed `editFixture: shaft` while the
first fixture's unsaved rename was still open. The helper closed the assembly before
the two prepared parts were closed.

## Closed-input blocker and remaining integration

In earlier runs, the production RH observer broke during nominal hidden read-only
`OpenDoc6`. The instrumented output reported a downgrade from RH to R, flags 3 and an
exclusive access request of `0x00120196` including write data and append data. The disk
observer therefore lost clean coverage even though no model save was observed. Two scratch
checks showed an unchanged forced per-file USN across the open. That alone is insufficient
evidence of continuous observation. The executor refuses closed declared targets until this
gap is resolved.

Before public dispatch, the worker still needs the verified hidden-open boundary and a
fresh per-owned-input comparison at each release, embedded ownership, support for loaded component configurations other than the available active fingerprint,
and the corresponding live acceptance. The D1 evidence is used for positive part selection and window takeover. Other
unattributed UI changes fail verification. This slice does not restore script-installed UI
state or publish structured findings on the external failure wire.

## Independent review checks

The worker traverses each loaded assembly through its active root and the children on each
component occurrence. The occurrence's referenced configuration and actual loaded model identity
are part of the topology. A loaded occurrence whose configuration differs from the available
active fingerprint, or whose model lacks a matching live baseline, refuses preflight. No
configuration is switched for verification. Non-string dependency payloads fail closed.

The nested live control on revision 34.0.0 used two new scratch assemblies and the prepared
part copies. The top assembly referenced a subassembly. After both assemblies were saved, the
worker inserted the shaft into the subassembly without saving it. A read declaring just the top
assembly succeeded. A later read declaring the same top assembly and renaming the newly added
shaft rejected the result and named the shaft as an input. The log is
`C:/SwAgentBuild/phaseD-verification/review-nested-evidence.log`.

A second pinned test made the shaft dirty, left a changed extrusion name in the first final
comparison, then restored the original name before the disk cutoff. An instrumented scratch
worker switched between its two fixture windows and back to force the verification epoch to
advance. Pass 0 observed the edit across epoch 0 to 2. Pass 1 was coherent at epoch 2 and the
earlier input finding still withheld the value. Logs
`C:/SwAgentBuild/phaseD-verification/review-cutoff-evidence.log` and
`C:/SwAgentBuild/phaseD-verification/review-cutoff-epochs.log` record the result and pass trace.
Both assemblies and parts were closed and the instance returned to an empty inventory.

Direct API renaming and restoring the same already-dirty feature entirely within the callback
did not emit an attributable notice on this revision and left the checked fingerprint unchanged.
This remains within SPEC/04's limitation for transient changes without an observed signal.
Selection and activation notices prompt resampling without attributing a content edit.
Document-specific ModifyNotify is retained as first-dirty evidence when the baseline was clean.
Specific content, configuration and save notices survive verification retries.

The Debug fixtures are authorized only after preparation completes. Each mutating hook checks
the recorded SolidWorks PID and start time, the originally created native file identity and the
open model's COM identity as applicable. File identity queries refuse reparse objects. Tests
exercise denial before the Save3 and QuitDoc callbacks, including a real file replacement and
a symbolic-link control when the Windows account permits creating one.

The gated read-in-place verifier refuses drawing inputs, including untitled drawings, until it can
establish the referenced configurations of views on every sheet. An unrelated open drawing is
still observed under the session checks. A path-only edge between loaded inputs needs direct
occurrence evidence for the same loaded model. Derived-part and assembly external references
whose measured configuration cannot be established therefore refuse preflight.

## Ordinary reads on the same SolidWorks session

The ordinary-read stamp at `c66e5a1` passed separate Windows shim tests on
SolidWorks 34.0.0. A fixture worker prepared the two-body part described in the
[measurement report](phaseD-whole-part-measurements.md). An independent worker
ran `sw_feature_tree` and the allowlisted measurement query with the part open,
with only the smaller body selected, with the larger body hidden and the part
dirty, and after the fixture had closed. All eight reads passed. The open cases
preserved the sampled selection, visibility, configuration, save flag and update
stamp. A fresh worker confirmed zero documents and three enabled visibility
defaults after the closed reads. The local records are
`C:/SwAgentBuild/d3-stamp-live/verify-final.log` and `after.json`.

A counting interop test with 25,000 reported open documents observed ten COM
calls across both stamp samples for an untitled active part. This measures the
stamp itself. A requested inventory or feature traversal has its own cost.
Large-assembly client latency remains a separate acceptance test.

## Concurrent edits through the public snippet tool

On SolidWorks 34.0.0 the native shim dispatched a read of the 20 mm shaft
through `sw_run_snippet`. After the callback measured the depth and signalled
its checkpoint, a second worker edited a separately identified disposable
model on its own STA. Both workers used the same reserved SolidWorks instance.

| Second worker's action | Public result |
|---|---|
| Rename a feature in the clean unrelated part | Returned 0.02 m and named the part in `changedDuringJob`. |
| Rename another time in an already-dirty unrelated part | Returned 0.02 m and named the part in `changedDuringJob`. |
| Rename and save the unrelated part | Returned `verify_failed`, named the part, and included a SolidWorks save, an oplock break and a metadata change. |
| Rename the measured shaft's extrusion | Returned `verify_failed` and named the shaft in `inputChanged`. |

Neither failure returned a value or a full-result path. All four runs ended
with zero open documents. A fresh worker confirmed the empty inventory and
three enabled visibility defaults. The local record is
`C:/SwAgentBuild/d4-hand-2bd5681/bracket.log`.
