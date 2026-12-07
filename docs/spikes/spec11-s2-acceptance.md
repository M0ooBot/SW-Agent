# SPEC/11 S2 live acceptance

This records the live acceptance of stage S2 (the unrestricted snippet and the Auto approval skip), after the review fixes on PR #54.
It ran on disposable SolidWorks sessions through the installed Debug test instance `s11s2`, started with `--test-headless`,
`--test-commands`, `--sw-pid` and `--test-allow`. `tools/s11-s2-acceptance.py` drove it over the installed shim.

The fixtures were built for this run by the runner's `--build-fixtures` mode, in a 2024 SP5 session of their own (change
`c_01M956PD6RE67ZSRBE6R51AS7A`). They are three parts, each a single extrusion whose depth is `D1@Boss-Extrude1`, and an assembly
of `veto-c`. Every run uses fresh copies of them. Run on 2026-12-06.

| Case | 2024 SP5 (32.5.0) | 2026 SP1.1 (34.1.1) |
| --- | --- | --- |
| #51 fresh session: the first unrestricted job on an open assembly adds a second part and saves | `c_01M9587JDKCXFVSG6ZMWDS9N6T` | `c_01M957Y25YETQPF0894RYN29MW` |
| auto_unrestricted_basic (#12: a driving dimension of a part the assembly loads hidden) | `c_01M95885C3BQ2DAE0NAKGJXXHC` | `c_01M957YHJW1D8TM5RB81DT4ZDY` |
| auto_unrestricted_component_veto (assembly `Save3` with SaveReferenced, dirty hidden component not a target) | `c_01M9588JQDG1694VCWB3EP0QSA` | `c_01M957YVPK9G8WSK6VKA077W15` |
| auto_unrestricted_saveas_veto (`FileSaveAsNotify` veto, overwrite veto, `RunCommand(swCommands_Save)` veto) | `c_01M9589DZACQ898Z2CST476X4B`, `c_01M9589JY1648CH61ZV8QFH1ZA` | `c_01M957ZFB4AN2Y93G44SV0QJXH`, `c_01M957ZHTWFQED995NG2QH5XJ5` |
| auto_unrestricted_floor (save vetoed, close reported, the live copy holds the unsaved value) | `c_01M958A8CFQWFH92MJ8C020A2K` | `c_01M957ZWTT2GKQ391CXM6DWN8H` |
| auto_unrestricted_assembly_copy (dirty assembly with a dirty hidden component, closed) | `c_01M958AP7989Y43SX2RW5A416E`, opened `c_01M958ARK1XQ5Q4RG04TFXDZ5H` | `c_01M95808P7AMC9GRM1QJ91PJH3`, opened `c_01M9580B9CDRV92CV7J2Y4H0SK` |
| auto_approval_skip: agent-v1 live save, first save | `c_01M958B75913GCBX3J24X0MQ3G`, `c_01M958CP3PQ789P2NCVX7XSM9D` | `c_01M9580W7V16TJVX72B7X9XGWK`, `c_01M9582BXV38AV91K0RMT6HBJH` |
| auto_approval_skip: closed native edit, then its undo | `c_01M958BVS0PQTCCNDMQ0C8DKH2`, undo `c_01M958C8ANEEJA7ARBZ9JJTKHB` | not available on SP1.1 in any mode |
| auto_unrestricted_kit (Kit save, export and a refused out-of-scope save inside an unrestricted snippet) | `c_01M958ERZCPRFN21CGPX12S1SF` | `c_01M9584QYCAJ0HZMHCRAK5NAYW` |
| auto_unrestricted_interrupted (worker killed while acting) | `c_01M958EWPMCAFNZZR4YAVKA3R7` | `c_01M9584YEGYCHN63SD641EW7AW` |
| guarded_unrestricted | refused before admission | refused before admission |

Every case passed on both revisions, apart from the routes noted as unavailable.

What each case checks:

- **#51**: SolidWorks stays alive, and no Application Error or Application Hang event names its process.
- **basic**: the hidden part is edited and listed under `documents.dirtied`, and the receipt has no `healthChanges`. No dialog belongs to
  the SolidWorks process, and the bridge log has no new `watchdog.dialogText`. There is no rollback state, and the assembly still
  rebuilds with its 2 components.
- **component_veto**: the assembly saves, and the hidden component's save is vetoed (`floor.save-writes-bystanders`,
  `stillUnsaved` true). Its file's SHA-256 is unchanged. A plain `Save3` (Silent only) does not try to save components at all.
