# Spike 12: change notices in place of the full re-read (SPEC/12)

Question (docs/spikes/write-cost-map.md 6 B1): may a checked write re-read only the open documents that raised a change notice,
or whose update stamp, save flag or active configuration changed, instead of reading every document's full content?

## Answer

**No, not as proposed.** 12 changes made through the API to a dirty document raised no notice at all and moved neither stamp,
save flag nor configuration, while today's full read sees each as a content change. All 12 repeated when run again by itself.

| Preset | Answer |
|---|---|
| `pilot` (16 runs, dirty, plain) | PILOT PASSED (on the third full attempt; the first two were fixture faults, below) |
| `decide`, plain (38 cases + 9 controls, 12 reruns) | **NO: a content miss repeated** (12 cases) |
| `decide`, self-cip | not run: stopped after the repeating "no" |
| `delivery` | not run: stopped after the repeating "no" |

SolidWorks 2026 (revision 34.0.0), 2026-12-25, on generated documents in the spike's own SolidWorks, beside the benchmark's.
Changes were made by a second process (another COM client). Harness: `spikes/Spike12.ChangeNotices`; how to run it is in
`spikes/README.md`.

## The misses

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

## Every `decide` case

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

Neither occurred in any run, so nothing here depends on them. Had they: a `by-ref-only` case would need the worker's sink
(`SolidWorksEvents`) to accept events with by-reference parameters (`SuppressionStateChangeNotify`, `ComponentMoveNotify2`,
`AddMatePostNotify2` among them), which it refuses today. A `modify-only` case could not be kept: `ModifyNotify` says nothing
once a document is dirty, so the check would need another signal. Suppression, component moves and mate creation are not in
`decide`, so the by-reference events were not exercised.

## What today's full read misses

None among the `decide` cases that were applied: it reported the changed document every time. `decide` does not contain the
changes suspected to be invisible to it (another configuration's dimension, appearance, equations and others in the full
matrix), so this says nothing about those.

## Not applied, or not measured

- **part.eq-change:** `EquationMgr.set_Equation` left the equation as it was. A tamper fault; not rerun.
- **derived.feat-rename:** renaming the derived part's last feature did nothing. A tamper fault; not rerun.
- These two make the run's status `NO CONCLUSION`. That does not touch the "no": it rests on misses, not on their absence.
- Not run: `decide` in self-cip (the change made by the listening process itself), `delivery`, clean documents, the rest of
  the dirty half of the matrix, cost, the steps by hand, SolidWorks 2024.
- Clean documents are covered by the next section.

## The narrower rule: notices and cheap checks for documents clean at the start

Rule: a bystander whose save flag is false when the write starts is proven untouched when no notice arrived, its flag is still
false, and stamp, active configuration, visibility, selection, path and the set of open documents are unchanged. A dirty one,
and a clean one with a notice, a changed cheap check or interrupted notices, is read in full.

**So far no change the full read sees went untold.** Runs on clean documents:

| Run | Runs | Changed clean documents told by: flag / other cheap check / notice only / nothing |
|---|---|---|
| `decide-clean`, plain (47 changes + 9 controls) | 56, all with evidence | 27 / 4 / 16 / **0** |
| `decide-clean`, self-cip | 56, all with evidence | 27 / 4 / 16 / **0** |
| whole matrix, clean, plain | 188 | 102 / 28 / 23 / **0** |
| whole matrix, clean, self-cip | 188 | 103 / 28 / 23 / **0** |
| whole matrix, clean, cip / gfx / self | PENDING | |
| delivery | PENDING | |

(The last three columns count changed documents, not runs.) Documents already dirty at the start of a run (untitled parts, the
`undo`, `save` and `rebuild-on-*` setups) are read in full under the rule and are not counted. In both matrices the rows with
no evidence are changes that did nothing on a clean document: rebuilds, `ReloadOrReplace` of an unchanged document, and closing
and reopening a part the assembly keeps loaded (`asm.comp-rename` in plain only, a tamper fault since fixed). So those runs say
`NO CONCLUSION` as a whole.

### The save flag alone is not enough: the subscriptions are needed

