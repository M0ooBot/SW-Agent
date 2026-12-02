# 10 — Unblock Gear Generator: one integrated line, spline-safe save sets, gear cleanup, a release

**Status:** draft for review, 2026-12-01. Spec only, no code.

**Why this exists.** Gear Generator's MCP plan (`docs/PLAN-MCP.md` in M0ooBot/SW-Gear-Generater, branch
`codex/mcp-implementation`) has passed M0 and M1 and stops at M2 on SW-Agent. Its phases M2 to M6 depend on this
spec. Four gaps are SW-Agent's:

1. **#22.** A first-save set saves the layout part and then refuses the pinion's equation-driven involute spline.
   The wheel is never saved. M2 Session A cannot reach its assembly, mate, turn or save steps.
2. **Nothing of SPEC/09 is on `main`.** X1 to X7 and the #21 cleanup fixes are on `codex/extensions` (22 commits
   past `main`) and `codex/gear-artifact-proof` (3 more, head `068ed72`). `codex/gear-created-part-scopes` holds a
   second implementation of X3.4's part-creation half, cut from `main` (`52d8981`, `09733e0`). Gear Generator's M0
   evidence cites `52d8981` and its M1 evidence cites `690c698`, so the evidence rests on both lines.
3. **Bevel and crown cleanup does not finish.** All eight `sw_cleanup_change` requests for the bevel (20, 35 teeth)
   and crown (40, 55 teeth) fixtures reached the 120 s worker deadline on 32.5.0 and 34.0.0. The other seven gear
   kinds close on both revisions.
4. **No release carries any of it.** The latest SW-Agent release is 0.1.4 (2026-11-29). M6 is defined as an
   install through the tray from a release, on a clean profile.

Follow [AGENTS.md](../AGENTS.md): every bug is first reproduced end to end through the installed MCP path, each batch
is reviewed by a subagent other than its author, and every change to a model goes through preflight → backup → act →
verify → report. Host and Kit code is built and tested on Windows, as SPEC/09 says.

## Where the code stands (at `068ed72`)

- **The save set reads parts in the strict mode.** `AgentWriteAct.FirstSaveSet` → `SaveNext`
  (`src/SwAgent.Host/Jobs/AgentWriteAct.SaveSet.cs`) reads each part with the default overloads, which select
  `SplineRecord.Refused`:
  - `AgentDocuments.ReadCheckpointContent(live.Model, configuration, cancel)` for `partContent`;
  - `AgentDocuments.CaptureCheckpoint(...)` and `AgentDocuments.ValidateCheckpoint(_app, checkpoint, cancel)`;
  - `NativeMatches`, which compares `ReadCheckpointContent` strings for equality and calls
    `LiveStepGeometry.Matches(compared)` without `allowBooleanProof`, on the live part before `SaveAs` and on the
    reopened saved copy afterwards.
  `LivePartStructure.Capture` throws on a 2D `SketchSpline` under `SplineRecord.Refused`, which is the #22 message.
