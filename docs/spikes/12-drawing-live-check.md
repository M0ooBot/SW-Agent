# SPEC/12 live check: unrestricted snippets with drawings open (2026-12-25)

SOLIDWORKS 2026 SP0 (34.0.0), safety mode Auto, test instances pinned to a SolidWorks the script started
(`--sw-pid`, `--test-allow pid@start`), disposable part and drawing. Script: `tools/s12-drawing-live-check.py`.
No display setting was changed and the optional hand-drag step was not run.

## Before the fix (853ad0ad)

With a new, unsaved drawing open as a bystander, `ctx.SetResult(1);` failed, and so did the next job:

    preflight_failed: JSON deserialization for type 'SwAgent.Core.Ipc.AgentDocumentState' was missing required properties including: 'configuration'.

## With the fix (19e7e094)

| Check | Result |
|---|---|
| No-op, unsaved drawing open as a bystander | ok |
| No-op, saved drawing open as the declared target | ok |
| No-op, saved drawing open and active | ok |
| Dirty drawing and dirty referenced part: both live copies taken | yes, recovery `unverified-copy` |
| Drawing copy repointed to the part's copy | yes: with nothing else open it lists and loads the part copy, at the unsaved depth (16 mm) |
| Save of the real drawing, not declared | vetoed (`floor.save-writes-bystanders`), `Save3` false, both files unchanged on disk |
| Documents without events (`unobservedDocuments`) | none |
| What's Wrong read of the drawing | 0 items, `NeedsRebuild2` 0, no health changes or failures reported |
| Application errors of the SolidWorks process | none |

While the original part is still open, `GetDocumentDependencies2` on the drawing copy answers with the original part:
SolidWorks resolves the reference to the loaded file of the same name. The receipt's `openCopies` text already says to
close the originals first.

## Measurement: a view moved through `View.Position`

On a clean, saved drawing. Read inside the job, then in the receipt, then by a following job that saves the drawing
without declaring it.

| Edit | `GetSaveFlag` | Update stamp | Notices | Receipt | Next job |
|---|---|---|---|---|---|
| Move, no rebuild | stays false | 103 → 103 | none | nothing changed or dirtied | **no live copy, no veto, `Save3` wrote the file** |
| Move, then `EditRebuild3` | false until the rebuild, then true | 103 → 103 | `ModifyNotify`, `RegenPostNotify` (on the rebuild) | changed and dirtied | live copy, save vetoed |
| `InsertNote` (control) | true at once | 103 → 103 | `ModifyNotify` | changed and dirtied | not measured here (the dirty case covers it) |

So a layout moved by API without a rebuild is invisible to all three signals: the save flag, the stamp and the notices.
The update stamp did not move for any of the drawing edits. In the job that saved it, the drawing was listed under
`saved` with a disk copy of the file as it was before (`earlierState.diskCopy`), so the earlier layout was recoverable;
nothing warned that unsaved work of an earlier state was written. Not measured: a view dragged by hand, and whether
closing such a drawing prompts. Nothing in the product was changed.

## Evidence

On the PC, `C:\SwAgentSpikes\drawing-live\<run>\evidence.jsonl`:

- `20261225-005907-2026`: before the fix.
- `20261225-010037-2026`: the three no-op cases. Its dirty case failed in the script, which read the copy's references
  while the original part was open.
- `20261225-011126-2026`: the dirty case and the measurement.

## Script faults found and fixed

- The fixture job's output folder held the evidence file being written, which it reported as replaced. The fixtures
  now have their own folder.
- The dependency read described above. The check now closes the originals and opens the copy.
