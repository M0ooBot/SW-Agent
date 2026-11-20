# Phase E1 closed-part STEP experiment

The experiment uses the existing Phase D NTFS read-handle oplock on the closed authoritative
source. The worker takes an opaque, flushed backup and a separate same-basename snapshot while
observation is armed. It requires matching SHA-256 and independent file identities. Only the
private snapshot enters the Phase D hidden, read-only SolidWorks open. The only supported
experiment input is the disposable spike 02 part with no external references and a known
whole-part volume of approximately 0.00011483517687777564 m³.

## Activation after hidden open

On 2026-11-20, the isolated Debug bridge pinned SolidWorks 2026 SP0 revision 34.0.0 to PID
14944, started at 2026-11-20T04:35:27.1954633Z. Initial open-document inventory was empty.
The fixture came from spike run `20261119-031926-spike02` and was prepared in
`C:\SwAgentSpikes\fixtures\phaseD-undo-9477fd6c03fa426b8ad21a01904d1800`.

The source passed the backup and observation checks, and remained continuously covered at
the checkpoint after the snapshot opened. The isolated snapshot's hidden OpenDoc6 call
returned zero errors and warnings. The worker could measure its expected volume.
Activating the snapshot with `ActivateDoc3` after Phase D restored the visibility defaults
made the document visible. The probe refused before calling SaveAs3. Phase D yielded the
visible document and made it writable, preserving it rather than closing it automatically.
No STEP artifact was produced.

The user confirmed that they had not edited the presented test copy and explicitly authorized
discarding that exact copy. A separately reviewed one-shot Host command checked the original
process generation and exact snapshot path, unchanged backup bytes, current document identity,
clean state, zero selection and idle background UI. It closed that snapshot without saving.
An independent inventory read returned zero. The one-shot command is outside the reusable
diagnostic.

## Direct export from the hidden model

A new disposable fixture in
`C:\SwAgentSpikes\fixtures\phaseD-undo-25db6ca5c1004eb8a84614413299ed4d` tested calling
`SaveAs3` directly on the returned invisible, read-only model. The Host did not call
`ActivateDoc3`. OpenDoc6 and SaveAs3 succeeded, and Phase D closed the private snapshot.
The authoritative source observer was clear after hidden cleanup. The preliminary
SolidWorks-only verifier then called `LoadFile4`, which produced an untitled, dirty
`export.SLDPRT` with a null path. The verifier could not safely close it by the STEP filename
and refused. That private import was preserved. Subsequent trials use an independent
neutral-file verifier to avoid creating such an import in SolidWorks.

Open CASCADE independently read the generated file
`closed-step-e579cf666d25446c8f97f8ec663e9fcd\export.step`. SHA-256 was
`ce5b9de330ae983e83ad5fcccb6204821781818c9b802109a7452982ea4e5cde`.
It was a valid single solid in millimetres with volume 114835.17687777565 mm³ and centroid
(-2.7019486317721606, -0.40278196994042276, 10.793706765996312) mm.

## Controlled runs with continuous observation

An independently launched SolidWorks 2026 SP0 process (PID 34128, started
2026-11-20T10:41:18.1516733Z) was bound by exact generation through the isolated Debug bridge.
The authoritative source was the closed `dimension.SLDPRT` under
`C:\SwAgentSpikes\fixtures\phaseD-undo-f449e285ded1416aa3eaa6f2fbc5d7d5`. Its SHA-256 was
`c3b2f9a6538feed6f737476ec20b1febcdc880e4a65921ba1d383963873ffd4b`. All native copies had
different file identities. The backup and snapshot identities and bytes still matched their
respective baselines after SolidWorks export and cleanup.

| Case | Host file observation | Independently read STEP |
|---|---|---|
| Empty instance | Clear through hidden open, export, close and final comparison. Source identity 8444249305070111 and SHA-256 matched. No Phase D findings. | `closed-step-b311d13d7d644097a7344451fa879ed8/export.step`, SHA-256 `2ba82fe0741cef728dc1734094de24bd06afd078f0f4aa6945325ef6622426fa` |
| Distinct active visible part | Clear. Source identity and hash matched. The other part remained active with volume 9,000 mm³, stamp 112, clear save flag, zero selections and unchanged file hash. It was the only open document after snapshot cleanup. | `closed-step-2e3b1ff97cd3444a80ab3e2b230704fd/export.step`, SHA-256 `ec26ca308941d359d2f5c846b5a94f0325baf9e04bb690ab1315a4d14cbc7479` |
| Same-byte replacement while the snapshot remained open | Refused verified outcome. Windows broke the oplock and source identity changed from 8444249305070111 to 3096224747568282 even though SHA-256 matched. The displaced original retained its original identity and bytes in the private run directory. The decoy remained unchanged. | Diagnostic artifact only, `closed-step-2d0d842fad83433f8110e52d016cab38/export.step`, SHA-256 `31576e4a17c3d3b60c9e812d6f8e0bece9a02f90417fda56e106b2d07e6186cd` |

Open CASCADE independently matched the Host's hashes and read one valid solid in all three
files. The measured volume was 114835.17687777565 mm³ and the centroid was
(-2.7019486317721606, -0.40278196994042276, 10.793706765996312) mm. The negative trial stayed
failed despite producing the right geometry. The Host closed the owned decoy and confirmed an
empty final inventory.