- **The owned-artifact mode already exists and is proven for cleanup.** `ownedArtifact: true` selects
  `SplineRecord.Exact`, the zero-origin full-support rebasing (`LivePartStructure.FullSupportOrigin`, counted as
  `CopyComparison.Rebased`) in `CompareCheckpointCopy`, and `allowBooleanProof` for solids whose coincidence
  transform is a symmetry of the gear (2024, 86.4°) or is not returned at all (2026, 40-tooth spur). Cleanup
  (`AgentDocuments.Cleanup.cs`) uses it. With it, seven gear kinds closed on both revisions (#21 comments).
- **A save set's members are all owned.** `SaveNext` calls `AgentDocuments.RequireFirstSaveOwner` on every member,
  so the owned-artifact mode applies to every part a set can contain.
- **Members are proven one at a time.** The act archives existing destinations for every member, starts the snippet,
  and proves each part only when the snippet's `Kit.Docs.FirstSaveOwned` reaches it. A member that cannot be proven
  is found after earlier members are published.
- **The cleanup deadline is fixed.** `WriteAdmission.cs` gives a capture or owned-document cleanup
  `new JobDeadlines(120_000, ...)` (raised from 30 s in `d2ecffb`). The worker also uses this deadline for the
  input hold. On 32.5.0 both bevel cleanups timed out during backup; on both revisions the crown cleanups, and on
  34.0.0 the bevel cleanups, timed out during the action with a partial outcome. The receipts do not say how the
  time divided between save-copy, reopen, content reads, boolean proof and close.
- **Revision coverage.** `StepRevisionQualification.Rows` (`src/SwAgent.Core/Ipc/StepRevisionQualification.cs`):
  `CreatePart` has evidence on 34.0.0 only (Gear Generator ran 32.5.0 with the unverified-revision override);
  `CreateAssembly`, `LiveAssemblyEdit` and `FirstSaveSet` have evidence on 32.5.0 and 34.1.1, not on 34.0.0.
  Gear Generator's 2026 runs were on 34.0.0.

## Goals

- One line on `main` carrying SPEC/09, the #21 fixes and a single X3.4 part-creation implementation.
- A first-save set that saves parts with equation-driven splines, writes nothing when any member cannot be proven,
  and keeps refusing changed or unprovable geometry.
- Cleanup of every Gear Generator fixture that closes inside its deadline, with a receipt that says where the time
  went.
- Evidence for each route Gear Generator uses on each revision it runs on.
- A release (bridge, Kit and extension SDK) that Gear Generator's M6 can install and pin.

## Non-goals

- #20 (user-approved overrides of rules). The single approval for a set of files (X3.3) already covers Gear
  Generator's approvals.
- #5 (closed-part STEP on 32.5.0 by the legacy route), #6 (guided-loft authoring), #2 (concurrent-client docs).
- #7, #8 and #12 (reads with virtual or lightweight components, health in `sw_status`, raw-COM guard). They matter
  before Gear Generator's M3 meets a real user's assembly, not for M2. See *After this spec*.
- Any change to how a gear is built. Gear Generator's worker library stays as it is at `8a2558d`.

## U1. One integrated line on `main`

### Contract

1. Integration branch `integration/extensions`, starting at `origin/codex/gear-artifact-proof` (`068ed72`). `main` has
   nothing that branch lacks (`git rev-list origin/main ^068ed72` is empty), so no merge from `main` is needed today.
   Check again before the PR.
2. **One X3.4 part-creation implementation.** `8ad67d8` (on the integration branch) and `52d8981` + `09733e0` (on
   `codex/gear-created-part-scopes`) both journal the dimension-dialog toggle and batch isolated part creation. Keep
   the integration branch's implementation as the base and bring over what only `52d8981`/`09733e0` have, judged
   file by file from `git diff 8ad67d8 52d8981`. At least:
   - settings recovery after worker loss (`JournalReplayer`, `JournalReplayerSettingsTests`);
   - `kit_help` text and the `writeCapabilities` entry for the toggle (`KitHelp.cs`, `WriteCapabilityStatus.cs`);
   - the SPEC/06 section and `docs/spikes/phaseE-created-part-preferences.md`, which Gear Generator's
     `FINDINGS-MCP-M0.md` links;
   - `09733e0`'s compile-time measurement in both stages;
   - the bridge-side argument and admission changes and their tests.
   Where the two differ in behaviour, the reconciled code follows the one Gear Generator's M0 and M1 evidence ran on
   and the reconciliation note says which. `codex/gear-created-part-scopes` is then closed unmerged.
3. **Evidence links.** `StepRevisionQualification` links evidence under `blob/main/`. Every linked document and anchor
   must exist on `main` after the merge. A test walks `Rows` and checks each path against the tree.
4. **One PR** from `integration/extensions` to `main`, with the reconciliation note in its description. It merges
   only after: CI green; Windows `check.cmd` green, Host suite included; the installed-path acceptance suites of
   SPEC/09 rerun on 32.5.0 and on the 2026 revision chosen in U4 (X3 assembly matrix, X3.3 save set, X3.4 creation
   with and without the dialog toggle, X4 to X7 lifecycle); an independent review.
5. U2 and U3 branch from `main` after this merge and land as their own PRs.

### Acceptance

| Case | Check |
|---|---|
| `single_x34` | `git grep` finds one journaled-toggle implementation and one batch scope. Both sets of X3.4 tests pass against it. |
| `m0_replay` | Gear Generator's M0 dimension trial (`FINDINGS-MCP-M0.md`) reruns on the integrated build on both revisions with the same outcome: one 25 mm dimension read back, the prompt restored, settings recovered after a killed worker. |
| `m1_replay` | One M1 fixture per revision (`spur_involute`) through `parts_qualification.py` against the integrated build: 27/27 and strict call parity as before. |
| `evidence_links` | Every `RevisionEvidence` path resolves on `main`. |

## U2. First-save sets with equation-driven splines (#22)

### Reproduce first

On 32.5.0, through the installed path, run Gear Generator's Session A driver (`probe/csharp/m2_session_a.py` at
`8a2558d`) on the integrated build. Record the same receipt as #22: `route=first-native-save-set`, `stage=acting`,
layout saved, P and W not saved. Then write the SW-Agent-side fixture (below) and see it fail the same way before
changing any code.

