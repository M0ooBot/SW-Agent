# Phase D spec review

One Astra subagent reviewed the coordinator's [Phase D draft](../../SPEC/04-phaseD-shared-state.md). The coordinator revised the spec and the design overview. The same reviewer checked the revisions and closed all five findings at spec level.

| Finding | Revision and acceptance evidence required |
|---|---|
| A file can be written and returned to its original size, timestamp and contents. | §3 requires continuous observation through verification. §8 tests a timestamp-preserving overwrite, a write followed by a revert, replacement and lost coverage. |
| An input can change while cleanup shows or reactivates a document. | §3 checks worker-owned documents immediately before release and surviving inputs again after cleanup. §8 includes a change during cleanup. |
| A second edit to an already-dirty bracket leaves its dirty flag set. | §3 compares applicable content signals and reports observable unsaved edits under `changedDuringJob`. §8 repeats the bracket test with a rename on an already-dirty document. |
| Raw COM can alter selection without going through a Kit helper. | §§3–4 cover ordered selection in active and inactive user documents before the script receives COM. §8 exercises a raw selection clear and checks the failure. |
| The original draft left some missing observations and visibility changes without a defined outcome. | §§3 and 6 distinguish preflight refusal, verification failure and interrupted verification. DESIGN §12.1 reflects the agreed behavior. |

The hands-on dimension undo trial in §2 remains open. Implementation must demonstrate file observation on supported storage and selection ownership on real SolidWorks. This review exercised neither.
