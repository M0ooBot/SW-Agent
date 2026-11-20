# Spike 2 — Undo

**Status: Phase D hands-on follow-up complete (2026-11-19).** The API half (`--edits api`, 2026-11-18):
recordings, undo, the undo-list search, and the stamp table with the API standing in for the user.
Its **follow-up re-run** the same day (P2-3, §19): parts S and T with a rebuilt dimension change as
the recorded step, part U on a freshly opened part per edit, and the 2026 interop searched for
undo-list members; its answers are marked "re-run". **The user half** (`--parts R,U --edits user`,
2026-11-19): the user made the edits by hand, each on the part freshly opened from disk, and read
SolidWorks' undo list; its answers are marked "user". A **second user run** the same day
(`--parts U --edits user`) committed the dimension change through the Modify box, with and without
Ctrl+B ("user, second run"). A **third user run** (`--parts U --edits user --user-edits
undoAfterSave`) tried a hand Ctrl+Z after a save, on a copy of the test part ("user, third run").
The fourth user run on SolidWorks 2026 reproduced a difference between memory and disk while the document appeared clean. It also completed the before-save rename control. [Hands-on observations](#hand-undo-after-saving-a-dimension)

## Answers

| Question | Answer |
|---|---|
| Do `StartRecordingUndoObject` / `FinishRecordingUndoObject2` (named) from an out-of-process client give one undo step that `EditUndo2` reverts? | **No.** `FinishRecordingUndoObject2` returned **false** around a rename and around a custom-property change (nothing recorded), true around a dimension change, a sketch with a boss, and all of them together. But one `EditUndo2(1)` never reverted a recorded group: around sketch + boss it removed the boss and **left the sketch**; around everything at once it removed only the boss, and 4 more undos changed nothing (the dimension stayed at 25 mm, the rename and property stayed). The unrecorded control behaved the same or better: the dimension change alone reverts with one undo whether recorded or not, and unrecorded "all" got the dimension back at the second undo, which the recorded run never did. |
| Does recording survive updates off (`EnableGraphicsUpdate`, `EnableFeatureTree` false) and `CommandInProgress`? | **No difference either way:** all four modes (plain, updates off, `CommandInProgress`, both) gave the same `Finish` results and the same undo behaviour as each other. With recording itself not grouping, there is nothing for those modes to break. |
| Can the undo list (names) be read out of process? | **No, in 2024 nor in 2026.** The 2024 interop (32.5, the build target) has no member that returns undo history: only `EditUndo`/`EditUndo2`, `EditRedo`/`EditRedo2`, `ClearUndoList`, `SketchUndo`, `ViewOrientationUndo`, `Start`/`FinishRecordingUndoObject(2)`, `SetApiUndoObject` and the `Undo`/`RedoPre`/`PostNotify` document events (`VersionHistory` is the file's save history, not undo). The running 2026's own type information could not be read (`GetTypeInfo` failed, `0x8002802B` / `0x8002000B`, again in the re-run). **Re-run:** SolidWorks 2026's own interop (`SOLIDWORKS (3)\api\redist`, `SolidWorks.Interop.sldworks` 34.0.0.5070, 14,017 interface members against 2024's 13,825) has **the same 74 undo/redo/history members as 2024 and no new one**; the members `ISldWorks`, `IModelDoc2`, `IModelDocExtension` and `IFeatureManager` gained since 2024 are `ISldWorks.ShadedEdgeThickness`, `IModelDocExtension.ExtractImageData` / `GetAnnotationsByType` / `GetMBDSTEP242Data` / `PublishSTEP242File2` / `ReloadWithReferences` / `ReorderFeature2` and `IFeatureManager.CutListFolderLocation`: none reads undo history. **User (2026-11-19): on screen only.** SolidWorks' own undo list (the arrow by the Undo button) showed a recorded group as **one** entry under its recording name: after a recording named `SW-Agent: spike 2 look` around rename, dimension, sketch + boss and property, the user read a single entry (typed back as "SW agent: spike 2 look"; the difference in case and hyphen is the retyping). Yet one `EditUndo2(1)` right after removed only the boss (37 → 36 features, stamp 151 → 155), and four more changed nothing, as in the matrix. |
| Which edits move the update stamp, feature count and save flag | **User (2026-11-19; second table below; each on the part freshly opened from disk, clean):** the hand edits agree with the API stand-ins on the **stamp** and the **feature count**, and on the **save flag** but for one edit: a custom property added by hand (File > Properties) **sets** the flag, where `Add3` does not. Every committed hand edit set the flag: rename, custom property, suppress, unsuppress, a dimension change (Edit Feature, Enter, Ctrl+B), a new sketch, Ctrl+Q. Rotating the view and selecting a face (then Esc) set nothing. The stamp moved on suppress (+2), unsuppress (+3), the dimension change (+11, against the API's +10), the sketch (+2) and Ctrl+Q (+30), not on the rename or the property; the feature count only on the sketch (+1). **A hand dimension change is never left unrebuilt** (user, second run): committed through the Modify box's green check **without** Ctrl+B, the model updated by itself (the user saw 30 mm) and the read was the same as **with** Ctrl+B: stamp 138 → 149 (+11), count 35, flag set, tree the same. So the API's blind spot (a dimension changed without rebuild leaves the stamp) did not occur by hand. In the first user run the "without rebuild" step was never committed: the user typed 30 and pressed Enter in Boss-Extrude1's PropertyManager (Edit Feature) but did not click OK, and the spike read with the PropertyManager open (stamp +1, flag still false, tree unchanged). **A hand Ctrl+Z after a save** (user, third run, on a copy of the part): the user renamed Boss-Extrude4 to UserRenamed (F2; flag set, stamp 138 unchanged), pressed Ctrl+S (flag cleared, file written), then Ctrl+Z once: **nothing changed**. The name stayed UserRenamed (read and confirmed by the user), stamp 138, count 35, flag still **false**, the file not written again, no message at any step. The document read clean and matched its file. Caveat: a rename is not reverted by `EditUndo2` in the API runs either, so this Ctrl+Z may simply have had nothing to undo; whether a Ctrl+Z after a save of an undoable edit dirties the document is not shown (follow-up). **API stand-in, 2026-11-18** (first table below; **re-run** on a freshly opened, clean part per edit). The **update stamp** moves on suppress (+2), unsuppress (+3), a dimension change **with** rebuild (+10), `ForceRebuild3` (+30) and a new sketch (+2); it does **not** move on a rename, a custom property, a dimension change **without** rebuild, `EditRebuild3` of a clean part, a selection, clearing it, or rotating the view (the first run's +10 for `EditRebuild3` was the rebuild of the dimension changed just before it). The **feature count** moves only when a feature is added (sketch: +1). The **save flag** is set by a rename, suppress, unsuppress, a dimension change **with or without** rebuild, `ForceRebuild3` (on a clean part) and a new sketch; it is **not** set by a custom property through `Add3`, `EditRebuild3` of a clean part, a selection, clearing it, or rotating the view. **An undo depends on whether the step was recorded** (re-run, part S): undoing an **unrecorded** change (the case closest to the user's own Ctrl+Z) moves the stamp **+10** and leaves the part dirty, also after a save (`save.unrecorded`: 158 → 168, flag false → **true**); undoing a step recorded through `StartRecordingUndoObject` / `FinishRecordingUndoObject2` moves **no** stamp number, and after a save leaves the flag **false**, so the part reads clean while its in-memory state (the old depth) differs from its file. The user's own edits: above. |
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

User table (part U, **user**, 2026-11-19: the user's own hands, each edit on the part freshly opened
from disk, clean; "unsuppress" on the SaveAs copy with the cut suppressed; read before the prompt and
after the user's answer):

| Edit | What the user did | Update stamp | Feature count | Save flag | Against the API stand-in |
|---|---|---|---|---|---|
| nothing | looked at the model | 138 → 138 | 35 → 35 | false → false | same |
| rotate the view | middle-mouse drag | 138 → 138 | 35 → 35 | false → false | same |
| select | clicked a face, then Esc | 138 → 138 | 35 → 35 | false → false | same (plane select, clear) |
| rename | F2 on Cut-Extrude3 in the tree, "new name", Enter | 138 → 138 | 35 → 35 | false → **true** | same |
| custom property | File > Properties, Custom, `UserTest` = 1, OK | 138 → 138 | 35 → 35 | false → **true** | **differs:** `Add3` leaves the flag false |
| suppress | right-click Cut-Extrude4, Suppress | 138 → **140** | 35 → 35 | false → **true** | same |
| unsuppress (suppressed copy) | right-click Cut-Extrude4, Unsuppress | 140 → **143** | 35 → 35 | false → **true** | same |
| dimension, "no rebuild" (**not committed**) | Edit Feature on Boss-Extrude1, 30, Enter; **PropertyManager left open** | 138 → **139** | 35 → 35 | false → false | not comparable |
| dimension, with rebuild | Edit Feature, 30, Enter (cleared the field), Enter (applied 30), Ctrl+B | 138 → **149** | 35 → 35 | false → **true** | +11 against +10 |
| add a sketch | Front Plane, Sketch, a circle, exit the sketch | 138 → **140** | 35 → **36** | false → **true** | same |
| Ctrl+Q | pressed it (busy cursor for about a second) | 138 → **168** | 35 → 35 | false → **true** | same as `ForceRebuild3` |

The feature tree saw what the stamp missed: the rename as `Cut-Extrude3` removed and `new name` added;
suppress and unsuppress as a suppression change; the sketch as `Sketch9` added. The property is not in
the tree. How the dimension steps went:
- The prompt said to double-click Boss-Extrude1 in the tree and then its depth dimension. **Double-clicking
  the feature in the tree did not show its dimensions** for the user, so in both dimension steps they
  used Edit Feature (the Boss-Extrude PropertyManager) instead.
- "No rebuild": typed 30, pressed Enter once, did not click OK ("I am still in the boss extrude like
  editor right now"). The spike read while the PropertyManager was open. Nothing was committed, so the
  save flag stayed false; the stamp's +1 came with the open Edit Feature alone.
- "With rebuild": the first Enter cleared the value, the second applied it (30 mm visible), then Ctrl+B.
  A PropertyManager commit rebuilds the feature by itself, so this is the rebuilt case either way.

Second user run (`20261119-011520-spike02`, part U only; the user skipped every other step, which
left those parts untouched, 138 → 138 and clean, and skipped the undo-list question). Both dimension
steps went through the **Modify box**: double-click the face or feature, double-click the depth,
type 30, the green check:

| Edit | What the user did | Update stamp | Feature count | Save flag | Tree |
|---|---|---|---|---|---|
| dimension, no Ctrl+B | Modify box, 30, green check; "the dimension change applied, it is now 30" | 138 → **149** | 35 → 35 | false → **true** | same |
| dimension, then Ctrl+B | Modify box, 30, green check, Ctrl+B | 138 → **149** | 35 → 35 | false → **true** | same |

The Modify box's check **rebuilt the model by itself** (the user saw the new depth with no Ctrl+B, and
the stamp moved exactly as with Ctrl+B, which then added nothing, as `EditRebuild3` of a rebuilt part
adds nothing). Through the PropertyManager and through the Modify box, a committed hand dimension
change moved the stamp +11, against the API's +10 with `EditRebuild3`; the extra 1 is not the Edit
Feature's, since the Modify box route shows it too. Whether some setting or route leaves a hand
change unrebuilt was not looked for; the dimension-value hash (P2-4) covers it either way.

Third user run (`20261119-031926-spike02`, `--user-edits undoAfterSave`): on
`part-undo-after-save.SLDPRT`, a SaveAs copy of the test part made for the step (so the test part is
never written), one prompt per step; the spike read after each (`U.undoAfterSave.read`, and the
`U.edit` `undoAfterSave` summary):

| After | What the user did | Update stamp | Count | Save flag | Boss-Extrude4's name | File (write time UTC, bytes) | Command |
|---|---|---|---|---|---|---|---|
| opening | nothing | 138 | 35 | false | Boss-Extrude4 | 08:21:48.79, 114,743 | -3 |
| rename | F2, "UserRenamed", Enter | 138 | 35 | **true** | UserRenamed | 08:21:48.79, 114,743 | -3 |
| save | clicked the graphics background, Ctrl+S | 138 | 35 | false | UserRenamed | **08:22:20.47, 114,378** | -3 |
| undo | clicked the background, Ctrl+Z once | 138 | 35 | false | **UserRenamed** | 08:22:20.47, 114,378 | -3 |

The user's answers: the name after Ctrl+Z, "it still says UserRenamed"; any message, "no no box at
any point". The depth stayed 20 mm throughout. So the Ctrl+Z **changed nothing any route reads**: the
document stayed clean and identical to the file Ctrl+S had written, with no undo, no stamp move and
no write. What it does **not** show: whether the hand F2 rename was undoable at all (no Ctrl+Z was
tried before the save, and the undo list was not read); a rename set through the API never is
(`Feature.Name`, surprise 1). Either way the case P2-4 is about, a Ctrl+Z after a save that does
revert something, did not occur here.

SolidWorks' undo list read by the user **after the last hand edit** (`U-undo-list`): "none, the arrow
is greyed out". It was read on `part.SLDPRT` straight after the user's Ctrl+Q, still open, dirty and at
stamp 168: the spike reopens the part before each edit, not after the last one (the step text said it
would reopen, the code does not), and its stop closed that one document. A freshly opened document
starts with an empty undo list, so the answer means **a forced rebuild by hand adds no undo entry**:
the document reads dirty with nothing to undo. It says nothing about the other hand edits, each on its
own fresh open and closed unread.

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
  half's to confirm. *(Third user run, 2026-11-19:)* after a hand rename and Ctrl+S, one Ctrl+Z changed
  nothing (name, stamp, flag false, file untouched): no document reading clean while it differs from
  its file, so nothing against keeping copies of dirty documents only. But a rename is not undoable
  through the API either, so the case P2-4 rests on, a hand Ctrl+Z after a save of an undoable edit,
  was still open at the end of that run. The fourth user run below confirmed a clean but divergent dimension.
- **P2-5. A configuration switch empties the undo stack** (five undos changed nothing after a switch
  away and back, recorded or not; no change proposed). Nothing in the design relies on the user's undo stack (P2-1), so no change is
  proposed; it is recorded for SW-Macro-Database and for §12.4's wording if it ever mentions the
  user's own undo.

**What the user half changes (2026-11-19).** The fallback stands: nothing in the user half bears on
the undo route. The on-screen undo list adds a reason for P2-1: it shows a recording as one entry
under its name, while `EditUndo2(1)` does not revert it as one (what a click on that entry reverts
was not tried). What changes is how §8.4 states change detection for the user's hand edits, and one
reading of §12.6. `DESIGN.md` edits made (P2-6 and P2-7 adopted, below):
- **§8.4** "Known limitation of the stamp": the hand-edit results, and P2-6.
- **§12.6** (Document profile, "another document became dirty"): P2-7.
- **§19** Phase 0 status row 2 and a spike 2 follow-up row (needs the user); **§20** question 3.

**Decided by the coordinator (2026-11-19), on the user half:**
- **P2-6. Change detection for the user's hand edits, per signal (§8.4): adopted.**
  1. On a document that was **clean** before act, the **save flag** catches every committed hand edit tried:
     each committed edit set it, a property through File > Properties included. Only rotating the
     view and selecting, which change nothing, left it alone. The flag's property blind spot is
     `Add3`'s, so it concerns scripts and add-ins, not the user's hands.
  2. On a document **already dirty** (every target once act has edited it) the flag says nothing.
     There the **stamp** sees suppress, unsuppress, a rebuilt dimension change, a new sketch and a
     rebuild; the **feature count** a new sketch or feature; and the **snapshot's feature names and
     property hash** the rename and the property, which the stamp misses by hand as it does through
     the API. That is the snapshot P2-2 and P2-4 already planned: the user half adds nothing to it and
     takes nothing out.
  3. **Any stamp move is a change, and its size is never read for meaning:** the same rebuilt
     dimension change moved it +10 through the API and +11 by hand, an open Edit Feature alone +1.
  4. **An uncommitted PropertyManager edit shows only as a stamp move** (+1; flag clean, tree
     unchanged). By 3 the diff reports it as a change though nothing is committed, and the flag would
     not. What the user is doing then is the precheck's to see: an open PropertyManager is a running
     command (§8.4 rule 2; spike 4 saw a new Extrude's as command 8; that Edit Feature on an existing
     one reads the same was not checked). Once the user commits it, it is an ordinary hand edit.
  5. A hand Ctrl+Q dirties a clean document (stamp +30) with nothing in the undo list and nothing in
     the tree changed. The diff reports it as a change; it is one (the document no longer matches
     its file's state as loaded), and the report need not guess that it was "only a rebuild".

  Reason: the user half shows the planned snapshot covers every committed hand edit tried, so §8.4 can state the
  rule per signal instead of "hand edits are spike 2's user half". The second user run closed the one
  gap: a committed hand dimension change rebuilt by itself (stamp +11, flag set), and the
  dimension-value hash (P2-4) would cover an unrebuilt one whatever the
  stamp does.
- **P2-7. A hand edit dirties another document exactly as the job would (§12.6): adopted as
  amended.** §12.6 failed a document-profile change when "another document became dirty" that is
  neither a target nor references one. Every committed hand edit sets that flag too, and the user can
  edit while act runs: through SolidWorks' tool windows, which stay live **even under the hold-off**
  (§8.4), and freely once they end it (Esc Esc, Stop: P6-3) or when it could not be put on. So such a
  document is **always** listed under `changedDuringJob`, **never a failure**. (The first proposal
  kept the failure while the hold-off covered the whole of act; dropped, since the tool windows make
  hand edits possible then too.) Trade-off: a script that dirties an unrelated document is listed,
  not failed. Reason: the flag cannot tell the user's edit from the job's, and failing the agent's
  change for the user's own edit misreports who did it.

## Still to answer (follow-ups for the user)

1. ~~**(user)** Make by hand: rename a feature, change a custom property, suppress a feature, change a
   dimension (with and without the rebuild), add a sketch, on a fresh document per edit~~: **done
   2026-11-19** (user table). The dimension change **without** a rebuild, never committed in the first
   run, was **done in the second user run** (`20261119-011520-spike02`): through the Modify box the
   model rebuilt by itself, stamp +11, flag set, as with Ctrl+B. The plan it followed: show Boss-Extrude1's dimensions in the graphics area (double-clicking
   the feature in the tree did not show them for the user; double-clicking its face in the model, or
   Instant3D, may), double-click the depth, type 30, click the Modify box's green check (not its
   rebuild button), no Ctrl+B; the model should show the rebuild marker. Read stamp, count and flag,
   and the dimension's value through the API. The step's text should say to click OK or the check
   and leave no PropertyManager open, and the spike should log `GetRunningCommandInfo` with each read,
   so an open command is logged instead of inferred (the last two still apply to the Ctrl+Z re-run).
2. ~~(user) What SolidWorks' undo list shows for a recorded step~~: no longer needed, since act
   records no undo step (P2-1); answered anyway on 2026-11-19 (one entry under the recording's name).
3. ~~Re-run S and T with a dimension change as the step (P2-3)~~: done 2026-11-18 (answers above).
4. ~~Reflect over the 2026 interop for undo-list members~~: done 2026-11-18, none found.
5. **Completed 2026-11-19.** The fourth user run answered both the dimension undo after saving and the rename control before saving. See the measurements below.
6. Harness nit for that re-run: the `U-undo-list` question is asked on the last edit's document
   (the Ctrl+Q one), while each U step's text promises a fresh reopen afterwards. Either say so in the
   question or reopen first, and log which document and state the list was read on.

## Hand undo after saving a dimension

SolidWorks 2026 revision 34.0.0, run `undo-e060fe6d70e7455cadf5f4f2`. The worker made two disposable copies from fixture run `20261119-031926-spike02`. Each started with two matching baseline samples. The user committed the dimension in the Modify box, saved with Ctrl+S, then pressed Ctrl+Z once. The worker sampled the active part after each step, closed the copy without a further save and reopened it read-only. File times below are UTC on 2026-11-20 (the evening of November 19 in Toronto).

| Dimension copy | Live depth | Stamp | Save flag | Last write UTC | Bytes |
|---|---:|---:|---|---|---:|
| Baseline | 20 mm | 138 | false | 04:41:32.1683092 | 115454 |
| Modify committed | 25 mm | 138 | true | 04:41:32.1683092 | 115454 |
| Ctrl+S | 25 mm | 148 | false | 04:42:59.7405904 | 112757 |
| One Ctrl+Z | 20 mm | 148 | false | 04:42:59.7405904 | 112757 |
| Reopened from disk | 25 mm | 148 | false | 04:42:59.7405904 | 112757 |

On the other copy the user renamed `Boss-Extrude1` to `PhaseDUndoRename` with F2, then pressed Ctrl+Z once before saving. The tree and worker both still showed the new name. The stamp stayed at 138 throughout. The save flag went from false to true on rename and stayed true after undo. The file stayed at 115369 bytes with the same last-write time. Both copies closed and the job exited successfully.

**Phase D consequence.** An ordinary hand undo can change a clean target's dimension with no stamp or save-flag change. Compare live dimension values across every full-API read for the target and its loaded dependencies. A dimension comparison across a job also cannot reconstruct an in-memory state that already differed from disk before the job began. Revisit the dirty-only backup assumption before Phase E2 document writes.

The public `sw_run_snippet` path reproduced this case on 2026-11-20 with
SolidWorks 34.0.0. A fresh disposable `dimension.SLDPRT` started at 20 mm.
The user changed the depth to 25 mm and saved. A separate worker measured the
live dimension, staged its value, and signalled that the job was waiting.
The user pressed Ctrl+Z once before verification. The live depth was 20 mm.
Both samples had update stamp 148, a clear save flag, and the same file size
(112741 bytes) and write time. Polling returned `verify_failed` with two
`inputChanged` findings naming the part, one from the live comparison and
one from a SolidWorks edit notification. The response carried neither the
staged value nor a full-result path. The fixture worker closed the copy
without saving again. A fresh worker found zero open documents and all three
visibility settings enabled. The local run is
`C:/SwAgentBuild/d4-hand-2bd5681/run.log`.

The raw probe transcript is at `C:\SwAgentSpikes\runs\20261119-233851-phaseD-handundo\probe.log`.

## Evidence

- SolidWorks **2026 SP0, revision 34.0.0** (Student/Academic edition); interop
  `SolidWorks.Interop.sldworks, Version=32.5.0.48`.
- **2026-11-18**, automatic run by the coordinator with the user's consent, no manual steps
  (`"edits":"Api","userInvolved":false`). The spike started and closed its own SolidWorks.
- Run used: `C:\SwAgentSpikes\runs\20261118-143239-spike02\` (`spike02.jsonl`,
  `spike02-summary.json`), parts R, U, T, S, outcome `completed`. Spike code:
  `spikes/Spike02.Undo`.
- **User half, 2026-11-19, 00:53–01:11 local** (05:53–06:11 UTC), SolidWorks **2026 SP0 (34.0.0)
  Student**, interop 32.5.0.48: `C:\SwAgentSpikes\runs\20261119-005308-spike02\` (`spike02.jsonl`,
  `spike02-summary.json`; `--parts R,U --edits user`, `"edits":"User","userInvolved":true`, outcome
  `completed`). **The user did the manual steps**, with the coordinator relaying the spike's prompts
  and the user's answers (`user.answer`, `user.stepDone` `report`). The spike started its own
  SolidWorks, closed it at the end (exit code 0, `run.solidWorksLeftRunning: []`), and touched no
  user document. The R matrix (25 scenarios through the API, the user's hands off) ran again in
  this run and **reproduced the first run's results** (`finished`, stamps, undos to get back) case
  for case.
- **Second user run, 2026-11-19, 01:15–01:25 local** (06:15–06:25 UTC), same SolidWorks:
  `C:\SwAgentSpikes\runs\20261119-011520-spike02\` (`--parts U --edits user`, outcome `completed`;
  the spike started and closed its own SolidWorks, exit code 0, `run.solidWorksLeftRunning: []`).
  The user did the two dimension steps through the Modify box and answered "skip" (or nothing) to
  every other step and to the undo-list question; those rows read 138 → 138 (140 → 140 for the
  suppressed copy), clean, and are not evidence of anything.
- **Third user run, 2026-11-19, 03:19–03:23 local** (08:19–08:23 UTC), same SolidWorks:
  `C:\SwAgentSpikes\runs\20261119-031926-spike02\` (`--parts U --edits user --user-edits undoAfterSave`,
  `"userEdits":["undoAfterSave"]`, outcome `completed`; the spike started and closed its own
  SolidWorks, exit code 0, `run.solidWorksLeftRunning: []`). The user did the rename, Ctrl+S and
  Ctrl+Z on the SaveAs copy `part-undo-after-save.SLDPRT`, with the coordinator relaying the prompts
  and answers; the test part itself was never written.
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

User half (`20261119-005308-spike02`). `spike02-summary.json`, `R.look` (the recorded group the user
looked at; trees reduced to their count):

```json
{"recording":{"name":"SW-Agent: spike 2 look","before":{"stamp":{"updateStamp":138,"featureCount":35,"dirty":false},"probeMm":20},"after":{"stamp":{"updateStamp":151,"featureCount":37,"dirty":true},"probeMm":25,"marker":"R"},"finished":true},"undoListSeenByUser":"SW agent: spike 2 look","undo":{"undosToGetBack":null,"steps":[{"undo":1,"back":false,"diff":{"added":["SwAgentRenamed (ICE)","Sketch9 (ProfileFeature)"],"removed":["Boss-Extrude4 (ICE)"]},"probeMm":25,"stamp":{"updateStamp":155,"featureCount":36,"dirty":true}},"… undos 2 to 5 the same"]}}
```

`spike02.jsonl`, the `U.edit` events (`by: "user"`; `detail.report` is the user's own words, shortened
here):

```json
{"edit":"rename","by":"user","stampMoved":false,"featureCountMoved":false,"saveFlagMoved":true,"treeDiff":{"added":["new name (ICE)"],"removed":["Cut-Extrude3 (ICE)"]},"before":{"updateStamp":138,"featureCount":35,"dirty":false},"after":{"updateStamp":138,"featureCount":35,"dirty":true}}
{"edit":"customProperty","by":"user","stampMoved":false,"featureCountMoved":false,"saveFlagMoved":true,"treeDiff":{"same":true},"before":{"updateStamp":138,"dirty":false},"after":{"updateStamp":138,"dirty":true}}
{"edit":"suppress","by":"user","stampMoved":true,"saveFlagMoved":true,"treeDiff":{"suppressionChanged":["Cut-Extrude4 (ICE): False -> True"]},"before":{"updateStamp":138,"dirty":false},"after":{"updateStamp":140,"dirty":true}}
{"edit":"unsuppress","by":"user","stampMoved":true,"saveFlagMoved":true,"treeDiff":{"suppressionChanged":["Cut-Extrude4 (ICE): True -> False"]},"before":{"updateStamp":140,"dirty":false},"after":{"updateStamp":143,"dirty":true},"detail":{"file":"part-suppressed.SLDPRT"}}
{"edit":"dimensionWithoutRebuild","by":"user","stampMoved":true,"featureCountMoved":false,"saveFlagMoved":false,"treeDiff":{"same":true},"before":{"updateStamp":138,"dirty":false},"after":{"updateStamp":139,"dirty":false},"detail":{"report":"so double click in the tree doesnt open it, so i used left click edit feature to open it, i entered 30 then pressed enter. I did not press okay so i am still in the boss extrude like editor right now"}}
{"edit":"dimensionWithRebuild","by":"user","stampMoved":true,"saveFlagMoved":true,"before":{"updateStamp":138,"dirty":false},"after":{"updateStamp":149,"dirty":true},"detail":{"report":"… left clicked edit feature, inserted 30 then press enter once which only clears the 30 number, then i pressed enter a second time which made the extrude dimension change … then i pressed control B … the 30 dimension did get applied visually"}}
{"edit":"addSketch","by":"user","stampMoved":true,"featureCountMoved":true,"saveFlagMoved":true,"treeDiff":{"added":["Sketch9 (ProfileFeature)"]},"before":{"updateStamp":138,"featureCount":35,"dirty":false},"after":{"updateStamp":140,"featureCount":36,"dirty":true}}
{"edit":"rebuild","by":"user","stampMoved":true,"saveFlagMoved":true,"treeDiff":{"same":true},"before":{"updateStamp":138,"dirty":false},"after":{"updateStamp":168,"dirty":true},"detail":{"report":"i think the control Q went through because i could see the loading icon around my mouse for a second …"}}
```

(`nothing`, `rotateView` and `select`: all three `false`, 138 → 138, clean, tree the same.) The two undo-list
answers (`user.answer`): `R-undo-list` "SW agent: spike 2 look"; `U-undo-list`, read on the part right
after the Ctrl+Q step, "none, the arrow is greyed out".

Second user run (`20261119-011520-spike02`, `spike02.jsonl`, the two `U.edit` events the user did):

```json
{"edit":"dimensionWithoutRebuild","by":"user","stampMoved":true,"featureCountMoved":false,"saveFlagMoved":true,"treeDiff":{"same":true},"before":{"updateStamp":138,"featureCount":35,"dirty":false},"after":{"updateStamp":149,"featureCount":35,"dirty":true},"detail":{"report":"the extrude applied/dimension change applied it is now 30. everything works seemingly normally nothing out of the ordinary"}}
{"edit":"dimensionWithRebuild","by":"user","stampMoved":true,"featureCountMoved":false,"saveFlagMoved":true,"treeDiff":{"same":true},"before":{"updateStamp":138,"featureCount":35,"dirty":false},"after":{"updateStamp":149,"featureCount":35,"dirty":true},"detail":{"report":"nothing out of the ordinary it seems to have worked finr on my end"}}
```

Third user run (`20261119-031926-spike02`, `spike02.jsonl`, the `U.edit` `undoAfterSave` event; `reads`
dropped, `steps` kept; "before"/"after" are the save and the undo):

```json
{"edit":"undoAfterSave","by":"user","stampMoved":false,"featureCountMoved":false,"saveFlagMoved":false,"probeMmBefore":20,"probeMmAfter":20,"treeDiff":{"same":true},"before":{"updateStamp":138,"featureCount":35,"dirty":false},"after":{"updateStamp":138,"featureCount":35,"dirty":false},"detail":{"file":"part-undo-after-save.SLDPRT","renameTarget":"Boss-Extrude4","userName":"UserRenamed","renameSeen":true,"fileWrittenBySave":true,"nameBackAfterUndo":false,"fileWrittenByUndo":false,"undoDiff":{"same":true},"steps":[{"label":"before","stamp":{"updateStamp":138,"featureCount":35,"dirty":false},"renamedByUser":false,"fileWriteUtc":"2026-11-19T08:21:48.7904225Z","fileBytes":114743,"runningCommand":{"commandId":-3}},{"label":"afterRename","stamp":{"updateStamp":138,"featureCount":35,"dirty":true},"renamedByUser":true,"fileWriteUtc":"2026-11-19T08:21:48.7904225Z","fileBytes":114743,"runningCommand":{"commandId":-3}},{"label":"afterSave","stamp":{"updateStamp":138,"featureCount":35,"dirty":false},"renamedByUser":true,"fileWriteUtc":"2026-11-19T08:22:20.4659927Z","fileBytes":114378,"runningCommand":{"commandId":-3}},{"label":"afterUndo","stamp":{"updateStamp":138,"featureCount":35,"dirty":false},"renamedByUser":true,"fileWriteUtc":"2026-11-19T08:22:20.4659927Z","fileBytes":114378,"runningCommand":{"commandId":-3}}]}}
```

The user's answers (`user.answer`): `U-undoAfterSave-name` "it still says UserRenamed";
`U-undoAfterSave-message` "no no box at any point".

## Surprises (for SW-Macro-Database gotchas)

1. **`Feature.Name = …` from the API is not undoable**: `EditUndo2` never reverts it, and a
   recording around it finishes false.
2. **`CustomPropertyManager.Add3` neither moves the update stamp nor sets the save flag**, and
   undo does not revert it. A document whose only change is a property set through the API can be
   closed "clean". By hand it does set the flag (user, surprise 10).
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
   of a clean part changes nothing (re-run, fresh part per edit). By hand, **Ctrl+Q does the same
   (+30, dirty) and adds no undo entry** (user): a document can read dirty with nothing to undo.
10. **A custom property added by hand (File > Properties) sets the save flag; `Add3` does not**
    (user). Neither moves the update stamp.
11. **SolidWorks' undo list shows a recording (`FinishRecordingUndoObject2`) as one entry under its
    name, though `EditUndo2(1)` does not revert it as one** (user): the list promises a single step
    the API's undo does not deliver.
12. **Double-clicking a feature in the FeatureManager tree did not show its dimensions** for the user
    in SolidWorks 2026 (they used Edit Feature); and in the Extrude PropertyManager's depth field the
    first Enter cleared the typed value and the second applied it, as the user reported it. A step
    that says "type, press Enter" can leave the user inside the PropertyManager, uncommitted.
13. **An open Edit Feature with an uncommitted value moves the update stamp by 1 and leaves the save
    flag clean** (user): a stamp read during a user's PropertyManager is not a committed change.
14. **The Modify box's green check rebuilds the part by itself** (user, second run): a hand dimension
    change committed there moved the stamp +11 and set the flag with no Ctrl+B, exactly as with it.
    Only the API (`SetSystemValue3` without `EditRebuild3`) leaves a dimension change unrebuilt.
15. **A hand Ctrl+Z right after Ctrl+S of an F2 rename does nothing** (user, third run): the name
    stays, no stamp move, the flag stays clean, the file is not written, no message. Whether a hand
    rename is undoable at all, before a save, was not tried.
