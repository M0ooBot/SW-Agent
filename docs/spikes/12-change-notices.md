# Spike 12: change notices in place of the full re-read (SPEC/12)

Question (docs/spikes/write-cost-map.md 6 B1): may a checked write prove the documents it did not target untouched without
reading each one's full content again?

## Answer

**Yes for a document that was clean when the write started, under the rule below. No for a dirty one.**

On clean documents no change that today's full read sees went untold, in any of the five modes. On dirty documents the same
notices miss renames and unrebuilt dimension changes completely.

### The rule

A bystander may be taken as untouched, without re-reading its content, only when **all** of these hold:

1. Its save flag was false at the write's first reads, made under the input hold, and its events had been subscribed before them.
2. No subscribed notice has arrived on it since, and notice coverage was not interrupted (subscription or handler failure,
   overflow, a closed, reopened or replaced document).
3. At the check its save flag is still false, and its update stamp, active configuration, visibility, selection and path are
   unchanged.
4. The set of open documents is unchanged.

A document dirty at the start keeps today's full read. For a clean one that fails 2 or 3 there are two choices:

- **Keep the first capture** of every document and compare against it, as today. Skips the two later reads. Nothing new can be
  refused. This is the recommended first step.
- **Treat it as changed.** Also skips the first capture, but a notice or a moved value with unchanged content now refuses a write.
  In 159 no-change control runs (921 document checks) the worker's events and the cheap values gave no such false alarm.

### Which events

The worker's own list is enough: nothing has to be added. That is `ReadSessionNotices.Track` (lines 90–110), with
`ComponentConfigurationChangeNotify` on assemblies and `PartUiObservation`'s `UserSelectionPostNotify` on parts. Checked offline
against every clean run: the changes told only by a notice were told by `AddCustomPropertyNotify`,
`DeleteCustomPropertyNotify`, `UndoPostNotify`, `FileSavePostNotify` (with `ModifyNotify`) or `NewSelectionNotify`, all on it.
No by-reference event was needed. The worker's sink must stay subscribed: the save flag alone is not enough (below).

### What is never seen

Changed through the API, the save flag stays false, nothing is raised, and **today's full read does not see it either**, so the
rule is no weaker than today: deleting an equation, the display mode, a drawing note's text, a drawing view's display mode, and
adding a layer. Deleting an equation is the one that matters.

### What it saves (estimate)

Not measured by this spike: no cost run was made. From the known 165–175 ms per document read, a clean share of 86–89% (below),
and three captures per checked live edit:

| Open documents (about clean) | Keep the first capture (skip 2) | Treat notices as change (skip 3) |
|---|---|---|
| 15 (13) | about 4.4 s | about 6.6 s |
| 50 (43) | about 14.5 s | about 22 s |

Against this stand subscribing (15–18 ms a document in spike 51: about 0.3 s at 15, 0.9 s at 50; less if subscriptions the
worker already makes are reused) and the cheap checks, whose cost was not measured.

### What was not tested

- **Changes made by a person's hand** (the spike's 20 hand steps were never run), by add-ins, and redo. Input is held during a
  write, but this is the largest gap: every change here came through the API, from another process or from the listening one.
- SolidWorks 2024.
- More than one change per run, beyond the change-then-save and save-then-undo cases.
- Cost.

SolidWorks 2026 (revision 34.0.0), 2026-12-25/26, on generated documents in the spike's own SolidWorks. Harness:
`spikes/Spike12.ChangeNotices`; how to run it is in `spikes/README.md`.

## Clean documents

| Run | Runs | Changed clean documents told by: flag / other cheap check / notice only / nothing |
|---|---|---|
| `decide-clean`, plain | 56 | 27 / 4 / 16 / **0** |
| `decide-clean`, self-cip | 56 | 27 / 4 / 16 / **0** |
| `decide-clean`, plain, CommandInProgress held over the check's reads | 56 | 27 / 4 / 16 / **0** |
| whole matrix, plain | 188 | 102 / 28 / 23 / **0** |
| whole matrix, self-cip | 188 | 103 / 28 / 23 / **0** |
| whole matrix, cip (two runs, 76 + 112) | 188 | 103 / 28 / 23 / **0** |
| whole matrix, gfx (two runs, 73 + 115) | 188 | 103 / 28 / 23 / **0** |
| whole matrix, self | 188 | 103 / 28 / 23 / **0** |

