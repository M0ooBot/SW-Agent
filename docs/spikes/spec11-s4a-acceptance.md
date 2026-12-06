# SPEC/11 S4a live acceptance

This records the live acceptance of stage S4a after the PR #56 review fixes. S4a covers the waiver machinery (§2.3), STEP export
outside the tested scope (§6.3), and disk observation and reparse paths (§6.7).

- **Setup**: disposable SolidWorks sessions, through the installed Debug test instance `s11s4a`
  (`tools/dev-install.ps1 -Instance s11s4a`). The bridge started with `--test-commands`, `--test-approve-writes`, `--sw-pid` and
  `--test-allow`.
- **Driver**: `tools/s11-s4a-acceptance.py`, over the installed shim.
- **Approvals**: Guarded runs that reached a confirmation were approved through `tools/approve-dev-write.ps1`. Auto skips
  confirmations (stage S2).
- **Run**: 2026-12-06, on the build at the head of `spec11/s4a-waivers`.

`spikes/Spike11.Safety` built the fixtures and held them open in the spike's own SolidWorks:

- **`s4a-export`**: an open assembly with 12 components and 8 distinct parts. Every part is loaded hidden by the assembly. A closed
  part with an equation sits outside the assembly.
  - `block` and `pin` are plain, and `pin` has unsaved changes.
  - `gear-a` to `gear-d` each have an equation.
  - `derived` is an inserted part, so it has an external reference.
  - `twin` has two solid bodies.
- **`s4a-reparse`**: `jpart` and the bystander `jbystander`, both opened through a directory junction (`mklink /J`). Also a
  closed part with an equation and a plain closed part.
- **`s4a-context`**: two closed parts, each made by inserting a 10x20x30 mm base part.
  - `cderived`'s base stays closed.
  - `dderived`'s base `dbase` is open, visible and dirty, with its depth changed from 30 to 45 mm.