- **saveas_veto**:
  - A save-as of a dirty bystander to a new path is vetoed: the new file does not exist, and the document keeps its path and stays
    unsaved.
  - A save-as copy of a clean document over an existing undeclared file is vetoed with `floor.overwrite-undeclared`, and that file's
    hash is unchanged.
  - `RunCommand(swCommands_Save)` reports true, but the save is vetoed and the bystander stays unsaved with its file unchanged.
- **floor**:
  - `Save3` returns false, and the file's hash is unchanged.
  - The close is reported in `floorBreached` as `floor-ask.discard-unsaved`, with the live copy named.
  - `sw_status.floorBreaches` shows the breach once, the change record records when it was shown, and `sw_changes_list` counts it.
  - Opening the live copy reads the unsaved value.
- **assembly_copy**:
  - Closing the dirty assembly reports breaches for the assembly and its dirty hidden component.
  - The assembly's live copy was repointed (`earlierState.references`, `repointed` true) to the component's live copy.
  - Opened with the originals closed, the copy loads the component from the `live` folder with the unsaved depth (0.043 m).
  - The component's original file is unchanged: the copy did not save it.
- **approval skip**: each available route reports `policy.consent` `mode-skipped`, shows no window, and has verified backups or
  checked copies. The closed edit's undo restores the part byte for byte, and its consent is `mode-skipped` too. The agent-v1 live save
  and first save keep a checked copy for manual recovery and have no undo route.
- **kit**: `Kit.Docs.SaveOpenPart` on the declared target leaves it clean with its file written, and `Kit.Docs.Export` writes a new
  STEP file in the declared output folder. `Kit.Docs.SaveOpenPart` on an undeclared document throws with
  `floor.save-writes-bystanders`. The findings include `kitSave` and `kitExport`.
- **interrupted**: the outcome is `partial` with the copies listed. The message says close detection did not run, and the write slot
  is free afterwards.
- **guarded**: `preflight_failed`, `mode.unrestricted`, class `mode`, `overridable` true, and no change ID.

Not covered live:

- **The restore floor-ask in Auto.** The routes whose restore can discard unsaved changes are the legacy live part edit and save
  (`live-part-dimension-write-v1`, `live-part-save-current-path-v1`) and the legacy first save (`first-save-untitled-part-v1`). None
  of them is verified on 2024 SP5 or 2026 SP1.1, so the runner records them as unavailable. The bridge tests cover the case instead
  (`WriteUndoTests.Auto_edits_without_a_confirmation_but_asks_before_a_restore_discards_unsaved_changes` and
  `Auto_without_a_tray_refuses_a_restore_that_would_discard_unsaved_changes`).
- **Closing an owned untitled part.** The cleanup of an owned untitled part whose unsaved state is the agent's own creation ran
  `mode-skipped`, with a verified checked copy (`c_01M958E4E4J66M899P3NPW5JGY` and `c_01M95846P6128PDCKSDGH3W1R0`). It is not a
  floor-ask: that rule protects the user's unsaved work, and a changed artifact is retained.

Notes:

- SolidWorks 2026 SP1.1's CAM add-in asks "Save changes to ...?" before a dirty document closes. While it is open, an unrestricted
  snippet waits, `sw_status` names the prompt, and the bridge logs `watchdog.dialogText`. SW-Agent never answers it. The runner
  answers No on its own disposable session, and each answer is in the evidence (`solidworks.startupBoxes`). Start-up boxes ("A journal
  file could not be created") are acknowledged the same way.
- The runner starts SolidWorks through `Win32_Process.Create`, with the install folder as the working directory. A process
  started from a WSL-launched PowerShell never finishes starting.
- Evidence: `C:\SwAgentSpikes\s11s2\20261206-034016-2024\evidence.jsonl` and
  `C:\SwAgentSpikes\s11s2\20261206-033501-2026\evidence.jsonl`. Every MCP answer is recorded in full.