(The last column counts changed documents, not runs.) Documents already dirty at the start of a run (untitled parts, the
`undo`, `save` and `rebuild-on-*` setups) are read in full under the rule and are not counted. No notice arrived after the
check in any run. The three `decide-clean` runs are sound; each whole-matrix run says `NO CONCLUSION` because some of its rows
are changes that did nothing on a clean document: rebuilds, `ReloadOrReplace` of an unchanged document, and closing and
reopening a part the assembly keeps loaded (and `asm.comp-rename` in the plain run, a tamper fault fixed for the later ones).
The gfx and cip runs were each split in two by pauses; the two parts are read together.

### The save flag alone is not enough: the subscriptions are needed

The full read sees these, the save flag stays false and no cheap check moves, so **only a notice tells**:

part.prop-add, part.prop-delete, part.cfgprop-add, part.cfgprop-delete, other.prop-add, asm.prop-add, asm.prop-delete, drw.prop-add, drw.prop-delete, asm.component-model-prop, derived.prop-add, part.save-undo, part.prop-add-legacy, part.prop-delete-legacy, loose.prop-add, readonly.prop-add, vasm.virtual-prop-add, sub.prop-add, part.rename-and-save, part.prop-and-save, other.rename-and-save, asm.rename-and-save.

That is: custom and configuration properties added or deleted through the API (a *changed* value does set the flag), an undo back
past a save, and anything changed and saved again before the check (there the save's own notices tell).

Told by a cheap check while the flag stays false: part.rollback, part.sketch-edit-norebuild, part.sketch-edit-open, part.select, part.select-clear, asm.cfg-switch, asm.select-comp, asm.select-clear-comp, asm.close-reopen, drw.close-reopen, part.window-close, other.window-open, part.save-as, part.dim-and-save, part.save-close-reopen, other.dim-and-save.

### Changes the full read does not see, on clean documents (the save flag stays false)

| Case | Notices |
|---|---|
| part.eq-delete | **none** |
| part.display-state-add | ConfigurationChangeNotify |
| part.units | UnitsChangeNotify |
| part.display-mode | **none** |
| asm.comp-move | ComponentMoveNotify |
| asm.comp-lightweight | ClearSelectionsNotify, NewSelectionNotify, ComponentStateChangeNotify2, ComponentStateChangeNotify3 |
| drw.note-change | **none** |
| drw.view-move | dispid 61 |
| drw.view-scale | SketchSolveNotify |
| drw.view-display | **none** |
| drw.layer-add | **none** |
| asm.comp-resolve | ClearSelectionsNotify, NewSelectionNotify, ComponentStateChangeNotify, ComponentStateChangeNotify2, ComponentStateChangeNotify3 |
| lwasm.resolve-all | ClearSelectionsNotify, ComponentStateChangeNotify, ComponentStateChangeNotify2, ComponentStateChangeNotify3 |


The bold ones are the "never seen" list above. For the others a notice arrives, so the rule is stricter than today's read.

## Delivery

One run, on 2026-12-26 with a CFD run loading eight cores, so **delays are under load**. The spike's own verdict is `FAILED`:

| Kind of change | Verdict | What it was |
|---|---|---|
| custom property (2 × 300) | pass | every notice had arrived when the change call returned |
| suppression (2 × 60), component visibility (2 × 100) | pass | the same |
| rename (2 × 200) | no evidence | `Feature.Name` raises no notice at all, as in the matrix |
| rebuild (2 × 60) | **fail** on one point | all 120 notices had arrived by return, but a second reader polling *during* the changes saw the update stamp move before `RegenPostNotify2` in 13 and 15 of about 260 polls, never by more than one |
| listening thread blocked | pass | notices arrived while it was blocked |

The rebuild failure does not touch the rule: the check runs after the change call has returned, and the stamp it reads shows the
rebuild by itself. The call also waited for a slow handler in every kind that raises a notice, and old subscriptions kept
delivering after `ReloadOrReplace` and after closing and reopening a part held by an assembly.

## The original proposal: rejected on dirty documents

Re-reading only documents with a notice or a changed stamp, flag or configuration misses 12 changes on dirty documents. All 12
repeated when run again by itself. `pilot` passed on its third attempt (two fixture faults), and `decide` in plain mode answered
**NO: a content miss repeated**.

### The misses on dirty documents

Each row: dirty document, mode `plain`, content differs in the full read, **no notice**, stamp/flag/configuration unchanged,
and re-reading selection, visibility, feature count and path as well would not catch it. Missed in both runs.

| Case | Changed document | API call | Read back, before → after |
|---|---|---|---|
| part.feat-rename | saved part | `Feature.Name` | a sketch's name in the tree |
| part.dim-rename | saved part | `Dimension.Name` | D1@Boss-Extrude1 → Depth@Boss-Extrude1 |
| part.dim-value | saved part | `SetSystemValue3`, no rebuild | 0.01002001 → 0.011022011 |
| part.dim-value-legacy | saved part | `Dimension.SystemValue`, no rebuild | 0.01002001 → 0.011022011 |
| other.feat-rename | part loaded only as a component | `Feature.Name` | a sketch's name |
| other.dim-value | part loaded only as a component | `SetSystemValue3` | 0.008008 → 0.0088088 |
| asm.component-model-dim | the same, through the assembly's component | `SetSystemValue3` | 0.008008 → 0.0088088 |
| loose.dim-value | hidden part, no assembly | `SetSystemValue3` | 0.007007 → 0.0077077 |
| vasm.virtual-dim | virtual component | `SetSystemValue3` | 0.007007 → 0.0077077 |
| asm.feat-rename | assembly | `Feature.Name` | a plane's name |
| asm.mate-value | assembly | `SetSystemValue3` on a distance mate, no rebuild | 0.0201 → 0.0301 |
| untitled.feat-rename | part never saved | `Feature.Name` | a sketch's name |

So the gap is renames of features and dimensions, and dimension values set without a rebuild. SolidWorks raised neither
`RenameItemNotify` nor `DimensionChangeNotify` for them (the help documents the latter for the Dimension dialog only), and
`ModifyNotify` fires only when a document is first dirtied. No event subscription can close this: nothing is raised.

One exception to note, not to rely on: the same dimension change on the **untitled** part did raise
`ConfigurationChangeNotify` (and was caught by that alone).

### Every `decide` case, dirty documents

| Case | Verdict | Full read differs in (changed document) | Notices on it |
|---|---|---|---|
| part.prop-add | caught | content | AddCustomProperty, ConfigurationChange |
| part.prop-change | caught | content | ChangeCustomProperty, ConfigurationChange |
| part.prop-delete | caught | content | DeleteCustomProperty |
| part.cfgprop-change | caught | content | ChangeCustomProperty, ConfigurationChange |
| part.feat-rename | MISS, again MISS | content | none |
| part.dim-rename | MISS, again MISS | content | none |
| part.dim-value | MISS, again MISS | content | none |
| part.eq-change | not-applied | none | none |
| other.prop-add | caught | content | AddCustomProperty, ConfigurationChange |
| other.prop-change | caught | content | ChangeCustomProperty, ConfigurationChange |
| other.feat-rename | MISS, again MISS | content | none |
| other.dim-value | MISS, again MISS | content | none |
| asm.prop-add | caught | content | AddCustomProperty, ConfigurationChange |
| asm.prop-change | caught | content | ChangeCustomProperty, ConfigurationChange |
| asm.feat-rename | MISS, again MISS | content | none |
| asm.mate-value | MISS, again MISS | content | none |
| drw.prop-add | caught | content | AddCustomProperty |
| drw.prop-change | caught | content | ChangeCustomProperty |
| asm.incontext-dim | caught | content+stamp/flag/config | ClearSelections, Regen, RegenPost |
| asm.component-model-prop | caught | content | AddCustomProperty, ConfigurationChange |
| asm.component-model-dim | MISS, again MISS | content | none |
| derived.prop-add | caught | content | AddCustomProperty, ConfigurationChange |
| derived.feat-rename | not-applied | none | none |
| part.save-undo | caught | content | UndoPre, ClearSelections, ConfigurationChange, UndoPost |
| part.modify-definition | caught | content+stamp/flag/config+selection | Regen, RegenPost, ClearSelections, ConfigurationChange |
| other.modify-definition | caught | content+stamp/flag/config+selection | Regen, RegenPost, ClearSelections, ConfigurationChange |
| part.dim-value-legacy | MISS, again MISS | content | none |
| part.prop-add-legacy | caught | content | AddCustomProperty, ConfigurationChange |
| part.prop-change-legacy | caught | content | ChangeCustomProperty, ConfigurationChange |
| part.prop-delete-legacy | caught | content | DeleteCustomProperty |
| part.rebuild-on-activate | caught | stamp/flag/config | Regen, RegenPost, FeatureManagerTreeRebuild |
| untitled.prop-add | caught | content | AddCustomProperty, ConfigurationChange |
| untitled.feat-rename | MISS, again MISS | content | none |
| untitled.dim-value | caught | content | ConfigurationChange |
| loose.prop-add | caught | content | AddCustomProperty, ConfigurationChange |
| loose.dim-value | MISS, again MISS | content | none |
| vasm.virtual-prop-add | caught | content | AddCustomProperty, ConfigurationChange |
| vasm.virtual-dim | MISS, again MISS | content | none |

All nine no-change controls were quiet: no false alarm in them, and no notice from the observer's own full read.

## by-ref-only and modify-only

Neither occurred in any run. A `by-ref-only` case would have needed the worker's sink to accept events with by-reference
parameters, which it refuses today; a `modify-only` case would have needed another signal, since `ModifyNotify` says nothing
once a document is dirty.

## How much of real sessions is clean

From this PC's change records (read only; 175 unrestricted writes whose plan lists the open documents; checked writes record only
their target, so this is a sample of the sessions, not of checked writes):

