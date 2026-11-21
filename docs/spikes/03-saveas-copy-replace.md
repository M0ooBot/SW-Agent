# Spike 3 — SaveAs copy and replace

**Status: finished 2026-11-18, follow-up re-run done the same day** (P3-3, §19): a drawing dirtied by
a real edit, SaveAs-copied (step E); a parent's own unsaved edits through a reload of its component
(step F); a component whose own window is open and dirty under `ReloadOrReplace` (step G). Preferred
path holds: dirty-document backup by SaveAs copy, close → replace → reopen, and `ReloadOrReplace`
with a read-only toggle replaces a component's file without closing the user's assembly. One open
point (F): after a component's file was replaced, a mate to it seemed to keep its old solution; the
read was of the part document's own geometry, not the assembly's, so the cause (stale geometry the
assembly caches for the component is the likeliest) needs one more re-run (P3-5).

## Answers

(The rows without "Re-run" are the first run's, steps A–D: both of its runs, 142021 and 145846, gave
the same results in every cell.)

| Question | Answer |
|---|---|
| Does a silent SaveAs copy (`SaveAs3`, `swSaveAsOptions_Copy \| swSaveAsOptions_Silent`) of a dirty part, assembly, drawing and untitled document leave its path, title, dirty flag and references untouched? | **Yes, for all four** (the drawing: re-run). Each returned true with errors 0, warnings 0, in 0.16–0.24 s; path, title, `GetSaveFlag` and the reference list read the same before and after (untitled: title `Part1`, empty path, still dirty), no fixture file on disk changed, and each copy reopened holding the in-memory state (the marker property; the part's dimension at the unsaved 25 mm). The first run's drawing was not dirty (a custom property does not set a drawing's save flag). **Re-run (step E):** on the drawing freshly opened each time, `InsertNote` and `Sheet.SetScale` (1:5 → 1:7) set the save flag; a custom property (`Add3`) and moving a view (`View.Position` + 10 mm, which did move it) did not; `SetSaveFlag` did, without any edit. The drawing dirtied by a note: `SaveAs3` copy true, errors 0, warnings 0, 0.16 s; title, path, save flag (true) and references the same before and after; no model file changed; the copy reopened (hidden, read-only) holds the note and the marker. |
| Can an open document's file be overwritten or deleted? | **Overwrite: only when SolidWorks has it open read-only. Delete: never.** Open normally, or loaded only as a component of an assembly opened normally: overwrite and delete both fail with `0x80070020` (sharing violation). Open read-only, visibly or hidden as `HiddenDoc` does: **overwrite succeeds**, delete still fails `0x80070020`. (The overwrite used a byte-identical copy, so it shows the file can be written under the open document, not what SolidWorks then does.) |
| After close → replace → reopen, do referencing assemblies and drawings accept the replaced file? | **Yes.** Part, assembly and drawing closed; the part's file replaced by its earlier copy (20 mm instead of the saved 30 mm); all three reopened with errors 0, warnings 0; the part reads 20 mm, the assembly's three components resolve to the same paths, `EditRebuild3` true and `GetWhatsWrong` empty for all three. |
| Can `ReloadOrReplace` with a read-only toggle replace a component's file without closing the user's assembly? | **Yes, by either toggle.** With only the assembly open (visible, dirty), the part loaded as its component: `ReloadOrReplace(readOnly: true, same file)` → code 0, part read-only → file replaced → `ReloadOrReplace(false, same file, discard, force)` → code 0; the part now reads the new file (20 → 30 mm), the assembly stayed open and visible, rebuilt with no errors. The same with `SetReadOnlyState(true)` as the toggle (30 → 20 mm), code 0 again. |
| **Re-run (step G):** a component whose own window is open and dirty, under `ReloadOrReplace`: does its unsaved state survive, and what happens to its window? | **The window stays open throughout and the reload completes, but the unsaved state survives only in the pre-restore SaveAs copy.** The part was opened first (its own visible window), then the assembly (which used it as its component), then the part was dirtied in its window (depth 20 → 23 mm, a marker property), SaveAs-copied, released, its file replaced and reloaded. **`ReloadOrReplace(true, same, discard: true, force)`** (the route §12.8 takes): code 0, the part read-only and **clean, already reading the disk file** (the unsaved 23 mm gone at the release; 1.3 s with a window, 0.03 s without). **`ReloadOrReplace(true, same, discard: false, force)`**: code 16, `swReadOnlyChanged`, the part read-only but **still dirty, holding 23 mm**. **`SetReadOnlyState(true)`**: true, the same as "keep" (read-only, dirty, 23 mm). Every release left the file writable (the copy over it succeeded), and every reload (`ReloadOrReplace(false, same, discard: true, force)`, code 0) loaded the new file (probe = the source's depth), with the part's window still listed, the part writable and clean, the assembly open, visible and dirty, and its rebuild clean. Each pre-restore copy reopened with 23 mm and its marker. (In a first attempt the part was opened after the assembly: `OpenDoc6` answered `AlreadyOpen` (warning 128) and opened **no window**; the three releases behaved the same there.) |
| **Re-run (step F):** a parent's own unsaved edits that depend on the reloaded component (§12.8 "Parents") | **The unsaved edits survive the reload; whether a mate to the replaced component follows the new geometry is not settled.** With only the assembly open, it got edits of its own, unsaved: a custom property, and a coincident mate between the far face of the part's first extrude (at the depth, 20 mm) and part-b's Front plane, which moved part-b (floating) from z = −17.5 to 20 mm (`AddMate5` no error, rebuild clean). The part was then released, its file replaced by the 30 mm version and reloaded (codes 0). Afterwards the assembly was still open, visible and **dirty**, its property and **its new mate were there, with no error**, and `GetWhatsWrong` was empty, through `EditRebuild3`, `ForceRebuild3(true)` and `ForceRebuild3(false)`. But **part-b stayed at z = 20 mm**, while the **part document's own geometry** (read through the component's `GetModelDoc2`, in part coordinates) had its face at 30 mm: right after the reload the mate's entity read z = 0.03 m, and after any rebuild 0.02 m again. **The control** (the same mate saved in an assembly of its own, reopened, part at 30 mm and part-b at 30 mm; then the 20 mm file reloaded, and the same three rebuilds): the same, part-b stayed at 30 mm; and **closing it and reopening it from disk** after the replace (warning 32, `NeedsRegen`), with `EditRebuild3` only, left part-b at 30 mm too, with no error. **Reading:** the face was never read in assembly space, and the mate's entity going back to the old depth after each rebuild suggests the assembly kept solving against stale geometry it caches for the component, not that mates ignore a replaced file; so this does not yet show what the user would see. Next re-run step (P3-5): read the face in assembly space (`Component2.GetCorresponding` → `GetClosestPointOn`) and the component's suppression / lightweight state after each step. Whether the user would see the same in the window (the session was minimised), and whether Ctrl+Q moves part-b, is not known. |


## Decision

**Preferred path, as §12.3 and §12.8 describe, with three refinements.** `DESIGN.md` edits made:
- **§12.3** (Backup, document profile): the SaveAs copy is proven for parts, assemblies and untitled
  documents; an assembly's copy holds only the assembly (its components' unsaved states need their
  own copies, as §12.3 already lists every dirty document of the closure); the copy's references
  point at the original component paths.
- **§12.8** (Document profile restore): **`ReloadOrReplace` is the preferred route** where the
  replaced file is loaded only as a component of a top-level document (release it read-only,
  replace the file, reload it); close → replace → reopen remains for a replaced file that is
  itself a top-level document, and as the fallback when the reload route fails. Both proven.
- **§12.10** (document-profile targets offer the restore of §12.8, by either route; file-profile
  targets are restored only once nothing has them loaded, P3-2); **§19** Phase 0
  status and Phase E2 acceptance; **§20** question 3.

**Decided by the coordinator (2026-11-18):**
- **P3-1. Which toggle: kept neutral.** §12.8 names both `ReloadOrReplace(true, …)` and
  `SetReadOnlyState(true)` and leaves the choice to the implementation. Reason: equal evidence.
  **Superseded by P3-4 (2026-11-18).**
- **P3-2. Never write over a file SolidWorks has loaded, even read-only: adopted** (§12.8 order,
  §12.10 file-profile restore). Reason: a read-only open, as every `HiddenDoc` open is, does not
  stop another process overwriting the file, so "the copy succeeded" proves nothing. The one
  exception is the component being reloaded in place, which its release made read-only for that
  copy. §12.8 also defines the restore as all or nothing from its first release or close: a failure
  undoes it (files put back from the restore's own pre-restore backup, components reloaded
  read-write, closed documents reopened from disk); every dirty document whose in-memory state a
  restore discards, reloaded components included, is named in the report and the tray with the path
  of its pre-restore SaveAs copy, which is never opened or saved over anything (untested for a
  component with its own dirty window, P3-3); if the rollback fails too, the undo's own record ends
  `partial` and is never resumed automatically.
- **P3-3. A dirty drawing, and a component whose own window is open and dirty before
  `ReloadOrReplace`: listed as a follow-up re-run** in §19 (automatic, before Phase E2). Reason:
  neither was covered here. **Done 2026-11-18** (steps E, F, G; answers above).

**What the re-run changes (2026-11-18).** The preferred path stands. `DESIGN.md` edits made:
- **§12.3** (Backup, document profile): the SaveAs copy is proven for drawings too (dirtied by a note).
- **§12.8** "Parents": a parent that stays open through a reload keeps its own unsaved edits (a
  property, a mate on the reloaded component) and its dirty flag; and the caveat below, as a possible
  limitation of the restore's verification, not yet settled (P3-5).
- **§12.8** "Discarded unsaved state": tested for a reloaded component with its own dirty window
  (the window stays open; the release with discard drops the unsaved state, which the pre-restore
  SaveAs copy holds).
- **§19** Phase 0 status and follow-up table; **§20** question 3.

**Decided by the coordinator (2026-11-18), on the re-run:**
- **P3-4. Which toggle, now that they differ on a dirty component: adopted —
  `SetReadOnlyState(true)` is the release step, and code 16 (`swReadOnlyChanged`) from the
  keep-changes `ReloadOrReplace` counts as success** (§12.8). The evidence and the recommendation as
  proposed: `ReloadOrReplace(true, …,
  discard: true)` drops a dirty component's unsaved state at the **release**; `SetReadOnlyState(true)`
  (and `ReloadOrReplace(true, …, discard: false)`, which answers `swReadOnlyChanged` (16), not 0)
  release the file lock while **keeping** the unsaved state until the reload. Both releases let the
  copy in, so P3-1's "either" still works; but with the second, a restore that fails between release
  and reload could give the user's unsaved state back in memory (set the component writable again,
  untested) instead of only naming its SaveAs copy. Recommendation: prefer `SetReadOnlyState(true)`
  for the release (it returns a plain bool), keep `ReloadOrReplace(true, …, discard: true)` as the
  fallback, and test "release, then writable again" before the rollback relies on it. An
  implementation that keeps `ReloadOrReplace(…, false, …)` must accept code 16 as success.
- **P3-5. A restore's "rebuild clean" may not prove the assembly reflects the restored files:
  an open question for the Phase E2 spec** (what verify must check after a restore; §20 question 3,
  with the evidence; the user may check visually whether Ctrl+Q re-solves it). **Before it is
  specified** (review, 2026-11-18): the next re-run reads the mated face in assembly space
  (`GetCorresponding` → `GetClosestPointOn`) and the component's suppression / lightweight state,
  since step F read the new geometry only in the part document and the mate's entity suggests stale
  cached component geometry. The evidence and the recommendation as proposed: a mate to a replaced
  component kept its old solution, with no error, after the reload route and after close → replace →
  reopen alike (step F). Recommendation: §12.8's verify step reads the
  positions of the components mated to a restored file before and after and reports any that did
  not move as "may need a rebuild in SolidWorks (Ctrl+Q)"; and a user check of what the window
  shows (and whether Ctrl+Q re-solves it) before Phase E2 relies on the reload route for
  assemblies with mates.

## Evidence

- SolidWorks **2026 SP0, revision 34.0.0** (Student/Academic edition).
- **2026-11-18**, automatic run by the coordinator with the user's consent, no manual steps. Each
  run started and closed its own SolidWorks; every file written was under the run's own fixtures
  folder.
- Runs used: `C:\SwAgentSpikes\runs\20261118-145846-spike03\` (steps A–D, `completed`) and
  `20261118-142021-spike03\` (same, `completed`). Spike code: `spikes/Spike03.SaveAsCopy`.
- **Re-run, 2026-11-18**, automatic (builder agent, with the user's standing consent), no manual
  steps, each run with its own fixtures and its own SolidWorks 2026, all `completed`:
  `C:\SwAgentSpikes\runs\20261118-182523-spike03\` (`--steps E,F,G`: E used; its G opened the
  part after the assembly, so the part had no window of its own), `20261118-182853-spike03\`
  (`--steps F,G`: G used), `20261118-185530-spike03\` (`--steps F`, with the mate's entities and
  the forced rebuilds) and `20261118-185840-spike03\` (`--steps F`, with the saved-mate control:
  F used).

Excerpts (`spike03-summary.json` of 145846; fields trimmed, values unchanged):

Step A, the copies:

```json
{"part":{"before":{"title":"part.SLDPRT","pathName":"C:\\SwAgentSpikes\\fixtures\\20261118-145846-spike03\\part.SLDPRT","dirty":true,"probeMm":25},"save":{"ok":true,"errors":0,"warnings":0,"seconds":0.236},"after":{"title":"part.SLDPRT","pathName":"C:\\SwAgentSpikes\\fixtures\\20261118-145846-spike03\\part.SLDPRT","dirty":true,"probeMm":25},"modelFilesChangedBySaveAs":[]}}
{"assembly":{"before":{"dirty":true,"dependencies":3},"save":{"ok":true,"errors":0,"warnings":0,"seconds":0.222},"after":{"dirty":true,"dependencies":3},"modelFilesChangedBySaveAs":[]}}
{"drawing":{"before":{"title":"assembly - Sheet1","dirty":false},"save":{"ok":true,"errors":0,"warnings":0,"seconds":0.162},"after":{"title":"assembly - Sheet1","dirty":false},"modelFilesChangedBySaveAs":[]}}
{"untitled":{"before":{"title":"Part1","pathName":"","dirty":true},"save":{"ok":true,"errors":0,"warnings":0,"seconds":0.221},"after":{"title":"Part1","pathName":"","dirty":true},"modelFilesChangedBySaveAs":[]}}
{"copiesReopened":{"part-copy.SLDPRT":{"marker":"A-part","probeMm":25},"untitled-copy.SLDPRT":{"marker":"A-untitled","probeMm":10},"assembly-copy.SLDASM":{"marker":"A-assembly","dependencies":["part | C:\\SwAgentSpikes\\fixtures\\20261118-145846-spike03\\part.SLDPRT","part-b | …\\part-b.SLDPRT","in-context | …\\in-context.SLDPRT"]},"assembly-copy.SLDDRW":{"marker":"A-drawing"}}}
```

Step B, overwrite and delete of the part's file while it is open:

```json
{"open":{"readOnly":false,"visible":true,"overwrite":{"ok":false,"hResult":"0x80070020"},"delete":{"ok":false,"hResult":"0x80070020"}}}
{"openReadOnly":{"readOnly":true,"visible":true,"overwrite":{"ok":true},"delete":{"ok":false,"hResult":"0x80070020"}}}
{"hidden":{"readOnly":true,"visible":false,"overwrite":{"ok":true},"delete":{"ok":false,"hResult":"0x80070020"}}}
{"componentOnly":{"overwrite":{"ok":false,"hResult":"0x80070020"},"delete":{"ok":false,"hResult":"0x80070020"}}}
```

Step C, close → replace → reopen:

```json
{"replace":{"ok":true,"before":{"sha":"43DE3A43","length":109340},"after":{"sha":"9C9F43A2","length":111635}},"reopened":[["part.SLDPRT",0,0],["assembly.SLDASM",0,0],["assembly - Sheet1",0,0]],"afterReopen":[{"title":"part.SLDPRT","probeMm":20,"rebuild":{"editRebuild3":true,"whatsWrong":[]}},{"title":"assembly.SLDASM","rebuild":{"editRebuild3":true,"whatsWrong":[]},"components":"3 resolved, same paths"},{"title":"assembly - Sheet1","rebuild":{"editRebuild3":true,"whatsWrong":[]}}],"probeExpectedMm":20}
```

(`reopened` entries are title, errors, warnings.)

Step D, `ReloadOrReplace` with the assembly open:

```json
{"reloadReadOnly":{"release":{"code":0,"part":{"readOnly":true,"visible":false}},"copy":{"ok":true,"after":{"sha":"43DE3A43"}},"reload":{"code":0,"seconds":0.028},"after":{"part":{"readOnly":false,"probeMm":30},"sourceProbeMm":30,"assembly":{"visible":true,"dirty":true},"assemblyRebuild":{"needsRebuildBefore":1,"editRebuild3":true,"whatsWrong":[]}}}}
{"setReadOnlyState":{"release":{"code":0,"part":{"readOnly":true}},"copy":{"ok":true,"after":{"sha":"9C9F43A2"}},"reload":{"code":0,"seconds":0.024},"after":{"part":{"readOnly":false,"probeMm":20},"sourceProbeMm":20,"assembly":{"visible":true,"dirty":true},"assemblyRebuild":{"needsRebuildBefore":1,"editRebuild3":true,"whatsWrong":[]}}}}
```

Re-run excerpts (`spike03-summary.json`; fields trimmed, values unchanged). Step E, the probes (each on
the drawing freshly opened; reshaped: `dirty` is `GetSaveFlag` before and after the edit), then the
copy (run 182523):

```json
{"edit":"customProperty","dirty":[false,false]}
{"edit":"insertNote","dirty":[false,true],"applied":{"text":"SW-Agent spike 3 note"}}
{"edit":"sheetScale","dirty":[false,true],"applied":{"ok":true},"trace":{"sheetScale":"1:7"}}
{"edit":"moveView","dirty":[false,false],"applied":{"view":"Drawing View1","before":[0.062865,0.08636],"after":[0.072865,0.08636]}}
{"edit":"setSaveFlag","dirty":[false,true]}
{"chosen":"insertNote","copy":{"before":{"title":"assembly - Sheet1","dirty":true},"save":{"ok":true,"errors":0,"warnings":0,"seconds":0.156},"after":{"title":"assembly - Sheet1","dirty":true},"modelFilesChangedBySaveAs":[]},"copyReopened":{"facts":{"title":"drawing-dirty-copy - Sheet1","readOnly":true,"marker":"E-drawing"},"trace":{"notes":["Sheet1: SW-Agent spike 3 note"]}}}
```

Step G, the part in its own window (run 182853):

```json
{"reloadReadOnlyDiscard":{"opened":{"part":{"warnings":0,"visible":true},"windows":["assembly.SLDASM","part.SLDPRT"]},"dirtied":{"part":{"dirty":true,"probeMm":23}},"release":{"code":0,"codeName":"swReloadOkay","part":{"readOnly":true,"dirty":false,"probeMm":30},"windows":["assembly.SLDASM","part.SLDPRT"]},"reload":{"code":0},"after":{"part":{"readOnly":false,"dirty":false,"probeMm":20},"assembly":{"dirty":true,"visible":true},"assemblyRebuild":{"editRebuild3":true,"whatsWrong":[]}},"copyReopened":{"probeMm":23,"marker":"G-reloadReadOnlyDiscard"}}}
{"reloadReadOnlyKeep":{"release":{"code":16,"codeName":"swReadOnlyChanged","part":{"readOnly":true,"dirty":true,"probeMm":23}},"reload":{"code":0},"after":{"part":{"readOnly":false,"dirty":false,"probeMm":30}},"copyReopened":{"probeMm":23}}}
{"setReadOnlyState":{"release":{"code":0,"part":{"readOnly":true,"dirty":true,"probeMm":23}},"reload":{"code":0},"after":{"part":{"readOnly":false,"dirty":false,"probeMm":20}},"copyReopened":{"probeMm":23}}}
```

Step F, the unsaved mate and the saved-mate control (run 185840; `partB` is part-b's origin in mm, the
mate's part-1 entity a point and normal in metres):

```json
{"edits":{"partBBefore":[150,0,-17.5],"partBAfter":[150,0,20],"probeFaceAtMm":[20],"mateErrorName":"swAddMateError_NoError"}}
{"afterReload":{"assembly":{"dirty":true,"marker":"F-assembly"},"part":{"probeMm":30},"partBMm":[150,0,20],"probeFaceAtMm":[30],"mates":["Coincident1 (MateCoincident): error 0; entities part-1: [0, 0, 0.03, -0, -0, 1, 0, 0]; part-b-1: [0.15, 0, 0.02, 0, 0, 1, 0, 0]"]}}
{"afterRebuild":{"partBMm":[150,0,20],"probeFaceAtMm":[30],"mates":["Coincident1 (MateCoincident): error 0; entities part-1: [0, 0, 0.02, …]; part-b-1: [0.15, 0, 0.02, …]"],"whatsWrong":[]}}
{"savedMateControl":{"beforeReload":{"partBMm":[150,0,30],"probeFaceAtMm":[30]},"afterForceRebuildAll":{"part":{"probeMm":20},"partBMm":[150,0,30],"probeFaceAtMm":[20],"whatsWrong":[]},"reopenedAfterReplace":{"errors":0,"warnings":32},"afterReopenRebuild":{"partBMm":[150,0,30],"probeFaceAtMm":[20],"mates":["Coincident1 (MateCoincident): error 0; entities part-1: [0, 0, 0.03, …]; …"]}}}
```

## Surprises (for SW-Macro-Database gotchas)

1. **A read-only open (and so every hidden `HiddenDoc` open) leaves the file writable by other
   processes**; only delete is refused. A normal open, or a component of a normally opened
   assembly, refuses both with `ERROR_SHARING_VIOLATION`.
2. **SaveAs3 with `swSaveAsOptions_Copy` works on an untitled document**: it writes the copy and
   leaves the document untitled (title `Part1`, no path) and dirty.
3. **A SaveAs copy of an assembly is the assembly file only**, still referencing the original
   component paths; dirty components are not in it.
4. **A custom property set through the API does not dirty a drawing** (nor a part, spike 2), yet a
   SaveAs copy carries it.
5. **`ReloadOrReplace(true, samePath, …)` makes a loaded component read-only and releases its file
   lock**; after the file is replaced, `ReloadOrReplace(false, samePath, true, true)` loads the new
   contents into the open assembly, which then needs a rebuild (`needsRebuildBefore: 1`).
6. Opening the fixture assembly marks it and its in-context component dirty at once, and the
   first open after a component changed on disk warns `32` (`swFileLoadWarning_NeedsRegen`).
7. **A drawing's save flag is set by a note (`InsertNote`) or a sheet scale (`Sheet.SetScale`), but
   not by a custom property nor by moving a view through `View.Position`** (re-run, step E).
8. **`OpenDoc6` of a part an open assembly has already loaded returns warning 128
   (`AlreadyOpen`) and opens no window**; open the part first to give it one (re-run, step G).
9. **`ReloadOrReplace(true, same, discard: false, …)` on a dirty document returns 16
   (`swReadOnlyChanged`), not 0**, and makes it read-only keeping its unsaved changes;
   `SetReadOnlyState(true)` does the same and returns true; with `discard: true` the release itself
   reloads the disk file. A document's own window survives all three and the reload (re-run, G).
10. **Not yet a gotcha, to confirm:** a mate to a component whose file was replaced (reloaded in
    place: through `EditRebuild3` and `ForceRebuild3(true/false)`; closed and reopened: through
    `EditRebuild3`) kept its old solution, with no error; the mate's entity read the new face right
    after the reload and the old one after any rebuild. The new geometry was read in the part
    document only, so stale geometry the assembly caches for the component may be the cause (re-run,
    F; out of process, SolidWorks minimised).

## Phase E2 assembly restore probe

Build the Windows Smoke project in Debug with `-p:EnableHoldOffProbe=true`. Attach the
[pinned test runner](../../tools/e2-holdoff-probe.py) to an empty disposable instance and
call `fixture("restoreAssemblyComponent", pid=args.pid, mode="clean")`. Repeat with
`mode="dirty"` for a parent with an unsaved mate and an unrelated reference-plane rename,
and with `mode="reopen"` for a separate top-level close and reopen control. This action
generates its own native files under a unique local temporary directory.

The target has an extrusion depth of 20 mm on disk and an independent 30 mm version
generated by editing a copy of the same feature. A fixed target transform translates
the component by (30, 10, 40) mm. The target's component body is probed at the interior
of the extrusion end face in part coordinates, then the point is transformed into
assembly coordinates. Expected end-face points are (50, 20, 60) mm before edit,
(50, 20, 70) mm after edit, and (50, 20, 60) mm after restore. The coincident mate
should carry the follower's Front Plane origin from Z = 60 mm to 70 mm and back.
The trace also includes the full component transforms, suppression states, part
dimension, mate entity coordinates, mate error, parent dirty state and disk fingerprints.

The open-parent cases measure after reload, after `EditRebuild3`, and after the
top-level `ForceRebuild3(true)`. The required rebuilds must report success. A
successful file reload with a missing or stale assembly measurement yields
`assemblyVerificationInconclusive`. The dirty-parent fixture must retain its save
flag at both post-edit and post-restore checks. A failed post-publication operation
reports whether recovery is needed, the target and archive paths, and each
observable file's SHA-256. If restoration remains unverified, the probe leaves
its private documents open for inspection.

On November 20, 2026, SolidWorks 2026 SP0.0 resolved both components in all three
runs. The component body, the mate's two assembly-space entity points, and the
follower's measured Z translation agreed at 60 → 70 → 60 mm. The mate had no
reported error. All three runs restored the exact 20 mm target bytes and left
the parent and follower disk fingerprints unchanged.

| Trial | Parent save flag before edit → after edit → after restore | Result |
|---|---|---|
| Saved mate, parent open | Clear → set → set | Geometry verified. The previously clean parent became dirty at the first rebuild and stayed dirty through restore. |
| Unsaved mate and plane rename, parent open | Set → set → set | Geometry verified. The unsaved mate and independent rename survived in the same open parent. |
| Saved mate, top-level reopen control | Clear → set → clear | Geometry verified. The final reopen returned to the saved clean parent. |

The earlier Step F stale-mate result still applies to its more complex fixture.
This probe establishes the route for one fully resolved two-block assembly.
It leaves open the effects on other assemblies, preserving a clean parent's save
flag during an in-place round trip, and coherence of backups for a loaded
dependency whose live content differs from disk.

### Loaded component with distinct live and disk states

The opt-in `restoreAssemblyComponent` test job also accepts `mode="divergent"`.
Use the same pinned test runner and an empty disposable SOLIDWORKS instance.
The test keeps the fully resolved parent open and makes its mate and an
independent reference-plane rename unsaved.

On SOLIDWORKS 2026 SP0.0, the worker recorded a change from 20 to 25 mm on the
component-only part, saved the part, then called `EditUndo2(1)` on the part.
The depth returned to 20 mm with a clear save flag and the same update stamp
(108). The component body still put the end face at assembly Z = 65 mm,
and the follower plane remained at Z = 60 mm. The native part requested a
rebuild. The unchanged disk file and its independent read-only archive held
25 mm, including the 25 mm solid.

The live SaveAs copy returned warning 2 (`NeedsRebuild`). A hidden clone
of that copy opened with warning 32 (`NeedsRegen`) and the captured 20 mm
dimension. The worker rebuilt the clone, saved it without warnings, and
independently reopened a healthy 20 mm solid with no diagnostics. The
component's depth, save flag, stamp and stale assembly geometry remained
unchanged through both private artifact checks. The dirty assembly and its
unsaved edits stayed in the same open document, and neither its disk file
nor the follower's changed.

The copy independently verifies the 20 mm dimension and the rebuilt solid.
The open assembly still showed the component's end face at Z = 65 mm, while
the rebuilt 20 mm solid has its end face at Z = 60 mm in that transform.
The probe reports `assemblyCaptureInconclusive` for fidelity to the original
loaded assembly state, with separate positive results for the dimension
capture and preservation of the source during inspection.

For the restore control, the worker made a known unsaved 22 mm edit and
rebuilt the assembly. It independently reopened and measured a 22 mm
SaveAs copy before releasing the component. It retained this artifact and
the exact 25 mm disk archive. The read-only release itself discarded the
22 mm edit and returned a clean 25 mm component before publication began.
The worker then published the independently rebuilt
20 mm capture, reloaded the component and rebuilt the same parent. Undo
republished the exact 25 mm bytes and replayed the known 22 mm edit without
saving. Component and follower geometry agreed at assembly Z = 62, 60,
65 and 62 mm at the pre-restore, restore, undo disk and undo live checkpoints.
The assembly remained dirty with the unsaved mate and rename intact, so
the probe reports a successful round trip for this known edit.
The separate final inventory query found zero documents. All four round-trip
checkpoints used the Default configuration with a current rebuild and no
diagnostics. The child save flag and update stamp were set/110, clear/122,
clear/108 and set/110 respectively.

This opt-in control exercised one known dimension edit on a simple
component. Its Undo replay used the known dimension and supports this
fixture; arbitrary unsaved component edits and more complex dependency
graphs still need separate verification. The public live-write gate remains
closed. The final trace is
`C:\SwAgentBuild\e2-loaded-divergence\divergent-03.json`.

#### Explicit parent rebuild before capture

The separately selected `mode="divergent-rebuilt"` samples the same
disposable component and parent immediately after recorded Undo. It calls
`EditRebuild3()` and `ForceRebuild3(true)` on the parent before any live
SaveAs capture. The original `divergent` mode skips these calls.

On SOLIDWORKS 2026 SP0.0, both rebuild calls succeeded. The loaded
component's end face and the target mate plane moved from assembly Z = 65 mm
to Z = 60 mm. The follower plane stayed at Z = 60 mm. The parent stayed dirty
with its unsaved mate and plane rename. The child still read 20 mm in Default
with zero diagnostics, and its rebuild-needed status cleared. The child
save flag changed from clear to set and its update stamp moved from 108 to 110.

The trial stopped before capture at `rebuild-disposable-parent-before-capture`.
This rebuild made the assembly geometry agree with the live dimension and
changed the clean pre-capture state. The 25 mm file had been saved and
archived before Undo, and the failed guard stopped before the post-rebuild
disk-fingerprint comparison. The independent final inventory was empty.
The trace is
`C:\SwAgentBuild\e2-loaded-divergence\divergent-rebuilt-01.json`.

### Two-component restore and compensation control

The Debug-only fixture stages a saved parent and two separate extrusion
parts, then adds a live coincident mate and renames a reference plane without
saving the parent. The test independently opens the before and replacement
files for both children. It releases both component files before the first
replacement and checks the original parent window and saved-file fingerprint
at each boundary. Its final oracle checks both child bodies, the mate
entities, follower pose, the parent edit and the full document inventory.

Use `tools/e2-multi-assembly-restore.py` with the HoldOffProbe-enabled Windows
Smoke output and an empty, explicitly pinned test generation. The modes
exercise success, failure after the first release, failure after the first
replacement, interruption during compensation, and refusal before closing a
dirty non-target parent. For the interrupted trial, `--confirm-retry` keeps
the same worker and waits for separate typed approval. The retry rechecks the
open fixture identities, both observed component states and the retained
archive fingerprints before any recovery write. Retain the evidence JSON and
all copies when a trial reports an unresolved state.

SOLIDWORKS 2026 SP0 on PID 101600 passed all five modes.

| Mode | Exact target file | Exact follower file | Verified live state |
|---|---|---|---|
| Success | Replaced with 30 mm bytes | Replaced with 14 mm bytes | Both writable at 30/14 mm. The mate and follower moved from 60 to 70 mm. |
| Failure after first release | Untouched | Untouched | Both writable at 20/10 mm after compensation. |
| Failure after first replacement | Put back | Untouched | Both writable at 20/10 mm after compensation. |
| Parent would close | Untouched | Untouched | Refused before either release and named the dirty parent. |
| Interrupted compensation | Replaced with 30 mm bytes | Untouched | Target remained 20 mm read-only. Follower was writable at 10 mm. The same three documents stayed loaded. |
| Separately confirmed retry | Put back | Untouched | Both writable at 20/10 mm. The mate and follower returned to 60 mm. |

The same active parent retained its unsaved coincident mate, plane rename,
dirty flag and original saved bytes at each measured boundary. The verified
terminal trials closed the disposable fixtures and a separate toolkit query
reported zero remaining documents. The independent before/replacement native
opens covered 20/30 mm for the target and 10/14 mm for the follower. The
per-file receipt compared the actual file identity and SHA-256 with those
archives. The retry was a separate test job with a verified same-worker
lease. See `C:\SwAgentBuild\e2-assembly-multi\multi-*-01.json`.

The fixture covers a dirty parent with unsaved structural edits. A clean
parent with divergent live and saved dimensions remains a separate control.
Injected interruption is a controlled stop between compensation steps. This
evidence is for the opt-in test route.

#### Attempted clean divergent non-target parent

An assembly-specific offset plane gave this fixture a measurable parent
dimension independent of either child's extrusion. The original clean
20 mm assembly was copied and independently reopened. The assembly
dimension then read 25 mm with the save flag set.
`FinishRecordingUndoObject2` returned false on this fixture. A separate
guarded save followed by `EditUndo2(1)` left the same active parent clean at
25 mm and stamp 111. Its saved bytes independently reopened clean at 25 mm.
The two native states were retained as archives. This sequence did not
produce simultaneous 20 mm live and 25 mm saved.

Public change `c_01M7YKH6Z6P85F3WJ0Q3BTVW2Q` refused both loaded component
targets during preflight and named their exact saved parent. It preserved the
stopped 25 mm parent. This establishes the refusal on that actual parent
state. The later desktop-control trial below established an actual clean divergent pair.
After the native 25 mm reopen and exact inventory and file checks, the worker
closed only the disposable fixture. A separate query found zero documents.
See `C:\SwAgentBuild\e2-parent-divergent\parent-refusal-03.json`,
`parent-refusal-04-observed.json`, and `parent-refusal-04-cleanup.json`.

## Public restore of two loaded clean components

The opt-in Debug worker ran two confirmed public `sw_undo_change` operations against SOLIDWORKS 2026 SP0. The earlier closed two-file edit `c_01M7YMVTJPFZMKDMNDV7JVN0NC` put both children at 30 mm. The test then opened the saved parent, added an unsaved mate and renamed a reference plane. The parent stayed open and dirty while the action operated on the two clean resolved children.

Restore `c_01M7YN02VY094PE7VYWA2WEBDC` returned the first component to 20 mm and the second to 10 mm, with matching native disk readbacks and a solved 60 mm mate position. The user-interface test selected **Release input** after the first component entered read-only state and before replacement. On the test date, the first release checkpoint was 08:54:40.687 UTC, the worker recorded `off release-input` at 08:54:58.763 UTC, and the first replacement checkpoint followed at 08:55:13.368 UTC. The restore finished successfully. Inverse `c_01M7YN3FFYDW8PN2HYP0YYMKB6` returned both children to 30 mm, same original disk fingerprints, and the solved 70 mm mate position. The parent's saved bytes and unsaved plane rename remained intact. Cleanup independently reopened a retained native parent copy, matched the parent content and mate, and verified an empty document inventory after closing the disposable fixture.

Evidence is in `C:/SwAgentBuild/e2-public-loaded/public-loaded-04.json` and `C:/SwAgentBuild/e2-public-loaded-cleanup/public-loaded-04-cleanup.json`. The public run covers clean resolved children under the supported dirty parent profile. The same public route also passed the forced-worker-stop and fresh-confirmation test below.

### Public worker-stop and separately confirmed recovery

In restore `c_01M7YNPGSY7ACZBJ56MB4JR6MK`, the guarded Debug controller invoked the tray's **Stop now** handler after the first in-place replacement. The bridge recorded the actual stop at 09:07:31.818 UTC, ending worker 55284. The public change reported a partial outcome and retained the approved source archives. The replacement worker reattached to the same SolidWorks generation. Its independent sample found both children clean and read-only at 30 mm. The first disk fingerprint matched the approved replacement archive, the second matched its pre-restore disk bytes, and the active dirty parent's saved fingerprint, mate and unrelated plane rename were preserved.

A separate normal approval for `c_01M7YNRSTS5J6KGF7CX7YRD2Q4` verified the fresh retry. The receipt named the first file as put back and the second as untouched. Both returned to clean, writable 30 mm live and exact pre-restore disk bytes, with the dirty parent's mate solved at 70 mm. The independent parent native-copy rehearsal succeeded before guarded cleanup, and a separate inventory returned zero open documents. This test restarted the worker through the actual Stop now handler while keeping the bridge and SolidWorks generation alive. Evidence is in `C:/SwAgentBuild/e2-loaded-stop/stop-01.json` and `C:/SwAgentBuild/e2-loaded-stop/stop-01-cleanup.json`.

### A new mate after approval

A separate disposable run used the Debug controller to add a second native coincident mate after approval and the first child's read-only transition. In `c_01M7YP27KST67N7W2PYPWHVR9G`, the worker logged the synthetic insertion at 09:13:21.883 UTC and stopped before releasing the second child because the named parent had changed. Both files were reported untouched with their backup paths. Separate native measurements showed both children still clean at 30 mm, the first read-only and the second writable, and the independently checked new mate solved with the follower translated to X = 30 mm. Both mates and the unsaved plane rename remained in the dirty active parent. The partial receipt withheld retry because the parent evidence no longer matched. The controller independently reopened a retained parent archive with both mates and verified empty inventory after cleanup. Evidence is in `C:/SwAgentBuild/e2-loaded-interference/mate-02.json`.

### Registered client compensation

The native Windows Codex plugin in a scratch profile submitted both public restores. The opt-in Debug controller armed one synchronous fixture failure per run and approved the exact review. In `c_01M7YQ0JH7VZ655NH21HBBADZ7`, the worker failed at 09:29:52.302 UTC after making the first child read-only. The compensated receipt reported both files untouched. In `c_01M7YQ3GB1Z6E1MAQ3GBNTG41K`, failure at 09:31:31.710 UTC followed replacement of the first child's bytes. The receipt identified the first file as put back and the second as untouched.

Both runs independently measured 30 mm, clean and writable for each child, exact starting fingerprints for both child files and the parent, and the same 70 mm mate position in the active dirty parent. Neither fully compensated receipt offered undo. The test independently reopened native copies of the dirty parent before cleanup and verified empty inventories. Evidence is in `C:/SwAgentBuild/e2-loaded-compensate/compensate-release-02.json` and `C:/SwAgentBuild/e2-loaded-compensate/compensate-replacement-01.json`.

### Release worker and visible approvals

The registered Windows Codex plugin submitted restore `c_01M7YQ8YWE4TTJ3X3FZ2AKGJHY` and inverse `c_01M7YQBTD0EB10KN2PWQQ0P188`. Both used the usual visible approval and an actual mouse click. The first changed the two clean children from 30 mm each to 20 mm and 10 mm. The inverse recovered 30 mm for both and the exact earlier disk hashes. A separate native read after the inverse verified clean writable children, the original dirty active parent, its unsaved plane rename, its solved 70 mm mate and its exact saved disk fingerprint. A retained native copy of the parent independently reopened before cleanup, and the final document inventory was empty.

The Release-configured Host had SHA-256 `E90A48244A521CDF72C338D6FDD6391AEAB9EA1C1F166491161C5962C870087B` and ran its normal dispatcher and capability selection. A test-only launcher outside the installed app confined the Host to the exact disposable generation and data root. The isolated Bridge supplied the normal visible approvals with its development approval commands disabled. This verified the Release actor through isolated transport. The ordinary Release Bridge rejected the development approval switch, and the Release Host rejected the test workload switch.

The capability `loaded-assembly-restore-v1` is independent of standalone live edit and save. It admits an existing durable closed batch of exactly two clean resolved components under one active saved dirty parent that stays open, with the supported mate, no assembly sketches, exact native archives and no outside references. Parents that would need closing, clear-flag parents, dirty children and unresolved or changed ownership fail preflight. Recovery after interruption binds the original generation and parent state and needs a new approval. The all-Release installed-client lane remains unmeasured. Evidence is in `C:/SwAgentBuild/e2-release-loaded/release-actor-04.json` and `C:/SwAgentBuild/e2-release-loaded/release-actor-cleanup.json`.

### Separate native live and saved archives

The Release actor above retained the exact saved bytes of each child, verified the measured geometry and left the parent open. Its restore intent had no native live copies or parent backup. The ordinary worker now withholds this capability. Use `-p:EnableLoadedAssemblyRestoreCandidate=true` for the bounded test route.

The candidate takes and independently opens a SolidWorks SaveAs copy of each loaded child and of the dirty parent before releasing a child. It retains separate exact saved bytes for all three files. The reopened parent archive binds the same two loaded components and the same solved mate. It retains the original component paths, so the paired child archives are part of its recovery evidence. The approved parent digest compares document and active configuration properties, features, dimensions, units and document appearance. The candidate refuses render materials and unsupported parent sketches. The child comparison also covers part material, named geometry and sketch relations within the qualified scope.

On SOLIDWORKS 2026 SP0, the registered Windows client restored and inverted the 30 mm child pair and preserved the dirty parent's unsaved mate and plane rename. The independently measured mate moved from Z = 70 mm to 60 mm and back. The parent saved archive matched its original disk SHA-256, and the native live copy had a different SHA-256. The child copies had distinct native file identities and independently reopened with the approved measurements. A separate registered test interrupted the actor after the first child release and verified compensation with both children clean, writable and back at their exact pre-restore disk bytes. Both tests ended with zero open documents. Evidence is in `C:/SwAgentBuild/e2-loaded-native-backups-dev/registered-01.json`, `registered-01-cleanup.json` and `registered-compensate-01.json`.

A native document appearance edit added a render material and set the child save flag. The public preflight named the exact child and refused with the saved files unchanged. The fixture controller retained a native copy of the modified child before reloading its original 30 mm saved model. The subsequent registered first-release failure control passed with the strict parent digest and child stamp checks in place, independently verified the retained archives before cleanup and left zero open documents. Evidence is in `C:/SwAgentBuild/e2-loaded-native-backups-dev/registered-metadata-01-observed.json` and `registered-compensate-02.json`.


The registered native control used `CustomPropertyManager.Add3` on the exact loaded child. It returned 0, and `Get6` read the same raw and resolved text in the live model and an absent property in the independently reopened saved child. Both remained clean at stamp 108, their 30 mm solids matched, and the active dirty parent retained its solved mate. The distinct strict content digests identified the metadata mismatch. Public restore `c_01M7Z4BB9VN19FH7TT1B4E6975` named the component and recorded only queued, preflight and done. A fresh native sample retained the property and all original file fingerprints. The fixture removed that exact property, again with native status 0, and verified matching native content before proceeding with the positive restore and inverse. See `C:/SwAgentBuild/e2-loaded-forward-native-dev/registered-clean-metadata-02.json`.

The same native-archive actor passed worker loss and full Bridge restart after the first replacement. Stop now interrupted `c_01M7Z4W9X1WMKDC5XBZ568S6WB`; the guarded Bridge restart interrupted `c_01M7Z54ME9A6CY03NW8ZN85J2K`. Each durable intent retained distinct saved and native live files for the parent and both children. Both public reports named retained backups and reported unobserved per-child outcomes. Independent reads after reattachment found clean read-only 30 mm components, only the first disk file replaced, and the original dirty parent and solved Z = 70 mm mate preserved. Separate confirmation of `c_01M7Z4Z6ED93SZ8ASVYR3T5R4T` and `c_01M7Z57HJDJV2NT77GWB48RRYT` put back the first exact file, left the second untouched and restored both writable. Independent final inventories were empty. See `C:/SwAgentBuild/e2-loaded-forward-native-dev/registered-two-child-current-stop-01.json` and `registered-two-child-current-bridge-restart-01.json`.

The ordinary Release Host ran the same actor through the registered Windows Codex plugin and a pinned Debug Bridge transport. It waited for normal WPF confirmation for each operation. Restore `c_01M7Z5FJG9HR70YHGMEP11REAX` verified 20 and 10 mm, and inverse `c_01M7Z5JTV9EXCKF0MVSJWMYVAW` recovered both 30 mm solids and both exact original saved files. The exact dirty parent stayed open and each durable intent retained the distinct live and saved identities. A fresh attached fixture checker verified the parent, mate and original bytes before returning an empty inventory. The transport needed Debug's isolated instance and generation pin. The Release Bridge build independently passed its admission, confirmation and undo tests. See `C:/SwAgentBuild/e2-release-loaded/release-actor-current-03.json` and `release-actor-current-cleanup.json`.

The unmodified Release transport policy rejected test slots. A separate worker pinned away from all SolidWorks processes sent the real ordinary user-slot Ready frame with `loaded-assembly-restore-v1` and without the forward loaded-child edit capability. See `C:/SwAgentBuild/e2-loaded-ordinary-release/default-ready-loaded-user.txt`. The exact default Release Host also ran through the registered Windows client and refused the clear-flag metadata mismatch in `c_01M7Z7HSTHE28511MYDJ1CWVPA`. It named the affected child and stopped in preflight. The next native measurement matched the property, stamp, solid, mate and all three saved fingerprints, and the final inventory was empty. See `C:/SwAgentBuild/e2-release-loaded/default-loaded-negative-01.json`.

### Native Undo leaves a clean divergent assembly

The guarded Host prepared one disposable active assembly with an independent 20 mm offset at `D1@ProbeIndependentOffset`. It verified a separate native baseline copy before handing off. The desktop-control tool selected the matching 20 mm dimension in the exact SolidWorks window. It temporarily disabled Instant3D to reach native Modify, entered `25mm`, accepted the edit, and sent Ctrl+S. The Host independently reopened the saved archive at 25 mm and observed the live parent clean at 25 mm, update stamp 110, on the original file object.

The desktop-control tool delivered one Ctrl+Z. An independent Host read on the same parent observed 20 mm live, a clear save flag, unchanged stamp 110, and exact original 25 mm disk bytes with SHA-256 `FD6AA5DEC04816B65E6D9D5D4B69EF29E8F0654F87EC0CDE64F3BCE5DECCF4A9`. Both children remained clean and writable at 30 mm. This was a native keyboard command delivered through desktop control. Instant3D was restored after the independent read.

The public restore `c_01M7YRG622QNJAHF3R757J5QK2` named the clear-flag parent and refused before releasing either child. The two separately verified native parent archives and both child files were checked through guarded teardown, and a separate inventory returned zero documents. This control establishes safe refusal for the actual 20 mm live / 25 mm saved parent. A successful child restore or compensation under this divergent parent remains unproven. Evidence is in `C:/SwAgentBuild/e2-parent-native-undo/native-parent-02.json` and `C:/SwAgentBuild/e2-parent-native-undo/native-undo-boundary.json`.

### Registered full Bridge restart

The registered Windows Codex plugin submitted `c_01M7YSZ0ZZA9S8PBH96JPR14BB` on an isolated Debug Bridge. The logged first replacement occurred at 10:22:01.712 UTC. The controller checked the installed executable, SolidWorks generation, active job and retained on-disk intent before terminating Bridge PID 96424 at 10:22:04.043 UTC. Its worker PID 35268 also exited. Bridge PID 92148 started on the same profile and attached to the original SolidWorks generation.

The registered client read the same change ID as `bridge_restarted` and `partial`. The receipt named both child archives and reported both live and disk states as unobserved. A new Host STA inspection then established that the first child alone had the approved replacement bytes, both children remained clean and read-only at 30 mm in memory, and the active dirty parent's disk bytes, plane rename and solved mate survived. A separate approval for `c_01M7YT1A9X4X4M9GMA8XZN60Z0` restored the exact original files. The receipt reported the first disk file put back and the second untouched. Both children were clean and writable at 30 mm afterward, the parent archive independently reopened, and final inventory was empty. See `C:/SwAgentBuild/e2-loaded-restart-and-clean-parent/bridge-restart-01.json`.

### Clean divergent parent with a solved starting mate

A fresh disposable assembly added and saved the known mate while its independent offset was 20 mm. Desktop control then changed the offset to 25 mm in native Modify, saved it, and delivered a single Ctrl+Z. The independent Host samples and retained native archives established the exact 20 mm live / 25 mm saved pair, a clear flag and stamp 114. Public change `c_01M7YTEX5D4GDKWHN13G43FP64` named the clear parent and refused before release.

The separate opt-in rehearsal `c_01M7YTFVGV49B3ASN9RHCCYYXC` pinned both parent archives and independently reopened both original and intended child files. Without asking SolidWorks to rebuild the parent, it released both children, replaced both files in place and reloaded both writable. The parent checks still matched the 20 mm live content, original 25 mm file and clear flag. The first failed check was the mate oracle after native reload. The restored child bytes and native child shapes did not establish a solved assembly mate. This run did not retain the transient face and follower coordinates before compensation, so it cannot attribute the geometric discrepancy to either entity. The verifier now captures the available face and follower coordinates, mate entity positions and resolution before compensation, and flushes the initial failure to the change backup directory.

The native failure was fully compensated. The receipt named both files as put back. Independent reads confirmed the exact original 30 mm children, writable and clean, and the original mate verification passed. The retained parent remained at 20 mm live with a clear flag and unchanged stamp 114, and the saved file retained its exact 25 mm fingerprint. Both parent archives survived guarded cleanup and the final inventory was empty. This proves a bounded compensated failure for the clear divergent case, while the public preserving success route remains withheld. See `C:/SwAgentBuild/e2-loaded-restart-and-clean-parent/mated-clean-parent-01.json`.

### Forward Batch on a loaded child

The public Windows MCP shim submitted the exact standalone live Kit body against one child of the disposable mated assembly. The public worker refused during preflight, before approval, because the part was owned by the open parent. The receipt was `c_01M7YVNZXDBRQ1VW50KPAEGFP4`.

A separate opt-in Host STA control ran the same Kit Batch against the exact loaded child after an independent native part rehearsal. The live depth changed from 30 to 22 mm and the child became dirty. Its assembly-space face moved from Z=70 to Z=62 mm while the follower remained at Z=70 mm and the parent flag was clear. An explicit parent solve moved the follower to Z=62 mm and set the parent dirty flag. The parent structure and independent sibling remained unchanged in the measured scope. File observations on the child, sibling and parent covered Batch and the solve, with unchanged file identities and fingerprints.

The Host independently reopened the dirty child's native archive before the diagnostic teardown. Reloading the approved saved baseline and solving the mate returned the child to 30 mm clean and writable and both positions to Z=70 mm. The parent was still dirty. Guarded fixture cleanup left an empty inventory. The native reload is a teardown control. A public inverse still needs to qualify replay of the dirty child and preservation of the original parent state. Evidence is in `C:/SwAgentBuild/e2-loaded-forward/forward-01.json`.

A second opt-in run marked the exact disposable parent dirty using the native save flag API before the first edit. The parent remained dirty at each boundary. The loaded child went from 30 mm clean to 22 mm dirty, 30 mm clean, then 22 mm dirty again. Each explicit solve brought the face and follower together at Z=70, 62, 70 and 62 mm respectively. The sibling and all three saved file fingerprints were unchanged. A final reload restored the clean child for guarded cleanup, and the separately queried inventory was empty. The synthetic dirty flag establishes that the route preserves an initially dirty flag. It supplies no new evidence about unrelated unsaved parent content. See `C:/SwAgentBuild/e2-loaded-forward/forward-inverse-02.json`.

#### Public loaded-child edit and restore

The Windows MCP shim exercised the opt-in Debug route on SOLIDWORKS 2026 SP0 using the ordinary live Kit edit and `sw_undo_change` tool. The first request named the clean referencing parent and refused at preflight (`c_01M7YX0N198SW5QX7TAB7T2XHE`). The exact test parent was then marked dirty using the native save flag API. The public edit (`c_01M7YX0QG5ZYAMC2VRDK3K1555`), confirmed restore (`c_01M7YX21DZ4FV5V7NQS11R99FQ`) and confirmed inverse (`c_01M7YX38JFQ3800HFQNJC7MYAQ`) each verified with a retained backup undo. The disposable Debug controls approved the two restore dialogs through their existing bound test approval route.

Independent native queries found 30 mm clean → 22 mm unsaved → 30 mm clean → 22 mm unsaved. The target face and follower moved together to Z=62, 70 and 62 mm after the three solves. The kept-open parent remained dirty with its independent 20 mm offset, the untouched child stayed clean at 30 mm, and the saved target reopened clean at 30 mm through an independent copy at each boundary. All three file fingerprints stayed exact. Continuous observation covered the parent and sibling files through reload. On the target, the intentional native reload was bracketed by exact fingerprint checks, with continuous observation during edit, replay and solve.

A final confirmed restore (`c_01M7YX4PSY94GV16XVKKXVG1JF`) returned the clean 30 mm test child for guarded teardown. The independently queried final inventory was empty. The Debug route requires one fixed child driving a supported coincident mate, exactly one clean sibling, a saved active already-dirty parent and a clean native forward baseline. Its inverse of a dirty result requires uninterrupted worker observation and independent rehearsal of its retained live/saved pair. Clean parents, uncertain ownership and unobserved dirty children refuse. Arbitrary loaded edits and ordinary Release admission are outside this result. Evidence is in `C:/SwAgentBuild/e2-loaded-forward/public-loaded-child-02.json`.

The separate native archive candidate then used an actual unsaved plane rename under the same solved-mate profile. The registered Windows client verified the forward edit (`c_01M7Z0242VK0EDWNZ7B9DHYE21`), including six separate native live and saved files, the dirty 22 mm live child, the clean 30 mm saved child, the unchanged sibling, and the solved Z = 62 mm face and follower. The next confirmed undo (`c_01M7Z03JSP18MJ8Y1VCPNN78GA`) refused before release. An independent reopen of the retained parent archive matched the exact strict parent content hash and solved mate and stayed hidden and read-only. Its save flag was set while it referenced the dirty loaded child. The independent archive of the actual dirty child reopened clean at 22 mm. Guarded fixture recovery returned the child to clean 30 mm, solved the mate at Z = 70 mm, and independently reopened the parent archive with the plane rename before teardown. The final inventory was empty. The public candidate now refuses new forwards until the exact dirty-child inverse can be reproduced. Evidence is in `C:/SwAgentBuild/e2-loaded-forward-native-dev/registered-forward-01.json` and `registered-forward-01-diagnostic-cleanup.json`.

A separate Host control rebased a disposable derivative of that parent archive to uniquely named derivatives of the independently retained 22 mm and 30 mm parts. SOLIDWORKS opened all three read-only and clean with zero warnings and reproduced the solved mate. The parent hash matched the approved original once the exact two path-bound component instance names were mapped back to their source names. Its other features, 20 mm independent offset, unsaved plane rename, configuration, properties, units and appearance matched directly. Copying the parts under the original basenames instead produced differing as-saved and resolved references. The original files retained their identities and hashes under uninterrupted observation. The derivative hashes also matched before and after opening, but the native opens broke the derivative oplocks. Both experiments left an empty inventory. Evidence is in `C:/SwAgentBuild/e2-loaded-forward-native-dev/registered-forward-rebase-05.json`.

The reviewed scratch Host applied the same private proof during a registered forward, confirmed undo, inverse, and final restore. Before each operation that would produce the dirty child, it solved a new private prospective parent, saved another derivative and independently reopened the exact solved closure. Only the initial prospective parent reported NeedsRegen (warning 32), before its explicit private solve. All three final opens reported zero errors and warnings. The existing dirty child's independent closure for each undo also opened clean with zero errors and warnings. The child changed 30 → 22 → 30 → 22 → 30 mm, and the face and mate follower changed Z = 70 → 62 → 70 → 62 → 70 mm. All saved hashes stayed fixed. The clean sibling, original dirty parent, and its unsaved plane rename survived every change. Final inventory was empty. This is an isolated same-worker proof. The public candidate remains withheld while this private closure is integrated with durable ownership and measured across interruption and fresh recovery. Evidence is in `C:/SwAgentBuild/e2-loaded-forward-native-dev/registered-forward-with-rebased-proof-02.json` and the `private-proof-*.json` traces in change groups `c_01M7Z32QRZTSY2CXSVJ2KZ33VC`, `c_01M7Z34D4J41789VQRGMJMWF6K`, `c_01M7Z35VWVBTHAQ871WTQCZTT1` and `c_01M7Z37NGDKRCPA64KGF3SXHA3`.

A separate Stop now control interrupted the dirty-child withdrawal after SOLIDWORKS had released the target read-only and before the writable reload (`c_01M7Z9N8YR9JMY76SXWA5MWCB2`). The partial receipt retained the sealed intent and all six native saved and live archives. A fresh worker independently measured the target clean and read-only at 30 mm, the exact saved files and sibling unchanged, and the original dirty parent with its unsaved plane rename still active. The target face and its mate entity had moved to Z = 70 mm, while the follower and its mate plane stayed at Z = 62 mm despite zero native mate errors. The ordinary solved-mate check refused the split. A guarded disposable cleanup separately reloaded the saved 30 mm child, solved both sides at Z = 70 mm, verified a native archive of the still-dirty parent, and left an empty inventory. Evidence is in `C:/SwAgentBuild/e2-loaded-forward-native-dev/registered-loaded-child-release-stop-01.json` and the interrupted change group's `fresh-native-observation.json`.

The repeat Stop (`c_01M7ZAVSSZ3NMEC07J9MV039EA`) reproduced the split and flushed a checkpoint before the worker was stopped. A fresh native copy of the dirty parent returned error 0 and save warning 2 (`NeedsRebuild`), which stopped the zero-warning diagnostic. A separate guarded retry accepted only that warning for the raw copy. Its uniquely rebased derivative reopened with error 0, open warning 32 (`NeedsRegen`), and a clear save flag. Both independently reopened 30 mm child copies were clean with zero errors or warnings. The parent preserved its strict content and its unsaved plane rename and reproduced the same Z = 70 mm target face and Z = 62 mm follower plane before any private rebuild. The source archives kept their exact identities and fingerprints. A guarded disposable cleanup solved Z = 70 mm, independently verified a cleanly reopened parent archive, and returned an empty inventory. Evidence is in `C:/SwAgentBuild/e2-loaded-forward-native-dev/registered-loaded-child-split-archive-02.json`, `registered-loaded-child-split-archive-02-cleanup.json`, and the interrupted change's `fresh-native-observation.json`, which links to the separate private verification proof. This diagnostic ends before any public recovery attempt.

A later registered scratch run used Stop now at the same native release (`c_01M7ZC2PVC410Z54AMA50W71V2`) and confirmed a separate recovery (`c_01M7ZC3X1D0CQBK37R0EJV9Y22`) on the fresh worker. Before replay, the worker independently reopened the stopped split (face and fixed mate entity Z = 70 mm, follower origin and mate entity Z = 62 mm), then rehearsed the solved 22 mm closure privately and reopened its final native archive with zero errors or warnings. The worker returned `recovered` with no inverse for reinstating the displaced split. An independent live read found a writable 22 mm child with unsaved changes and a clean, independently reopened saved 30 mm part. The face, follower and both native mate entities were at Z = 62 mm with zero diagnostics. The dirty parent stayed active with its unsaved plane rename and the same strict content, although its update stamp advanced from 114 to 116. The three exact saved files and the clean sibling stayed unchanged. Guarded cleanup retained the native recovery archive and left an empty inventory. A fresh retry of the original restore would still need to establish this changed parent stamp under its own approval. Evidence is in `C:/SwAgentBuild/e2-loaded-forward-native-dev/registered-loaded-child-fresh-compensation-01.json`. This is scratch evidence for the exact post-release state.

The integrated Debug opt-in repeated the registered run with Kit 0.6. The approved forward was `c_01M7ZCY41EETMVCKA4X9XFE9X2`. Stop now left `c_01M7ZCZSWMG4BJWHJMZH2GGQEQ` partial, with a sealed recovery checkpoint and no direct undo. The independently confirmed recovery `c_01M7ZD10EWWPA9XJN2S4TRW1GS` put back the writable, dirty 22 mm child and solved Z = 62 mm on both sides. The clean 30 mm saved copy, the other part, and the original dirty parent content stayed exact. The recovery receipt recorded no inverse. The original forward record kept its verified parent stamp of 114. The live parent measured 116 after recovery, so requesting that original restore again (`c_01M7ZD362DH7BQSWH6RMXAETXA`) stopped during preflight and left the recovered state untouched. A separate plan based on the current stamp was outside this test. Independent cleanup found an empty SOLIDWORKS inventory. See `C:/SwAgentBuild/e2-release-loaded/registered-loaded-child-integrated-compensation-01.json`. Default Release Ready still advertised qualified two-child restore and omitted the single-loaded-child capability.

#### Native mate insertion during the forward edit

The clean-parent opt-in prototype at `4fd3297` ran a public forward edit on
SOLIDWORKS 2026 SP0 with a one-shot, Debug-only fixture injection. After the
approved 30 → 22 mm child edit and native solve, the fixture inserted
`ProbeConcurrentMate` between the children’s Right planes. Both new mate
entities measured X = 30 mm, and the follower moved from X = 180 mm to
X = 30 mm. The original `ProbeDepthMate` still solved the fixed face and
follower plane at Z = 62 mm. Both mates had zero native errors.

Change `c_01M7ZD777621NR02MDT44WCB1Q` returned `verify_failed` with outcome
`partial`, named the protected parent and retained the six prior native
archives. It offered no automatic undo. A separate native read found both
mates and the unsaved 22 mm child still live, the saved child independently
reopened clean at 30 mm, the sibling clean and all three saved fingerprints
exact. Guarded fixture cleanup retained copies of the modified parent and
child, reversed the synthetic mate and child edits, and verified the final
inventory was empty. This trial used the opt-in worker and development
fixture code in `C:/SwAgentBuild/e2-forward-mate/source`. The public receipt
and native readings are in `C:/SwAgentBuild/e2-forward-mate/forward-mate-01.json`
and `C:/SwAgentBuild/e2-forward-mate/injected-forward-mate.json`.

### Ordinary loaded-child mate solve

The registered Windows client ran the same ordinary Release Host build for both native controls. SOLIDWORKS 2026 SP0 stayed pinned to the disposable generation. A guarded Debug transport supplied the isolated instance and visible approval dialog. The exact Release Host had SHA-256 `5C55DBD03AEA996544C2C354A9B7CE3BFE2A9700CBD9D89E70B62572E9887718`. Its default serialized Ready advertised both the loaded-child dimension write and the separate two-child assembly restore.

The first control started with a clean, fully rebuilt parent whose independent saved closure matched the live assembly. Forward `c_01M806NRAN7HBR6R3JSNZKAQQB`, confirmed restore `c_01M806QF8Z8Q2VT732A8B1G50P`, inverse `c_01M806SBKZNM6JZ9AGB2CMQ99B` and final restore `c_01M806V1B6DJ6PFDN2M6HST01N` moved the target 30 → 22 → 30 → 22 → 30 mm. The forward reported the parent under `dirtiedReferencing`. The parent stayed dirty through the subsequent solves.

The second control started with a dirty parent containing a genuine unsaved plane rename. Forward `c_01M806YRW9C9YS0V7Q4RCFY6PC`, confirmed restore `c_01M8070C5K9XJX1S135YN5XGR5`, inverse `c_01M80729H0VTSDNTDR2NYDWBZJ` and final restore `c_01M80742ESZGPQ7908JYQQ48GY` verified the same target sequence while retaining the plane rename. Each ordinary operation independently rehearsed its own parent stamp delta and both mate endpoints on private copies. Both native controls measured parent stamps 112 → 114 → 116 → 118 → 120, and the mate endpoints moved together from Z = 70 mm to 62 mm and back. The final prospective archives opened with zero errors or warnings. Native readback preserved the original active viewport, the sibling, and all three saved files, with separate live and saved copies retained for each member.

Both controls rejected the obsolete original restore ID before backup or act, and an independent native read found the post-undo state unchanged. An edit request targeting the floating follower `c_01M806YECZB2WPM3XMAWP00H42` also refused at preflight and left the exact initial dirty-parent fixture unchanged. Both runs closed the disposable documents only after archiving the exact final parent and independently verified an empty inventory. See `C:/SwAgentBuild/e2-release-loaded/registered-release-loaded-child-clean-05.json` and `registered-release-loaded-child-dirty-01.json` in the same folder.

A separate integrated Debug fixture injected an additional native mate after the verified solve. In `c_01M8077QWS24PMY310YZ7FW9S4` the expected +2 solve ended at stamp 114. The added mate changed the parent to stamp 115 and moved the follower from X = 180 mm to X = 30 mm while the original Z = 62 mm mate remained satisfied. The operation returned `partial` and `verify_failed`, named the protected assembly, preserved both live mate objects and the dirty 22 mm child, and retained unchanged saved files. The disposable cleanup archived the changed state before removing its test-only mate and closed to an independently empty inventory. This test injected the change using a Debug-only fixture hook outside the solve. See `C:/SwAgentBuild/e2-release-stamp-mate/forward-mate-01.json` and `injected-forward-mate.json`.

A final trial used the integrated Debug fixture to stop a confirmed withdrawal at its first read-only release (`c_01M807DNA4VPC0HKFSWE37DVA0`). The measured parent stamp remained 114, and the exact partial receipt retained the checkpoint and six native archives. After the isolated Bridge restarted, the ordinary Release Host independently read the same 30 mm clean read-only child and split mate at Z = 70 mm and 62 mm. New confirmation `c_01M807FF32MCPQ7FCBAPWQMJ9E` archived that split, rehearsed the intended solve on native copies, and returned `recovered` with no direct inverse. The actual stamp moved 114 → 116 only across the verified solve. The observed child was writable and dirty at 22 mm, its unchanged saved file reopened at 30 mm, and both mate endpoints reached Z = 62 mm with zero diagnostics. The original dirty parent content and all three saved files stayed exact. Requesting the old forward ID again stopped at preflight (`c_01M807HD52ACD9MM2EW2ET7Z31`). Guarded cleanup archived the recovered closure and independently verified an empty inventory. See `C:/SwAgentBuild/e2-release-loaded/registered-release-compensation-stage-01.json` and `registered-release-compensation-01.json` in the same folder.
