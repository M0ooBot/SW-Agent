# SPEC/11 S0c: STEP export of a hidden, loaded part

**Answer: yes, on both revisions.** `SaveAs3` with `swSaveAsOptions_Silent | swSaveAsOptions_Copy` to `.STEP`,
called on a part that is loaded only as a component of a visible open assembly (`Visible` false), writes **the
target's own body**, not the active document's, whether another part or the assembly is active. A **dirty** hidden
target exports **with its unsaved edits**. Nothing in the session changes: same open documents, visibility, dirty
flags and update stamps, same active document, no dialog. The native **STL** translator, by contrast, wrote the
**active** document (SW-Macro-Database G133), here even with a plain part active, so the STEP result does not carry
over to other formats.

Revisions: SOLIDWORKS 2026 SP1.1 (**34.1.1**; the installed 2026 is SP1.1, not SP0) and 2024 SP5 (**32.5.0**). Each in
its own disposable SolidWorks started by `spikes/Spike11.Safety`, beside the user's session, which was not touched.

## Fixture

Built through the API in the spike's own SolidWorks (`HiddenExport.cs`), saved under
`C:\SwAgentSpikes\spec11\fixtures\<run>\s0c\`:

- `target.SLDPRT`: one box, 10 x 20 x 30 mm (Front-plane rectangle 10 x 20, extruded 30).
- `partner.SLDPRT`: a disc, radius 40, 5 mm.
- `holder.SLDASM`: target and partner as components.
- `other.SLDPRT`: two separate cylinders (radius 5, 50 mm apart, 70 mm long): two solids.

The session: `holder.SLDASM` opened visibly (`OpenDoc6`, silent), which loads `target` and `partner` hidden; then
`other.SLDPRT` opened visibly. The target is `ISldWorks.GetOpenDocumentByName(target)`; `Visible` read false
before every export. The document to be active was set with `ActivateDoc3` and checked with `ActiveDoc`.

The call (the product's own form, `AgentWriteAct.Files.SaveAs`):

```csharp
target.Extension.SaveAs3(output, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
    (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy), null, null, ref errors, ref warnings);
```

The dirty case set `D1@Boss-Extrude1` from 30 to 50 mm on the hidden target
(`Dimension.SetSystemValue3(0.050, swSetValue_InThisConfiguration)` then `EditRebuild3` on the target, no save):
`GetSaveFlag` true, the assembly stayed clean. (Advice in SW-Macro-Database assemblies/15 is to change sizes through
a driving dimension, not sketch edits; that is what this did, in a disposable session.)

## Results

The STEP was read back as text: `MANIFOLD_SOLID_BREP` count and the box of all `CARTESIAN_POINT`s in millimetres
(`Probe.ReadStep`). The point box is exact for the box target; for cylinders it under-reports the curved extent
(the control's 0 mm Y size), which is enough to tell the documents apart. STL files were read as binary STL
(triangle count, file length = 84 + 50 n, vertex box).

| Case | Call | Active document | Target state | 2026 SP1.1 output | 2024 SP5 output |
|---|---|---|---|---|---|
| hidden-clean-other-active | Extension.SaveAs3 | other.SLDPRT | clean | 1 solid, 10 x 20 x 30 mm | 1 solid, 10 x 20 x 30 mm |
| hidden-clean-assembly-active | Extension.SaveAs3 | holder.SLDASM | clean | 1 solid, 10 x 20 x 30 mm | 1 solid, 10 x 20 x 30 mm |
| hidden-clean-other-active-legacy-call | ModelDoc2.SaveAs3 | other.SLDPRT | clean | 1 solid, 10 x 20 x 30 mm | 1 solid, 10 x 20 x 30 mm |
| control-active-other (exports other.SLDPRT itself) | Extension.SaveAs3 | other.SLDPRT | clean | 2 solids, 60 x 0 x 70 mm | 2 solids, 60 x 0 x 70 mm |
| hidden-clean-other-active-stl | Extension.SaveAs3 | other.SLDPRT | clean | STL 305 triangles, 60 x 9.991 x 70 mm | STL 304 triangles, 60 x 9.991 x 70 mm |
| hidden-dirty-other-active | Extension.SaveAs3 | other.SLDPRT | dirty | 1 solid, 10 x 20 x 50 mm | 1 solid, 10 x 20 x 50 mm |
| hidden-dirty-assembly-active | Extension.SaveAs3 | holder.SLDASM | dirty | 1 solid, 10 x 20 x 50 mm | 1 solid, 10 x 20 x 50 mm |

Every call returned `true` (legacy `IModelDoc2.SaveAs3`: 0) with errors 0 and warnings 0, wrote exactly the path
asked, left the active document as it was, and left the open-document list identical (title, path, visibility, dirty
flag, update stamp). No window appeared, except on 2024 where SolidWorks raised its "system is running critically
low on memory" box during the last case (the machine's C: drive was nearly full); that export still matched.

## What this means for SPEC/11 §6.3 item 4

- The relaxed path "export from the loaded document by `SaveAs3` copy mode, without making it visible" is sound for
  STEP on 34.1.1 and 32.5.0: no activation is needed, the target's own body is written, and the user's active
  document and visibility are untouched. The comment in `AgentWriteAct.Files.cs:201` ("SaveAs3's neutral-format
  translator requires the exact private model to be active") is not true for STEP on these revisions.
- A dirty target's unsaved edits **are** in the STEP, so the warning §6.3 item 4 plans ("unsaved edits are included")
  is the right one.
- Keep the body-count read-back §6.3 item 4 requires: it is cheap (text scan) and STL shows the translator family can
  still pick the active document. Any format other than STEP needs its own qualification before it rides this path.
- Not covered: an in-context target (external references to the assembly), multi-configuration targets, SP0
  (34.0.0, not installed), and targets loaded lightweight (no model document to call `SaveAs3` on; see
  [11-lightweight-reads.md](11-lightweight-reads.md)).

## Evidence

Logs (JSON lines, one `s0c.case` event per row) and the exported files, on the development machine:

- 2026 SP1.1: `C:\SwAgentSpikes\spec11\runs\20261205-191108-spike11-probes-2026\spike11.jsonl`, outputs in
  `C:\SwAgentSpikes\spec11\fixtures\20261205-191108-spike11-probes-2026\s0c\out\`; repeated identically in `20261205-192142-spike11-probes-2026`.
- 2024 SP5: `C:\SwAgentSpikes\spec11\runs\20261205-193503-spike11-probes-2024\spike11.jsonl`, outputs in
  `C:\SwAgentSpikes\spec11\fixtures\20261205-193503-spike11-probes-2024\s0c\out\`.
- Distilled rows: [11-s0-evidence.json](11-s0-evidence.json) (`s0c`).

Reproduce: `spikes/run.ps1 -Spike spike11 2026 s0c` (or `2024`), with `SWAGENT_SPIKES_ROOT` set to a spikes root
of its own (these runs used `C:\SwAgentSpikes\spec11`).
