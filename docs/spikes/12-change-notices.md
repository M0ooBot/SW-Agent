# Spike 12: change notices in place of the full re-read (SPEC/12)

Question (docs/spikes/write-cost-map.md 6 B1): may a checked write prove the documents it did not target untouched without
reading each one's full content again?

## Answer

**Yes for a document that was clean when the write started, under the rule below. No for a dirty one.**

On clean documents no change that today's session read sees went untold, in any of the five modes on SW 2026 and in the full
plain run on SW 2024, provided the two reload events are subscribed with the worker's list. On dirty documents the same notices miss renames and unrebuilt dimension
changes completely.

### The rule

Order: subscribe each open document; note how many notices it has raised; make the first read; make the later cheap reads; read
its notice count **last**. A bystander may then be taken as untouched, without re-reading its content, only when **all** of
these hold:

1. The input hold is still on at the check. Otherwise read in full.
2. Its save flag was false at the first reads, made under the hold.
3. Its own notice count has not moved, and, checked separately, no delivery failed and coverage was not interrupted (subscription
   or handler failure, overflow, a closed, reopened or replaced document).
4. Its save flag is still false, and its update stamp, active configuration, visibility, selection and path are unchanged.
5. The active document is unchanged.
6. The set of open documents changed only by what the write itself opened or closed. A newly opened document needs its own
   subscription and first read.
7. No cheap read failed. Any failure means a full read.

A document that fails any of these, or that was dirty at the start, is read in full. **The first read is kept** for every
document and the two later reads are skipped, so the rule can refuse nothing that is not refused today.

The rule replaces only the session read. It does not replace the separate checks on referencing assemblies or in assembly
creation. An assembly the write is expected to dirty keeps today's comparison. Subscribe with `allModelItems: true`.

### Which events

The worker's list, `ReadSessionNotices.Track` with `ComponentConfigurationChangeNotify` on assemblies and
`PartUiObservation`'s `UserSelectionPostNotify` on parts, **plus `FileReloadPreNotify` and `FileReloadNotify`**, which it
does not subscribe today (the shadow build does). A real reload changes content while the save flag stays false, the stamp does
not move and nothing on today's list fires.

This was checked as a filter over the event names the spike recorded, not by running the worker's class. No by-reference event
was needed. The sink must stay subscribed: the save flag alone is not enough (below).

### What is never seen

Changed through the API, the save flag stays false, no cheap value moves, no listed event fires, **and today's session read does
not see it either**, so the rule is no weaker than today:

- Nothing at all is raised: deleting an equation, the display mode, a drawing note's text, a drawing view's display mode, adding
  a layer.
- Only an event outside the list: adding a display state, changing units, moving a component, moving or scaling a drawing view,
  and deleting a sketch relation with no sketch open (`SketchSolveNotify`).

Deleting an equation is the one that matters most. The protected-part read is different: see "Protected parts".

### What it saves (estimate)

Not measured by this spike: no cost run was made. From #60's 175–211 ms per document read
(docs/spikes/write-cost-map.md), net of subscribing and the cheap reads, with about 85% of documents clean: **about 3.3 s at 15
open documents and about 11 s at 50**. Small sessions gain little: with 1–7 documents open 70% of them were dirty (below).

An ordinary assembly edit that made most untouched parts raise a notice would take this away. Measured, see "An ordinary
assembly edit" below: a normal rebuild does not, a forced rebuild of the whole assembly does.

### An ordinary assembly edit

A 16-part assembly, every part clean: suppress one component, rebuild. "Hit" means a notice on the worker's list, a reload event
or `SketchSolveNotify`, or a moved flag, stamp, configuration, visibility, selection or membership. The same on SW 2026 and 2024.

| Rebuild | Untouched parts hit, of 15 |
|---|---|
| `EditRebuild3` | **0** (no event of any kind) |
| `ForceRebuild3(false)` | **15** (`ModifyNotify` and `SketchSolveNotify`, flag set, stamp moved; content reads unchanged) |
| no change (control), of 16 | 0 |