### Contract

1. **The owned-artifact mode for every part member.** Every proof of a part member in a save set uses the
   owned-artifact mode: content with `SplineRecord.Exact`, the checkpoint captured and validated with
   `ownedArtifact: true`, geometry with `allowBooleanProof: true`. This covers the live read before capture,
   `CaptureCheckpoint`, `ValidateCheckpoint`, the check just before `SaveAs`, and the reopened saved copy.
2. **Copies are compared as copies.** The reopened saved file is compared with the live part through the same
   comparison cleanup uses for a reopened backup (`CompareCheckpointCopy` or one function both call). It must not use
   string equality of content: SolidWorks reports a reopened equation-driven curve's parameter range from zero, and
   only the full-support rebasing may account for that. Live-to-live checks (before and after activation, before
   `SaveAs`) stay exact.
3. **Prove all, then write.**
   - *Preflight*, before the tray review: every part member is read in the owned-artifact mode (content, body count,
     geometry capture). A member that cannot be read refuses the set before the user is asked to approve it. The
     refusal names the member by document reference and gives the reason (for a spline, the sketch and the reason
     the curve is unprovable).
   - *Act*, before any archive or publication: every member is read again in the same mode and compared with what
     preflight approved. A difference refuses the set with zero files written and zero destinations touched.
   - A member that changes after this check and before its own `SaveAs` is still caught by that member's own checks.
     Earlier members are then already published. That remains a partial outcome and is reported as one (point 5).
4. **Still refused.** A spline whose control points, knots, weights or trimmed range differ from the approved
   state; a changed sketch relation, dimension, feature or body; a 3D sketch spline (no qualified evidence); a
   substituted document; a curve the rebasing does not explain. None of the comparisons added for cleanup in
   `77dc58d` and `068ed72` is loosened for save sets.
5. **The receipt.** Success and failure both carry `files` with one disposition per member (`saved` and verified,
   `not-saved`, or `saved` but unverified) and, on failure, the member and stage that stopped the set and the first
   difference in `CopyMismatchMessage` form. `query_failed` is not the classification when a member is refused
   for its content. That is a gate refusal and is named as one.
6. **Time.** Each member's receipt records milliseconds for content read, checkpoint capture, checkpoint validation,
   `SaveAs`, and reopened-copy verification. The set's `timeoutMinutes` default stays unless U3's measurements
   show a bevel or crown member near it.

### Acceptance

Installed MCP path, on 32.5.0 and on the 2026 revision chosen in U4.