The full read sees these, the save flag stays false and no cheap check moves, so **only a notice tells**:

part.prop-add, part.prop-delete, part.cfgprop-add, part.cfgprop-delete, other.prop-add, asm.prop-add, asm.prop-delete, drw.prop-add, drw.prop-delete, asm.component-model-prop, derived.prop-add, part.save-undo, part.prop-add-legacy, part.prop-delete-legacy, loose.prop-add, readonly.prop-add, vasm.virtual-prop-add, sub.prop-add, part.rename-and-save, part.prop-and-save, other.rename-and-save, asm.rename-and-save.

That is: custom and configuration properties added or deleted through the API (a *changed* value does set the flag), an undo back
past a save, and anything changed and saved again before the check (there the save's own notices tell).

Told by a cheap check while the flag stays false: part.rollback, part.sketch-edit-norebuild, part.sketch-edit-open, part.select, part.select-clear, asm.cfg-switch, asm.select-comp, asm.select-clear-comp, asm.close-reopen, drw.close-reopen, part.window-close, other.window-open, part.save-as, part.dim-and-save, part.save-close-reopen, other.dim-and-save.

### What a notice on a clean document still costs

"Read in full" needs something to compare with: the content at the start. A rule that reads a clean document only after a notice
has nothing to compare it to, so it must either keep the first capture for every document (saving two of the three captures), or
treat any notice or changed cheap check on a clean bystander as a change (saving all three, at the price of refusing on a false
alarm; in these runs a view activation raised `FeatureManagerTreeRebuildNotify` on the activated document).

### Changes that leave the save flag false on a clean document and that today's full read does not see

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

The bold ones are invisible to today's check and to notices alike: nothing anywhere reports them. `part.eq-delete` is the one
that matters most: deleting an equation through the API leaves the document clean and the full read unchanged.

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

With many documents open, about 85% are clean, so the rule would spare most of the per-document reading where it matters; 32 of the
175 writes had no dirty document at all. At #60's 175–211 ms per document and capture, a 50-document checked write would save
roughly 7 s per capture skipped (estimate from those figures; not measured here).

## Other work on the PC during the runs

Catch and miss verdicts do not rest on timing: no run hit a timeout.

- 00:49:10–00:50:30 local, 2026-12-25: an unlocked benchmark run overlapped the first locked run. No sample falls in it (the first
  case ran at 00:54), and both runs of each of the 12 misses above were made between 01:30 and 01:57.
- 02:36–02:40, 04:46:48–04:47:04, 05:14:44–05:19:42, 05:26:24–05:29:43: other sessions' builds and tests.
- 03:19–05:31 in bursts: CFD solves. Explorer was restarted at 04:45:47.

No cost or delay figure from these windows is used.

## Faults found while running, and fixed

- Dirtying a drawing tried to insert a reference plane (a drawing has none); it now adds a note.
- Dirtying a hidden subassembly, then closing its window, dropped the change; the window is now hidden instead.
- `C:\SwAgentSpikes` gained another session's folder, so the runs moved to `C:\SwAgentSpikesNotices`
  (`SWAGENT_SPIKES_ROOT`).
- The spike now takes `C:\SwAgentBuild\write-speed-measuring.lock` for each run and hands it over after 22 minutes.
- The verdict logic was not changed during or after the live runs.

The spike's dialog watch acknowledged boxes in its own SolidWorks (the second-session journal warning, and a CAM add-in error on
a lightweight load). It never attached to another SolidWorks.

## Evidence

- `docs/spikes/12-change-notices-decide.jsonl`: the `decide` rows, one run per line.
- `C:\SwAgentSpikesNotices\runs\20261225-013013-spike12-matrix-2026\result.md` (decide, plain)
- `C:\SwAgentSpikesNotices\runs\20261225-011354-spike12-matrix-2026\result.md` (pilot, passed)
- Earlier pilot attempts: `C:\SwAgentSpikes\runs\20261225-004910-spike12-matrix-2026`,
  `C:\SwAgentSpikesNotices\runs\20261225-010157-spike12-matrix-2026`
