# SPEC/11 S4b live acceptance

This records the live acceptance of stage S4b: live edits of a part an open assembly loads (§6.4), weaker recovery levels
(§6.5) and waived cleanup across changes (§6.6).

- **Setup**: disposable SolidWorks sessions, through the installed Debug test instance `s11s4b`
  (`tools/dev-install.ps1 -Instance s11s4b -SkipTask`). The bridge started with `--test-commands`, `--test-approve-writes`,
  `--sw-pid` and `--test-allow`.
- **Driver**: `tools/s11-s4b-acceptance.py`, over the installed shim.
- **Approvals**: the floor-ask reviews were approved through `tools/approve-dev-write.ps1`; a waived cleanup across changes
  is matched with `-CleanupBatch` by every artifact it closes, in order. Auto skips the other confirmations.
- **Run**: 2026-12-06, on the head of `spec11/s4b-edits-backups-cleanup` after merging the S4a review fixes.

`spikes/Spike11.Safety` built the fixtures and held them open in the spike's own SolidWorks:

- **`s4b-loaded`**: `holder.SLDASM`, visible, loading `plate` and `peg` hidden, with a reference plane `PLANE1`. After it
  opens, the rollback bar is placed before `PLANE1`, so the assembly is dirty and rolled back.
- **`s4b-session`**: an empty session and an output folder. The parts are created through SW-Agent. While it holds, the spike
  edits a named open part by hand (a custom property) when asked, standing in for the user.

| Case | 2024 SP5 (32.5.0) | 2026 SP1.1 (34.1.1) |
| --- | --- | --- |
| auto_live_edit_loaded_child: edit the part the assembly loads, in place | `c_01M95W2HCSJ80XPZ2XEF0JWVHB` | `c_01M95VYBRWDWFK4JQXH2ED3Y20` |
| disk backup restore with the part closed (undo of the edit) | `c_01M95W329RM5SWFCFH0HCQY2AY` | `c_01M95VYPA6A627BZ1FPTR5X6GG` |
| auto_save_set_spline (#22): layout part and two involute gears in one set | `c_01M95W66HD454FX9ZBGQWH6MPE` | `c_01M95TSFSKE4PZ2HC2N94VVBAZ` |
| auto_cleanup_batch (#20): 13 parts from 13 changes, one hand-edited | `c_01M95X2F8T75D6XCMZNP16VG8T` | `c_01M95VDEYJAXJFFQ80A76S8ZX2` |
| a dirty part after a worker recycle | `c_01M95XGH7Y8Y3X3FMKXDTE3JEY` | `c_01M95VRWDQBZFMGXJXG8Z5EMK0` |
| Ask: the loaded edit refuses with every waiver listed | `c_01M95W24S01SRZ5J99J0VQ02ZC` | `c_01M95VY8ETZ1AK1NPNW67ZMBRV` |
| Guarded: the loaded edit refuses as before | `c_01M95W1Y8DYB6TXQG7Y4DQW3RA` | `c_01M95VY5NK2DDDFGTK7FD47G0F` |
| Guarded: an unproven cleanup refuses as before | `c_01M95XHT27ZP3ZKN24W9HN70DP` | `c_01M95VV068BD0NEBKF3V9F2JNW` |

Every case passed on both revisions. Evidence: `C:\SwAgentSpikes\s11s4b-acceptance\<run>\evidence.jsonl`.

## What each case checks

- **auto_live_edit_loaded_child**: a dimension edit of `plate` through `sw_run_snippet` (`agent-v1`, `edits-open-document`).
  - Waivers `scope.live-target-hidden`, `proof.live-target-referenced` and `backup.checkpoint-preconditions`, all found in
    preflight. `recoveryLevel` is `disk-backup` (the part is saved and clean), `verificationLevel` `full`.
  - `referencingRebuilt` and `dirtiedReferencing` list `holder.SLDASM` once (one `EditRebuild3`).
  - `verification`: `bystandersPreserved`, `savedFilesPreserved` and `healthPreserved` are true. Before and after the edit,
    the runner reads the assembly's health: no sketch in edit, no new rebuild error, and the rollback bar the fixture left up
    is still up.
- **disk backup restore**: an unrestricted snippet saves the edited part and closes the assembly, so the edit reaches the saved
  file (its SHA-256 changes). `sw_undo_change` on the edit then runs `disk-backup-restore` with outcome `restored`, and the
  saved file's SHA-256 equals the original again. The replaced file is kept as `replaced-plate.SLDPRT` in the undo's folder.
- **auto_save_set_spline**: the set saves all three parts. The gears' splines fail the checkpoint reader, so preflight waives
  `backup.checkpoint-unverifiable-geometry` for both. The plan's `recoveryLevel` is `unverified-copy` and `verificationLevel`
  `reduced`; the gear rows carry the same levels and `unverifiedCopy`, the layout row a verified checkpoint.
- **auto_cleanup_batch**: one `sw_cleanup_change` without `changeId` closes all 13 parts, each from its own creation change. The
  hand-edited part is waived as `proof.cleanup-unproven` with an unverified copy, and the review asks exactly once (one
  `confirming` stage, one approval, `consent: user`). `recoveryLevel` is `unverified-copy`.
- **after a worker recycle**: a part created before `restart-worker` is inherited by title in the new generation. With no
  change notices left, closing it is waived and asks once.
- **Guarded**: refusals are unchanged apart from the rule fields (`overridable: true` where a relaxed path exists).

## Notes

- Creating parts slows as the session fills: the 13th part took 70 to 160 s, against 20 s for the first. The time is in the
  creation act, not in the cleanup; the cleanup of all 13 took about 6 minutes on 2024 and 5 minutes on 2026.
- Runs that failed on runner or fixture mistakes and were rerun clean are not counted: the hand edit first looked an
  untitled part up by `GetOpenDocumentByName` (it does not find one), `Get-FileHash` could not read a file SolidWorks held,
  and the approval driver needed its batch mode.
