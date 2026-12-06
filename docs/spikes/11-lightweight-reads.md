# SPEC/11 S0d: reading a lightweight component without changing the assembly

**Answer: `IComponent2.GetBodies3` reads a lightweight component's B-rep in place and changes nothing.** It returned
the solid body with its real faces (count, areas, surface types, edges, body box) for lightweight parts at the top
level and inside a lightweight sub-assembly, on both revisions, with the assembly's save flag, update stamp,
lightweight count, every component's suppression state and the open-document list identical before and after.
`IComponent2.GetBox`, the component properties and the mates' entities (`IMate2.MateEntity`: component,
reference type, `Reference` non-null, `EntityParams`) read without change too.

**Opening the component's file is not a read: it resolves the component.** `OpenDoc6` of a lightweight
component's file, hidden and read-only, returned **the same model object** the component then reported through
`GetModelDoc2` (no separate copy), and the component went from lightweight (1) to fully resolved (2), the
assembly's lightweight count dropped, and the document stayed loaded and the component stayed resolved after
`CloseDoc`. The save flag and update stamp did not change, so a dirty-flag check alone would miss it.

Revisions: SOLIDWORKS 2026 SP1.1 (**34.1.1**) and 2024 SP5 (**32.5.0**), each in its own disposable SolidWorks
started by `spikes/Spike11.Safety` (`Lightweight.cs`). Results were the same on both.

## Fixture and state comparison

`lw-top.SLDASM` holds `lw-a` (box 30 x 20 x 10), `lw-b` (cylinder r 8, 40 long), two coincident plane mates
between them, and `lw-sub.SLDASM` holding `lw-c` (box 5 x 5 x 50). Opened with
`OpenDoc6(top, swDocASSEMBLY, Silent | OverrideDefaultLoadLightweight | LoadLightweight)`. Then every component read
`GetSuppression2() == swComponentLightweight (1)`, `IsSuppressed() == true`,
`AssemblyDoc.GetLightWeightComponentCount() == 4`, and `ISldWorks.GetDocuments` listed only the top assembly.

After each read the spike compared: `GetSaveFlag`, `GetUpdateStamp`, `GetLightWeightComponentCount`, each
component's `Name2`, path, `GetSuppression2`, `IsSuppressed`, and the open documents (title, path, visibility,
dirty flag, update stamp) and the active document.

## Reads tried

| Read | Result on a lightweight component | Assembly unchanged |
|---|---|---|
| `ISldWorks.GetOpenDocumentByName(component path)` | null for every component | yes |
| `IComponent2.GetModelDoc2()` | null for every component | yes |
| `IComponent2.GetBodies3(swSolidBody, out info)` | 1 body per part component; `lw-a` 6 planar faces (areas 200/300/200/300/600/600 mm²), `lw-b` 1 cylindrical + 2 planar faces (2010.6 / 201.1 / 201.1 mm²), `lw-sub/lw-c` 6 faces; the sub-assembly itself returns null; `GetBodyBox` is in the **component's model space** (apply `Transform2` for assembly space) | yes |
| `IComponent2.GetBody()` | throws `0x80040001` (OLE_E_ADVF) | yes |
| `IComponent2.GetBox(false, false)` | assembly-space box per component | yes |
| `Name2`, `GetPathName`, `ReferencedConfiguration`, `IsVirtual`, `Transform2`, `GetChildren` | all read | yes |
| Mates: `MateGroup` subfeatures, `GetSpecificFeature2` as `Mate2`, `MateEntity(i)` | type, error code, both entities' component names, `ReferenceType2` 4, `Reference` non-null, `EntityParams` | yes |
| `OpenDoc6(component file, Silent \| ReadOnly)` with `DocumentVisible(false)` around it | returned the component's own model (same IUnknown as `GetModelDoc2` afterwards), invisible, read-only; **component resolved (1 to 2), lightweight count 4 to 3**; for the sub-assembly, the sub-assembly and its child resolved (count 4 to 2) | **no** |
| `CloseDoc` of that document | the document stays loaded (the assembly holds it) and the component stays resolved | **no** |

## SOLIDWORKS CAM

With the SOLIDWORKS CAM add-in loaded (this install loads it at startup), every lightweight open raised a modal
"SOLIDWORKS CAM Error: SOLIDWORKS CAM data cannot be restored because loading of lightweight parts has been
detected" box that held `OpenDoc6` until answered (the first 2026 run hung on it for 5 minutes). The spike's
dialog watch answers exactly that box (logged as `acknowledged the CAM add-in's lightweight-load error`). The box
belongs to the user's own lightweight open, not to SW-Agent's reads; reads on an assembly already open lightweight
raised nothing.

## What this means for SPEC/11 §6.1 item 3

- The observed read can read lightweight components **in place** through the component's own API: `GetBodies3`
  for faces and bodies, `GetBox`, `Transform2`, and the mates' `MateEntity` data. That covers #7's and #26's
  geometry and mate reads without resolving anything. Code that needs `ModelDoc2` members (features, dimensions,
  custom properties, configurations) has no model on a lightweight component; those reads should name the
  lightweight occurrences they skipped, as §6.1 item 3 already says, and resolving stays the user's choice.
- **Never open a lightweight component's file to read it.** `OpenDoc6` resolves the occurrence and the change
  outlives `CloseDoc`. A HiddenDoc-style "open hidden, read, close" on a lightweight component's path changes the
  user's assembly while leaving its save flag and stamp untouched.
- `IComponent2.IsSuppressed()` is **true** for a lightweight component (with `GetSuppression2() == 1`), and
  `GetModelDoc2()` is null. `LiveReferenceInventory.Describe` returns a "suppressed" occurrence for
  `loaded is null && suppressed`, so on these revisions a lightweight occurrence would be recorded as suppressed
  rather than refused at `LiveReferenceInventory.cs:52-53`. Worth a look when S3 classifies
  `proof.read-lightweight-occurrence`: the refusal #7 saw may come from a different lightweight state (for
  example `swComponentFullyLightweight`, 4) or from the query path (`SldWorksHiddenDocHost.cs:190-191`).

## Evidence

- 2026 SP1.1: `C:\SwAgentSpikes\spec11\runs\20261205-192639-spike11-s0d-s0b-2026\spike11.jsonl` (face detail) and
  `20261205-192142-spike11-probes-2026` (first full pass), events `s0d.baseline` and `s0d.read`.
- 2024 SP5: `C:\SwAgentSpikes\spec11\runs\20261205-193503-spike11-probes-2024\spike11.jsonl`.
- Distilled rows: [11-s0-evidence.json](11-s0-evidence.json) (`s0d`).

Reproduce: `spikes/run.ps1 -Spike spike11 2026 s0d` (or `2024`) with `SWAGENT_SPIKES_ROOT` set to a spikes root of
its own.
