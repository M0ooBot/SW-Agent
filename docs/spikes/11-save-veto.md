# SPEC/11 S0b: vetoing saves and closes from a COM event sink

**Saves: yes, on both revisions, silently.** A handler for the part document's `FileSaveNotify` (the API help's
"FileSavePreNotify"; the .NET interop names the pre-save event `FileSaveNotify`) or `FileSaveAsNotify` that returns
non-zero (1 and -1 both tested) cancels the save. The call returns failure with `swGenericSaveError` (1),
`FileSavePostCancelNotify` fires, the file on disk is unchanged (same SHA-256 and write time), the document stays
dirty, and **no window appears**. This held for `IModelDoc2.Save3`, `IModelDocExtension.SaveAs3` (copy, STEP copy,
and rename) and for `ISldWorks.RunCommand(swCommands_Save)`, the user's Save command.

**Closes: no.** `DestroyNotify2` fires (type 0) when a dirty document is closed by `ISldWorks.CloseDoc` or
`QuitDoc`, but its return value is ignored: the document closes and its unsaved changes are gone. The application's
`FileCloseNotify` did not fire for these API closes. SPEC/11 §7.4's expectation is confirmed: closes can only be
detected, not vetoed; the live copy taken before the job is the protection.

Revisions: SOLIDWORKS 2026 SP1.1 (**34.1.1**) and 2024 SP5 (**32.5.0**). Probe: `spikes/Spike11.Safety/SaveVeto.cs`,
compiled C#, the sink and the calls on one STA thread with a message pump, out of process, as in the worker. Each in
a disposable SolidWorks the spike started.

## What was run

Fixture: `veto-a`, `veto-b` (boxes) and `veto-asm.SLDASM` holding `veto-c`. Each case opens the part visibly
(for the assembly case: opens the assembly, so `veto-c` is a hidden component), dirties it by changing
`D1@Boss-Extrude1` and `EditRebuild3`, subscribes `FileSaveNotify`, `FileSaveAsNotify`, `FileSaveAsNotify2`,
`FileSavePostNotify` and `FileSavePostCancelNotify` on that part (`DPartDocEvents_Event`), makes the call, and
records the return, the events in order, the dirty flag, the file's hash and write time, and every window the
SolidWorks process showed (a 100 ms Win32 watch; boxes still up after 5 s would have been closed by the watch, none
were). Veto 0 is the control (the same call with the handler returning 0).

| Call | Veto 0 (control) | Veto 1 or -1 |
|---|---|---|
| `IModelDoc2.Save3(Silent)` | true, saved, clean, `FileSavePostNotify(1)` | false, error 1, file unchanged, still dirty, `FileSavePostCancelNotify` |
| `Extension.SaveAs3(copy .SLDPRT, Silent\|Copy)` | true, copy written | false, error 1, nothing written (fires `FileSaveAsNotify`, not `FileSaveAsNotify2`) |
| `Extension.SaveAs3(copy .STEP, Silent\|Copy)` | true, STEP written | false, error 1, nothing written |
| `Extension.SaveAs3(rename .SLDPRT, Silent)` | true, document renamed | false, error 1, nothing written, path unchanged |
| `ISldWorks.RunCommand(swCommands_Save)` on the active part | true, saved | **true**, but nothing saved, still dirty |
| Assembly `Save3(Silent\|SaveReferenced)`, veto on its hidden dirty component only | true, both saved | **true, errors 0**: the assembly saved, the vetoed component not (still dirty, file unchanged) |
| `ISldWorks.CloseDoc` / `QuitDoc` of a dirty part, `DestroyNotify2` returning the veto | closed | **closed anyway**, changes discarded |

Every row: zero windows on both revisions.

## What this means for SPEC/11 §7.4

- The optional hardening works: the worker's event sink can veto saves of non-target dirty documents during an
  unrestricted snippet, without a modal message, on both revisions.
- **Check the document, not the return value.** `RunCommand(swCommands_Save)` returns true and an assembly
  `Save3` returns success with errors 0 while a vetoed component stays unsaved. The record should report each
  vetoed save from the handler itself (name, time) and, after the job, the dirty flags.
- Subscribe on every open document, components included: the assembly save raised the component's own
  `FileSaveNotify`. Subscribe `FileSaveAsNotify` as well as `FileSaveAsNotify2`: only the former fired for
  `SaveAs3` here.
- A veto turns a snippet's own save of a non-target document into a failed call the snippet may not expect; the
  result should say which saves were vetoed so the agent understands its error.
- Closes cannot be vetoed; keep §7.3's live copies and `floorBreached` reporting as the protection.
- Low memory cancels saves too: on 2024 one run's control `Save3` returned false with error 1 and
  `FileSavePostCancelNotify` while SolidWorks' "system is running critically low on memory" box was up (the C:
  drive was full at the time). That run was discarded and re-run after space was freed.

## Evidence

- 2026 SP1.1: `C:\SwAgentSpikes\spec11\runs\20261205-193145-spike11-s0b-2026\spike11.jsonl` (events `s0b.save`, `s0b.close`).
- 2024 SP5: `C:\SwAgentSpikes\spec11\runs\20261205-195745-spike11-s0b-2024\spike11.jsonl` (the discarded low-memory and full-disk attempts:
  `20261205-194035-spike11-s0b-2024`, `20261205-195003-spike11-s0b-2024`).
- Distilled rows: [11-s0-evidence.json](11-s0-evidence.json) (`s0b`).

Reproduce: `spikes/run.ps1 -Spike spike11 2026 s0b` (or `2024`) with `SWAGENT_SPIKES_ROOT` set to a spikes root of its own.
