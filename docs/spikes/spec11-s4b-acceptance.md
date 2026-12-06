# SPEC/11 S4b live acceptance

This records the live acceptance of stage S4b: live edits of a part an open assembly loads (§6.4), weaker recovery levels
(§6.5) and waived cleanup across changes (§6.6).

- **Setup**: disposable SolidWorks sessions, through the installed Debug test instance `s11s4b`
  (`tools/dev-install.ps1 -Instance s11s4b -SkipTask`). The bridge started with `--test-commands`, `--test-approve-writes`,
  `--sw-pid` and `--test-allow`.
- **Driver**: `tools/s11-s4b-acceptance.py`, over the installed shim.
- **Approvals**: the floor-ask reviews were approved through `tools/approve-dev-write.ps1`; a waived cleanup across changes
  is matched with `-CleanupBatch` by every artifact it closes, in order. Auto skips the other confirmations.
- **Run**: 2026-12-06, on the head of `spec11/s4b-edits-backups-cleanup` after the PR #59 review fixes (rerun after the machine slept;
  runs that spanned the sleep are not counted).

`spikes/Spike11.Safety` built the fixtures and held them open in the spike's own SolidWorks:

- **`s4b-loaded`**: `holder.SLDASM`, visible, loading `plate` and `peg` hidden, with a reference plane `PLANE1`. After it
  opens, the rollback bar is placed before `PLANE1`, so the assembly is dirty and rolled back.
- **`s4b-session`**: an empty session and an output folder. The parts are created through SW-Agent. While it holds, the spike
  edits a named open part by hand (a custom property) when asked, standing in for the user.

| Case | 2024 SP5 (32.5.0) | 2026 SP1.1 (34.1.1) |
| --- | --- | --- |
| auto_live_edit_loaded_child: edit the part the assembly loads, in place | `c_01M96ACA0D21HHNFQZ8DFRDV2Q` | `c_01M9687EX3RQPWCT0K3WRA6JNQ` |
| disk backup restore with the part closed (undo of the edit) | `c_01M96ACN1DDGBHXGCG5ZD034DN` | `c_01M9687PMEMM6W4RWMEA32YCZV` |
| auto_hidden_sketch_edit_refused (#12 incident 2): EditSketch on the hidden part | `c_01M96AC9AEFTWQTHJ0AKQMX0QR` | `c_01M9687E6JKAF23R60EQHDN48K` |
| auto_save_set_spline (#22): layout part and two involute gears in one set | `c_01M96AFYY6CSNWXNQBV4MEN76S` | `c_01M969M0ZH3CSGF72MJ4J19DGW` |
| auto_first_save_reduced: one gear saved on its own at reduced verification | `c_01M96AK9TJQX20X4878DZE6XRA` | `c_01M969NJNY95DRVTZXERCD8JWQ` |
| auto_cleanup_geometry_hand_edit (review C1): unproven gear, dimension changed from another process | `c_01M96ANEVTKXMAJAY4AM85MY5M` | `c_01M969P9GD6JEG14E0Z2EYTPJA` |
| auto_cleanup_batch (#20): 13 parts from 13 changes, one hand-edited | `c_01M96BVAK65DE9CZ1JY010Y864` | `c_01M96A2PR7J7XPN1GKREMHAPFM` |
| a dirty part after a worker recycle | `c_01M96CC5TE48N0J3MPKW0EK6MR` | `c_01M96A82J2D5CAWB8CRPVTWAM9` |
| Ask: the loaded edit refuses with every waiver listed | `c_01M96AC8JHY2D5DZG72RSAGDKB` | `c_01M9687D69ZZP6F4RC6AW0GKG1` |
| Guarded: the loaded edit refuses as before | `c_01M96AC7S50XVYVGTYNBEBA5BK` | `c_01M9687C296ETGP5MD1Y7R0B4N` |
| Guarded: an unproven cleanup refuses as before | `c_01M96CE3WVC9M2VY3RWXP5RF9G` | `c_01M96A96J5TX37G1WABBN1AF2V` |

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

- **auto_hidden_sketch_edit_refused**: a snippet that selects a sketch of the hidden part and calls `EditSketch` is refused before
  approval with `scope.live-target-hidden`, `overridable: false`, naming the calls; SolidWorks keeps answering `sw_status`.
- **auto_first_save_reduced**: the gear saves through the single first-save route with `recoveryLevel` and `recoveryGuarantee`
  `unverified-copy`, `verificationLevel` `reduced`, the three skipped comparisons named and `bodyCountAndSolidMatched` true.
- **auto_cleanup_geometry_hand_edit**: the spike, a separate COM client, grows the gear's `D1@Boss-Extrude1` by a tenth and rebuilds.
  SolidWorks raises no change notice for it, so the only evidence is the update stamp (108 to 110). The cleanup asks once:
  "Its state changed after SW-Agent last recorded it (update stamp 108 to 110), and no change notice explains it." The disposition
  before the fix had no reason to ask for it (no notice, no proof), so it would have closed without a question.

## Notes

- Creating parts slows as the session fills (2026: 8 s for the first part, 50 to 55 s for the 13th, against 70 to 160 s before the
  witness stopped subscribing app-wide): each act captures every open
  document several times (filed separately). The 13-part batch cleanup on 2026 took 22 s preflight and 135 s act, against about
  300 s from approval to finish before the review fixes. On 2024 it took 80 s preflight and 428 s act while another builder's
  build ran on the machine; part creation was slowed as much, so that measurement is not comparable.
- Runs that failed on runner or fixture mistakes and were rerun clean are not counted: the hand edit first looked an
  untitled part up by `GetOpenDocumentByName` (it does not find one), `Get-FileHash` could not read a file SolidWorks held,
  and the approval driver needed its batch mode.
