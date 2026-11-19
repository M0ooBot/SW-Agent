# Spike 2 — Undo

**Status: partial (2026-11-18).** The API half ran (`--edits api`): recordings, undo, the undo-list
search, and the stamp table with the API standing in for the user. **Follow-up re-run done the same
day** (P2-3, §19): parts S and T with a rebuilt dimension change as the recorded step, part U on a
freshly opened part per edit, and the 2026 interop searched for undo-list members; its answers are
marked "re-run" below. **Not done:** the user-edit half (the user making the edits by hand); reading
SolidWorks' own undo list is no longer needed (P2-1).

## Answers

| Question | Answer |
|---|---|
| Do `StartRecordingUndoObject` / `FinishRecordingUndoObject2` (named) from an out-of-process client give one undo step that `EditUndo2` reverts? | **No.** `FinishRecordingUndoObject2` returned **false** around a rename and around a custom-property change (nothing recorded), true around a dimension change, a sketch with a boss, and all of them together. But one `EditUndo2(1)` never reverted a recorded group: around sketch + boss it removed the boss and **left the sketch**; around everything at once it removed only the boss, and 4 more undos changed nothing (the dimension stayed at 25 mm, the rename and property stayed). The unrecorded control behaved the same or better: the dimension change alone reverts with one undo whether recorded or not, and unrecorded "all" got the dimension back at the second undo, which the recorded run never did. |
| Does recording survive updates off (`EnableGraphicsUpdate`, `EnableFeatureTree` false) and `CommandInProgress`? | **No difference either way:** all four modes (plain, updates off, `CommandInProgress`, both) gave the same `Finish` results and the same undo behaviour as each other. With recording itself not grouping, there is nothing for those modes to break. |
| Can the undo list (names) be read out of process? | **No, in 2024 nor in 2026.** The 2024 interop (32.5, the build target) has no member that returns undo history: only `EditUndo`/`EditUndo2`, `EditRedo`/`EditRedo2`, `ClearUndoList`, `SketchUndo`, `ViewOrientationUndo`, `Start`/`FinishRecordingUndoObject(2)`, `SetApiUndoObject` and the `Undo`/`RedoPre`/`PostNotify` document events (`VersionHistory` is the file's save history, not undo). The running 2026's own type information could not be read (`GetTypeInfo` failed, `0x8002802B` / `0x8002000B`, again in the re-run). **Re-run:** SolidWorks 2026's own interop (`SOLIDWORKS (3)\api\redist`, `SolidWorks.Interop.sldworks` 34.0.0.5070, 14,017 interface members against 2024's 13,825) has **the same 74 undo/redo/history members as 2024 and no new one**; the members `ISldWorks`, `IModelDoc2`, `IModelDocExtension` and `IFeatureManager` gained since 2024 are `ISldWorks.ShadedEdgeThickness`, `IModelDocExtension.ExtractImageData` / `GetAnnotationsByType` / `GetMBDSTEP242Data` / `PublishSTEP242File2` / `ReloadWithReferences` / `ReorderFeature2` and `IFeatureManager.CutListFolderLocation`: none reads undo history. |
| Which edits move the update stamp, feature count and save flag | **API stand-in only** (table below; **re-run** on a freshly opened, clean part per edit). The **update stamp** moves on suppress (+2), unsuppress (+3), a dimension change **with** rebuild (+10), `ForceRebuild3` (+30) and a new sketch (+2); it does **not** move on a rename, a custom property, a dimension change **without** rebuild, `EditRebuild3` of a clean part, a selection, clearing it, or rotating the view (the first run's +10 for `EditRebuild3` was the rebuild of the dimension changed just before it). The **feature count** moves only when a feature is added (sketch: +1). The **save flag** is set by a rename, suppress, unsuppress, a dimension change **with or without** rebuild, `ForceRebuild3` (on a clean part) and a new sketch; it is **not** set by a custom property through `Add3`, `EditRebuild3` of a clean part, a selection, clearing it, or rotating the view. **An undo depends on whether the step was recorded** (re-run, part S): undoing an **unrecorded** change (the case closest to the user's own Ctrl+Z) moves the stamp **+10** and leaves the part dirty, also after a save (`save.unrecorded`: 158 → 168, flag false → **true**); undoing a step recorded through `StartRecordingUndoObject` / `FinishRecordingUndoObject2` moves **no** stamp number, and after a save leaves the flag **false**, so the part reads clean while its in-memory state (the old depth) differs from its file. The user's own edits: **not done**. |
| Do save, rebuild or a configuration switch clear the undo stack? | **Re-run: save and rebuilds do not; a configuration switch does.** After a rebuilt dimension change (20 → 25 mm), recorded or not, one `EditUndo2(1)` got the part back after nothing (the control), after `EditRebuild3`, after `ForceRebuild3` and after `Save3`. After a switch to a second configuration and back (`ShowConfiguration2`, both true), five undos changed nothing: the depth stayed at 25 mm. (The first run's S recorded a rename, which no undo reverts, and answered nothing.) |
| Can recordings be open on several documents at once? | **Re-run: yes, and undo acts on the document it is called on.** With recordings open on the part and part-b at once around a rebuilt dimension change on each, both `FinishRecordingUndoObject2` calls returned true; `EditUndo2(1)` called on either document reverted that document only, whether it was the active one or not (part-b active throughout; no `ActivateDoc3` needed), and the other stayed changed until its own undo. The unrecorded control behaved the same. (The first run recorded a rename and answered nothing.) |

Stamp table (part U, **re-run**: each edit on the part freshly opened from disk, clean; "unsuppress" on
a SaveAs copy with the cut suppressed; API as the user's stand-in):

| Edit | Update stamp | Feature count | Save flag |
|---|---|---|---|
| nothing | 138 → 138 | 35 → 35 | false → false |
| rename a feature | 138 → 138 | 35 → 35 | false → **true** |
| custom property (`Add3`) | 138 → 138 | 35 → 35 | false → false |
| suppress a cut | 138 → **140** | 35 → 35 | false → **true** |
| unsuppress it (suppressed copy) | 140 → **143** | 35 → 35 | false → **true** |
| dimension, no rebuild | 138 → 138 | 35 → 35 | false → **true** |
| dimension, with rebuild | 138 → **148** | 35 → 35 | false → **true** |
| `EditRebuild3` | 138 → 138 | 35 → 35 | false → false |
| `ForceRebuild3` | 138 → **168** | 35 → 35 | false → **true** |
| add a sketch | 138 → **140** | 35 → **36** | false → **true** |
| select a plane / clear selection / rotate view | 138 → 138 | 35 → 35 | false → false |

The first run made these edits in a row on one part, which the rename left dirty; its numbers for the
stamp agree with these except `EditRebuild3`'s +10, which was the pending dimension change's rebuild.

## Decision

**Fallback taken: the backup route only.** SPEC/00 allows §12.8's freshness rule (stamp plus
top-of-undo-list name) only if the undo list is readable, and it is not. The stronger reason: a
recording does not make one step that undo reverts, so `route: "undo"` could not revert a change
even when fresh. `DESIGN.md` edits made:
- **§12.8:** `route: "undo"` is not offered (refused with `invalid_argument` naming the backup
  route; the parameter stays); the route is always `backup`; why; what would reopen it.
- **§12.3** (Act, document profile): no undo recording (P2-1), and with it the §7.5 journal entry
  for an open recording.
- **§8.4:** the stamp's blind spots as a known limitation (P2-2).
- Ripples of the same: **§10.4** (`sw_undo_change`), **§12.1** (several targets: a restore is all
  or nothing), **§12.4** (the named undo step is no longer a safety net), **§12.7** (`undo` field),
  **§19** Phase E2 (scope and acceptance).
- **§19** Phase 0 status and the follow-up re-run (P2-3); **§20** question 3, with the user half.

**Decided by the coordinator (2026-11-18):**
- **P2-1. No undo recording in the act stage: adopted** (§12.3; the §7.5 journal entry for an open
  recording goes too, and §12.8 never points the user to SolidWorks' undo list). Reason:
  `route: "undo"` is not offered, and the recording broke undo of the dimension change (after a
  recorded "all" edit it could no longer be undone; unrecorded, the second undo reverted it).
- **P2-2. The stamp's blind spots: recorded as a known limitation in §8.4.** The update stamp misses
  renames, custom-property changes and unrebuilt dimension changes (and a property set through the
  API with `Add3` does not set the save flag; hand edits are the user half), so the stamp-diff
  fallback also compares a cheap snapshot (feature names and count, a custom-property hash); that
  snapshot's design is Phase D work. Reason: stamp, count and save flag alone would miss those user
  edits.
- **P2-3. Re-run S and T with a rebuilt dimension change as the recorded step: listed as a
  follow-up re-run** in §19 (automatic, before Phase E2). Reason: the rename used here is never
  undone, so S and T observed nothing. **Done 2026-11-18** (run `20261118-182019-spike02`).

**What the re-run changes (2026-11-18).** The fallback stands: the 2026 interop has no undo-list
reader either, so §12.8's freshness rule still cannot be met, whatever S and T show (save and rebuilds
keep a step undoable, and undo acts on the document it is called on). `DESIGN.md` edits made:
- **§19** Phase 0 status and the follow-up table (P2-3 and the 2026 interop: done); **§20**
  question 3.
- **§8.4** "Known limitation of the stamp": the fresh-per-edit table (`EditRebuild3` of a clean
  document moves nothing; `ForceRebuild3` dirties a clean one), the undo behaviour (an unrecorded
  step's undo moves the stamp and sets the flag; a recorded step's does neither), marked as the
  re-run's; with P2-4, the dimension-value hash in the snapshot.
- **§12.3** (Backup, document profile) and **§12.8** ("What is replaced"): unchanged in the end
  (P2-4 was adopted, then reverted, below): SaveAs copies of the dirty documents only.

**Decided by the coordinator (2026-11-18), on the re-run:**
- **P2-4. Undo and the save flag: SaveAs copies stay for dirty documents only (reverted); dimension
  values join the Phase D snapshot (kept).** The first reading of part S was wrong: it took the
  recorded cases for all undos. Corrected (review of the re-run, 2026-11-18): undoing an
  **unrecorded** change, the case closest to the user's own Ctrl+Z, moves the update stamp +10 and
  sets the save flag, also after a save (`none` / `editRebuild3` unrecorded: 148 → 158;
  `forceRebuild3`: 178 → 188; `save.unrecorded`: 158 → 168, flag false → true). Only undoing a step
  recorded through `StartRecordingUndoObject` leaves the stamp unchanged and, after a save, the flag
  false while the document differs from its file (`save.plain`: 148 → 148, false). The coordinator
  first adopted a SaveAs copy of every open document, dirty or not, then **reverted** it: the save
  flag is reliable for an unrecorded undo, and SW-Agent itself records no undo steps (P2-1), so
  §12.3 keeps copying the in-memory state of **dirty** open targets and closure documents only.
  **Kept:** a cheap hash of the targets' dimension values in the planned Phase D snapshot (§8.4), as
  a content check for the remaining blind spot, a step an add-in or macro recorded and the user undid
  after a save. Whether a hand undo (Ctrl+Z) behaves as the unrecorded `EditUndo2` does is the user
  half's to confirm.
- **P2-5. A configuration switch empties the undo stack** (five undos changed nothing after a switch
  away and back, recorded or not; no change proposed). Nothing in the design relies on the user's undo stack (P2-1), so no change is
  proposed; it is recorded for SW-Macro-Database and for §12.4's wording if it ever mentions the
  user's own undo.

## Still to answer (the user-edit half, and the re-runs)

1. **(user)** Make by hand: rename a feature, change a custom property (File > Properties),
   suppress a feature, change a dimension (with and without the rebuild), add a sketch; record
   update stamp, feature count and save flag before and after each, **on a fresh document per
   edit**, so the save flag is seen for each.
2. ~~(user) What SolidWorks' undo list shows for a recorded step~~: no longer needed, since act
   records no undo step (P2-1).
3. ~~Re-run S and T with a dimension change as the step (P2-3)~~: done 2026-11-18 (answers above).
4. ~~Reflect over the 2026 interop for undo-list members~~: done 2026-11-18, none found.
5. **(user)** Whether a hand undo (Ctrl+Z) after a save sets the save flag and moves the stamp, as
   an unrecorded `EditUndo2` does (P2-4); one step to add to the user half.

## Evidence

- SolidWorks **2026 SP0, revision 34.0.0** (Student/Academic edition); interop
  `SolidWorks.Interop.sldworks, Version=32.5.0.48`.
- **2026-11-18**, automatic run by the coordinator with the user's consent, no manual steps
  (`"edits":"Api","userInvolved":false`). The spike started and closed its own SolidWorks.
- Run used: `C:\SwAgentSpikes\runs\20261118-143239-spike02\` (`spike02.jsonl`,
  `spike02-summary.json`), parts R, U, T, S, outcome `completed`. Spike code:
  `spikes/Spike02.Undo`.
- **Re-run, 2026-11-18**, automatic (builder agent, with the user's standing consent), no manual
  steps: `C:\SwAgentSpikes\runs\20261118-182019-spike02\` (`--edits api --parts U,T,S`, outcome
  `completed`; the spike started and closed its own SolidWorks 2026), with the S and T steps on a
  rebuilt dimension change, U on a fresh part per edit, and the 2026 interop in `undoApi.interop2026`;
  the same interop search alone, without SolidWorks: `20261118-181949-spike02\spike02-interop.json`
  (`--interop-only`).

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

Parts T and S of the first run (why they answered nothing):

```json
{"T":{"undoActive":{"recorded":{"renamedA":true,"renamedB":true,"finishedA":false,"finishedB":false},"undo":{"withoutActivating":{"targetChanged":false,"otherChanged":false},"afterActivating":{"targetChanged":false,"otherChanged":false}}}}}
{"S":{"save":{"recording":{"name":"SW-Agent: spike 2 before save","finished":false,"diff":{"added":["SwAgentRenamed"],"removed":["Boss-Extrude4"]}},"operation":{"ok":true,"dirty":false},"undo":{"undosToGetBack":null}}}}
```

Re-run (`20261118-182019-spike02`, `spike02-summary.json`; fields trimmed, values unchanged). Part S,
per operation and mode, the stamp and save flag after the operation (`afterOperation`, condensed)
and the undos that followed (`after`: each undo's depth, update stamp, save flag):

```json
{"none.plain":{"finished":true,"probeMm":[20,25],"operation":null,"afterOperation":{"stamp":148,"dirty":true},"undo":{"undosToGetBack":1,"after":[{"probeMm":20,"stamp":148,"dirty":true}]}}}
{"none.unrecorded":{"finished":null,"probeMm":[20,25],"operation":null,"afterOperation":{"stamp":148,"dirty":true},"undo":{"undosToGetBack":1,"after":[{"probeMm":20,"stamp":158,"dirty":true}]}}}
{"forceRebuild3.unrecorded":{"finished":null,"probeMm":[20,25],"operation":true,"afterOperation":{"stamp":178,"dirty":true},"undo":{"undosToGetBack":1,"after":[{"probeMm":20,"stamp":188,"dirty":true}]}}}
{"save.plain":{"finished":true,"probeMm":[20,25],"operation":{"ok":true,"errors":0,"warnings":0,"dirty":false},"afterOperation":{"stamp":148,"dirty":false},"undo":{"undosToGetBack":1,"after":[{"probeMm":20,"stamp":148,"dirty":false}]}}}
{"save.unrecorded":{"finished":null,"probeMm":[25,30],"operation":{"ok":true,"errors":0,"warnings":0,"dirty":false},"afterOperation":{"stamp":158,"dirty":false},"undo":{"undosToGetBack":1,"after":[{"probeMm":25,"stamp":168,"dirty":true}]}}}
{"configurationSwitch.plain":{"finished":true,"probeMm":[20,25],"operation":{"away":true,"there":"SwAgentSpike02","back":true,"active":"Default"},"undo":{"undosToGetBack":null,"after":[{"probeMm":25,"stamp":148,"dirty":true},"… 4 more, the same"]}}}
```

(`editRebuild3` and `forceRebuild3`, recorded and not: one undo back, as `none`, the recorded ones
with the stamp unchanged, the unrecorded ones +10; `configurationSwitch.unrecorded`: never back, as
above. `save.unrecorded` started from the part `save.plain` had saved at 25 mm.)

Part T, recordings on both documents, the part undone first while part-b is active:

```json
{"plain.undoNotActiveFirst":{"recorded":{"setA":0,"setB":0,"finishedA":true,"finishedB":true,"afterA":{"probeMm":25},"afterB":{"probeMm":25},"active":"part-b.SLDPRT"},"undoFirst":{"withoutActivating":{"activeDocument":"part-b.SLDPRT","targetChanged":true,"targetBack":true,"otherChanged":false}},"undoSecond":{"withoutActivating":{"activeDocument":"part-b.SLDPRT","targetChanged":true,"targetBack":true,"otherChanged":false}}}}
```

(The three other cases, part-b first and both unrecorded, read the same.)

The 2026 interop:

```json
{"interop2026":{"interop":{"assembly":"SolidWorks.Interop.sldworks, Version=34.0.0.5070","interfaceMembers":14017,"unreadable":[],"members":["… the same 74 as 2024"]},"comparedWith":"SolidWorks.Interop.sldworks, Version=32.5.0.48","matchingNotInComparedWith":[],"watchedMembersNotInComparedWith":{"ISldWorks":["ISldWorks.ShadedEdgeThickness [Property]"],"IModelDoc2":[],"IModelDocExtension":["…ExtractImageData","…GetAnnotationsByType","…GetMBDSTEP242Data","…PublishSTEP242File2","IModelDocExtension.ReloadWithReferences(Boolean ReadOnly, Boolean DiscardChanges, Object ReferencesToReload) : Int32","…ReorderFeature2"],"IFeatureManager":["IFeatureManager.CutListFolderLocation(Object QueryObj) : Object"]}}}
```

## Surprises (for SW-Macro-Database gotchas)

1. **`Feature.Name = …` from the API is not undoable**: `EditUndo2` never reverts it, and a
   recording around it finishes false.
2. **`CustomPropertyManager.Add3` neither moves the update stamp nor sets the save flag**, and
   undo does not revert it. A document whose only change is a property set through the API can be
   closed "clean". (Whether a property changed by hand behaves the same is the user half.)
3. **`FinishRecordingUndoObject2` returns false when nothing undoable was recorded**, and true
   does not mean one undo step: a recorded sketch + boss is undone one feature at a time (and the
   sketch not at all), and a recorded multi-edit can leave earlier edits **less** undoable than
   without the recording.
4. **The update stamp ignores renames, custom properties, selection, view changes and a dimension
   change until the rebuild**; `ForceRebuild3` moves it by 30 on a 10-feature part.
5. **No out-of-process API reads the undo list** (2024 interop, nor 2026's: re-run); and the
   running 2026's `IDispatch.GetTypeInfo` fails for `ISldWorks`, `ModelDoc2` and
   `ModelDocExtension` (`TYPE_E_ELEMENTNOTFOUND` / `DISP_E_BADINDEX`), so its members cannot be
   listed that way; reflecting over the install's own `api\redist` interop can.
6. **Undoing a recorded step (`StartRecordingUndoObject` / `FinishRecordingUndoObject2`) moves no
   stamp number, and after a save it leaves the save flag false** (re-run): the document then reads
   clean while it differs from its file. Undoing an unrecorded change moves the stamp (+10 here) and
   sets the flag.
7. **A configuration switch (away and back) empties the undo stack** (re-run); save,
   `EditRebuild3` and `ForceRebuild3` do not.
8. **`EditUndo2` acts on the document it is called on**, not the active one (re-run, part T); and
   named recordings can be open on several documents at once.
9. **`ForceRebuild3` sets the save flag of a clean part** (and moves the stamp by 30); `EditRebuild3`
   of a clean part changes nothing (re-run, fresh part per edit).