So the saving stands after a normal rebuild and is gone for a write that force-rebuilds the whole assembly. The parts are
generated and simple. For mates, in-context parts and equations see "A mated assembly".

### What was not tested

- **Changes made by a person's hand**: the hand steps were never run (see "Hand steps"). Input is held during a write, but this is
  the largest gap: every change here came through the API.
- **PDM.** No vault was involved: check-in, check-out, state changes and a vault's own reloads are untested.
- **Real models.** Every document was generated and small. No imported geometry, no large assembly, and design tables only as
  far as inserting one.
- **Seventeen of the 207 cases on SW 2024 changed nothing**, so say nothing either way: `asm.rebuild`, `asm.reload`,
  `derived.rebuild`, `drw.reload`, `other.rebuild-on-activate`, `part.rebuild`, `part.reload`, `part.close-reopen`,
  `part.rebuild-on-activate`, `readonly.reload`, and `sk-point`, `sk-line`, `sk-rel-add` on `part` and `other` (no sketch
  open) and `part.sk-translate` (the points read back did not move; the protected-part read did see the sketch plane move).
- **A real add-in.** A text macro run by SolidWorks in its own process (`RunMacro2`) added a property, changed a dimension and
  renamed a sketch; the flag or a listed event told each. An add-in that holds its own event handlers is unproven.
- The cip, gfx and self modes on SW 2024.
- Cost.

SolidWorks 2026 (revision 34.0.0) unless said otherwise, 2026-12-25/26, on generated documents in the spike's own SolidWorks.
Harness: `spikes/Spike12.ChangeNotices`; how to run it is in `spikes/README.md`.

## SolidWorks 2024 (revision 32.5.0)

2026-12-26, the same harness. Changed clean documents, classified against the worker's list plus the two reload events:

| Run | Rows | Told by: flag / other cheap check / listed event only / nothing |
|---|---|---|
| whole matrix, plain (six parts and the 16-part run) | 214 (207 cases) | 130 / 31 / 28 / **0** |
| `decide-clean`, CommandInProgress held over the check's reads | 85 | 36 / 6 / 21 / **0** |
| `decide-clean`, self-cip | 85 | 36 / 6 / 21 / **0** |

No flag, stamp, configuration or listed event moved on a clean document in any no-change control. The changes nobody sees are
the same as on 2026. Some cases did nothing there, as on 2026 (rebuilds, the `ReloadOrReplace` of an unchanged file,
`SetCoords` and `AddRelation` with no sketch open), so a whole run says `NO CONCLUSION`.

## Added cases (clean documents, plain mode, 2026 and 2024)

| Change | Save flag / stamp | Listed events that told | Session read sees it |
|---|---|---|---|
| redo on a part saved after the undo | false / same | `RedoPostNotify` only | yes |
| real reload of a writable and of a read-only part | false / same | `FileReloadPreNotify`, `FileReloadNotify` only | yes |
| macro: add a property | false / same | `AddCustomPropertyNotify` only | yes |
| macro: change a dimension, rename a sketch | true / same | `ModifyNotify` | yes |
| several changes in one write (two part cases, one assembly case) | flag or stamp | properties, `ModifyNotify`, save | yes |
| point or line moved, or relation added or deleted, through an opened sketch | flag or stamp moved | `NewSelection`, `AddItem` (and usually `Modify`) | no |
| Modify Sketch scale or translate on a selected sketch | true / same | `NewSelection`, `Modify` | no |
| sketch relation deleted, no sketch open (visible and windowless part) | **false / same** | **none** (`SketchSolveNotify`) | **no** |

`SetCoords` and `AddRelation` with no sketch open did nothing. In the changed clean documents of these cases nothing went
untold by flag, cheap value or listed event, apart from the last row, which today's read does not see either. On 2024,
deleting a relation through an opened sketch left the flag false and moved the stamp.

## Protected parts (the part-content read, not the session read)

A live assembly edit reads the parts it protects with `ReadAssemblyPartContent` and their settings, which include sketch
geometry, relations and document settings. This section is about that read only; the rule above does not cover it.

