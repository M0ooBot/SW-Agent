# Spike 3 — SaveAs copy and replace

**Status: finished 2026-11-18**, with one gap: the drawing was not dirty when it was copied (see
the first answer). Preferred path holds: dirty-document backup by SaveAs copy, close → replace →
reopen, and `ReloadOrReplace` with a read-only toggle replaces a component's file without closing
the user's assembly.

## Answers

| Question | Answer |
|---|---|
| Does a silent SaveAs copy (`SaveAs3`, `swSaveAsOptions_Copy \| swSaveAsOptions_Silent`) of a dirty part, assembly, drawing and untitled document leave its path, title, dirty flag and references untouched? | **Yes for the part, the assembly and the untitled part; partly for the drawing.** Each returned true with errors 0, warnings 0, in 0.16–0.24 s; path, title, `GetSaveFlag` and the reference list read the same before and after (untitled: title `Part1`, empty path, still dirty), no fixture file on disk changed, and each copy reopened holding the in-memory state (the marker property; the part's dimension at the unsaved 25 mm). **The drawing was not dirty:** setting the marker property on it did not set its save flag (`"dirty":false` before), so a dirty drawing was not tested; its copy still carried the marker. |
| Can an open document's file be overwritten or deleted? | **Overwrite: only when SolidWorks has it open read-only. Delete: never.** Open normally, or loaded only as a component of an assembly opened normally: overwrite and delete both fail with `0x80070020` (sharing violation). Open read-only, visibly or hidden as `HiddenDoc` does: **overwrite succeeds**, delete still fails `0x80070020`. (The overwrite used a byte-identical copy, so it shows the file can be written under the open document, not what SolidWorks then does.) |
| After close → replace → reopen, do referencing assemblies and drawings accept the replaced file? | **Yes.** Part, assembly and drawing closed; the part's file replaced by its earlier copy (20 mm instead of the saved 30 mm); all three reopened with errors 0, warnings 0; the part reads 20 mm, the assembly's three components resolve to the same paths, `EditRebuild3` true and `GetWhatsWrong` empty for all three. |
| Can `ReloadOrReplace` with a read-only toggle replace a component's file without closing the user's assembly? | **Yes, by either toggle.** With only the assembly open (visible, dirty), the part loaded as its component: `ReloadOrReplace(readOnly: true, same file)` → code 0, part read-only → file replaced → `ReloadOrReplace(false, same file, discard, force)` → code 0; the part now reads the new file (20 → 30 mm), the assembly stayed open and visible, rebuilt with no errors. The same with `SetReadOnlyState(true)` as the toggle (30 → 20 mm), code 0 again. |

Both runs (142021 and 145846) gave the same results in every cell.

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
  neither was covered here.

## Evidence

- SolidWorks **2026 SP0, revision 34.0.0** (Student/Academic edition).
- **2026-11-18**, automatic run by the coordinator with the user's consent, no manual steps. Each
  run started and closed its own SolidWorks; every file written was under the run's own fixtures
  folder.
- Runs used: `C:\SwAgentSpikes\runs\20261118-145846-spike03\` (steps A–D, `completed`) and
  `20261118-142021-spike03\` (same, `completed`). Spike code: `spikes/Spike03.SaveAsCopy`.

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