| Open documents | Writes | Dirty share of open documents | Dirty per write, median / p90 |
|---|---|---|---|
| 1–7 | 36 | 70% (mostly untitled parts) | 3 / 5 |
| 8–19 | 61 | 11% | 1 / 2 |
| 20–49 | 34 | 12% | 2 / 7 |
| 50 or more | 44 | 14% | 14 / 27 |
| all | 175 | 15% (797 of 5469) | 2 / 15 |

With many documents open, about 85% are clean; 32 of the 175 writes had no dirty document at all.

## Other work on the PC during the runs

Catch and miss verdicts do not rest on timing, and no matrix run hit a timeout.

- 2026-12-25 00:49:10–00:50:30 local: an unlocked benchmark run overlapped the first locked run. No sample falls in it (the first
  case ran at 00:54), and both runs of each of the 12 misses were made between 01:30 and 01:57.
- 2026-12-25 02:36–05:31: other sessions' builds, tests and CFD solves at times; Explorer restarted at 04:45:47.
- From 2026-12-25 20:07: a long CFD run on eight cores, under all later runs. Other sessions' live checks took turns on the lock.

## Faults found while running, and fixed

- Dirtying a drawing tried to insert a reference plane (a drawing has none); it now adds a note.
- Dirtying a hidden subassembly, then closing its window, dropped the change; the window is now hidden instead.
- `part.eq-change`, `derived.feat-rename` and `asm.comp-rename` changed nothing at first; all three apply now.
- The verdict logic was not changed during or after the live runs. The narrower-rule table is a separate section added before
  the clean runs.