| Case | 2024 SP5 (32.5.0) | 2026 SP1.1 (34.1.1) |
| --- | --- | --- |
| auto_step_assembly_open (#43): all 8 parts in one change | `c_01M95PXMQQV8QZZEYAK780KFKS` | `c_01M95PDFHKVEDZJJGNH9R76MAT` |
| auto_loaded_single: one loaded part with an external reference | `c_01M95Q2GRV4MZG4RC3Y8WT7AQT` | `c_01M95PGJYXQDDXDPCCSNKKBPBW` |
| closed_in_context: closed in-context part, base closed | `c_01M95QCDQ5DH4SVWFAEAJYRNGB` | `c_01M95P5B8SKF1TZ8GK7BD9Y60S` |
| closed_dirty_dependency: closed in-context part, base open and dirty | `c_01M95QD05R0596F3PKM9APPCMT` | `c_01M95P5YZCN6AJ2X8HNESJ12R2` |
| step_scope_preflight (Guarded): equation refusal before approval | `c_01M95QGP01NSTTJ0PK66C5J3SD` | `c_01M95PMMJ3RXPGRPPTHZXRGTZS` |
| auto_onedrive_part (junction): live save with the reparse and disk-observation waivers | `c_01M95QJ22FBT6H6Q9AY99V73B5` | `c_01M95PNHJ1TZS9B62XPP694BAT` |
| legacy_revision_next_step (#5): legacy closed STEP | `c_01M95QGSXGXW1M02E3DRJE9SWC` | `c_01M95PMPWWZ4RHCB8AZ6TTWB56` |
| ask_waivers: Ask refuses with every waiver listed | `c_01M95PXCDX4MM23HBNWGZE5YT6` | `c_01M95PD80DTFN2Q439CVHXSV2J` |
| Guarded: a part the assembly loads | `c_01M95PXBMBE3P0XE13KKVEMKSJ` | `c_01M95PD6JC35XY76A60A756D56` |
| Guarded: closed export with the assembly open | `c_01M95PXARY12VTZ365YABEZ1HN` | `c_01M95PD4ZQ1FSJH7Y4EC2Z98SA` |
| Guarded: live save through the junction | `c_01M95QGRJ1WPQTA8JRMG0GE1JA` | `c_01M95PMNVNDMKC644033Q6E1RA` |
| Guarded: closed in-context part | `c_01M95QCA3SSB2V1BM1VG55E4GS` | `c_01M95P5A1V6HSFVBW4TJQPSM0G` |

Every case passed on both revisions.

Two runs on 2024 failed and were rerun clean. They are not counted above:
- The first `s4a-context` run failed on a runner assertion. It expected the closed base to load as its own document, which 2024
  does not do.
- The first `s4a-reparse` run hit `write.boundaryReplyLost` while verifying, under machine load. The legacy route did not change in
  this round.

## What each case checks

- **auto_step_assembly_open**:
  - The result is `ok` with `exported` 8. Recovery is `none`: nothing deletes the new files automatically, and the result lists
    each one with its SHA-256. `consent` is `mode-skipped`.
  - Each target's body count and vertex extents were checked against the part in the act. On disk, the
    `MANIFOLD_SOLID_BREP`/`BREP_WITH_VOIDS` count is 1 for each part and 2 for `twin`.
  - Six waivers are recorded with `foundAt: preflight` and `decision: auto`: `scope.export-batch`, `scope.live-target-hidden`,
    `proof.live-target-referenced`, `scope.step-equations`, `scope.step-external-references` and `proof.export-ownership`.
  - The `proof.export-ownership` waiver names the open assembly it could not inspect. The publish check found no gap the
    preflight had not found.
  - The dirty `pin` is warned about. The assembly file's SHA-256 is unchanged.
  - At release, the session's documents have the same paths, visibility, dirty flags and update stamps as before the run.
- **auto_loaded_single**: the export comes from the loaded model with no checkpoint. The external reference is waived.
- **closed_in_context and closed_dirty_dependency** (§6.3 item 3). The vertex extents of each STEP file show which state of the
  base the export used:

  | | 2024 SP5 | 2026 SP1.1 |
  | --- | --- | --- |
  | base closed | 10 x 20 x 30 mm: the saved base. The base is not loaded as a document. | 10 x 20 x 30 mm: the saved base. The base is loaded as a document (reported visible), reported and closed again. |
  | base open and dirty in the attached SolidWorks | 10 x 20 x 45 mm: the **unsaved** base. The copy opens needing a rebuild, and SolidWorks updates it while exporting. | 10 x 20 x 45 mm: the **unsaved** base, the same way. |

  The waiver messages say what happens.
  - `scope.export-dirty-dependency`, for a dependency open in the attached SolidWorks: the STEP file includes its unsaved changes.
  - The same rule, for a dependency open in another SolidWorks: the export reads its saved file. That process's unsaved state is
    not visible to the attached one. This case was not run live.
  - `scope.step-external-references`: the geometry is rebuilt from a reference as it is open here, otherwise from the saved file.

  The private open accepts the references it loads, reports them as `snapshotReferencesLoaded`, and closes them with the copy.
  At the end, the session holds only `dbase`, as before.
- **step_scope_preflight**: `preflight_failed`, `scope.step-equations`, `overridable` true. The stages are queued, preflight and
  done, with no `confirming`, and `actDispatched` is false.
- **auto_onedrive_part**:
  - The waivers are `proof.path-reparse` for the target and `proof.write-disk-observation` for the bystander. The bystander is
    compared by size, time and SHA-256 and listed in `observedByHashOnly`.
  - `reparse` names the declared and final paths and the volume and file ID.
  - `reparseIdentityVerified` is true: the identity was checked before and after the save.
- **legacy_revision_next_step**: the legacy closed STEP route is qualified on both revisions (docs/spikes/sp11-standard-routes.md).
  It exported one solid through its confirmation, so the unsupported-revision next step was not reached on either.
- **ask_waivers**: `preflight_failed`, `overridable` true, the Ask next step, and a `waivers` list of the six rules.
- **Guarded**: refusals as before S4a, now with `ruleId`, `ruleClass` and `overridable`. There are two classification changes.
  - A path through a junction is `proof.path-reparse` (overridable) instead of `floor.path-identity`.
  - A closed export while an assembly is open is `proof.export-ownership` (overridable) instead of an unclassified refusal.

## Gaps stated plainly

- **Act-time waivers.** No live route reaches the act-time waiver path. The only act-time rule is
  `proof.write-disk-observation` for a document opened after preflight. The act's first step is a full recheck of the preflight,
  which now probes disk observation on every route, the batch included. A newly opened document therefore changes the plan's
  waivers, and the recheck refuses with `plumbing.scope-drift` before the act's own check. The path is covered by the fake-worker
  bridge tests: the Auto act waiver; the Ask stop and `priorChangeId` carry with its argument match, one use and time limit; and a
  waiver recorded when the act then fails.
- **OneDrive.** No test file was written to the user's OneDrive. A read-only check (directory enumeration with `FindFirstFileExW`,
  attributes only, nothing opened) of `%OneDrive%` found 3 files and no entry with `FILE_ATTRIBUTE_REPARSE_POINT`. That held in
  the process's default placeholder mode and in `PHCM_EXPOSE_PLACEHOLDERS` and `PHCM_DISGUISE_PLACEHOLDER`. So this machine shows
  no cloud reparse tags to observe.
  - The code now treats a hydrated entry whose tag is `IO_REPARSE_TAG_CLOUD` (any of its 16 variants) as an ordinary path for
    the reparse check, because such a tag does not redirect the name. The unit tests cover this with synthetic tags.
  - A real OneDrive Files On-Demand save remains a live gap. The junction above stands in for the reparse path.
- **Batch recovery.** SPEC/11 §6.5 `delete-outputs` (an undo that deletes the batch's new files after checking each one's identity
  and SHA-256) is not built. The batch reports recovery `none`, and an interrupted batch has no NeedsRecovery path.
- **Undo of a loaded export** while its assembly is open is refused (`proof.export-ownership`, no relaxed path). The restore
  route has no relaxed path.
