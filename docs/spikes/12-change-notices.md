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
  the matrix, cost, the steps by hand, SolidWorks 2024.
- **Clean documents** may behave differently: #60 found that a rename or an unrebuilt dimension change sets a clean part's save
  flag. A rule "notices and cheap checks for documents clean at the start, the full read for dirty ones" is therefore not ruled
  out by this spike, and not shown by it either.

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
