# SPEC/11 S4a live acceptance

This records the live acceptance of stage S4a: the waiver machinery (§2.3), STEP export outside the tested scope (§6.3), and disk
observation and reparse paths (§6.7). It ran on disposable SolidWorks sessions through the installed Debug test instance `s11s4a`
(`tools/dev-install.ps1 -Instance s11s4a`), started with `--test-commands`, `--test-approve-writes`, `--sw-pid` and
`--test-allow`. `tools/s11-s4a-acceptance.py` drove it over the installed shim. Guarded runs that reached a confirmation were
approved through `tools/approve-dev-write.ps1`; Auto skipped the confirmations (stage S2). Run on 2026-12-06 on the merged build.

`spikes/Spike11.Safety` built the fixtures and held them open in the spike's own SolidWorks:

- `s4a-export`: an open assembly of 12 components and 8 distinct parts. `block` and `pin` are plain, and `pin` has unsaved
  changes. `gear-a` to `gear-d` each have an equation. `derived` is an inserted part, which gives it an external reference.
  `twin` has two solid bodies. Every part is loaded hidden by the assembly. A closed part with an equation sits outside the
  assembly.
- `s4a-reparse`: `jpart` and the bystander `jbystander`, both opened through a directory junction (`mklink /J`), plus a closed
  part with an equation and a plain closed part. A junction stands in for OneDrive, so no test files sync to the user's account.

| Case | 2024 SP5 (32.5.0) | 2026 SP1.1 (34.1.1) |
| --- | --- | --- |
| auto_step_assembly_open (#43): all 8 parts in one change | `c_01M95FY0F5EFSCJ37NPPDC2851` | `c_01M95FGCVCDZSYD7TKDJPSH355` |
| auto_loaded_single: one loaded part with an external reference | `c_01M95G52YGHS52GK5MA02K81ZG` | `c_01M95FK7T8695KKQRHY3P4FHAV` |
| step_scope_preflight (Guarded): equation refusal before approval | `c_01M95GA166AWA1EWARQABA3B1G` | `c_01M95FQ3F2PWH7KRBRZ5JWPK1Q` |
| auto_onedrive_part (junction): live save with the reparse and disk-observation waivers | `c_01M95GB68T0N12G45CMWRMY3D5` | `c_01M95FR0FSBJP5FP56EP7R5MS2` |
| legacy_revision_next_step (#5): legacy closed STEP | `c_01M95GA424ZHDRTX0DC0BFKGJJ` | `c_01M95FQ5J3ADZWTY6RN66X24C0` |
| ask_waivers: Ask refuses with every waiver listed | `c_01M95FXHNKVGJC70SS7601SW8Q` | `c_01M95FG6NEWCJSA03Q1M7E69BD` |
| Guarded unchanged: a part the assembly loads | `c_01M95FXGH3AHFAKKETGHE4ADQG` | `c_01M95FG5E034532EQMYFN9W9RZ` |
| Guarded unchanged: closed export with the assembly open | `c_01M95FXF3P1KEKX9017VNR4CRD` | `c_01M95FG48YAGVAGMB9GZJM7SYK` |
| Guarded unchanged: live save through the junction | `c_01M95GA317WJVDYE4YS3MN5MKH` | `c_01M95FQ4PJJ90XP1BP6JN97K4S` |

Every case passed on both revisions.

What each case checks:

- **auto_step_assembly_open**:
  - The result is `ok`, `exported` 8, `recoveryLevel` `delete-outputs` and `consent` `mode-skipped`.
  - Each target's `solidBodies` equals the count of `MANIFOLD_SOLID_BREP`/`BREP_WITH_VOIDS` entities in its STEP file: 1 for
    each part and 2 for `twin`.
  - `policy.waivers` records six rules, each with `foundAt` `preflight` and `decision` `auto`: `scope.export-batch`,
    `scope.live-target-hidden`, `proof.live-target-referenced`, `scope.step-equations`, `scope.step-external-references` and
    `proof.export-ownership`.
  - The dirty `pin` is warned about: its STEP has the unsaved edit, and its saved file does not.
  - The assembly file's SHA-256 is unchanged. At release, the session's documents have the same paths, visibility, dirty flags
    and update stamps as before the run.
- **auto_loaded_single**: the export comes from the loaded model with no checkpoint (`loadedExport.solidBodies` equals
  `stepSolidBodies`), and the external reference is waived. Undo of this export is refused while the assembly is open; see the PR.
- **step_scope_preflight**: `preflight_failed`, `scope.step-equations`, `overridable` true. The stages are queued, preflight and
  done, with no `confirming`, and `actDispatched` is false.
- **auto_onedrive_part**: the waivers are `proof.path-reparse` (the target) and `proof.write-disk-observation` (the bystander,
  compared by size, time and hash). `reparse` names the declared and final paths and the volume and file ID.
  `reparseIdentityVerified` is true: the identity was checked before the save and again after it. `observedByHashOnly` lists
  the bystander.
- **legacy_revision_next_step**: the legacy closed STEP route is qualified on both revisions (docs/spikes/sp11-standard-routes.md).
  It exported one solid through its confirmation, so the unsupported-revision next step was not reached.
- **ask_waivers**: `preflight_failed`, `overridable` true, the Ask next step, and a `waivers` list of the six rules.
- **Guarded**: the same refusals as before S4a, now with `ruleId`, `ruleClass` and `overridable` true.