| Case | Check |
|---|---|
| `set_spline_parts` | A new SW-Agent fixture in `AgentAcceptanceFixture.SaveSet`: an untitled layout part and two untitled parts whose sketches hold an equation-driven involute (one spur, one helical), created through isolated part creation. One set, one tray review. All three are saved and verified. Each reopened native file matches its live part, with `Rebased` counted. |
| `set_symmetric_body` | A rotationally symmetric part (a 25-tooth spur) whose coincidence transform comes back rotated, or not at all, saves and verifies through the boolean proof. |
| `set_refuse_preflight` | A member with a 3D sketch spline is refused at preflight. No tray review appears and no file is written. |
| `set_refuse_act` | After approval and before the act, a test hook moves one control point of the second member's spline. Zero files are written, every destination is as before, and the refusal names that member, the sketch and the field. |
| `set_trimmed_curve` | The same with a trimmed range in place of a moved point: refused, zero files. |
| `set_partial_reported` | A test hook changes the third member after the first two are published. The receipt reports two `saved` and verified and one `not-saved`, and names the stage. |
| `set_bevel_pair` | A 20-tooth and a 35-tooth bevel gear from Gear Generator's M1 fixtures in one set: saved and verified, with per-stage times recorded. |
| `gear_session_a` | Gear Generator's Session A driver runs past the save on both revisions: three native parts saved, then the assembly build, mate and turn proceed. Whatever then stops Session A is Gear Generator's M2, not this spec. |

Close #22 when this PR merges and `gear_session_a` has passed on both revisions.

## U3. Bevel and crown cleanup (#21 remainder)

### Measure first

1. Add per-stage milliseconds to the owned-document cleanup receipt: save-copy of the backup, reopen, live content
   read, copy content read, coincidence-transform attempt, boolean proof (each directed difference and the
   intersection separately), close, and verify-closed. Record them on success, on refusal, and in the partial
   receipt a deadline leaves.
2. Run cleanup for all nine Gear Generator fixtures, original and edited part, on both revisions, with the deadline
   raised to 10 minutes for this measurement build only. Commit the table to `docs/spikes/10-gear-cleanup-timing.md`.
3. **Stop and report** the table to the coordinator before choosing the fix.

### Contract

1. **Cut the work before raising the deadline.** Candidates, to be confirmed by the measurements:
   - no content read twice for the same state;
   - the boolean proof only when the coincidence transform is missing or is not the identity;
   - the cheapest proof first, and no second proof when the first is conclusive.
   No check is weakened. A proof that is skipped must be one whose outcome another check has already decided.
2. **The deadline after the cut.** If every fixture then closes within 60 s on both revisions, the deadline stays a
   fixed bound, set to the measured worst case plus a stated margin. Otherwise, stop and ask: the deadline also
   bounds the user's input hold, and a longer hold is the user's decision.
3. **A deadline leaves a plain state.** When cleanup hits its deadline, the part stays open and unchanged, the
   backup is either complete and named or absent, the receipt says "not closed" in its summary with the stage, and a
   repeated `sw_cleanup_change` for the same artifact can succeed without the user closing anything first.

### Acceptance

| Case | Check |
|---|---|
| `cleanup_nine_kinds` | All nine fixtures, original and edited, close through ordinary approved cleanup on both revisions (36 closures). The other open documents keep their state. |
| `cleanup_changed_stays` | A fixture changed after creation (one tooth count) is refused, with the differing evidence named. |
| `cleanup_deadline_retry` | With a test hook that stalls the boolean proof past the deadline: the receipt says not closed and names the stage, and a second request without the hook closes the part. |

Close #21 when this PR merges and `cleanup_nine_kinds` has passed.

## U4. Revision evidence for Gear Generator's routes

1. **Which 2026 revision.** SPEC/09 ran its acceptance on 34.1.1 (user approval, 2026-11-30). Gear Generator ran M0
   and M1 on 34.0.0. *Open question for the user:* qualify 34.0.0 for the assembly routes, or move Gear Generator's
   2026 runs to 34.1.1. Until answered, run U1 to U3 acceptance on both.
