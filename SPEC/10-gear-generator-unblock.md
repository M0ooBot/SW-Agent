# 10 — Unblock Gear Generator: one integrated line, spline-safe owned saves and assembly edits, gear cleanup, a release

**Status:** draft, revised after review r1 (`docs/reviews/2026-12-01-spec10-review-opus.md`), review r2
(`docs/reviews/2026-12-02-spec10-review-r2-opus.md`) and the user's rulings of 2026-12-01 (*Decided with the user* at
the end). Spec only, no code. All rulings are made.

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

1. **Read, in order:** [AGENTS.md](../AGENTS.md); this spec, including *Decided with the user* at the end; both reviews
   it folds (`docs/reviews/2026-12-01-spec10-review-opus.md`, `docs/reviews/2026-12-02-spec10-review-r2-opus.md`);
   SPEC/09; `docs/HANDOFF.md` sections *Build and test* and *How the user wants the work done*. Where HANDOFF differs
   (it says at most two builder subagents and "push to main any time"), AGENTS.md and this spec win: up to four
   subagents, and U1 lands through a PR. On the Gear Generator side, read `docs/PLAN-MCP.md` §1.4, §5 and the status at
   its top, `probe/results/csharp/m2/SESSION-A.md` and `probe/results/csharp/m1/LIVE-QUALIFICATION.md`
   (M0ooBot/SW-Gear-Generater, branch `codex/mcp-implementation`, cloned at `~/repos/gear-generator`).
2. **Where to work.** This spec lives on `spec/gear-unblock` (`068ed72` plus spec commits). Start
   `integration/extensions` (U1) from its head, so SPEC/10 and its reviews reach `main` with the integration PR. Do all
   branch work in git worktrees beside `~/repos/SW-Agent`. Leave alone:
   - the main clone `~/repos/SW-Agent`: it sits on a deleted branch with another session's uncommitted edits;
   - the Windows worktrees `/mnt/c/Users/M0obo/source/Gear-SWAgent-GeometryProof` (`codex/gear-artifact-proof`),
     `…-X34` (`codex/gear-created-part-scopes`) and `…-M1SDK` (`690c698`). Gear Generator's evidence ran on them.
     Ask the user before removing any.