It was run over every case whose changed document is a part (128 cases with the derived-configuration ones) and over the
controls, on 2026 and 2024, with the same result on both. Changes it saw on clean parts, 87 on each:

| Told by | Changes |
|---|---|
| save flag | 57 |
| another cheap value | 7 |
| an event on the worker's list or a reload event only | 20 |
| `SketchSolveNotify` only: a sketch relation deleted with no sketch open (visible and windowless part) | 2 |
| `UnitsChangeNotify` only: `part.units` | 1 |
| nothing | **0** |

So a skip of this read needs the worker's list, the two reload events, `SketchSolveNotify` and `UnitsChangeNotify`. With
them nothing it saw went untold. The read succeeded on every one of these parts, raised neither event itself, and differed
in no control.

**What the two extra events cost.** In the 16-part and the mated assembly, on 2026 and 2024:

| Rebuild | `SketchSolveNotify` on untouched documents | `UnitsChangeNotify` |
|---|---|---|
| `EditRebuild3` | none, except the one in-context part that followed a moved block (flag and stamp moved too) | none |
| `ForceRebuild3(false)` | every part (15 of 15; 9 of 9), each with flag and stamp moved | none |

It fired on no untouched document without the save flag or stamp also moving, so adding the two events makes no part be read
again that would not be already. After a forced rebuild nothing can be skipped either way.

### Cases that read back unchanged

Of the 128 part cases, 13 on 2026 and 15 on 2024 read back the same after the change as before. Not all of them are "no
change":

| Cases | Why |
|---|---|
| `sk-point`, `sk-line`, `sk-rel-add` on `part` and `other` (6) | no change: with no sketch open these calls do nothing; flag false, no notice |
| `part.rebuild`, `derived.rebuild` | no change: there was nothing to rebuild |
| `part.reload`, `readonly.reload` | no change: SolidWorks cancelled the reload |
| `part.close-reopen` | no change: the assembly keeps the part loaded, unsaved value and all |
| `part.rebuild-on-activate`, `other.rebuild-on-activate` (2024 only) | no change: no rebuild happened (flag, stamp and volume the same) |
| `part.sk-translate` | **a change the session read does not see**: the sketch plane moved, so the points read the same in the sketch's own coordinates. The part read sees it, and the flag tells |
| `part.cfg-parent-dim` | **a change neither read sees**: a dimension was set in the inactive parent configuration (the call succeeded, flag set, `ModifyNotify`); the read-back looked at the derived configuration, which did not move |

The last row is a limit of today's check, not only of this case: **both reads take the dimension values of the active
configuration only.** `part.dim-value-other-config` and `part.cfg-derived-dim` do read back changed (by asking for that
configuration), and neither the session read nor the part read differs; only the save flag says so. A document already
dirty would give no sign from the reads at all.

Two of the 87 changes the part read "saw" are reads that could not be made afterwards, because the document was no longer
open under its name (`part.save-as`, and `other` in `asm.comp-rename-document`: "... is not open"), not content that
differed.

## A mated assembly (2026 and 2024)

Concentric, coincident, distance and angle mates, a flexible subassembly, parts made in the context of others and an assembly
equation linking two components; ten part and subassembly documents, all clean. Every change the session read saw was told;
the results were the same on both versions.

| Edit, then `EditRebuild3` | Untouched part or subassembly documents with a moved value or notice |
|---|---|
| suppress an unrelated part; suppress a mated part | 1: the flexible subassembly (flag, `ModifyNotify`) |
| change the distance mate | 1: the in-context part that follows the moved block (flag, stamp) |
| change the angle mate; change the driving part's depth (followed by the equation) | 0 |
| suppress a part, then `ForceRebuild3(false)` | all of them |

Property, rename, dimension, feature suppression and in-context edits on the in-context part were each told by the flag or a
listed event.

### Limit: the part-content read cannot read some in-context parts

    The assembly component part 'mfollow2.SLDPRT' could not be verified. The entities of a offsetedge relation in sketch 'Sketch1' could not be verified.

Seen on 2026 and 2024 for a part whose sketch is Convert Entities of **one whole flat face of another part** (a plain
rectangle, four edges; also a face with a hole). A part made by converting **one circular edge** was read without error, so
the smallest refused case seen is the four-edge face; a single straight edge was not tried.