2. **Evidence rows.** Through the installed path, record change IDs and evidence documents for:
   - `CreatePart` on 32.5.0, so Gear Generator no longer needs the unverified-revision override;
   - `CreateAssembly`, `LiveAssemblyEdit` and `FirstSaveSet` on 34.0.0, if the answer to point 1 keeps 34.0.0;
   - `FirstSaveSet` with splines (U2's cases) on every revision listed.
   Add them to `StepRevisionQualification.Rows`. `sw_status.writeCapabilities` then reports each route verified
   on that revision.

## U5. The release

1. **Versions.** The bridge's `Version` goes from 0.1.x to 0.2.0: the extension API and service version 2 are
   visible to clients. `SwAgentKitVersion` stays 0.9.0 unless U1's reconciliation changes the Kit surface. Extension
   API 1 (SPEC/09 *Versioning*).
2. **The extension SDK is a release asset.** Gear Generator's `M6-PACKAGING.md` validates against an SDK commit
   (`690c698`) built from source. The release publishes what an extension builds and validates against: the
   `SwAgent.Extensions` reference assembly and the package verifier as a command-line tool (the
   `ExtensionPackageVerifier.Verify` and `ExtensionToolPayload.Arguments` that Gear Generator's harness calls today).
   Each carries a SHA-256. Gear Generator then pins a release, not a commit.
3. **Release evidence** follows SPEC/07 *Release requirements* rows 4, 5, 7 and 11. The candidate is built on the
   controlled Windows machine. It is tested as an update from 0.1.4 on the maintainer machine and as a clean install
   on a clean profile, Windows-only and Windows + WSL, with SolidWorks 2024 and the U4 2026 revision. Install,
   enable, disable and uninstall of a fixture extension (X4) is part of it.
4. **Publishing waits for the user.** Promoting the tested candidate to `M0ooBot/SW-Agent-Releases` is an
   outward-facing action. The coordinator asks the user with the evidence in hand.

## U6. Hand back to Gear Generator

After U5 is published, Gear Generator moves its SW-Agent pin to the release and resumes M2 on SolidWorks: Session A
in full, the ring pair, the 90° bevel pair. SW-Agent's part ends with:
- U2's `gear_session_a` passed on the release candidate;
- U3's table showing all nine kinds closing;
- a short note in Gear Generator's `docs/PLAN-MCP.md` *Implementation status*, written by Gear Generator's own
  session, with the release version and digests.

## Build order

| Batch | Contents | Depends on |
|---|---|---|
| **U1** | Reconcile X3.4, integration PR, SPEC/09 acceptance rerun | — |
| **U2** | #22 fix and its cases | U1 merged |
| **U3a** | Cleanup timing instrumentation and measurement table | U1 merged; runs beside U2 |
| **U3b** | Cleanup cut and deadline | U3a reported and ruled |
| **U4** | Evidence rows | U2, U3b; the user's answer on 34.0.0 |
| **U5** | Release candidate, evidence, publish on the user's OK | U4 |

U2 and U3a share no files beyond receipts in `AgentDocuments.Checkpoint.cs`. They may run side by side, in separate
worktrees, with one SolidWorks per revision each. They must never share a SolidWorks session.

Stop and ask the user when: the two X3.4 implementations differ in behaviour that Gear Generator's evidence does not
settle; U3a's measurements show the deadline must rise; a check would have to be weakened to pass a gear; a release
is ready to publish.

## After this spec

Before Gear Generator's M3 meets a real user assembly, a later spec takes up:
- #7 and #8: reads through preflight when an assembly holds a virtual component, and lightweight components in reads
  and in the live assembly edit (SPEC/09 X3 requires them resolved today);
- #12: health in `sw_status` (rollback-lock dialog, crash and hang events from the watchdog) and treating
  `0x80010105` inside a job as a crash.