The [SolidWorks SaveAs3 documentation](https://help.solidworks.com/2026/english/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IModelDocExtension~SaveAs3.html)
specifies an active source for STEP. The tested SolidWorks build nevertheless exported the
hidden returned model directly with a different model active. This proves a single native
standalone fixture on revision 34.0.0. Assemblies, external references, path-sensitive models,
arbitrary raw COM or file I/O, output publication, restore and other revisions require their
own evidence. Product write entry points remain disabled.

## Reproduce

Build the Windows Smoke application with `-c Debug -p:EnableHoldOffProbe=true`. Start a
dedicated empty SolidWorks 2026 generation. Use the matching output and exact PID/start ticks
with `python3 -i tools/e2-holdoff-probe.py APP PID UTC_START_TICKS 20261119-031926-spike02` in WSL.
The Debug bridge exposes `closedStepProbe` only with the opt-in build and test jobs enabled.

1. Run `fixture("prepare")` and leave both copies closed. Run
   `tool("test_job", what="closedStepProbe", args={}, timeoutSeconds=75)`.
2. Create the decoy with `measurementFixture` action `prepare`, supplying this process's
   `pid`, its `started` value from status, and the installed `solidworks materials.sldmat`
   library path. Leave this clean visible measurement part active. Repeat with
   `args={"withDecoy": True}`.
3. Run `args={"withDecoy": True, "replaceDuringExport": True}` last. The probe runs its
   authorized same-byte replacement only against the disposable prepared source. Its prior
   file identity is stale afterward. The original and verified backup remain in scratch.
4. Close the decoy through `measurementFixture` action `close` with the same process
   identification and verify the empty inventory. Read the neutral STEP artifacts in a
   standalone acceptance verifier. With Open CASCADE Python bindings 8.0.1.1.0, use
   `STEPControl_Reader.ReadFile`, `FileUnits`, `SetSystemLengthUnit(1.0)`, `TransferRoots`,
   then `TopExp.MapShapes_s` with `TopAbs_SOLID`, `BRepCheck_Analyzer.IsValid`, and closed
   solid `BRepGProp.VolumeProperties_s`. Compare the SHA-256 and measured geometry to the
   Host result. No runtime geometry-verifier dependency is needed in the bridge.

## First worker activation slice

At `c401f29` the combined Windows solution built in Debug and Release with zero warnings. The six Debug test projects passed 2,621 tests and skipped 23. Eighteen skips were end-to-end cases that require SolidWorks to be closed. On a separate bridge instance with an empty SolidWorks allowlist, the real shim discovered 16 tools. Both `sw_run_snippet` and `sw_undo_change` advertised write capability. Requesting `route: "undo"` returned `invalid_argument`, named the supported backup route, and left change history empty. Approval layout was checked at 100% and 150% display scaling. An attended installed-client run is still needed to exercise actual focus, deliberate approval and the live CAD round trip.

The scoped worker executes the compiled Kit.Docs.Export snippet through the private write runtime. It backs up the observed source and any prior destination under the change ID, stages the STEP inside that backup directory, and publishes with handle-relative no-replace renames. The worker verifies the final source observation, open model state, output identity and hash before recording a verified manifest. Neutral geometry import is part of the disposable acceptance experiment and is outside this worker verification.

The first slice covered standalone closed parts on 2026 SP0 using the Default configuration, with no references, design table or equations, and a verified ownership scope. It initially required an empty output directory or one containing only the chosen STEP file. The next section describes support for existing siblings. The output and backup roots must be on the same fixed NTFS volume. Files with named NTFS data streams are refused before publication. Other configurations, SolidWorks revisions and cross-volume backup/publication remain open.

An explicit restore backs up the current file shown during approval, even if it differs from the original exported file. Restoring that restore reinstates those backed-up bytes or absence. If a later process replaces the destination after approval, the worker preserves that file. Interrupted Acting can recover when the manifest and live file IDs establish ownership. A Verifying interruption retains the destination and backups for inspection.

Native Windows tests cover publication to an unused name, replacement, restore and undo of restore, edits before and after restore approval, a later competing name, and recovery with an unrelated sibling. The product approval UI and normal installed-client writes still require attended end-to-end acceptance.

## Output trees with existing siblings

The broader worker scope binds a deterministic inventory of existing directories and files in approval. The worker checks the approved directory identities, file identities, and timestamps, and hashes every existing ordinary file. It verifies independent sibling copies under the private `output-tree` directory and commits their original relative paths, metadata, and backup fingerprints in the durable change manifest before acting. It grants publication and restore for one STEP leaf. Restore takes a fresh backup of the current tree and does not replay sibling backups over it.

Windows tests cover nested backups, same-byte replacement after approval, and publication followed by restore while a user edit to a sibling survives. Existing sibling file streams are observed with NTFS oplocks. The worker compares the namespace at preflight, publication, and verification and reports surviving unrelated entries and observable sibling changes as `changedDuringJob`. Transient names created and removed between comparisons are outside the namespace evidence. This remains on the same fixed NTFS volume and refuses ambiguous aliases and additional streams. Live CAD acceptance of the broader scope is pending.