3. **Building.** Edit in WSL. Build and test on Windows from rsync mirrors under `C:\SwAgentBuild\<branch>\`
   (exclude `bin`, `obj`, `.git`), with `C:\SwAgentBuild\check.cmd <dir>` as the merge check. Keep `C:` lean:
   delete a mirror once its branch is merged.
4. **Which bridge "the installed MCP path" means.** The user's own install is not touched until U5. Every acceptance run
   uses a Debug test bridge started from the branch's mirror as its own instance (`--instance`), as Gear Generator's
   evidence did ("isolated development host"). The approval driver for SW-Agent's own dialogs on disposable fixtures is
   `tools/approve-dev-write.ps1` / `tools/e2-dev-write-approval.py` (AGENTS.md allows it). SPEC/09's acceptance runners
   are `tools/e3-*.py` (`e3-assembly-save-set.py`, `e3_assembly_live_matrix.py`, `e3-created-part-settings.py`,
   `e3-service-grants.py`, …).
5. **How to run it.** The session coordinates and delegates code to subagents (AGENTS.md). Each batch is reviewed by a
   subagent other than its author, and the review's fixes are verified before merge. Commit and push each step. No
   agent co-author lines in commits.
6. **SolidWorks.** 2024 SP5 (32.5.0) is `C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (2)\` (also the interop source in
   `Directory.Build.props`). 2026 is `C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (3)\` (a Student edition).
   Pin its installed revision, 34.0.0, and confirm it from the live attachment on each run. One SolidWorks per
   revision at a time. Driving SolidWorks puts windows and dialogs on the user's screen and can take their typing: ask
   the user before the first live run of a session, and check they are not using that SolidWorks.
7. **Gear Generator's drivers.** They run with Windows Python and need inputs this repo does not document:
   `m2_session_a.py` takes `--status` (a fresh `sw_status` capture), `--owner-token-file`, `--grant-file` (a
   `modifies-models` grant minted with `sw_grant_service` in an owning MCP session), `--output`, `--evidence`, and the
   development extension `gear-generator-m2-dev` registered; `parts_qualification.py` takes `--package ID=FOLDER`,
   `--grant-file` and `--instance`. Before U1's `m0_replay` and `m1_replay`, get the exact invocations and the pinned
   Gear Generator commit from Gear Generator's session or the user. Gear Generator's repo is not this session's to edit;
   changes there go to its own session (U6).
8. **Ask the user before:** weakening a check to pass a gear; publishing the release; closing an issue before its
   stated acceptance has passed; removing any worktree listed in point 2.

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
- **Cleanup deadline and hold.** Study capture had 120 s already; `d2ecffb` joined owned cleanup to that arm
  (`new JobDeadlines(120_000, ...)`), and the worker uses it as the input hold (`WriteAdmission.cs:1279-1281`). The
  assembly-edit cleanup has its own 60 s (`:1284-1285`). The cleanup *preflight* runs `InspectCleanup` →
  `witness.RequireUnchanged` (content, geometry, Booleans when needed; `JobRunner.AgentDocument.cs:47-57`) under the
  30 s read deadline (`WriteAdmission.cs:1083-1084`). The act's `Recheck()` re-runs the whole preflight and requires it
  to equal the approved plan (`AgentWriteAct.cs:27-35`, `:494-499`). Geometry capture accepts exactly one visible
  solid and no sheets (`LiveStepGeometry.cs:52-54`). A save set's act deadline
  and hold is `timeoutMinutes`, 10 min by default (`:1270-1290`). A job past its hard deadline is killed
  (`JobScheduler.cs:634`), losing the ownership witness. #21 measured cleanup at about 44 s (2024 spur) and 63–71 s
  (2026 helical). Bevel timed out during backup on 32.5.0; the rest timed out in the action. The user has three ways out of a hold
(DESIGN §8.4, SPEC/05): click SolidWorks and press Esc twice, or the tray notification's **Release input**, both of
which hand input back; or **Stop now**. For a snippet, act carries on after a release (DESIGN §8.4 P6-3). The
owned-document routes deliberately do not: cleanup stops at its next `RequireHold` ("SolidWorks input was released.
Remaining artifacts were kept.", `Cleanup.cs:253-258`, called before every stage and just before `CloseDoc`), the
save set at its next `RequireHolding` (`AgentWriteAct.cs:501-506`), and `CaptureCheckpoint` likewise
(`Checkpoint.cs:97-102`). **Stop now kills the worker**: `StopNowAsync` → `KillWhenNoHoldAsync(…, TimeSpan.Zero)` →
`worker.Kill()` (`WorkerSupervisor.cs:1257-1271`), and the ownership registry is per worker process
(`AgentDocuments.cs:309-337`), so every owned artifact in that worker loses its proof.
- **One cleanup act repeats work.** `InspectCleanup` → `witness.RequireUnchanged` (content and geometry,
  `Cleanup.cs:113` → `:31`); `CaptureCheckpoint` (live content, copy content, a second live and copy read in
  `FullSupportIdentity`, `Checkpoint.cs:296-329`, a live re-read and geometry match, `:37`, `:60-72`);
  `ValidateCheckpoint` (`Cleanup.cs:156`); and `RequireUnchanged` twice more (`:165`, `:177`). That is about six
  live content reads and four geometry matches of an unchanged part. "Boolean only when the coincidence transform is
  missing or not the identity" is already the behaviour (`LiveStepGeometry.cs:85-89`).
- **Revision coverage.** `StepRevisionQualification.Rows` is keyed by capability. `CreateAssembly`,
  `LiveAssemblyEdit` and `FirstSaveSet` have evidence on 32.5.0 and 34.1.1, not 34.0.0. `CreatePart` lists 34.0.0;
  32.5.0 evidence exists in SPEC/09's X3.4 section (`c_01M8QV228GM3817EYH8Y6FB39S`, `c_01M8RV650B37DKN4SDT6NDB6TP`)
   but is not in the row. Gear Generator's 2026 runs were on 34.0.0, also the target for this execution (U4.1).
- **The SDK's verifier is internal.** `ExtensionPackageVerifier` and `ExtensionToolPayload` are `internal static` in
  `SwAgent.Bridge`. Gear Generator reaches them by reflection (`tools/extension-validation/Program.cs:23-26`).

## Goals

- One line on `main` carrying SPEC/09, the #21 fixes and one X3.4 part-creation implementation.
- A first-save set that saves parts with equation-driven splines, proves every member before writing any, and keeps
  refusing changed or unprovable geometry.
- A live assembly edit whose component parts may hold equation-driven splines.
- Cleanup of every Gear Generator fixture within its hang-guard deadline, with a receipt that says where the time went.
- Evidence for each route Gear Generator uses on each revision it runs on, and a release it can install and pin.

## Non-goals

- #20 (user-approved overrides). Its motivating case was a cleanup refusal of owned parts. For Gear Generator, U3
  and #21's fixes address that. The single approval for a set of files (X3.3) covers its approvals.
- #5 (legacy closed-part STEP on 32.5.0), #6 (guided-loft authoring), #2 (concurrent-client docs).
- #7, #8 (field report: virtual and lightweight components, write scope, hook noise), #12 (health in `sw_status`,
  raw-COM guard), and style or 3D splines in user parts: see *After this spec*.
- Any change to how a gear is built. The Session A driver and gear planning and geometry remain pinned to
  `8a2558daf2c869eec87fa159926f3ada30a1d8c8`. The development worker is pinned separately to
  `84892bed1ccbde13713d29f1fd1aee1d4e13ac5a` for its assembly-local gear-mate equations. The Python
  receipt verifier is pinned to `a2d9951a90a7574755722cc4f6c54a961f13a59e`. Only
  `jobs/assembly_service.py` and `jobs/locators.py` differ from the original runtime source.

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
3. **Keep `52d8981` reachable.** Tag it `archive/gear-created-part-scopes-52d8981`. Closing the branch then means
   deleting the remote branch only; its Windows worktree stays until Gear Generator's session releases it.
   Gear Generator's `FINDINGS-MCP-M0.md` links a file at that commit. Port the spike doc to `main` and tell Gear
   Generator's session to relink it there.
4. **Evidence links.** A test walks `StepRevisionQualification.Rows` and checks each path, and each heading anchor
   (computed as GitHub slugs it), against the tree.
5. **One PR** to `main` with the reconciliation table above in its description. It merges after: CI green; Windows
   `check.cmd` green, Host suite included; SPEC/09's installed-path acceptance rerun on 32.5.0 and 34.0.0 (X3 assembly matrix, X3.3 save set, X3.4 creation with and without the toggle, on creation and on a live
   edit, X4 to X7 lifecycle); an independent review.
6. While touching SPEC/09: its manifest example requires `"kit": ">=1.0.0"` (SPEC/09:680) and says
   `"verifiedOn": ["32.5.0", "34.0.0"]`. Make them `>=0.9.0` and `["32.5.0", "34.1.1"]`.
7. U2, U3 and U4 branch from `main` after this merge.

### Acceptance

| Case | Check |
|---|---|
| `single_x34` | One journaled-toggle implementation and one batch scope. Both lines' X3.4 tests pass against it, plus the `52d8981`-only test `A_created_part_toggle_is_replayed_after_the_scope_cannot_restore_it`. |
| `x34_live_edit` | The toggle declared on a live assembly edit is admitted. A request with two entries for one name is refused. |
| `x34_capabilities` | On a capable worker `sw_status.writeCapabilities.isolatedPartCreation.preferences` lists `swInputDimValOnCreate` (an array of names, as `52d8981` sets it and Gear Generator's `transport.py:546-551` reads it) and `.batch` is true; the live-edit routes gain the same `preferences` field (`liveAssemblyEdit.preferences` and the live part edit's). On a worker without the capabilities, `preferences` is empty, `batch` is false, and a request declaring them is refused at admission. |
| `m0_replay` | Gear Generator's M0 dimension trial reruns on the integrated build on 32.5.0 and 34.0.0 with the same outcome (one 25 mm dimension read back, the prompt restored, settings recovered after a killed worker), and Gear Generator's transport admission check passes. |
| `m1_replay` | One M1 fixture per revision (`spur_involute`) through `parts_qualification.py`: 27/27 and strict call parity as before. |
| `evidence_links` | Every `RevisionEvidence` path and anchor resolves on `main`. |

## U2. Equation-driven splines in owned saves and live assembly edits

### Reproduce first

On 32.5.0, through the installed path on the integrated build, run Gear Generator's Session A driver
(`probe/csharp/m2_session_a.py`, pinned at `8a2558daf2c869eec87fa159926f3ada30a1d8c8`). See #22's receipt. Then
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
   records each member's content SHA-256 and body count in the plan evidence, which the plan hash binds. It writes the
   full content to the change's private directory under the data root, keyed by change ID (the worker does not know the
   plan hash). This is a new preflight side effect: name it in DESIGN, and delete the file when the change is declined,
   expires or ends. A set's preflight gets its own deadline under R3's per-stage rule (which replaces U3b.2's per-job sum); its first measurement runs under U3a's
   development-only measurement deadline.
4. **The act's pre-pass**, before `Start()` and the snippet. For the set route, `Recheck()` compares everything except
   the per-member content evidence, so a changed member reaches the pre-pass and is named there, and owned-mode reads are
   not done twice. The pre-pass then, for every part member: checks its state against the plan, compares its live
   content hash with preflight's (from the checkpoint's `LiveContentSha256`, not an extra read), and runs the full
   `CaptureCheckpoint` and `ValidateCheckpoint` in the owned mode. It keeps each member's checkpoint, its
   `LiveStepGeometry` and its owned-mode content string until the set ends, and disposes them in the act's `finally`. A difference refuses the set with zero files written and every destination as
   before. The refusal names the first differing sketch and field, found with `FirstContentDifference` against the
   stored preflight content, and reports state and content differences together. Because the refusal is raised outside
   the snippet, it is a gate refusal with its own error code, `set_refused` (not `query_failed`), which Gear
   Generator's transport can match. The test hook for `set_refuse_act` fires after `Recheck()` and before the
   pre-pass.
5. **`SaveNext`** reuses the member's checkpoint, geometry and content from the pre-pass and does not re-capture them.
   The pre-`SaveAs` check, the reopened copy and the post-`SaveAs` live check all compare against the pre-pass baseline,
   so the saved file is proven equal to what the pre-pass verified, not to whatever state the snippet left. A member
   that changes after the pre-pass is caught there. Earlier members are then published, and the receipt reports a
   partial outcome. The checkpoint passes the member's witness through an accessor to the private
   `OwnedArtifact.WithCheckpointCopy` (`AgentDocuments.cs:339`, `:495`). Confirm that `Activate` (`SaveSet.cs:163`) and the
   post-save activation restore raise no notice the witness counts as a mutation.
5a. **Ending the hold or Stop now mid-set.** Release input stops the set at its next `RequireHolding`, as today:
   earlier members stay published and verified, the rest `not-saved`, still owned and cleanable, and the receipt says
   how the hold ended. Continuing without the hold is not allowed: a user edit between the pre-`SaveAs` check and
   `SaveAs` would be written to the approved path. Stop now follows U3b.4.
6. **The receipt** keeps today's per-member dispositions (`not-saved`, `saved` + `unverified`, `saved` + `verified`).
   It adds `stoppedAt` (member, stage), `difference` (`CopyMismatchMessage` form), `rebasedCurves` per member, and
   per-stage milliseconds per member (content read, capture, validation, `SaveAs`, reopened-copy verification).
7. **Time.** The set's preflight and act deadlines follow R3's per-stage hang guard. The request's `timeoutMinutes` no longer sets
   a set act's deadline.

### Contract: the live assembly edit

8. **Protected-part reads** (`AgentWriteAct.Assembly.cs:43-46`, `:88`, `:236-241`, `:398`), virtual children
   (`:292`) and `AssemblyVirtualCheckpoint.cs:79` read content with `SplineRecord.Exact`. These are live-to-live
   comparisons in one session, so Exact only adds rows to an exact equality check. It refuses nothing `Refused`
   accepts, except a part whose spline APIs fail, which then refuses by name.
9. **Whose parts.** Exact applies to every protected component part, the user's included (user, 2026-12-01). The
   calls are read-only spline queries. Style and 3D splines keep refusing the edit, as today.
10. **Stable under rebuild.** The edit allows unprotected child regeneration (`AgentWriteAct.Assembly.cs:50`). The
    measurement on both revisions found that a full-depth `ForceRebuild3(false)` moves a full-support equation curve's
    raw range (the zero-origin effect of #21), so the `:398` comparison falsely refused an unchanged gear. R1 settles
    this: such ranges compare as one canonical value.
11. **Equation-curve capabilities** (`firstSaveSet.equationCurves`, `liveAssemblyEdit.equationCurves`, U4.3) are
    advertised in `writeCapabilities` as part of U2. U4 adds their evidence rows.

### Acceptance

Installed MCP path, on 32.5.0 and 34.0.0.

| Case | Check |
|---|---|
| `set_spline_parts` | New fixture in `AgentAcceptanceFixture.SaveSet`: an untitled layout part and two untitled parts with equation-driven involutes (one spur, one helical), made through isolated creation. One set, one tray review. All three saved and verified; `rebasedCurves` counted on the reopened copies. |
| `set_symmetric_body` | A 25-tooth spur whose coincidence transform comes back rotated or not at all saves and verifies through the Boolean proof. |
| `set_refuse_two_bodies` | A two-body owned part is refused at preflight, naming the body count: geometry capture accepts one solid (`LiveStepGeometry.cs:52-54`). No tray review, no file. Multi-body support is out of scope. |
| `set_refuse_style_spline` | A member with a style 2D spline, and another with a 3D sketch spline, are refused at preflight. No tray review, no file. |
| `set_refuse_act` | After approval, a test hook changes the second member's curve equation (its text or range). Zero files written, every destination as before. The refusal names that member, the sketch and the `equation` field. The control-point and knot comparison is covered as a unit test on content strings (`CheckpointCopyDiagnosticsTests`). |
| `set_refuse_dimension` | The same with a changed dimension, and with a changed relation: refused, zero files. |
| `set_refuse_substituted` | A document with the approved title but a different model: refused, zero files. |
| `set_partial_reported` | A test hook changes the third member after two are published. Two `saved` + `verified`, one `not-saved`; `stoppedAt` names the stage. |
| `set_worker_killed` | The worker is killed mid-set. The reconciled receipt reports partial, names every file's disposition, and says that the unsaved members' ownership is lost (neither the set route nor cleanup will take them). |
| `set_release_input` | Release input between members: earlier members `saved` + `verified`, the rest `not-saved`; the receipt names how the hold ended; approved cleanup then closes the unsaved members. |
| `edit_rebuild_stable` | Per R1, on both revisions: each gear's canonical Exact content is equal before and after the assembly's full-depth and top-only rebuilds and the turn test's drive. |
| `set_refused_members_cleanable` | After both `set_refuse_act` and `set_partial_reported`, approved cleanup closes any untouched unsaved members. The edited gear remains open and unsaved. |
| `set_bevel_pair` | A 20- and a 35-tooth bevel gear in one set: saved and verified. Per-stage times are recorded against their R3 stage allowances; three consecutive runs on 32.5.0 (R3). |
| `set_assembly_only` | After the parts are saved, an assembly over them is saved in its own set (Session A step 8). |
| `edit_with_spline_components` | An assembly of a layout and two saved gear parts. An `assembly.edit` adds a gear mate and runs the restoring scope (`expectNoNetChange`): passes. The same with a component holding a style spline: refused, naming the part and sketch. |
| `gear_session_a` | Gear Generator's pinned Session A driver and assembly worker complete steps 4 to 8 on both revisions: three parts saved, assembly built, gears placed, gear mate with its turn test, assembly saved. |

Close #22 when this merges and `gear_session_a` has passed on both revisions.

## U3. Bevel and crown cleanup, deadlines and the ways out (#21 remainder)

### Measure first (U3a)

1. Add one per-stage timing primitive, shared with U2's receipts and landed first. Use it in the cleanup receipt by
   **call site**, not only by stage: each `RequireUnchanged`, each content read inside `CaptureCheckpoint` and
   `FullSupportIdentity`, `ValidateCheckpoint`, the save-copy, the reopen, each coincidence attempt, each directed
   difference and the intersection, the close and the verify-closed. Record them on success, on refusal, and in the
   partial receipt. Time the cleanup **preflight** (`InspectCleanup`, which runs the full unchanged proof under the 30 s
   read deadline today) the same way. Record each owned artifact's creation-time capture cost (content and geometry
   in the witness's `Track`, `AgentDocuments.cs:383-435`).
2. Run cleanup for all nine fixtures, original and edited, on both revisions, with a measurement deadline of 10 min.
   That deadline is a development-build setting only (Debug configuration, or an environment override compiled out of
   Release), so it cannot ship. Commit the table to `docs/spikes/10-gear-cleanup-timing.md`.
3. **Stop and report** the table before choosing the fix.

### Contract (U3b)

1. **Cut repeated work.** Each removed read or match names the check that already decides it: the same update stamp,
   no change notices since the last read, the same job. No check is weakened. The cleanup preflight may check change
   notices and content and leave geometry to the act's `RequireUnchanged`.
2. **The deadline is a hang guard, not a cap on the user's input** (user, 2026-12-01). The user can end a hold at any
   time, so the hold lasts as long as the act and is not capped for the user's sake. One rule for every owned-document
   route: cleanup (its preflight included) and the save set (preflight and act).
   - *Replaced by R3 (2026-12-04): the guard is per stage and restarts at each stage boundary. This bullet records the
     first design, which was built.* The deadline exists only to end a job that has stopped making progress (a hung native call). It is per job, from
     the artifacts' own measured cost: each owned artifact records its creation-time capture cost; the preflight reports
     the sum for the job's members; the bridge sets the deadline to a stated multiple of that sum plus a fixed overhead,
     under a ceiling that serves only as the hang guard. U3a's fixtures calibrate the multiple and confirm it bounds the
     slowest kind. A larger part or slower machine then gets a larger budget instead of a cooperative stop on every
     retry.
   - Only the owned-cleanup arm of `d2ecffb`'s 120 s goes. Study capture keeps its arm. Say whether the assembly-edit
     cleanup's 60 s follows the same rule.
   - The worker's budget and input hold run on the worker's stopwatch, which does not see time a SolidWorks dialog
     held the call; the bridge pauses its deadline for a dialog and adds `Job.HoldGrace` (30 s) after it
     (`Job.cs:144-145`, `:390-402`; `WorkerSupervisor.cs:1251-1253`). The worker's budget and hold use the bridge's
     adjusted deadline, so a dialog does not make the worker stop early.
   - The tray notification shows the ways out and the time left (DESIGN §8.4). Check that it does so for cleanup and
     save-set acts.
   - The cut of Contract 1 still lands. Shorter holds are better even when they are not capped.
3. **Stop before the deadline** (user, 2026-12-01). Before each expensive stage (save-copy, reopen, content read, each
   Boolean), cleanup compares the current stage's remaining allowance (R3) with that stage's measured estimate. If the budget is short, it stops
   cooperatively: the part stays open and unchanged, the backup is complete and named or absent, and the summary says
   "not closed" with the stage. The worker survives, and so does the witness, so a repeated `sw_cleanup_change` can
   succeed. A hard kill (the native Boolean does not observe cancellation) loses the ownership proof of **every** owned
   artifact in that worker, of every session, not only the target. The reconciled receipt lists each such artifact and
   says it stays open for the user to close.
4. **The ways out during an owned-document act.**
   - **Release input** (or Esc Esc) stops cleanup at its next `RequireHold`, as today: the part stays open and
     unchanged, the witness intact, and a later `sw_cleanup_change` can close it. Continuing without the hold is not
     allowed: `CloseDoc` discards unsaved changes without prompting, so a user edit in the last window would be lost.
     Record this deviation from DESIGN §8.4 P6-3 in §8.4.
   - **Stop now: a cooperative stop by default, with a force stop kept** (user, 2026-12-02).
     - **Stop now** (default) for cleanup and save-set acts sends a cooperative cancel first (every
       `RequireHold`/`RequireHolding` already calls `cancel.ThrowIfCancellationRequested()`). It kills the worker only
       if the job has not ended within a short wait, as `EndJobBeforeShutdownAsync` already does with `StopJobWait`
       (`WorkerSupervisor.cs:1349-1383`). The worker and its ownership records survive, so the agent can still clean up
       or save the parts.
     - **Force stop** stays available: today's immediate kill. While a Stop now is waiting, the tray notification shows
       "Stopping…" with a **Force stop** button, and the tray menu offers Force stop during any act. Its confirmation
       says what it costs: agent-created parts in SolidWorks stay open and become the user's to close. The reconciled
       receipt lists every owned artifact whose proof was lost.
     - Other routes keep Stop now's present meaning (an immediate kill) unless the job observes cancellation; say so per
       route.
     - Record the change to Stop now's meaning, and the new Force stop, in SPEC/05 and DESIGN §8.4 and §12.9. The tray
       states are captured as screenshots at 96 and 144 DPI and reviewed, as SPEC/09 X7 did for its window.

### Acceptance

| Case | Check |
|---|---|
| `cleanup_nine_kinds` | All nine fixtures, original and edited, close through ordinary approved cleanup on both revisions (36 closures), within the hang-guard deadline and with no cooperative stop. Other open documents keep their state. |
| `cleanup_changed_stays` | A fixture changed after creation (tooth count) is refused, naming the differing evidence. |
| `cleanup_budget_retry` | A test hook makes one stage's estimate exceed its remaining stage allowance (R3). The receipt says not closed and names the stage; the worker did not recycle; a second request without the hook closes the part. |
| `cleanup_preflight_bevel` | The cleanup preflight of the 35-tooth bevel and the 55-tooth crown passes on both revisions within its deadline. |
| `cleanup_release_input` | During a bevel cleanup the test driver ends the hold with **Release input**. The receipt says not closed (input released) and names the stage; the witness is intact; a retry closes the part. The same with an edit after the release: the retry refuses, naming the change. |
| `cleanup_stop_now` | **Stop now** during a cleanup: the job is cancelled cooperatively, the worker survives, the part stays open and owned, and a retry closes it. |
| `cleanup_stop_timeout` | **Stop now** while a hook keeps a native call from returning: after the short wait the worker is killed, and the receipt lists every owned artifact whose proof was lost. |
| `cleanup_force_stop` | **Force stop** during a cleanup, from the notification while stopping and from the tray menu: the confirmation names the cost, the worker is killed at once, and the receipt lists every owned artifact whose proof was lost. |
| `set_stop_now` | **Stop now** between members of a save set: earlier members `saved` + `verified`, the rest `not-saved`, still owned, and cleanup then closes them. |
| `cleanup_kill_reported` | With two owned parts open, a hook stalls a native call in one part's cleanup past its stage allowance (R3). The receipt reconciled after the kill lists both parts as having lost their ownership proof and left open. |

Close #21 when this merges and `cleanup_nine_kinds` has passed.

## U4. Revision evidence

1. **Use the installed 2026 revision, 34.0.0** (user, 2026-12-02). Keep SPEC/09's historical 34.1.1 evidence and
   record new evidence under the revision reported by the attached worker.
2. **Rows.** Through the installed path on the integrated build, record evidence in `StepRevisionQualification.Rows`:
   - `CreatePart` on 32.5.0 and 34.0.0: rerun SPEC/09's X3.4 cases and add their IDs. Gear Generator's isolated part
     builds must run on 34.0.0 without the unverified-revision override.
3. **A sub-capability for equation curves.** Rows are keyed by capability. Add `firstSaveSet.equationCurves` and
   `liveAssemblyEdit.equationCurves`, each with its own evidence rows from U2's cases. They are advertised in
   `sw_status.writeCapabilities` from U2 on, so a client can check before it submits. Gear Generator's session will
   require them in its transport for the assembly tools (U6).

## U5. The release

1. **Versions.** The bridge goes to 0.2.0: the extension API and service version 2 are visible to clients. Kit stays
   0.9.0 unless U1 changes its surface. Extension API 1 (SPEC/09 *Versioning*).
2. **What an extension builds and validates against ships with the release** (SPEC/07 row 3, SPEC/09 X2.1):
   - the `SwAgent.Extensions` reference assembly;
   - **a public verification library**, `SwAgent.Extensions.Packaging` (user, 2026-12-01: an API, not a command-line
     tool). It is a separate assembly from `SwAgent.Extensions`, which the worker loads into extension jobs and which
     should not carry zip handling. Its public surface, to be settled in review, must cover what Gear Generator's
     harness (`tools/extension-validation/Program.cs`) does today: verify into a chosen folder, read the manifest and
     tool list, launch the packaged front end from the extracted tree, and translate arguments for a WSL caller.
     ```csharp
     public static class ExtensionPackage
     {
         // The checks the tray runs before install: layout and paths, file hashes, manifest and extension API,
         // worker DLL metadata and declared job types, tool definitions, and with options the release binding
         // and the prefix clash with installed extensions.
         public static PackageReport Verify(string zipPath, VerifyOptions options);

         // What the front end receives for one tool call: the schema check, then the caller's path translation.
         // A rejection is a typed result naming the schema or path problem, not an exception.
         public static ArgumentsResult PrepareArguments(PackageReport package, string tool, JsonElement arguments,
                                                        CallerInfo caller);
     }

     public sealed record VerifyOptions(string ExtractTo, ReleaseBinding? Release = null,
         IReadOnlyCollection<InstalledPackage>? Installed = null, int? ExtensionApi = null);

     public sealed record PackageReport(bool Accepted, string Id, string Version, int ExtensionApi, string Sha256,
         string ExtractedRoot, IReadOnlyList<string> FrontEndCommand, IReadOnlyList<ToolInfo> Tools,
         IReadOnlyList<PackageProblem> Problems);
     ```
     - **One code path.** The tray's install calls this library with the release binding (asset digest, size, owner,
       file name), the installed set and the current API; `ExtensionPackageVerifier` and `ExtensionToolPayload`
       become thin callers or go. An author's check and the tray's are the same code.
     - **What moves out of the bridge.** Split the zip-safety helpers (`VerifierLimits`, `PackagePath`, `Extract`,
       `ExtractedFiles`, `Sha256File`) out of `Bridge/Knowledge/PackageVerifier.cs`, leaving the SW-Macro-Database
       verifier and its Sqlite dependency in the bridge. Move `SemanticVersion`, the extension-API constants and
       validation from `Bridge/Mcp/ExtensionJobs.cs` (`CurrentExtensionApi`, `Compatibility`, `ValidEntry`), and the
       argument schema check (JsonSchema.Net) and path translation. Keep job running in the bridge.
     - **The framework list is the worker's, not the caller's.** `WorkerLibraryFiles.ReadFrameworkNames` reads the
       host process's deps file, so an author's check and the tray's can disagree. Generate the shared-assembly list at
       build time from the worker's runtime (net10.0-windows: NETCore plus WindowsDesktop), embed it, and stop reading
       the host's. A test verifies one zip under the tray and under a framework-dependent net10.0 console, with
       identical results.
     - **A refusal is data.** `Verify` returns `Accepted: false` with the problems found before the first check that
       cannot continue (extraction or manifest parsing stop the rest). It throws only for I/O faults and bad
       arguments.
     - **Versioning.** The library has its own SemVer, as Kit does, starting at 1.0.0. Its public surface is guarded by
       a shipped-API file and `Microsoft.CodeAnalysis.PublicApiAnalyzers`. It reports the extension-API numbers it
       verifies (`SupportedExtensionApis`). A change to its C# surface does not raise the extension API, which stays what
       SPEC/09 *Versioning* defines (what an extension notices at run time). Add the library to SPEC/09 *Versioning*.
       Core types on the public surface (`CallerInfo`) make `SwAgent.Core.dll` a shipped dependency: list them in the
       shipped-API file too, or wrap them.
     - **Runtime.** `net10.0`: Core is already `net10.0`, and JsonSchema.Net and System.Reflection.Metadata are
       portable once the zip helpers are split from the knowledge verifier. An author can then verify from Linux or WSL.
     - Shipped as a release asset (and a NuGet package in the release, if the build already produces one), with
       its XML docs.
   - each with a SHA-256.
   Gear Generator's validation harness (`tools/extension-validation`, already C#) then references the released
   library instead of reaching `SwAgent.Bridge` internals by reflection, and its Python packager keeps calling that
   harness. Acceptance `library_gear_harness`: the harness's logic, rewritten against the library in a test in this
   repo, passes on Windows and from WSL against Gear Generator's 0.4.0 preview package.
3. **Release evidence: SPEC/07 row 11 in full** (user, 2026-12-01). Its hands-on items (the clean teammate-equivalent
   machine, a real next logon, the floating-panel check) need the user, and the coordinator schedules them. Plus a row-7 case:
   an update from 0.1.4 with pending recovery data and a development-extension setting present. Data, recovery
   records and settings survive; the extension catalogue starts empty or as configured. Plus X4's install, enable,
   disable and uninstall of a fixture extension on the packaged build.
4. **Publishing waits for the user.** Promoting the tested candidate to `M0ooBot/SW-Agent-Releases` is outward-facing.
   Ask with the evidence in hand.

## U6. Hand back to Gear Generator

After U5 is published, Gear Generator pins the release (bridge and SDK assets), reruns its M1 matrix on 34.0.0,
and resumes M2: Session A in full,
the ring pair, the 90° bevel pair. SW-Agent's part ends with `gear_session_a` and `cleanup_nine_kinds` passed on the
release candidate. Gear Generator's own session then: records the release version and digests in its `PLAN-MCP.md`
status; relinks the M0 spike doc to `main`; moves its validation harness onto `SwAgent.Extensions.Packaging`; makes its
transport require the `equationCurves` capabilities for the assembly tools; and releases the Windows worktrees named in
*For the executing session*.

## Build order

| Batch | Contents | Depends on |
|---|---|---|
| **U1** | Port `52d8981`/`09733e0`, tag, integration PR, SPEC/09 acceptance rerun | — |
| **U3a** | Shared timing primitive, cleanup instrumentation, measurement table | U1 merged |
| **U2** | Comparison rule, save set, live assembly edit, cases | U3a's timing primitive merged |
| **U3b** | Cleanup cut, deadline rule, budgeted stop | U3a reported |
| **U5.2** | `SwAgent.Extensions.Packaging`, the tray moved onto it, `library_gear_harness` | U1 merged; runs beside U2 and U3 |
| **U4** | Evidence rows for the routes and the `equationCurves` capabilities (advertised in U2) | U2, U3b |
| **U5** | Release candidate, evidence, publish on the user's OK | U4, U5.2 |

U2 and U3a both touch `CaptureCheckpoint`, `CompareCheckpointCopy` and `LiveStepGeometry`. U3a's timing primitive
lands first. Never more than one SolidWorks per revision at a time: four at once caused low-memory warnings in the X3
runs.

Stop and ask the user when: a check would have to be weakened to pass a gear; a release is ready to publish; an equation
curve's range moves in a way R1's canonical value does not cover; the short Stop now wait proves too short for a stage that cannot observe cancellation.

## Review follow-ups (2026-12-04)

A review of the build at `main` `e9c96eb` and PR #42 `7f2c6ef` found the merged work (U1, U3a, U3b, U5.2) sound and
U2 close but not done. The report is [docs/reviews/2026-12-04-spec10-build-review.md](../docs/reviews/2026-12-04-spec10-build-review.md).
The user ruled R1–R3 on 2026-12-04. R1–R3 and F1–F11 are part of SPEC/10's acceptance: #22 closes and U5 builds its
release candidate only after they pass. Line numbers are at `7f2c6ef`.

### R1. One canonical value for a full-support curve range (replaces U2.10's "stop")

**What was found.** After a full-depth `ForceRebuild3(false)` of a reopened assembly, the wheel's equation curves report
their native range as `[k0, kN]` where they reported `[0, kN−k0]` before (on both revisions, to the bit, in four
archived turn journals). Equation text, sketch end points, control-point hash and knot hash are unchanged, and the
interval length is bit-equal. This is #21's zero-origin pattern: SolidWorks reports a part loaded from disk in
zero-origin form, and a full regeneration restores the absolute support. The pinion does not move because its first knot
is 0. Today the live assembly edit then refuses an unchanged gear at `AgentWriteAct.Assembly.cs:398-401` ("changed the
protected document 'W.sldprt'"). It fails safe, but falsely.

**Contract.** In every live-to-live Exact comparison (the save set's check points and the live assembly edit's
protected-part reads), an equation-driven curve whose reported range spans its whole clamped knot support records that
range as one canonical full-support value, whether SolidWorks reported `[0, kN−k0]` or `[k0, kN]`. Use the clamped-knot
test that `LivePartStructure.FullSupportOrigin` already applies to reopened copies (`LivePartStructure.cs:489`). Share the
code; do not write a second test. This changes how live reads are made:
- **Every Exact read calls `FullSupportOrigin`.** That includes live-to-live reads (`ReadProtectedPart`, the save-set
  content hash). It needs the curve's evaluated end points, which today come from `Trace(...)` only when evidence is
  collected for the checkpoint copy (`:355-361`). Live reads therefore gain two `Evaluate2` calls per curve, at the
  reported start and end.
- **Both forms write the knot values `(k0, kN)`**, so they produce identical bits. Today only the zero-origin reading is
  rebased, and an absolute reading stays raw through `Number()`'s 12-decimal rounding (`:667-669`), where two values one
  ulp apart can round differently. Add this as a mode of `FullSupportOrigin`.
- **The canonical value goes into the row itself.** Live and stored contents are compared as SHA-256 hashes and strings
  (`AgentFirstSaveSet.cs:88`, `AgentWriteAct.Assembly.cs:399`), so substituting at comparison time would not work. Rows,
  content hashes and plan evidence all carry the canonical row.
- **Remove the "the live reading is never rewritten" invariant** (`:358`, `:564-566`). `rebasedCurves` still counts only
  the reopened copy.
- **Tilted sketch planes.** Keep the reported range raw in live Exact rows when the sketch's model-to-sketch
  transform is nonidentity. This includes the bevel's heel and toe sections. For a reopened owned copy, retain
  the existing zero-origin rule with its endpoint checks and the independent native length and 33-sample proof
  (user ruling, 2026-12-04).
- **Calibrate after R1.** The extra calls add read time, so R3's calibration is measured after R1 lands. Every other field is compared exactly as now: equation text, sketch end points,
control points, knots. A range that does not span the full support is compared raw, so a real trim is still caught. When
`k0 = 0` the two forms are the same value. This is exact equality on a canonical value, not a tolerance. Exact equality
stays enforced everywhere else (user, 2026-12-04).

**The refusal names the difference.** The live assembly edit's protected-part refusal names the part, sketch and field,
using the existing `FirstContentDifference(..., includeSketchName: true)`.

**Tests.** Keep `LivePartStructureTests.cs:223` as the trim-refuses case; its knots start at 0, so it still holds. Its
fake curve must now support `Evaluate2`. Add unit cases:
- zero-origin and absolute full-support ranges compare equal;
- a trimmed range that differs still refuses;
- a changed knot vector or equation text still refuses;
- `k0 = 0` is unchanged.

Before any native run, check which fields the four archived turn journals hold. If they hold whole content rows, replay
them offline through the new comparison: the wheel compares equal, and a hand-edited copy with a moved trim does not. If
they hold only range bits (the Debug recorder at `LivePartStructure.cs:603-651`), the offline replay checks
canonicalisation on those bits, and the native rerun covers the rest.

**Acceptance.** `edit_rebuild_stable` on 32.5.0 and 34.0.0: each gear's canonical Exact content is equal before and
after the assembly's `ForceRebuild3(false)`, after its top-only rebuild, and after the turn test's drive. Then a live
assembly edit that triggers a full-depth rebuild passes. `edit_with_spline_components` (F3) runs on this build.

### R2. A refused set keeps the edited gear open (confirms decision 9)

The decision recorded on 2026-12-04 stands. In plain terms: after a save set is refused because a member changed after
SW-Agent made it, cleanup closes the members nobody touched. It does not discard the changed one, because that change
may be the user's work; it leaves that part open and unsaved for the user. Add if it is missing: the cleanup receipt
names each retained member, says what changed (sketch and field, as in R1), and says it is left open for the user to save
or close. `set_refused_members_cleanable` checks that text.

### R3. The hang guard runs per stage (replaces U3b.2's single per-job sum and its 600 s job ceiling)

**What was found.** `OwnedDocumentBudget` (`WriteAdmission.OwnedBudget.cs:10-41`) prices a whole job as 16 × summed
capture cost + 30 s, clamped to 600 s. It was calibrated on cleanup and is applied unchanged to save sets. On 32.5.0 the
20/35 bevel set's formula gave 682–701 s, so the 600 s ceiling applied. One run was killed at 600.3 s, losing ownership of
every owned part in the worker. The other finished at 569.7 s. A cleanup of several heavy 32.5.0 gears backs up every
part before closing any (`AgentDocuments.Cleanup.cs:186` vs `:295`), so it hits the same ceiling on every retry. Decision 3 makes the
deadline a hang guard only; a guard that kills work that is still progressing breaks that ruling.

**Contract.**
1. **Allowance per stage.** Each per-member stage (capture or backup, save, verify, close) gets its own allowance:
   multiple × that member's measured capture cost + overhead, capped at a per-stage ceiling of 600 s. The bridge and the
   worker use the same rule.
2. **Job-wide stages** get their own allowance: multiple × the sum of member costs + overhead, capped at the per-stage
   ceiling. These are the act's `Recheck()`, the workspace-integrity passes, the pre-pass, the snippet, writing the
   manifest, and the acting and verifying boundaries. `JobDeadlines.ComputeMs` is the sum of every allowance, and must
   stay positive (`Messages.cs:192`).
3. **Unmeasured members.** A member with no measured cost gets the per-stage ceiling, in the bridge and the worker alike.
   Today the worker counts it as 0 inside the preflight's scope sum (`src/SwAgent.Host/Jobs/AgentFirstSaveSet.cs:128-129`;
   for cleanup, `AgentDocuments.Cleanup.cs:64-65`). Fix both. The development measurement mode (`measureOwnedDocuments`,
   a flat 600 s at `OwnedBudget.cs:25-26`) also becomes per stage.
4. **The deadline is a no-progress guard.** Once a stage's start row is written to the timing journal, the worker sends a
   new `StageMessage(jobId, memberRef, stage, seq)`.
   - The bridge works out the allowance from its own `_ownedCaptures` record; it never takes the allowance from the
     worker.
   - The bridge restarts the deadline the way `Job.HasStagedDeadline` already does for snippet routes (`Job.cs:327-339`,
     `:490-508`).
   - The bridge refuses any `(member, stage)` the plan does not list. That refusal bounds the job's total; a job has no
     fixed total ceiling.
   - `JobClockMessage` carries the stage deadline. `CleanupStageBudget` (`CleanupStageBudget.cs:19-48`) waits for the
     refreshed clock before it checks, so a stage boundary never triggers a cooperative stop.
   - The input hold and the tray countdown follow the bridge clock's stage deadline. Today the hold is sized as
     `ComputeMs − elapsed` (`JobRunner.AgentWrites.cs:144-145`).
5. **Separate multiples.** Calibrate the save-set multiple separately from cleanup, from per-stage save-set measurements
   on both revisions, the bevel pair included. Choose it so the slowest measured stage uses at most half its allowance.
   Keep cleanup's 16× unless its per-stage data says otherwise. Record both calibrations in
   `docs/spikes/10-gear-cleanup-timing.md`. If any stage measures more than 300 s, stop and ask before raising the
   ceiling: the half-allowance rule cannot hold under the 600 s cap.
6. **Cooperative stop.** The cooperative budget stop (U3b.3) checks the current stage's allowance.
7. **Interface.** `sw_status` and the receipts report the stage allowance in place of one job deadline.

**Acceptance.**
- `set_bevel_pair` on 32.5.0: three consecutive runs, each saved and verified, none stopped or killed, with per-stage
  times recorded against their allowances. One run on 34.0.0.
- `cleanup_many_heavy` on 32.5.0: one cleanup of four bevel and crown parts finishes. Its total time may exceed 600 s.
- `stage_hang_killed`: a Debug hook stalls one stage. The worker is stopped at that stage's allowance, and the receipt
  lists every artifact whose ownership proof was lost.

### Fixes from the review

- **F1. Advertise the live assembly flag.** The worker never advertises `liveAssemblyEdit.equationCurves`
  (`src/SwAgent.Host/Program.cs:127` lists only `FirstSaveSetEquationCurves`). Add it. Add a test of the worker's real
  capability list; today's tests use synthetic snapshots (`WriteAdmissionTests.cs:830-853`). Each flag turns true only
  when its evidence row exists (U4.3).
- **F2. Evidence rows (U4.2, U4.3).** In `StepRevisionQualification.Rows`:
  - move the spline save-set receipts on 32.5.0 and 34.0.0 into `firstSaveSet.equationCurves`, which today has
    `new(false, [], [])` while the receipts sit in the ordinary `FirstSaveSet` row;
  - fill `liveAssemblyEdit.equationCurves` from `edit_with_spline_components` and `edit_rebuild_stable`;
  - add the integrated 34.0.0 `CreatePart` change IDs;
  - add `CreateAssembly`, `LiveAssemblyEdit` and `FirstSaveSet` 34.0.0 rows from U1's reruns
    (`docs/spikes/10-extension-integration.md`).

  With these rows in place, `sw_status` on 34.0.0 no longer reports `unverified-revision` for Session A's routes.
- **F3. Native runs still owed.** On 32.5.0 and 34.0.0 unless one revision is named:
  - `edit_with_spline_components`: the positive gear-mate edit on a build with the Exact reads. Every receipt so far
    predates `44ba3fa`.
  - `set_stop_now` on its own: Stop now ends the set within the wait, with no Force stop. Every run so far went on to
    Force stop (`tools/e3-gear-spline-save-set.py:437`).
  - `set_assembly_only`.
  - `set_release_input` and `set_worker_killed` on 34.0.0.
  - `cleanup_release_input`, `cleanup_stop_now`, `cleanup_stop_timeout` and `cleanup_force_stop` on 32.5.0.
  - `set_symmetric_body` standalone, with the transform recorded.
  - `gear_session_a`.
- **F4. A kill during an owned preflight names what it lost.** Owned cleanup and save-set preflights are submitted as
  plain jobs (`WriteAdmission.cs:1099-1101`). Reconciliation runs only after an act (`WriteAdmission.cs:2085`). Tray Stop now during preflight is an immediate kill (`WorkerSupervisor.cs:1405-1413`).
  Give these preflights the owned-act stop mode: Stop now is cooperative, and any kill (Stop now timeout, Force stop,
  stage allowance) reconciles from the preflight inventory and names every artifact.
  Acceptance: `cleanup_preflight_stop` and `set_preflight_stop`.
- **F5. Release input during checkpoint capture.** Release input or Esc Esc during checkpoint capture throws a plain error
  (`AgentDocuments.Checkpoint.cs:121-125`, `AgentDocuments.AssemblyCheckpoint.cs:92`). The cleanup's handler does not catch it
  (`AgentDocuments.Cleanup.cs:149-150`), so the receipt says `preflight_failed` with no stage. Return the same structured stop as
  `RequireHold` elsewhere, with the stage and "input released". Acceptance: `cleanup_release_during_backup`.
- **F6. Receipt wording.**
  - A budget stop during an approved act reports the act's stage, not `preflight_failed`.
  - Release input on a save set is not reported as `query_failed`.
  - The live mismatch message (`AgentDocuments.Checkpoint.cs:287`) names the live document, not "the reopened native
    checkpoint".
  - Check that a transient SolidWorks busy error before the snippet (`AgentWriteAct.SaveSet.cs:665-675`) is not mapped
    to `set_refused`.
- **F7. Stop-control UI** (AGENTS.md's pixel standard). Recapture all screenshots in
  `docs/assets/spec10-owned-stop/` at 96 and 144 DPI. Fix the following:
  - render each DPI natively; the 144 DPI menu is an upscale today (`OwnedStopRenderTests.cs:138-152`);
  - show the real tray menu, not a synthetic one;
  - include window chrome;
  - fix the orphaned "input." line;
  - the **Stopping…** state says what it is waiting for and that SW-Agent will stop the worker by itself after the stop
    wait;
  - the hold countdown names the current stage and says what happens when it reaches zero.

  Click the buttons through the approval driver, not from code.
- **F8. Missing tests.** At unit or fake-worker level, cover:
  - the `preferenceUnrestored` report (`AgentWriteAct.cs:481-486`);
  - the batch-ownership refusals (`:496-499`);
  - save-set private content deleted on decline, expiry and completion;
  - the mapping to `set_refused`;
  - `Recheck()` ignoring stamp and dirty changes for parts only;
  - the accessor refusing a foreign owner;
  - a pre-pass refusal leaving every destination untouched.
- **F9. PR hygiene.**
  - Close #29 and #34–#41 as superseded by #42.
  - Split #42 into a product PR and an evidence PR.
  - Each PR description lists failed, skipped and single-revision runs: the 32.5.0 bevel kill, #33's 34.0.0-only stop
    cases, and the Debug edit fixture.
  - Add a comment to closed #21 citing the 36/36 cleanup evidence.
  - Merge this branch (`spec/10-review-followups`) into the U2 line before splitting.
- **F10. Harness.**
  - Move the seeded turn and rebuild study, the saved-pair fixture and its launcher, and the offline adjudication tooling
    to an archive tag, as U1 did for `52d8981`.
  - Keep the style-spline acceptance fixture, a slim population journal and the acceptance runners.
  - Move Debug-only hooks out of production files into Debug-only partial files: the thread-static range recorders in
    `LivePartStructure` and the magic-string hooks at `AgentWriteAct.cs:447`.
- **F11. Docs.** `docs/DESIGN.md` records that live assembly edits read equation curves in user parts (decision 2), the
  canonical full-support range (R1), and the per-stage hang guard (R3).

## After this spec

Before Gear Generator's M3 meets a real user assembly, a later spec takes up:
- user parts holding style or 3D splines, which refuse every live edit of their assembly;
- live part edits of a part with equation-driven splines: the bevel's "Heel Section Sketch" refuses today
  (`docs/spikes/10-owned-stop.md:27`), so Gear Generator cannot live-edit its own bevel;
- #7 and the virtual- and lightweight-component parts of #8 (SPEC/09 X3 requires lightweight components resolved);
- the rest of #8 (write scope, hook noise, `kit_help` for `ScriptContext`);
- #12: health in `sw_status` (rollback-lock dialog, crash and hang events) and `0x80010105` inside a job treated as a
  crash.
- what an agent does with owned untitled parts stranded by a worker loss. Today only the single first-save route
  admits them, one approval per file (`CanFirstSaveSingle`, `AgentDocuments.cs:236-239`), and it also reads with
  `Refused` (`AgentWriteAct.cs:64-71`, `AgentWriteAct.Files.cs:317`, `:453`), so a stranded gear cannot be saved there
  either.

## Decided with the user

1. The 2026 target was originally 34.1.1. On 2026-12-02 the user requested the installed 34.0.0 for qualification (U4.1).
2. Live assembly edits read equation curves in every protected component part, the user's included (U2.9).
3. No cap on the input hold for the user's sake: the user has Esc Esc, **Release input** and **Stop now**. The deadline
   only guards against hangs and is set from measurements (U3b.2, replaced by R3's per-stage guard). Release input stops an owned-document act at its
   next check rather than letting it run on (U3b.4; this matches the code and is the safe reading).
4. Cleanup stops cooperatively before its deadline; a hard kill leaves the parts for the user (U3b.3).
5. X3.4 batch ownership adopts both checks (U1 row 3).
6. Release evidence is SPEC/07 row 11 in full (U5.3).
7. Extension authors verify packages through a public library, `SwAgent.Extensions.Packaging`, not a command-line
   tool (U5.2).
8. Stop now during cleanup or a save set is a cooperative stop that kills only after a short wait; an immediate
   **Force stop** stays available, with its cost stated (U3b.4; 2026-12-02).
9. **Close untouched members and retain the edited gear** (2026-12-04). After both the pre-pass refusal
   (`set_refuse_act`) and a partial save-set refusal (`set_partial_reported`), use approved owner cleanup to close
   any untouched unsaved members. Leave the deliberately edited gear open and unsaved. Confirmed by the user in review
   (R2).
10. Full-support equation-curve ranges compare as one canonical value; exact equality stays enforced otherwise (R1;
    2026-12-04).
11. The hang guard runs per stage and restarts at each stage boundary; no fixed job ceiling (R3; 2026-12-04).
12. Tilted sketch planes keep their raw live ranges. A reopened owned copy retains the existing checked-copy
    rule (R1; 2026-12-04).