- `C:\SwAgentSpikes` gained another session's folder, so the runs moved to `C:\SwAgentSpikesNotices`.
- To pause for other work, the spike's process was twice stopped or suspended between cases, and once a tool time limit ended
  it while it waited for the lock. Every recorded row is a whole case; only the spike's own processes were stopped.

The spike's dialog watch acknowledged boxes in its own SolidWorks (the second-session journal warning, and a CAM add-in error on
a lightweight load). It never attached to another SolidWorks.

## Evidence

Rows, one run per line: `12-change-notices-decide.jsonl`, `12-change-notices-clean-plain.jsonl`,
`12-change-notices-clean-selfcip.jsonl`; delivery: `12-change-notices-delivery.json`. Full reports are under
`C:\SwAgentSpikesNotices\runs\`:

| Run | Folder |
|---|---|
| pilot; decide (dirty) | `20261225-011354-…`; `20261225-013013-…` |
| decide-clean plain; self-cip; flag held | `20261225-021324-…`; `20261225-023220-…`; `20261226-020956-…` |
| matrix plain; self-cip | `20261225-030201-…`; `20261225-041700-…` |
| matrix cip | `20261225-052624-…` and `20261225-202628-…` |
| matrix gfx | `20261225-211327-…` and `20261225-222647-…` |
| matrix self | `20261226-002135-…` |
| delivery | `20261226-023742-…` |
