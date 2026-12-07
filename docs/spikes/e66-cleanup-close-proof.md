# #66: a cleanup close rebuilt another open part

A batch `sw_cleanup_change` stopped at its first close with "SolidWorks could not prove it closed exactly 'PartN'" whenever another
open part had a change SolidWorks had not rebuilt yet. This records the cause, the probes and the before and after runs, on
SolidWorks 2026 SP1.1 (34.1.1), 2026-12-06. Evidence rows: `e66-cleanup-close-proof.jsonl`.

- **Setup**: one disposable SolidWorks 2026 that `spikes/Spike11.Safety` started and held (`s4b-session`), the installed Debug test
  instance `closeproof` (`tools/dev-install.ps1 -Instance closeproof -SkipTask`), Auto mode, the bridge started with
  `--test-commands`, `--test-approve-writes`, `--sw-pid` and `--test-allow`.
- **Driver**: `tools/s11-cleanup-close-proof.py`. `probe` runs unrestricted snippets; `repro` and `control` run agent writes and
  one cleanup.
- **Builds**: before is `spec11/integration` at 5f9f968; after adds the change below.

## Cause

Closing a document makes SolidWorks activate another window, and activating a part with a pending rebuild rebuilds it. The probe
matrix (`probe`, build b85d460; each case on four new box parts, the last one active, one with `D1@Boss-Extrude1` set by
`SetSystemValue3` and not rebuilt; the rows record stamp, save flag, `NeedsRebuild2` and the active part before and after):

| Case | Window SolidWorks activated | The pending part |
| --- | --- | --- |
| `QuitDoc` of an inactive part | the one below it in z-order (the pending part), not the active one | rebuilt (106 → 108), now active |
| `CloseDoc` of the active part | the one below it (the pending part) | rebuilt |
| `ActivateDoc3(pending, false, swDontRebuildActiveDoc)` | the pending part | rebuilt anyway |
| each of the three with `swRebuildOnActivation` set to `swDontRebuildActiveDoc` | the same | rebuilt the same way |
| `ActivateDoc3(target)`, then `CloseDoc(target)` | the previously active part | untouched (106, still pending) |
| the same when the previously active part is the pending one | the pending part | rebuilt |
| the active part closing: `ActivateDoc3(landing)`, `ActivateDoc3(target)`, `CloseDoc(target)` | the landing | untouched |

An assembly holding a saved part that waits for a rebuild reports `NeedsRebuild2` 1 itself; activating the assembly with
`swDontRebuildActiveDoc` rebuilt neither it nor the part (stamps 104 and 106 unchanged). That is one observation, so assemblies and
drawings are still never landings.

The close proof (`FinishClose`) compares every other open document's state, stamp included, after each close, so it saw the rebuilt
part and stopped the batch after its first close. In the #60 runs the part was a tamper victim created right before the first part
the timed batch closed. An unrestricted snippet also rebuilds such a part, because it saves copies of the open documents first; the
driver reads states through an observed read for that reason.

## The change

- **What counts as pending**: a window whose non-frozen features wait for a rebuild (`NeedsRebuild2`'s
  `swModelRebuildStatus_NonFrozenFeatureNeedsRebuild` bit; a frozen feature's pending rebuild is not done by an activation), or that could depend on an open document that does (hidden
  ones included, to the end of the chain, through the references the cleanup's incoming-reference check already reads); a document
  the references do not cover counts as depending.
- **What may take the focus**: only a visible part with nothing pending, no external references
  (`ListExternalFileReferencesCount` 0) and an activation name no other open document shares. Assemblies and drawings are not
  landings until probed further.
- **The steered close**: when another visible window is pending, each close activates a landing (the active document when it can
  be, so the user keeps their window; otherwise a window the cleanup keeps open, then a later artifact), then the artifact. It runs
  inside the close's `requireUnchanged` step, so the artifact's state checks and the final hold and mutation gate run after the
  activations. It skips a busy SolidWorks (`InteractivePrecheck.FindBusy`), requires the activations to leave the open inventory and
  the pending set as they were, checks after the close that SolidWorks returned to the landing, activates the user's window again
  when it stops after an activation (only while the input is held, SolidWorks is not busy, and a fresh read shows the window has
  nothing pending and a unique activation name), and reports `cleanupFocusMoved` whenever the user's window (other than the artifact)
  loses the focus or cannot get it back.
- **The refusal**: the inspection (preflight and the act's recheck) refuses a batch where some close could only activate a pending
  window, before anything is backed up or closed, as `floor.cleanup-rebuilds-bystander` (every mode) with a `nextStep`.
- With nothing pending, closes are unchanged: SolidWorks still moves the focus to the window below a closed one (the control run).

## Before and after

`repro`: five agent parts; a creation whose snippet sets part 1's dimension without a rebuild and then fails retains its new part
right above part 1; the batch closes that retained part first, then parts 2 to 4; part 5 stays open and active. `control` gives part
1 a custom property instead. `active-pending`: five agent parts, a live edit of the active part 5 that sets its dimension without a
rebuild and fails; the batch closes parts 2 and 3, so the close must land on part 1 or 4.

| Run | Before (5f9f968) | After (b85d460) |
| --- | --- | --- |
| repro | stopped at the first close: "could not prove it closed exactly 'Part139'"; part 1 rebuilt (106 → 108); `c_01M9711Y56CBV5M38T9V63F7E5` | 4 closed; part 1 still 106 and pending; part 5 still active; `c_01M974SE13Q5P16K40FVGN2ZXJ` |
| repro, the batch also closes part 5 | stopped at the first close the same way (`c_01M970EBZFPQ7JDP1FS539PGB1`) | refused in preflight, nothing closed, `floor.cleanup-rebuilds-bystander` with its `nextStep` (`c_01M9744XCPKG7G5VN0QD8AQ7HR`) |
| active-pending | not run | 2 closed; part 5 still 106, pending; part 1 became active (landing); `cleanupFocusMoved` reported; `c_01M974GX8G1J8T5W0QRKNXQEWX` |
| control | 5 closed (`c_01M970JGF984N664CPBCSKKKD6`) | 4 closed, the focus moved from part 5 to part 1 as before (`c_01M974W9JQ2X9J9M5T2CG6584M`) |

The re-review build (013fc1f: fresh focus restore, reverse-edge closure, non-frozen pending only) repeated repro (4 closed, part 1
still 106 and pending, part 5 still active; `c_01M976ZEDR9Y39ZM56GQQ256WC`) and active-pending (2 closed, the pending active part
untouched, `cleanupFocusMoved`; `c_01M97745Y4BBDQPH3JZKDR0RHM`): the unrebuilt dimension sets the non-frozen bit.

Every row in `e66-cleanup-close-proof.jsonl` carries the build it ran on; rows before the review fixes are from 42b3a51 (after) and
5f9f968 (before).