In `12-change-notices-mated-2024.jsonl` one of the three `follow-incontext-dim` rows (run `20261227-053117`, the one that reads
0.005 before and after) edited `mfollow2` by mistake, its name starting like `mfollow`. Fixed in `9e2cdd56`; the case was run
again (`20261227-063547`), and the other rows are sound.

From reading the code (not run): this is the read a real checked write of an open assembly makes of every loaded saved part
(`AgentWriteAct.Assembly.cs`, `CaptureProtectedPartContent` to `ReadProtectedPart`), before the snippet runs, and nothing
catches the error there. So **such a live assembly edit is refused today**, whatever the snippet does. Not fixed here.

## SolidWorks 2024 and event sinks

Another investigation found that SolidWorks 2024 can crash while a mated assembly and its drawing are built with an
out-of-process **application** event sink attached. In this spike's runs SolidWorks 2024 did not crash:

| Sinks, from outside SolidWorks | Closes and reopens of the mated assembly with them attached | Crashes |
|---|---|---|
| application and every document | 40 | 0 |
| every document only | 40 | 0 |

Half of each ran with `CommandInProgress` set. No sink was attached while the fixtures were built, and no drawing of the mated
assembly was involved, so this does not contradict that finding: it says only that closing and reopening the saved assembly
under these sinks did not crash in 80 tries.

The close test had no drawing, and no mate was added before closing, so **it says nothing about the crash recipe of spike 14**
(parts, a mated assembly and its drawing built, then closed).

## Design tables and derived configurations

Derived-configuration changes (add, delete, a dimension or property in it) were told like any other. For design tables only
the **insert** is covered: `InsertFamilyTableOpen` adds the table (flag set; the part read sees it) but builds no
configurations through the API, so changing and deleting a table were not tested.

## Open items in the harness

- Every SolidWorks the spike harness starts now has a temporary folder of its own. Spikes 9 and 11 hold a SolidWorks for a
  separately started bridge, which then needs the same `TEMP`: the folder should be written to `ready.json` so their scripts
  can pass it on. Not done.

## Delivery, run again with a reload SolidWorks accepts (2026 and 2024)

The verdicts are those of the first delivery run on both versions: property, suppression, assembly and the blocked thread pass,
rename is no evidence (nothing is raised), rebuild fails on the one point. All notices had arrived when each change call
returned. A reader polling during the rebuilds saw the stamp ahead of `RegenPostNotify2` in 42 of about 335 polls on 2026 and
in 26 to 37 of about 350 on 2024, never by more than one, with no CFD load this time.

The reload was accepted (`FileReloadPreNotify` ... `FileReloadNotify`), and **the old subscription kept delivering afterwards**
(6 notices for 3 later changes), on both versions.

## Reload: what the earlier runs proved

Every reload case in the matrix, and the reload in the delivery test, showed `FileReloadPreNotify` then
`FileReloadCancelNotify`: the file had not changed, so SolidWorks **cancelled every reload**. Nothing about reload was proven
by them. The real reload under "Added cases" replaces the file on disk with a later version first (`ForceReleaseLocks`,
copy, `ReloadOrReplace`).

## Hand steps, for the owner

About 10 minutes (an estimate), at the PC, on the spike's own SolidWorks and generated documents. It prompts in the terminal for
each step, with no-change controls between.

    .\spikes\run.ps1 -Spike spike12 2026 hand --states clean --cases part.save-ctrl-z,part.ctrl-y,part.dim-dialog,part.rename-tree,part.prop-dialog

Ctrl+Z after Ctrl+S, redo (Ctrl+Y), a dimension change, a rename in the tree, File > Properties.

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
are changes that did nothing on a clean document: rebuilds, reloads, and closing and
reopening a part the assembly keeps loaded (the reloads did nothing because SolidWorks cancelled them, see below) (and `asm.comp-rename` in the plain run, a tamper fault fixed for the later ones).
The gfx and cip runs were each split in two by pauses; the two parts are read together.

