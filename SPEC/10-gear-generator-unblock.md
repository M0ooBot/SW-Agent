# 10 — Unblock Gear Generator: one integrated line, spline-safe owned saves and assembly edits, gear cleanup, a release

**Status:** draft, revised after review r1 (`docs/reviews/2026-12-01-spec10-review-opus.md`) and the user's rulings of
2026-12-01 (*Decided with the user* at the end). Spec only, no code.

**Why this exists.** Gear Generator's MCP plan (`docs/PLAN-MCP.md` in M0ooBot/SW-Gear-Generater, branch
`codex/mcp-implementation`, head `8a2558d`) has passed M0 and M1 and stops at M2 on SW-Agent. Five gaps are SW-Agent's:

1. **#22.** A first-save set saves the layout part and then refuses the pinion's equation-driven involute spline.
   The wheel is never saved.
2. **The live assembly edit refuses the same splines.** Session A's next SW-Agent call after the save is a live
   assembly edit (`gear_place`, then `gear_mesh` with its turn test). Before and after the snippet it reads every
   component part with the strict reader (`AgentWriteAct.Assembly.cs:43-46`, `:88`, `:236-241`, `:398`), so the
   saved gears refuse it with #22's message. SPEC/09's X3 matrix passed because its fixtures hold no splines.
3. **Nothing of SPEC/09 is on `main`.** X1 to X7 and the #21 cleanup fixes are on `codex/extensions` and
   `codex/gear-artifact-proof` (head `068ed72`). `codex/gear-created-part-scopes` (from `main` + the SPEC/09 commit,
   `aae2a9e`) holds a second implementation of X3.4's part-creation half (`52d8981`, `09733e0`). Gear Generator's M0
   evidence cites `52d8981`; its M1 evidence cites `690c698` (SDK) and `77dc58d`/`068ed72` (cleanup host).
4. **Bevel and crown cleanup does not finish.** All eight `sw_cleanup_change` requests for the bevel (20, 35 teeth)
   and crown (40, 55 teeth) fixtures reached the 120 s deadline on 32.5.0 and 34.0.0. The other seven kinds close.
5. **No release carries any of it.** The latest SW-Agent release is 0.1.4 (2026-11-29). M6 is an install through the
   tray from a release on a clean profile.

**What this unblocks:** Gear Generator's M2, M4 on its own assembly, M5 and M6, and M3 only in part (see *After this
spec*).

Follow [AGENTS.md](../AGENTS.md): every bug is first reproduced end to end through the installed MCP path, each batch
is reviewed by a subagent other than its author, every change to a model goes through preflight → backup → act →
verify → report. Host and Kit code is built and tested on Windows.

## For the executing session

A fresh session builds this spec. The session that wrote it does not. Start here:

1. **Read, in order:** [AGENTS.md](../AGENTS.md); this spec, including *Decided with the user* at the end; the review it
   folds (`docs/reviews/2026-12-01-spec10-review-opus.md`); SPEC/09; `docs/HANDOFF.md` *working conventions* (build
   mirrors, `check.cmd`, dev install). On the Gear Generator side, read `docs/PLAN-MCP.md` §1.4, §5 and the status at
   its top, `probe/results/csharp/m2/SESSION-A.md` and `probe/results/csharp/m1/LIVE-QUALIFICATION.md`
   (M0ooBot/SW-Gear-Generater, branch `codex/mcp-implementation`, cloned at `~/repos/gear-generator`).
2. **Where to work.** This spec lives on `spec/gear-unblock`, which is `068ed72` plus the spec commits. Start
   `integration/extensions` (U1) from `spec/gear-unblock`'s head, so SPEC/10 and its review reach `main` with the
   integration PR. Do all branch work in git worktrees beside `~/repos/SW-Agent`. Do not check out or clean the main
   clone `~/repos/SW-Agent`: it sits on a deleted branch with another session's uncommitted edits.
