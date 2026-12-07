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

Closing a document makes SolidWorks activate another window, and activating a part with a pending rebuild rebuilds it. Probes on
four new box parts (stamp 106), one with `D1@Boss-Extrude1` set by `SetSystemValue3` and not rebuilt:

| Close | Window SolidWorks activated | The pending part |
| --- | --- | --- |
| `QuitDoc` or `CloseDoc` of an inactive part | the one below it in z-order, not the active one | rebuilt when it was that one (106 → 108) |
| `CloseDoc` of the active part | the one below it | rebuilt when it was that one |
| `ActivateDoc3(target, swDontRebuildActiveDoc)`, then `CloseDoc(target)` | the previously active part | untouched, unless it was the previously active part |
| `ActivateDoc3(pending, swDontRebuildActiveDoc)` alone | the pending part | rebuilt anyway |
| any of these with `swRebuildOnActivation` set to `swDontRebuildActiveDoc` | the same | the same |

The close proof (`FinishClose`) compares every other open document's state, stamp included, after each close, so it saw the rebuilt
part and stopped the batch after its first close. In the #60 runs the part was a tamper victim created right before the first part
the timed batch closed. An unrestricted snippet also rebuilds such a part, because it saves copies of the open documents first; the
driver reads states through `sw_describe_document` for that reason.

## The change

When another visible window waits for a rebuild, a cleanup close is steered: activate a window with nothing to rebuild (the active
document when it can be, so the user keeps their window; otherwise a window the cleanup keeps open, then a later artifact), activate
the artifact, require that the activations changed no open document, and close it; SolidWorks returns to that window. A landing is
activated by its title, so it must have a title nothing else open shares. The inspection (preflight and the act's recheck) refuses a
batch where some close could only activate a pending part, before anything is backed up or closed. With nothing waiting for a
rebuild, closes are unchanged.

## Before and after

`repro`: five agent parts; a creation whose snippet sets part 1's dimension without a rebuild and then fails retains its new part
right above part 1; the batch closes that retained part first, then parts 2 to 4; part 5 stays open and active. `control` gives part
1 a custom property instead.

| Run | Before | After |
| --- | --- | --- |
| repro | stopped at the first close: "could not prove it closed exactly 'Part139'"; part 1 rebuilt (106 → 108); `c_01M9711Y56CBV5M38T9V63F7E5` | 4 closed; part 1 still 106, still waiting for its rebuild; `c_01M970X76BS135W9YEWXJ0TCH0` |
| repro, the batch also closes part 5 (only part 1 left to take the focus) | stopped at the first close the same way (`c_01M970EBZFPQ7JDP1FS539PGB1`) | refused in preflight, nothing closed: "Closing 'Part125' would make SolidWorks activate and rebuild 'Part120' … Nothing was closed." (`c_01M970PX58RRXC052MGN2YN2EA`) |
| control | 5 closed (`c_01M970JGF984N664CPBCSKKKD6`) | 5 closed (`c_01M970S4SDWFPTPG9A2FK2E92D`) |