### The save flag alone is not enough: the subscriptions are needed

The full read sees these, the save flag stays false and no cheap check moves, so **only a notice tells** (23 cases):

part.prop-add, part.prop-delete, part.cfgprop-add, part.cfgprop-delete, other.prop-add, asm.prop-add, asm.prop-delete, drw.prop-add, drw.prop-delete, drw.select-view, asm.component-model-prop, derived.prop-add, part.save-undo, part.prop-add-legacy, part.prop-delete-legacy, loose.prop-add, readonly.prop-add, vasm.virtual-prop-add, sub.prop-add, part.rename-and-save, part.prop-and-save, other.rename-and-save, asm.rename-and-save.

That is: a selection in a drawing, custom and configuration properties added or deleted through the API (a *changed* value does set the flag), an undo back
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


The bold ones raise nothing. Several of the others raise only events outside the worker's list, so only a listener to every event
would be stricter than today's read (see "What is never seen").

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
delivering after closing and reopening a part held by an assembly (which keeps it loaded). Its reload was cancelled by
SolidWorks, so it says nothing about delivery after a reload.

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

- Twice on 2026-12-26 a SolidWorks 2026 the spike started stayed on its splash behind the "problems loading SOLIDWORKS CAM" box
  and the harness left it running; no case of those two runs was executed. (The coordinator later traced the slow starts to
  SOLIDWORKS CAM having used up every `swt*.tmp` name in the temp folder, so a start took about 30 minutes; not checked here.) The first was ended with a window close while still
  loading, against the rule in docs/DESIGN.md "Ending a disposable SolidWorks".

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
`12-change-notices-clean-selfcip.jsonl`; delivery: `12-change-notices-delivery.json` and, with the real reload, `12-change-notices-delivery-reload-2026.json` and
`-2024.json`; SW 2024: `12-change-notices-clean-2024.jsonl`, `-clean-flag-2024.jsonl`, `-clean-selfcip-2024.jsonl`; added cases:
`12-change-notices-added-2026.jsonl`, `12-change-notices-added-2024.jsonl`. Full reports are under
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
| added cases, 2026 | `20261226-033256-…`, `20261226-042047-…`, `20261226-043019-…` |
| added cases and protected parts, 2024 | `20261226-045258-…` |
| protected parts, 2026; 16-part count, 2026 and 2024 | `20261226-111816-…`, `20261226-112849-…`, `20261226-113452-…` |
| whole clean matrix, 2024 | `20261226-114540-…`, `-120824-…`, `-123229-…`, `-125856-…`, `-132241-…`, `-133821-…` |
| decide-clean 2024, flag held | `20261226-135803-…`, `-141927-…`, `-143407-…` |
| decide-clean 2024, self-cip | `20261226-150349-…`, `-151950-…`, `-155259-…` |
| delivery with the real reload, 2026; 2024 | `20261226-161439-…`; `20261226-162839-…` |
| mated assembly, 2026 | `20261227-045809-…` |
| mated assembly, 2024: all sinks; document sinks only; the in-context case again | `20261227-053117-…`; `20261227-055712-…`; `20261227-063547-…` |
| protected-part read over every part case, 2026 | `20261227-023231-…`, `-031039-…`, `-034802-…` |
| protected-part read over every part case, 2024 | `20261227-065107-…`, `-072949-…`, `-074843-…`, `-080709-…` |
| design tables, 2026; 2024 | `20261227-084904-…`; `20261227-090257-…` |

Also rows: `12-change-notices-mated-2026.jsonl`, `-mated-2024.jsonl`, `-partread-2026.jsonl`, `-partread-2024.jsonl`,
`-parts16-2024.jsonl` and `-tables.jsonl`. In no file: the earlier attempts of 2026-12-27 whose
fixtures failed to build (mated: `014436`, `015035`, `015645`), the first whole mated run, superseded when cases were added
(`020303`), and the first table run (`042908`).

The rows of the 2026 16-part count and protected-part runs are `12-change-notices-parts16-2026.jsonl` and
`12-change-notices-protected-2026.jsonl`.