3. **Building.** Edit in WSL. Build and test on Windows from rsync mirrors under `C:\SwAgentBuild\<branch>\`
   (exclude `bin`, `obj`, `.git`), with `C:\SwAgentBuild\check.cmd <dir>` as the merge check. Keep `C:` lean:
   delete a mirror once its branch is merged.
4. **How to run it.** As AGENTS.md says: the session coordinates and delegates the code to subagents, at most four at
   once. Each batch is reviewed by a subagent other than its author, and the review's fixes are verified before merge.
   Commit and push each step. No agent co-author lines in commits.
5. **SolidWorks.** The test machine runs 2024 SP5 (32.5.0) and 2026, which must be SP1.1 (34.1.1): confirm the
   installed revision first (U4.1). One SolidWorks per revision at a time. Driving SolidWorks puts windows and dialogs
   on the user's screen and can take their typing. Ask the user before the first live run of a session, and check
   that they are not using that SolidWorks.
6. **Gear Generator is not this session's to edit.** Run its drivers (`probe/csharp/m2_session_a.py`,
   `probe/csharp/parts_qualification.py`) from a pinned commit as acceptance. Changes on its side, such as relinking
   the M0 spike doc, moving the SDK pin and rerunning M1 on 34.1.1, go to its own session (U6).
7. **Ask the user before:** a check would be weakened to pass a gear; publishing the release; closing issues before
   their stated acceptance has passed.

## Where the code stands (at `068ed72`)

- **The save set reads parts in the strict mode.** `AgentWriteAct.FirstSaveSet` → `SaveNext`
  (`src/SwAgent.Host/Jobs/AgentWriteAct.SaveSet.cs`) uses the default overloads, which select `SplineRecord.Refused`:
  `ReadCheckpointContent` (`:180`); `CaptureCheckpoint(..., saveCopy: null, cancel)` (`:186-187`);
  `ValidateCheckpoint(_app, checkpoint, cancel)` (`:189`); and `NativeMatches` (`:320-326`), which compares content
  strings for equality and calls `LiveStepGeometry.Matches(compared)` without `allowBooleanProof`, used before
  `SaveAs` (`:207`), on the reopened saved copy (`:258`) and on the live model after `SaveAs` (`:259`).
  `LivePartStructure.cs:249-253` throws #22's message for any `SketchSpline` under `Refused`.
- **The owned-artifact mode exists and is proven for cleanup.** `ownedArtifact: true` selects `SplineRecord.Exact`,
  the zero-origin full-support rebasing of a reopened copy (`LivePartStructure.FullSupportOrigin`, counted as
  `CopyComparison.Rebased`) and `allowBooleanProof`. The Boolean fallback accepts any finite non-identity
  coincidence transform, or none, when both directed differences are empty and the intersection is one solid
  (`LiveStepGeometry.cs:85-106`). It does not test for a symmetry. Cleanup (`AgentDocuments.Cleanup.cs:126-127`,
  `:156`) uses it. With it, seven gear kinds closed on both revisions (#21 comments).
- **A save set's members are all owned**: `RequireFirstSaveOwner` on every member (`SaveSet.cs:157`; preflight
  `AgentFirstSaveSet.cs:61`). Ownership lives in the worker's in-memory registry (`AgentDocuments.cs:383-480`). A
  worker that is killed or recycled loses it, and the set and cleanup routes then refuse those documents.
- **Preflight reads no content.** `AgentFirstSaveSet.Inspect` (`AgentFirstSaveSet.cs:19-111`) checks ownership,
  checkpointability, aliases and outputs. The plan binds `AgentDocumentState` only. Preflight runs under the 30 s read
  deadline (`ToolDispatcher.cs:98`, chosen at `WriteAdmission.cs:1083-1084`).
- **Members are proven one at a time inside the snippet.** The act archives existing destinations (`:72-92`), starts
  the snippet, and proves each part only when `Kit.Docs.FirstSaveOwned` reaches it (`:93-104`). A member that cannot
  be proven is found after earlier members are published. Because it throws inside the snippet the receipt says
  `query_failed`.
- **The checkpoint copy is invisible to the witness.** Cleanup passes `witness.WithCheckpointCopy` as `saveCopy`
  (`Cleanup.cs:126`), and the witness excuses only that copy's notice (`AgentDocuments.cs:340-352`, `:403-407`,
  `:495-500`). The set passes `saveCopy: null`, so its checkpoint probably records a mutation, and an unsaved member
  of a refused set is then probably not cleanable.
- **Cleanup deadline and hold.** Capture and owned cleanup get `new JobDeadlines(120_000, ...)` (raised from 30 s in
  `d2ecffb`), and the worker uses it as the input hold (`WriteAdmission.cs:1279-1281`). A save set's act deadline
  and hold is `timeoutMinutes`, 10 min by default (`:1270-1290`). A job past its hard deadline is killed
  (`JobScheduler.cs:634`), losing the ownership witness. #21 measured cleanup at about 44 s (2024 spur) and 63–71 s
  (2026 helical). Bevel timed out during backup on 32.5.0; the rest timed out in the action. The user has three ways out of a hold
while it runs (DESIGN §8.4, SPEC/05): click SolidWorks and press Esc twice, or the tray notification's **Release
input**, which both hand input back while the job carries on; or **Stop now**, which cancels the job.
- **One cleanup act repeats work.** `InspectCleanup` → `witness.RequireUnchanged` (content and geometry,
  `Cleanup.cs:113` → `:31`); `CaptureCheckpoint` (live content, copy content, a second live and copy read in
  `FullSupportIdentity`, `Checkpoint.cs:296-329`, a live re-read and geometry match, `:37`, `:60-72`);
  `ValidateCheckpoint` (`Cleanup.cs:156`); and `RequireUnchanged` twice more (`:165`, `:177`). That is about six
  live content reads and four geometry matches of an unchanged part. "Boolean only when the coincidence transform is
  missing or not the identity" is already the behaviour (`LiveStepGeometry.cs:85-89`).
- **Revision coverage.** `StepRevisionQualification.Rows` is keyed by capability. `CreateAssembly`,
  `LiveAssemblyEdit` and `FirstSaveSet` have evidence on 32.5.0 and 34.1.1, not 34.0.0. `CreatePart` lists 34.0.0;
  32.5.0 evidence exists in SPEC/09's X3.4 section (`c_01M8QV228GM3817EYH8Y6FB39S`, `c_01M8RV650B37DKN4SDT6NDB6TP`)
  but is not in the row. Gear Generator's 2026 runs were on 34.0.0; they move to 34.1.1 (user, 2026-12-01).
- **The SDK's verifier is internal.** `ExtensionPackageVerifier` and `ExtensionToolPayload` are `internal static` in
  `SwAgent.Bridge`. Gear Generator reaches them by reflection (`tools/extension-validation/Program.cs:23-26`).

## Goals

- One line on `main` carrying SPEC/09, the #21 fixes and one X3.4 part-creation implementation.
- A first-save set that saves parts with equation-driven splines, proves every member before writing any, and keeps
  refusing changed or unprovable geometry.
- A live assembly edit whose component parts may hold equation-driven splines.
- Cleanup of every Gear Generator fixture inside one stated hold, with a receipt that says where the time went.
- Evidence for each route Gear Generator uses on each revision it runs on, and a release it can install and pin.

## Non-goals

- #20 (user-approved overrides). Its motivating case was a cleanup refusal of owned parts. For Gear Generator, U4
  and #21's fixes address that. The single approval for a set of files (X3.3) covers its approvals.
- #5 (legacy closed-part STEP on 32.5.0), #6 (guided-loft authoring), #2 (concurrent-client docs).
- #7, #8 (field report: virtual and lightweight components, write scope, hook noise), #12 (health in `sw_status`,
  raw-COM guard), and style or 3D splines in user parts: see *After this spec*.
- Any change to how a gear is built. Gear Generator's worker library stays as at `8a2558d`.

## U1. One integrated line on `main`

### Contract

1. Integration branch `integration/extensions` from `spec/gear-unblock` (`068ed72` plus this spec).
   `git rev-list origin/main ^068ed72` is empty today. Check again before the PR.
2. **Port, do not diff.** `8ad67d8` and `52d8981` sit on different bases, and 25 integration commits after `8ad67d8`
   rewrote the same files. Cherry-pick `52d8981` and `09733e0` onto the integration branch and resolve each conflict
   by hand. Read `git diff 8ad67d8 52d8981` only as an aid. Already identical in both, nothing to port: `Kit.Batch`'s
   signature, the `JournalReplayer` read-back, the untitled-part `suppressGraphics: false` path, Kit 0.9.0, the
   `swInputDimValOnCreate` allowlist. Settle the differences as follows:

   | # | Difference | Ruling |
   |---|---|---|
   | 1 | Request validation: `8ad67d8` accepts any number of entries on every `edits-open-document` route; `52d8981` allows one, on isolated creation only | Keep the integration's route scope (SPEC/09 X3.4 needs live part and assembly edits). Adopt "at most one entry per preference name" within it. |
   | 2 | Capability gating: worker capabilities `created-part-preferences-v1` and `created-part-batch-v1`, refusal at admission and before act, `writeCapabilities.isolatedPartCreation.preferences` and `.batch` (`52d8981` only) | Adopt, generalised to the live-edit routes. Gear Generator's transport requires `isolatedPartCreation.batch == true` (`src/gear_generator/jobs/transport.py:536-555`). |
   | 3 | Batch ownership: COM identity plus title and visibility (`8ad67d8`) vs `ReferenceEquals` plus "the created part stays the active window" (`52d8981`) | Adopt both checks (user, 2026-12-01). |
   | 4 | Batch begin refused while a `CommandInProgressEntry` is pending (`52d8981` only) | Adopt. |
   | 5 | Abort: `Abort(primary)` on failure only, both exceptions surfaced (`8ad67d8`) vs `Abort()` in `finally`, where a restore failure replaces the script's exception (`52d8981`) | Keep `8ad67d8`. |
   | 6 | Unrestored preference: throw after the snippet (`8ad67d8`) vs deny the runtime and report `preferenceUnrestored` (`52d8981`) | Adopt `52d8981`'s named report, and still fail the change. |
   | 7 | `readCreatedPartFlags` test job, e2 runner (`52d8981`) vs e3 runner (`8ad67d8`) | Keep `readCreatedPartFlags` and one runner that covers both runners' cases. |
   | 8 | Evidence: `52d8981`'s spike doc has 32.5.0 + 34.0.0; SPEC/09 has 32.5.0 + 34.1.1 | Keep both documents. Link both from the rows. |

   `09733e0` needs adapting: `068ed72`'s `JobRunner.AgentWrites.cs:73` calls `compiled.Query.ExecuteScript`.
3. **Keep `52d8981` reachable.** Tag it `archive/gear-created-part-scopes-52d8981` before the branch is closed.
   Gear Generator's `FINDINGS-MCP-M0.md` links a file at that commit. Port the spike doc to `main` and tell Gear
   Generator's session to relink it there.
4. **Evidence links.** A test walks `StepRevisionQualification.Rows` and checks each path, and each heading anchor
   (computed as GitHub slugs it), against the tree.
5. **One PR** to `main` with the reconciliation table above in its description. It merges after: CI green; Windows
   `check.cmd` green, Host suite included; SPEC/09's installed-path acceptance rerun on 32.5.0 and 34.1.1 (X3 assembly matrix, X3.3 save set, X3.4 creation with and without the toggle, on creation and on a live
   edit, X4 to X7 lifecycle); an independent review.
6. While touching SPEC/09: its manifest example requires `"kit": ">=1.0.0"` (SPEC/09:680). Make it `>=0.9.0`.
7. U2, U3 and U4 branch from `main` after this merge.

### Acceptance

| Case | Check |
|---|---|
| `single_x34` | One journaled-toggle implementation and one batch scope. Both lines' X3.4 tests pass against it, plus the `52d8981`-only test `A_created_part_toggle_is_replayed_after_the_scope_cannot_restore_it`. |
| `x34_live_edit` | The toggle declared on a live assembly edit is admitted. A request with two entries for one name is refused. |
| `x34_capabilities` | `sw_status.writeCapabilities.isolatedPartCreation.preferences` and `.batch` read true on a capable worker. On a worker without the capabilities, a request declaring them is refused at admission. |
| `m0_replay` | Gear Generator's M0 dimension trial reruns on the integrated build on 32.5.0 and 34.1.1 with the same outcome (one 25 mm dimension read back, the prompt restored, settings recovered after a killed worker), and Gear Generator's transport admission check passes. |
| `m1_replay` | One M1 fixture per revision (`spur_involute`) through `parts_qualification.py`: 27/27 and strict call parity as before. |
| `evidence_links` | Every `RevisionEvidence` path and anchor resolves on `main`. |

## U2. Equation-driven splines in owned saves and live assembly edits

### Reproduce first

On 32.5.0, through the installed path on the integrated build, run Gear Generator's Session A driver
(`probe/csharp/m2_session_a.py`, pinned at the commit Gear Generator names when U2 starts). See #22's receipt. Then
build the SW-Agent fixtures below and see them fail the same way before changing code. Separately, run a live assembly
edit over two saved gear parts and see it refuse with the same message.

### Contract: the comparison rule

One rule for every comparison of a part that may hold equation-driven splines:
- **Content** is read with `SplineRecord.Exact`. Live-to-live comparisons use exact string equality. Only a
  reopened file may be matched with the full-support rebasing, through the comparison cleanup uses
  (`CompareCheckpointCopy` or one function both call).
- **Geometry** uses `allowBooleanProof: true` at every comparison, live or reopened. Two captures of one untouched
  gear can return a rotated coincidence transform or none (#21).
- **Still refused**: non-equation-driven (style) 2D splines and 3D sketch splines (`LivePartStructure.cs:289-293`); a
  changed equation, range, control point, knot, relation, dimension, feature or body; a substituted document; a
  difference the rebasing does not explain. Nothing added for cleanup in `77dc58d` and `068ed72` is loosened.
- Update the comments at `LivePartStructure.cs:30-32` and `AgentDocuments.Checkpoint.cs:26-29`, which say only owned
  cleanup opts in.

### Contract: the save set

1. **All six check points of a part member** follow the rule: the capture at `:179-180`, inside `CaptureCheckpoint`,
   `ValidateCheckpoint`, the pre-`SaveAs` check (`:207`), the reopened copy (`:258`) and the post-`SaveAs` live
   check (`:259`). Measure on both revisions that a non-copy `SaveAs` leaves the live curve's reported range unchanged.
   If it does not, stop and report.
2. **Each member's checkpoint passes `witness.WithCheckpointCopy`**, as cleanup does, so taking it records no
   mutation. Confirm the notice behaviour on SolidWorks.
3. **Preflight** reads every part member's content in the owned mode and captures each solid once, to prove it can be
   captured. It refuses an unreadable member before the tray, naming it by document reference, sketch and reason. It
   records each member's content SHA-256 and body count in the plan evidence, bound by the plan hash. It keeps the full
   content in the change's private backup directory, keyed by plan hash. A set's preflight gets its own deadline,
   measured with `set_bevel_pair` plus a stated margin, not the 30 s read deadline.
4. **The act's pre-pass**, before `Start()` and the snippet: for every part member, check its state against the plan,
   compare its live content hash with preflight's, and run the full `CaptureCheckpoint` and `ValidateCheckpoint` in the
   owned mode. Keep the checkpoints. A difference refuses the set with zero files written and every destination as
   before. The refusal names the first differing sketch and field, found with `FirstContentDifference` against the
   stored preflight content, and reports state and content differences together. Because the refusal is raised outside
   the snippet, it is classified as a gate refusal, not `query_failed`.
5. **`SaveNext`** reuses the member's checkpoint and repeats only state, `ValidateCheckpoint` and the pre-`SaveAs`
   check. A member that changes after the pre-pass is still caught there. Earlier members are then published, and the
   receipt reports a partial outcome.
6. **The receipt** keeps today's per-member dispositions (`not-saved`, `saved` + `unverified`, `saved` + `verified`).
   It adds `stoppedAt` (member, stage), `difference` (`CopyMismatchMessage` form), `rebasedCurves` per member, and
   per-stage milliseconds per member (content read, capture, validation, `SaveAs`, reopened-copy verification).
7. **Time.** The act's deadline follows U3's deadline rule.

### Contract: the live assembly edit

8. **Protected-part reads** (`AgentWriteAct.Assembly.cs:43-46`, `:88`, `:236-241`, `:398`), virtual children
   (`:292`) and `AssemblyVirtualCheckpoint.cs:79` read content with `SplineRecord.Exact`. These are live-to-live
   comparisons in one session, so Exact only adds rows to an exact equality check. It refuses nothing `Refused`
   accepts, except a part whose spline APIs fail, which then refuses by name.
9. **Whose parts.** Exact applies to every protected component part, the user's included (user, 2026-12-01). The
   calls are read-only spline queries. Style and 3D splines keep refusing the edit, as today.

### Acceptance

Installed MCP path, on 32.5.0 and 34.1.1.

| Case | Check |
|---|---|
| `set_spline_parts` | New fixture in `AgentAcceptanceFixture.SaveSet`: an untitled layout part and two untitled parts with equation-driven involutes (one spur, one helical), made through isolated creation. One set, one tray review. All three saved and verified; `rebasedCurves` counted on the reopened copies. |
| `set_symmetric_body` | A 25-tooth spur whose coincidence transform comes back rotated or not at all saves and verifies through the Boolean proof. |
| `set_two_bodies` | A two-body owned part saves and verifies. |
| `set_refuse_style_spline` | A member with a style 2D spline, and another with a 3D sketch spline, are refused at preflight. No tray review, no file. |
| `set_refuse_act` | After approval, a test hook changes the second member's curve equation (its text or range). Zero files written, every destination as before. The refusal names that member, the sketch and the `equation` field. The control-point and knot comparison is covered as a unit test on content strings (`CheckpointCopyDiagnosticsTests`). |
| `set_refuse_dimension` | The same with a changed dimension, and with a changed relation: refused, zero files. |
| `set_refuse_substituted` | A document with the approved title but a different model: refused, zero files. |
| `set_partial_reported` | A test hook changes the third member after two are published. Two `saved` + `verified`, one `not-saved`; `stoppedAt` names the stage. |
| `set_worker_killed` | The worker is killed mid-set. The reconciled receipt reports partial and names every file's disposition. |
| `set_refused_members_cleanable` | After `set_refuse_act` and `set_partial_reported`, approved cleanup closes every unsaved member. |
| `set_bevel_pair` | A 20- and a 35-tooth bevel gear in one set: saved and verified. Per-stage times are recorded against the preflight and act deadlines. |
| `set_assembly_only` | After the parts are saved, an assembly over them is saved in its own set (Session A step 8). |
| `edit_with_spline_components` | An assembly of a layout and two saved gear parts. An `assembly.edit` adds a gear mate and runs the restoring scope (`expectNoNetChange`): passes. The same with a component holding a style spline: refused, naming the part and sketch. |
| `gear_session_a` | Gear Generator's Session A driver, at its pinned commit, completes steps 4 to 8 on both revisions: three parts saved, assembly built, gears placed, gear mate with its turn test, assembly saved. |

Close #22 when this merges and `gear_session_a` has passed on both revisions.

## U3. Bevel and crown cleanup, and one hold policy (#21 remainder)

### Measure first (U3a)

1. Add one per-stage timing primitive, shared with U2's receipts and landed first. Use it in the cleanup receipt by
   **call site**, not only by stage: each `RequireUnchanged`, each content read inside `CaptureCheckpoint` and
   `FullSupportIdentity`, `ValidateCheckpoint`, the save-copy, the reopen, each coincidence attempt, each directed
   difference and the intersection, the close and the verify-closed. Record them on success, on refusal, and in the
   partial receipt.
2. Run cleanup for all nine fixtures, original and edited, on both revisions, with a measurement deadline of 10 min.
   That deadline is a development-build setting only (Debug configuration, or an environment override compiled out of
   Release), so it cannot ship. Commit the table to `docs/spikes/10-gear-cleanup-timing.md`.
3. Also measure the candidate in Contract 2b. **Stop and report** the table before choosing the fix.

### Contract (U3b)

1. **Cut repeated work.** Each removed read or match names the check that already decides it: the same update stamp,
   no change notices since the last read, the same job. No check is weakened.
2. **The deadline is a hang guard, not a cap on the user's input** (user, 2026-12-01). The user can end a hold at any
   time (Esc Esc, **Release input**) or cancel the job (**Stop now**), so the hold lasts as long as the act and is not
   capped for the user's sake. One rule for every owned-document route (cleanup and the save set):
   - The deadline exists only to end a job that has stopped making progress (a hung native call). It is set from
     U3a's measurements: the slowest fixture's measured time times a stated factor, with the same rule for the save
     set's members. The fixed 120 s of `d2ecffb` goes.
   - The tray notification shows the hold's three ways out and the time left, as DESIGN §8.4 already specifies. Check
     that it does so for cleanup and save-set acts, which are newer than §8.4.
   - The cut of Contract 1 still lands. Shorter holds are better even when they are not capped.
   - Ending the hold mid-act must fail safe. Owned cleanup continues without the hold; if the user touches the part
     meanwhile, the witness sees the change and the part stays open with "changed during the job". A save set
     continues; a member the user changed is refused by its own checks.
3. **Stop before the deadline** (user, 2026-12-01). Before each expensive stage
   (save-copy, reopen, content read, each Boolean), cleanup compares the remaining budget with that stage's measured
   estimate. If the budget is short, it stops cooperatively: the part stays open and unchanged, the backup is complete
   and named or absent, and the summary says "not closed" with the stage. The worker survives, and so does the
   witness, so a repeated `sw_cleanup_change` can succeed. A hard kill (the native Boolean does not observe
   cancellation) still strands the part. The receipt then says the ownership proof is lost, the part stays open, and
   the user closes it by hand. `Job.HoldGrace` (30 s) and the kill are stated in the contract text.

### Acceptance

| Case | Check |
|---|---|
| `cleanup_nine_kinds` | All nine fixtures, original and edited, close through ordinary approved cleanup on both revisions (36 closures), inside the stated hold. Other open documents keep their state. |
| `cleanup_changed_stays` | A fixture changed after creation (tooth count) is refused, naming the differing evidence. |
| `cleanup_budget_retry` | A test hook makes one stage's estimate exceed the remaining budget. The receipt says not closed and names the stage; the worker did not recycle; a second request without the hook closes the part. |
| `cleanup_release_input` | During a bevel cleanup the test driver ends the hold with **Release input** and edits the part. The part stays open, and the receipt says it changed during the job and how the hold ended. The same without an edit closes the part. |
| `cleanup_stop_now` | **Stop now** during a cleanup: the job is cancelled, the part stays open and owned, and a retry closes it. |
| `cleanup_kill_reported` | A hook stalls a native call past the hard deadline. The receipt reconciled after the kill says the ownership proof is lost and the part was left open. |

Close #21 when this merges and `cleanup_nine_kinds` has passed.

## U4. Revision evidence

1. **The 2026 revision is 34.1.1** (user, 2026-12-01). SPEC/09 already ran its acceptance there. Gear Generator moves
   its 2026 runs from 34.0.0 to 34.1.1. No new 34.0.0 qualification is made. Before U1's acceptance, confirm 34.1.1 is
   the 2026 installed on the test machine.
2. **Rows.** Through the installed path on the integrated build, record evidence in `StepRevisionQualification.Rows`:
   - `CreatePart` on 32.5.0 and 34.1.1: rerun SPEC/09's X3.4 cases and add their IDs. Gear Generator's isolated part
     builds must run on 34.1.1 without the unverified-revision override.
3. **A sub-capability for equation curves.** Rows are keyed by capability. Add `firstSaveSet.equationCurves` and
   `liveAssemblyEdit.equationCurves`, each with its own evidence rows from U2's cases. Advertise them in
   `sw_status.writeCapabilities` so a client can check before it submits. Gear Generator's transport requires them for
   its assembly tools.

## U5. The release

1. **Versions.** The bridge goes to 0.2.0: the extension API and service version 2 are visible to clients. Kit stays
   0.9.0 unless U1 changes its surface. Extension API 1 (SPEC/09 *Versioning*).
2. **What an extension builds and validates against ships with the release** (SPEC/07 row 3, SPEC/09 X2.1):
   - the `SwAgent.Extensions` reference assembly;
   - **a public verification library**, `SwAgent.Extensions.Packaging` (user, 2026-12-01: an API, not a command-line
     tool). It is a separate assembly from `SwAgent.Extensions`, which the worker loads into extension jobs and which
     should not carry zip handling. Its public surface, to be settled in review:
     ```csharp
     public static class ExtensionPackage
     {
         // The checks the tray runs before install: layout and paths, file hashes, manifest and extension API,
         // worker DLL metadata and declared job types, tool definitions.
         public static PackageReport Verify(string zipPath, VerifyOptions? options = null);

         // What the front end receives for one tool call, after the schema check and caller path translation.
         public static JsonElement PrepareArguments(PackageReport package, string tool, JsonElement arguments,
                                                    CallerKind caller);
     }

     public sealed record PackageReport(bool Accepted, string Id, string Version, int ExtensionApi, string Sha256,
         IReadOnlyList<ToolInfo> Tools, IReadOnlyList<PackageProblem> Problems);
     ```
     - **One code path.** The tray's install, `ExtensionPackageVerifier` and `ExtensionToolPayload` call this
       library, so an author's check and the tray's are the same code. The internals move out of `SwAgent.Bridge`
       with it.
     - **A refusal is data.** `Verify` returns `Accepted: false` with each problem (file, rule, message). It throws
       only for I/O faults and bad arguments.
     - **Versioning.** The surface belongs to extension API 1 (SPEC/09 *Versioning*). Any change an existing caller
       could notice raises that number, and the previous number stays supported. A shipped-API file and analyzer
       (`Microsoft.CodeAnalysis.PublicApiAnalyzers`) fail the build on an unrecorded change to the surface.
     - **Runtime.** `net10.0` if its dependencies allow, so an author can verify from Linux or WSL as well as
       Windows; otherwise `net10.0-windows`. Record which in the build.
     - Shipped as a release asset (and a NuGet package in the release, if the build already produces one), with
       its XML docs.
   - each with a SHA-256.
   Gear Generator's validation harness (`tools/extension-validation`, already C#) then references the released
   library instead of reaching `SwAgent.Bridge` internals by reflection, and its Python packager keeps calling that
   harness.
3. **Release evidence: SPEC/07 row 11 in full** (user, 2026-12-01). Its hands-on items (the clean teammate-equivalent
   machine, a real next logon, the floating-panel check) need the user, and the coordinator schedules them. Plus a row-7 case:
   an update from 0.1.4 with pending recovery data and a development-extension setting present. Data, recovery
   records and settings survive; the extension catalogue starts empty or as configured. Plus X4's install, enable,
   disable and uninstall of a fixture extension on the packaged build.
4. **Publishing waits for the user.** Promoting the tested candidate to `M0ooBot/SW-Agent-Releases` is outward-facing.
   Ask with the evidence in hand.

## U6. Hand back to Gear Generator

After U5 is published, Gear Generator pins the release (bridge and SDK assets), reruns its M1 matrix on 34.1.1 in
place of 34.0.0, and resumes M2: Session A in full,
the ring pair, the 90° bevel pair. SW-Agent's part ends with `gear_session_a` and `cleanup_nine_kinds` passed on the
release candidate. Gear Generator's own session then records the release version and digests in its `PLAN-MCP.md`
status and relinks the M0 spike doc to `main`.

## Build order

| Batch | Contents | Depends on |
|---|---|---|
| **U1** | Port `52d8981`/`09733e0`, tag, integration PR, SPEC/09 acceptance rerun | — |
| **U3a** | Shared timing primitive, cleanup instrumentation, measurement table | U1 merged |
| **U2** | Comparison rule, save set, live assembly edit, cases | U3a's timing primitive merged |
| **U3b** | Cleanup cut, deadline rule, budgeted stop | U3a reported |
| **U4** | Evidence rows and sub-capabilities | U2, U3b |
| **U5** | Release candidate, evidence, publish on the user's OK | U4 |

U2 and U3a both touch `CaptureCheckpoint`, `CompareCheckpointCopy` and `LiveStepGeometry`. U3a's timing primitive
lands first. Never more than one SolidWorks per revision at a time: four at once caused low-memory warnings in the X3
runs.

Stop and ask the user when: a check would have to be weakened to pass a gear; a release is ready to publish.

## After this spec

Before Gear Generator's M3 meets a real user assembly, a later spec takes up:
- user parts holding style or 3D splines, which refuse every live edit of their assembly;
- #7 and the virtual- and lightweight-component parts of #8 (SPEC/09 X3 requires lightweight components resolved);
- the rest of #8 (write scope, hook noise, `kit_help` for `ScriptContext`);
- #12: health in `sw_status` (rollback-lock dialog, crash and hang events) and `0x80010105` inside a job treated as a
  crash.
- what an agent does with owned untitled parts stranded by a worker loss. Today only the single first-save route
  admits them, one approval per file (`CanFirstSaveSingle`, `AgentDocuments.cs:236-239`).

## Decided with the user (2026-12-01)

1. Gear Generator's 2026 runs move to 34.1.1. No 34.0.0 qualification for the new routes (U4.1).
2. Live assembly edits read equation curves in every protected component part, the user's included (U2.9).
3. No cap on the input hold for the user's sake: the user has Esc Esc, **Release input** and **Stop now**. The deadline
   only guards against hangs and is set from measurements (U3b.2).
4. Cleanup stops cooperatively before its deadline; a hard kill leaves the part for the user (U3b.3).
5. X3.4 batch ownership adopts both checks (U1 row 3).
6. Release evidence is SPEC/07 row 11 in full (U5.3).
7. Extension authors verify packages through a public library, `SwAgent.Extensions.Packaging`, not a command-line
   tool (U5.2).
