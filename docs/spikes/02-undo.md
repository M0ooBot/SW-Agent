# Spike 2 — Undo

**Status: partial (2026-11-18).** The API half ran (`--edits api`): recordings, undo, the undo-list
search, and the stamp table with the API standing in for the user. **Not done:** the user-edit half
(the user making the edits by hand) and the user reading SolidWorks' own undo list. Two of the API
parts (T, S) used a rename as their recorded step, which no undo reverts, so they answered nothing;
they must be re-run (see "Still to answer").

## Answers

| Question | Answer |
|---|---|
| Do `StartRecordingUndoObject` / `FinishRecordingUndoObject2` (named) from an out-of-process client give one undo step that `EditUndo2` reverts? | **No.** `FinishRecordingUndoObject2` returned **false** around a rename and around a custom-property change (nothing recorded), true around a dimension change, a sketch with a boss, and all of them together. But one `EditUndo2(1)` never reverted a recorded group: around sketch + boss it removed the boss and **left the sketch**; around everything at once it removed only the boss, and 4 more undos changed nothing (the dimension stayed at 25 mm, the rename and property stayed). The unrecorded control behaved the same or better: the dimension change alone reverts with one undo whether recorded or not, and unrecorded "all" got the dimension back at the second undo, which the recorded run never did. |
| Does recording survive updates off (`EnableGraphicsUpdate`, `EnableFeatureTree` false) and `CommandInProgress`? | **No difference either way:** all four modes (plain, updates off, `CommandInProgress`, both) gave the same `Finish` results and the same undo behaviour as each other. With recording itself not grouping, there is nothing for those modes to break. |
| Can the undo list (names) be read out of process? | **No.** The 2024 interop (32.5, the build target) has no member that returns undo history: only `EditUndo`/`EditUndo2`, `EditRedo`/`EditRedo2`, `ClearUndoList`, `SketchUndo`, `ViewOrientationUndo`, `Start`/`FinishRecordingUndoObject(2)`, `SetApiUndoObject` and the `Undo`/`RedoPre`/`PostNotify` document events (`VersionHistory` is the file's save history, not undo). The running 2026's own type information could not be read (`GetTypeInfo` failed, `0x8002802B` / `0x8002000B`), so a member added after 2024 is not excluded; the 2026 interop's `api\redist` DLL was not reflected. |
| Which edits move the update stamp, feature count and save flag | **API stand-in only** (table below). The **update stamp** moves on suppress (+2), unsuppress (+3), `EditRebuild3` (+10), `ForceRebuild3` (+30), a new sketch (+2) and a dimension change **with** rebuild (+10); it does **not** move on a rename, a custom property, a dimension change **without** rebuild, a selection, clearing it, or rotating the view. The **feature count** moves only when a feature is added (sketch: +1). The **save flag**: on a fresh document a rename, a dimension change (with rebuild) and a sketch with a boss set it; a **custom property set through `Add3` did not**. (In part U the rename came first and set the flag, so every later row there starts dirty and cannot show it.) The user's own edits: **not done**. |
| Do save, rebuild or a configuration switch clear the undo stack? | **Not answered.** Part S recorded a rename before each; a rename is never reverted by undo (recorded or not), so "still undoable afterwards" had nothing to observe. |
| Can recordings be open on several documents at once? | **Not answered.** Both `StartRecordingUndoObject` calls (part and part-b) returned without error, but the recorded edit was again a rename, both `Finish` calls returned false, and undo changed neither document. |

Stamp table (part U, one part, edits in this order, API as the user's stand-in):

| Edit | Update stamp | Feature count | Save flag |
|---|---|---|---|
| nothing | 138 → 138 | 35 → 35 | false → false |
| rename a feature | 138 → 138 | 35 → 35 | false → **true** |
| custom property (`Add3`) | 138 → 138 | 35 → 35 | (already true) |
| suppress a feature | 138 → **140** | 35 → 35 | (already true) |
| unsuppress it | 140 → **143** | 35 → 35 | (already true) |
| dimension, no rebuild | 143 → 143 | 35 → 35 | (already true) |
| `EditRebuild3` | 143 → **153** | 35 → 35 | (already true) |
| `ForceRebuild3` | 153 → **183** | 35 → 35 | (already true) |
| add a sketch | 183 → **185** | 35 → **36** | (already true) |
| select a plane / clear selection / rotate view | 185 → 185 | 36 → 36 | (already true) |

## Decision

**Fallback taken: the backup route only.** SPEC/00 allows §12.8's freshness rule (stamp plus
top-of-undo-list name) only if the undo list is readable, and it is not. The stronger reason: a
recording does not make one step that undo reverts, so `route: "undo"` could not revert a change
even when fresh. `DESIGN.md` edits made:
- **§12.8:** `route: "undo"` is not offered (refused with `invalid_argument` naming the backup
  route; the parameter stays); the route is always `backup`; why; what would reopen it.
- **§12.3** (Act, document profile): the recording no longer promises an undoable step; its fate is
  an open question (P2-1).
- Ripples of the same: **§10.4** (`sw_undo_change`), **§12.1** (several targets: a restore is all
  or nothing), **§12.4** (the named undo step is no longer a safety net), **§12.7** (`undo` field),
  **§19** Phase E2 (scope and acceptance).
- **§19** Phase 0 status; **§20** question 3, with the user half and the recording's fate.

**Proposed (not applied; for the coordinator):**
- **P2-1. Drop the undo recording from act** (§12.3) unless the user half shows that SolidWorks'
  undo list displays the named step and that undoing it there reverts the whole change. The
  evidence suggests the recording can make things worse: after a recorded "all" edit the dimension
  change could no longer be undone, while the unrecorded run undid it at the second step. If it is
  dropped, the §7.5 journal entry "undo recording open on a document" goes with it, and §12.8's
  "the user can undo by hand" becomes "the user's own undo reverts at most the last API edit;
  restore from the backup".
- **P2-2. The stamp is blind to renames, custom properties and unrebuilt dimension changes, and a
  property change does not even set the save flag.** §8.4's stamp-diff fallback (spike 6) and any
  freshness check must not rely on stamp, count and save flag alone for those edits; a
  feature-name list and a custom-property hash would cover the gaps (cost to be measured).
- **P2-3. Re-run S and T with a dimension change (rebuilt) as the recorded step**, the one edit
  undo reverts, so "save/rebuild/configuration switch clears it" and "two documents at once" get a
  real answer.

## Still to answer (the user-edit half, and the re-runs)

1. **(user)** Make by hand: rename a feature, change a custom property (File > Properties),
   suppress a feature, change a dimension (with and without the rebuild), add a sketch; record
   update stamp, feature count and save flag before and after each, **on a fresh document per
   edit**, so the save flag is seen for each.
2. **(user)** After a recorded API step, open SolidWorks' undo list (the arrow beside Undo) and
   report what it shows: is "SW-Agent: …" there as one entry, and does undoing it there revert all
   of the step (sketch and boss, rename, property, dimension)?
3. Re-run S (save, `EditRebuild3`, `ForceRebuild3`, configuration switch after a recorded
   step) and T (recordings on two documents) with a dimension change as the step (P2-3).
4. Reflect over the 2026 interop (`SOLIDWORKS (3)\api\redist`) for undo-list members, since the
   running instance's type information could not be read.

## Evidence

- SolidWorks **2026 SP0, revision 34.0.0** (Student/Academic edition); interop
  `SolidWorks.Interop.sldworks, Version=32.5.0.48`.
- **2026-11-18**, automatic run by the coordinator with the user's consent, no manual steps
  (`"edits":"Api","userInvolved":false`). The spike started and closed its own SolidWorks.
- Run used: `C:\SwAgentSpikes\runs\20261118-143239-spike02\` (`spike02.jsonl`,
  `spike02-summary.json`), parts R, U, T, S, outcome `completed`. Spike code:
  `spikes/Spike02.Undo`.

Excerpts (`spike02-summary.json`; trees reduced to their difference, values unchanged):

Part R, a dimension change (`D1@Boss-Extrude1`, 20 → 25 mm), recorded and not:

```json
{"edit":"dimension","mode":"plain","finished":true,"stamp":[{"updateStamp":138,"featureCount":35,"dirty":false},{"updateStamp":148,"featureCount":35,"dirty":true}],"probeMm":[20,25],"undo":{"undosToGetBack":1}}
{"edit":"dimension","mode":"unrecorded","finished":null,"probeMm":[20,25],"undo":{"undosToGetBack":1}}
```

Part R, sketch and boss (every mode alike):

```json
{"edit":"sketchAndBoss","mode":"plain","finished":true,"diff":{"added":["Sketch9","Boss-Extrude5"]},"stamp":[{"updateStamp":138,"featureCount":35,"dirty":false},{"updateStamp":142,"featureCount":37,"dirty":true}],"undo":{"undosToGetBack":null,"steps":[{"undo":1,"back":false,"diff":{"added":["Sketch9 (ProfileFeature)"]},"featureCount":36},{"undo":5,"back":false,"diff":{"added":["Sketch9 (ProfileFeature)"]},"featureCount":36}]}}
```

Part R, everything at once (rename, dimension, sketch + boss, property):

```json
{"edit":"all","mode":"plain","finished":true,"undo":{"steps":[{"undo":1,"probeMm":25,"featureCount":36},{"undo":2,"probeMm":25},{"undo":5,"probeMm":25,"diff":{"added":["SwAgentRenamed (ICE)","Sketch9 (ProfileFeature)"],"removed":["Boss-Extrude4 (ICE)"]}}]}}
{"edit":"all","mode":"unrecorded","finished":null,"undo":{"steps":[{"undo":1,"probeMm":25,"featureCount":36},{"undo":2,"probeMm":20},{"undo":5,"probeMm":20,"diff":{"added":["SwAgentRenamed (ICE)","Sketch9 (ProfileFeature)"],"removed":["Boss-Extrude4 (ICE)"]}}]}}
```

Part R, rename and custom property (every mode alike):

```json
{"edit":"rename","mode":"plain","finished":false,"stamp":[{"updateStamp":138,"dirty":false},{"updateStamp":138,"dirty":true}],"undo":{"undosToGetBack":null,"steps":[{"undo":5,"back":false,"diff":{"added":["SwAgentRenamed (ICE)"],"removed":["Boss-Extrude4 (ICE)"]}}]}}
{"edit":"customProperty","mode":"plain","finished":false,"stamp":[{"updateStamp":138,"dirty":false},{"updateStamp":138,"dirty":false}],"marker":[null,"R"],"undo":{"undosToGetBack":null,"steps":[{"undo":5,"back":false,"marker":"R"}]}}
```

Undo-list search:

```json
{"undoApi":{"interop":{"assembly":"SolidWorks.Interop.sldworks, Version=32.5.0.48","members":["IModelDoc2.EditUndo2(Int32 Steps) : Void","IModelDoc2.EditRedo2(Int32 Steps) : Void","IModelDoc2.ClearUndoList() : Void","IModelDoc2.SketchUndo() : Void","IModelDoc2.ViewOrientationUndo() : Void","IModelDoc2.VersionHistory() : Object","IModelDocExtension.StartRecordingUndoObject() : Void","IModelDocExtension.FinishRecordingUndoObject2(String UndoObjectName, Boolean MakeHidden) : Boolean","IModelDocExtension.SetApiUndoObject(Object PHandler, String DisplayName) : Boolean","DPartDocEvents.UndoPostNotify() : Int32","…"]},"runtime":[{"label":"ISldWorks","error":"GetTypeInfoCount returned 0x00000000 (count 1); GetTypeInfo: lcid 0x0000: 0x8002802B; …"},{"label":"ModelDocExtension","error":"GetTypeInfoCount returned 0x00000000 (count 0); …"}]}}
```

Parts T and S (why they answer nothing):

```json
{"T":{"undoActive":{"recorded":{"renamedA":true,"renamedB":true,"finishedA":false,"finishedB":false},"undo":{"withoutActivating":{"targetChanged":false,"otherChanged":false},"afterActivating":{"targetChanged":false,"otherChanged":false}}}}}
{"S":{"save":{"recording":{"name":"SW-Agent: spike 2 before save","finished":false,"diff":{"added":["SwAgentRenamed"],"removed":["Boss-Extrude4"]}},"operation":{"ok":true,"dirty":false},"undo":{"undosToGetBack":null}}}}
```

## Surprises (for SW-Macro-Database gotchas)

1. **`Feature.Name = …` from the API is not undoable**: `EditUndo2` never reverts it, and a
   recording around it finishes false.
2. **`CustomPropertyManager.Add3` neither moves the update stamp nor sets the save flag**, and
   undo does not revert it. A document whose only change is a property can be closed "clean".
3. **`FinishRecordingUndoObject2` returns false when nothing undoable was recorded**, and true
   does not mean one undo step: a recorded sketch + boss is undone one feature at a time (and the
   sketch not at all), and a recorded multi-edit can leave earlier edits **less** undoable than
   without the recording.
4. **The update stamp ignores renames, custom properties, selection, view changes and a dimension
   change until the rebuild**; `ForceRebuild3` moves it by 30 on a 10-feature part.
5. **No out-of-process API reads the undo list** (2024 interop); and the running 2026's
   `IDispatch.GetTypeInfo` fails for `ISldWorks`, `ModelDoc2` and `ModelDocExtension`
   (`TYPE_E_ELEMENTNOTFOUND` / `DISP_E_BADINDEX`), so its members cannot be listed that way.
