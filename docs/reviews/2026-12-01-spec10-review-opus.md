# Review of SPEC/10 — Gear Generator unblock (independent review, Opus)

Reviewed: `SPEC/10-gear-generator-unblock.md` at `spec/gear-unblock` 63b3adf (only change vs 068ed72 is that file).
Code base checked: `068ed72` (origin/codex/gear-artifact-proof), `8ad67d8`, `52d8981`, `09733e0`, `origin/main` 9c8dfb0.
Gear Generator checked at `8a2558d` (codex/mcp-implementation). Issues #21 (with comments) and #22 read through `gh api`.
No code, spec or SolidWorks was touched.

## Summary verdict

**Needs changes.** The facts in *Where the code stands* are mostly right. The U2 diagnosis of #22 is correct: the
set reads parts with `SplineRecord.Refused`. Using the owned-artifact mode in the set is the right direction and does
not in itself weaken safety. Four problems would still leave Gear Generator blocked, or make the work unbuildable as
written:

1. Session A's next SW-Agent step after the save is a live assembly edit. That route reads every saved component part
   with the same strict, spline-refusing reader, so `gear_session_a` stops at `gear_place`/`gear_mesh` with the
   #22 message (B1).
2. U2's "prove all, then write" cannot compare geometry from preflight to act. A content-only preflight also misses the
   failure class #21 was about: the reopened-copy comparison (B2).
3. U3's retry-after-deadline promise breaks the ownership model. A deadline kills the worker, and the worker holds the
   originating proof in memory (B3).
4. The U1 reconciliation starts from the wrong diff. It also gives a tie-break rule that both implementations satisfy,
   and bringing over 52d8981's bridge validation as written would regress X3.4 on live edits (I1).

---

## Blocker

### B1. U2 fixes the save set, but Session A's next SW-Agent route refuses the same spline

**Where:** U2 *Contract*, U2 acceptance `gear_session_a` ("Whatever then stops Session A is Gear Generator's M2, not this spec"), *Non-goals*, *After this spec*.

**What is wrong:** After step 4 (the save set), Session A runs `gear_place` (an assembly build, then `assembly.edit`), `gear_mesh` (live assembly edit with the turn test) and, in M4, interference as a live assembly edit. Experiment 6 showed that interference does not meet the verified-read contract. Before and after the snippet, the live assembly edit reads the content of every saved component part and every declared input, using the default strict overload:

- `src/SwAgent.Host/Jobs/AgentWriteAct.Assembly.cs:43-46` builds `protectedPartPaths` from every non-virtual component and the declared inputs, and calls `CaptureProtectedPartContent()`. It calls it again at `:88`.
- `:236-241` `ReadProtectedPart` → `AgentDocuments.ReadCheckpointContent(document.Model, config, CancellationToken.None)`, which is `SplineRecord.Refused` (`AgentDocuments.Checkpoint.cs:175-177`).
- `:398` re-reads it after the edit.
- `LivePartStructure.cs:249-253`: under `Refused` every `SketchSpline` throws "Sketch '…' includes a spline segment whose live geometry cannot be verified." That is #22's message.

P.sldprt and W.sldprt (equation-driven involutes) are saved component parts of Session A's assembly, so the first live assembly edit refuses. `AgentWriteAct.Assembly.cs:292` (virtual children) and `AssemblyVirtualCheckpoint.cs:79` share the same reader. SPEC/09's X3 matrix passed only because its fixtures have no splines. This is an SW-Agent gap, not Gear Generator's M2. As written, `gear_session_a` would "pass" on the save and then fail at the next SW-Agent call.

**Fix:** Add a U2b (or widen U2) to cover the live assembly edit's protected-part reads:
- Read protected parts with `SplineRecord.Exact`. These are live-to-live comparisons in one session: no reopened copy and no rebasing, so `Exact` only adds rows to a string-equality check and refuses nothing `Refused` accepts.
- Keep refusing non-equation-driven and 3D splines (`LivePartStructure.cs:289-293`).
- State this explicitly as an extension of where spline APIs may be called. The comments at `LivePartStructure.cs:30-32` and `AgentDocuments.Checkpoint.cs:26-29` say only owned cleanup opts in. For user-owned parts (M3) this means calling spline APIs on the user's documents, which is a ruling for the user (open question 2).
- Add acceptance `edit_with_spline_components`: an assembly of two saved gear parts plus a layout, an `assembly.edit` that adds a gear mate and runs the restoring scope, passing on both revisions; and a variant where a component has a style spline, refused by name.
- Redefine `gear_session_a` to pass through step 6 (`gear_mesh` with its turn test) and step 8 (assembly save).

### B2. "Prove all, then write" (U2 Contract 3) is part infeasible, part insufficient

**Where:** U2 Contract 3, acceptance `set_refuse_act` / `set_refuse_preflight`.

**What is wrong:**
- **Preflight reads nothing today.** `AgentFirstSaveSet.Inspect` (`src/SwAgent.Host/Jobs/AgentFirstSaveSet.cs:19-111`) checks ownership, `RequireCheckpointPart`, aliases and outputs only. The plan binds `AgentDocumentState` (stamp, dirty flag), not content.
- **Geometry cannot cross jobs.** Preflight and act are separate worker jobs, possibly minutes apart while the tray waits. `LiveStepGeometry` is a live `Body2` copy on the STA (`LiveStepGeometry.cs:44-71`) and cannot go into the plan. "Compared with what preflight approved" works only for content (as a hash) and state, not geometry.
- **A content-only preflight misses #21's failure class.** In #21, content and solids read fine live. The failures came from the reopened-copy comparison: zero-origin curve ranges, and no or rotated coincidence transforms between captures. Those run only inside `CaptureCheckpoint` (`AgentDocuments.Checkpoint.cs:60-68`), today per member inside `SaveNext`, after earlier members are published (`AgentWriteAct.SaveSet.cs:183-189`). A set can still pass a content-only "prove all" and then publish the layout before the pinion's copy comparison fails.
- **The preflight deadline is 30 s.** `ToolDispatcher.ReadToolDeadlines` (`ToolDispatcher.cs:98`; chosen at `WriteAdmission.cs:1083-1084`). Owned-mode reads and solid captures of three gear parts, let alone a bevel pair, are unmeasured against it. A preflight deadline kill recycles the worker, and the in-memory owner registry goes with it. `RequireFirstSaveOwner` (`AgentDocuments.cs:241-248`) then refuses every member of the set.
- **The act already catches a change between approval and act**, through `live.State != target.Document` (`AgentWriteAct.SaveSet.cs:158-162`), but only per member and only with a generic message.

**Fix:** Restate Contract 3 as:
- *Preflight:* read every part member's content in owned mode, record per-member content SHA-256 and body count in the plan evidence (bound by the plan hash), capture each solid once to prove it is capturable, and refuse unreadable members before the tray. Give the set's preflight its own measured deadline, not the 30 s read deadline.
- *Act pre-pass, before `Start()` and the snippet* (`AgentWriteAct.SaveSet.cs:93-104`): for every part member, check its state against the plan, then run the full `CaptureCheckpoint(ownedArtifact: true)` + `ValidateCheckpoint(ownedArtifact: true)`, compare the live content hash with the preflight hash, and keep the checkpoints. Only then start the snippet. `SaveNext` reuses the member's checkpoint and repeats only the cheap checks: state, `ValidateCheckpoint`, and the pre-`SaveAs` `NativeMatches`. This moves work earlier rather than adding it, and catches the copy-comparison class before any publication.
- To *name* the differing sketch and field at act time (`set_refuse_act`), keep the full preflight content in the change's private backup directory, keyed by plan hash, and compare against it with `FirstContentDifference`. The plan carries only the hash.

### B3. U3 Contract 3 / `cleanup_deadline_retry`: a deadline kills the worker, and with it the ownership proof

**Where:** U3 Contract 3 ("a repeated `sw_cleanup_change` for the same artifact can succeed without the user closing anything first"), acceptance `cleanup_deadline_retry`.

**What is wrong:**
- A job past its hard deadline is killed (`IWorkerPort.cs:108`; `JobScheduler.cs:634`).
- Cleanup's ownership and "unchanged since creation" proof is the `OwnedArtifact` witness in the worker's in-memory registry: the content, `LiveStepGeometry` and SolidWorks change-notice tracking captured at creation (`AgentDocuments.cs:383-433`, `:437-480`). A replacement worker has no witness, so `RequireOwnedArtifact` refuses: "stale or ambiguous ownership evidence" (`AgentDocuments.Cleanup.cs:50-55`). That matches SPEC/06 `cleanup_identity_reuse` and what #21's 2024 comment observed: after worker recovery, all four test parts were still open.
- A test hook that "stalls the boolean proof past the deadline" therefore cannot be followed by a successful retry. The native Boolean (`LiveStepGeometry.cs:153-184`) does not observe cancellation either.

**Fix:** Pick one and specify it:
- (a) A worker-side budget. Before each expensive stage (save copy, reopen, content read, each Boolean), cleanup checks the remaining compute budget against a measured per-stage estimate and stops cooperatively with "not closed, stage X". The worker survives, so the witness survives, and a retry can succeed. Make the acceptance case a budget exhaustion, not a stall.
- (b) Accept that a kill strands the part. Then say so, and name the user's recourse (close by hand) in the receipt.

Either way, the hold grace (`Job.HoldGrace`, 30 s) and the kill must appear in the contract.

---

## Important

### I1. U1's reconciliation starts from the wrong diff, and its tie-break rule does not decide

**Where:** U1 Contract 2.

**What `git diff 8ad67d8 52d8981` actually shows** (32 files): the two commits sit on different bases. 8ad67d8's parent is 7ea11b3 (main merged into extensions); 52d8981's is aae2a9e (main + the SPEC/09 commit). The diff is therefore both changes against each other, and it ignores the 25 integration commits after 8ad67d8 that rewrote the same files. `git diff --stat 8ad67d8 068ed72` shows `AgentWriteAct.cs` +368, `WriteAdmission.cs` +71, `ToolDispatcher.cs` +221 and `AgentWriteRequest.cs` +40. Read naïvely, the diff also shows integration-only material as "deleted": `tools/e3-created-part-settings.py` (−415) and SPEC/09's X3.4 evidence.

**The same in both:**
- the public `Kit.Batch(ModelDoc2)` signature;
- the `JournalReplayer` CommandInProgress read-back, byte-identical (+2 lines in each);
- the `JournaledPartBatch` `suppressGraphics: false` path for an untitled created part, and the owner-thread check;
- Kit 0.8.0 → 0.9.0;
- a toggle allowlist of `swInputDimValOnCreate`.

So "settings recovery after worker loss (`JournalReplayer`…)" is not something only 52d8981 has. Only the extra test `A_created_part_toggle_is_replayed_after_the_scope_cannot_restore_it` and the test-fake rename are unique to it.

**Behavioural differences the spec does not list:**
1. **Request validation.**
   - 8ad67d8 (`DeclaresInputDimensionToggle`) accepts any number of entries, duplicates included. At 068ed72 it is applied to every `edits-open-document` request (`AgentWriteArguments.cs:69`; X3.4 live part and assembly edits).
   - 52d8981 (`ValidatePreferences`) allows at most one entry and refuses `preferences` on any route other than isolated part creation. `ToolDispatcher` also refuses it on legacy snippets.
   - **Porting 52d8981's bridge-side argument changes as listed would break X3.4 on live edits** (SPEC/09 acceptance `preference`: "on the existing part-creation route and on a live assembly edit").
2. **Capability gating** (52d8981 only):
   - worker capabilities `created-part-preferences-v1` and `created-part-batch-v1` (`Program.cs`);
   - bridge refusal at admission and again before act when the worker lacks them (`WriteAdmission.cs`);
   - `writeCapabilities.isolatedPartCreation.preferences` and `.batch`. Gear Generator's `src/gear_generator/jobs/transport.py:536-555` requires `isolatedPartCreation.batch == true`.
3. **Batch ownership.** 8ad67d8: `ui.Identify(document) == created`, plus a title/COM-identity/visibility check. 52d8981: `ReferenceEquals(requested, model)`, plus a requirement that the created part stays the **active** window.
4. **Batch begin.** 52d8981 refuses to begin while any `CommandInProgressEntry` is pending. 8ad67d8 does not.
5. **Abort.** 8ad67d8's `Abort(Exception primary)` runs only on failure and surfaces both script and restore failures (AggregateException). 52d8981 calls `batch?.Abort()` in `finally`, so a restore failure **replaces** the script's exception.
6. **Unrestored preference.** 8ad67d8 throws after the snippet. 52d8981 denies the runtime and reports `preferenceUnrestored`.
7. **Test job and tooling.** `readCreatedPartFlags` (`TestJobs`, `ToolCatalog`) and the e2 runner exist only in 52d8981. The e3 runner exists only in 8ad67d8.
8. **Evidence.** 52d8981's spike doc has 32.5.0 + **34.0.0**. 8ad67d8/068ed72's SPEC/09 has 32.5.0 + 34.1.1.

**Tie-break problem:** M0 ran on the 52d8981 line. FINDINGS-MCP-M0 links `blob/52d8981/...`, and its compile timings need 09733e0. M1 ran on the integration line (cleanup hosts 77dc58d/068ed72; SDK 690c698). "Follows the one M0 and M1 evidence ran on" therefore points to both.

**Fix:**
- Base the port on `git show 52d8981` and `git show 09733e0`, applied onto 068ed72 as a cherry-pick with conflicts resolved by hand. Use `git diff 8ad67d8 52d8981` only as a reading aid.
- Settle per item:
  - keep integration's widened route scope (1), and adopt 52d8981's at-most-one-distinct-name rule within that scope;
  - adopt 52d8981's capability gating and both `writeCapabilities` fields, generalised to the live-edit routes (2);
  - keep 8ad67d8's `Abort(primary)` (5);
  - decide (3), (4) and (6) explicitly;
  - keep one acceptance runner.
- Note that 09733e0 needs adapting: 068ed72's `JobRunner.AgentWrites.cs:73` calls `compiled.Query.ExecuteScript`.
- Add a `m0_replay` assertion that Gear Generator's transport admission check passes.

### I2. U2 Contracts 1 and 2 disagree on the pre-`SaveAs` check, and the list of check points is incomplete

**Where:** U2 Contract 1 ("geometry with `allowBooleanProof: true` … the check just before `SaveAs`") vs Contract 2 ("Live-to-live checks (before and after activation, before `SaveAs`) stay exact").

**Evidence:**
- `NativeMatches` (`AgentWriteAct.SaveSet.cs:320-326`) checks both geometry (`geometry?.Matches(compared)`) and content string equality. It is used live before `SaveAs` (`:207`), on the reopened copy (`:258`) and on the live model again after `SaveAs` (`:259`).
- Live-to-live geometry is not safe without the Boolean proof. #21 and LIVE-QUALIFICATION record "no coincidence transform even between two copies of the same solid", and a rotated 86.4° transform between two captures of an untouched gear. `CaptureCheckpoint` already uses `allowBooleanProof: ownedArtifact` for its live re-check (`AgentDocuments.Checkpoint.cs:72`).
- The before/after-activation checks (`:162-165`) compare `AgentDocumentState` only, not content.

**Fix:** Say "content: exact string equality for every live-to-live comparison, rebasing only for a reopened file. Geometry: `allowBooleanProof: true` at every comparison of a part member, live or reopened." List all five points: the capture at `:179-180`, inside `CaptureCheckpoint`, `ValidateCheckpoint`, the pre-`SaveAs` check at `:207`, the reopened copy at `:258`, and the post-`SaveAs` live check at `:259`. For the post-`SaveAs` live content, require exact equality, and add a measurement that `SaveAs` (non-copy) does not change the live curve's reported range.

### I3. The set's checkpoint copy is invisible to the owned-artifact witness, which probably makes unsaved members un-cleanable

**Where:** U2 Contract 1, which says nothing about the witness.

**Evidence:** Cleanup passes `witness.WithCheckpointCopy` as `saveCopy` (`AgentDocuments.Cleanup.cs:126`). The witness's change-notice filter excuses only a `swFileSaveAsCopy` to `_copyPath` and the listed unit-property notices (`AgentDocuments.cs:340-352`, `:403-407`, `:495-500`); any other notice is a mutation (`MutationRefusal`, `:372-381`). The save set calls `CaptureCheckpoint(..., saveCopy: null, ...)` (`AgentWriteAct.SaveSet.cs:186-187`). After a refused or partial set, members whose checkpoint was taken but which were not saved then probably carry a recorded mutation, and `sw_cleanup_change` refuses them: "lacks uninterrupted proof".

**Fix:** Pass `witness.WithCheckpointCopy` for each set member's checkpoint, and confirm the notice behaviour on SolidWorks. Add the acceptance case `set_refused_members_cleanable`: after `set_refuse_act` and `set_partial_reported`, approved cleanup closes every unsaved member.

### I4. U3's 60 s threshold contradicts the 120 s bound already in place and the save set's own hold

**Where:** U3 Contract 2, U2 Contract 6.

**Evidence:**
- d2ecffb already set owned-document cleanup to 120 s and noted that "the worker also uses this … deadline for the input hold" (`WriteAdmission.cs:1279-1281`).
- #21's first comment measured the 2026 helical cleanup at 71 s and 63 s, and the 2024 spur at about 44 s. With today's code, therefore, not every fixture closes within 60 s. A deadline at "measured worst case plus margin" under 60 s would break helical unless the cut also speeds it up.
- A save set's act deadline, and so its input hold, is `timeoutMinutes` × 60 s, 10 min by default (`WriteAdmission.cs:1270-1290`; `JobRunner.AgentWrites.cs:126-127`). U2 Contract 6 keeps that, while U3 treats more than 60 s as needing the user.

**Fix:** Use one policy for every owned-document route: state the hold the user has accepted (open question 3), apply it to cleanup and the save set alike, and use 120 s as the current baseline rather than 60 s. Add one more candidate to U3b: shorten the *hold*, not only the work. The witness already tracks change notices, so copy reopen and verification, which touch only a hidden copy, could run without holding input, followed by a final `RequireUnchanged` + `RequireNoMutationBeforeClose` under the hold just before `CloseDoc`. Measure it before adopting it.

### I5. U3's cut candidates: one already exists; the real duplicates are not named

**Where:** U3 Contract 1.

**Evidence:**
- "Boolean proof only when the coincidence transform is missing or is not the identity" is already the behaviour (`LiveStepGeometry.cs:85-89`).
- The duplicates in one cleanup act job are:
  - `InspectCleanup` → `witness.RequireUnchanged`: content read + geometry, possibly Booleans (`Cleanup.cs:113` → `:31`);
  - `CaptureCheckpoint`: live content read, copy content read, `FullSupportIdentity`'s second read of live and copy with evidence (`Checkpoint.cs:296-329`), a live re-read and a live geometry match (`:37`, `:60-72`);
  - `ValidateCheckpoint`: another live read (`Cleanup.cs:156`);
  - `witness.RequireUnchanged` twice more, each content + geometry (`:165`, `:177`).
- That is roughly six live content reads and four geometry matches of an unchanged part per cleanup act, on top of preflight's.

**Fix:** List these in the spec. Require each cut to name the check that already decides it: the same update stamp, no change notices since the last read, and the same job. U3a's table should break time down by these call sites, not only by stage.

### I6. U2 needs deadlines and a recovery story for owned documents

**Where:** U2 Contract 6, *Build order*.

**What is wrong:** A worker kill at any point between creation and save (preflight deadline, act deadline, crash) loses every owned artifact's registry entry, `OwnerSessionId` included. The set route then refuses them (`RequireFirstSaveOwner`, `AgentDocuments.cs:241-248`), and cleanup refuses them too (B3). For bevel or crown members the act could approach the 10 min default: each member is copied and reopened twice, with about four content reads and up to four geometry matches.

**Fix:**
- Measure `set_bevel_pair`'s per-stage time against the act deadline, not "U3's measurements", which time cleanup.
- Set the preflight deadline for sets explicitly (B2).
- State what the agent should do with stranded untitled parts after a worker loss. The single first-save route admits a document with no recorded owner (`CanFirstSaveSingle`, `AgentDocuments.cs:236-239`), at one approval per file.

### I7. Scope: what SPEC/10 unblocks is narrower than "M2 to M6"

**Where:** *Why this exists* ("Its phases M2 to M6 depend on this spec"), *Non-goals*, *After this spec*.

**What is wrong:**
- Even with B1 fixed, M3 (the user's assembly) reads the user's parts with the same reader. A user part with a style spline, or a 3D-sketch spline, is refused in both modes (`LivePartStructure.cs:289-293`), so every live edit of such an assembly refuses.
- #7/#8 (virtual and lightweight components) also bite M3 only.
- Deferring #7/#8/#12 is justified for M2, M4 on Gear Generator's own assembly, M5 and M6.
- #8 is a broad field report, not a virtual/lightweight issue as the spec describes it.

**Fix:** State the scope as "M2, M4 on our own assembly, M5, M6; M3 partly". Add to *After this spec*: protected-part reads that refuse user parts holding style or 3D splines in a live assembly edit. Re-describe #8 accurately.

### I8. U5.2: the SDK's verifier and payload function are internal, and a CLI needs a contract

**Where:** U5 Contract 2.

**Evidence:** `ExtensionPackageVerifier` and `ExtensionToolPayload` are `internal static class` in `SwAgent.Bridge` (`src/SwAgent.Bridge/Mcp/ExtensionPackageVerifier.cs:13`, `ExtensionToolPayload.cs:12`). Gear Generator reaches them by reflection with `BindingFlags.NonPublic` (`tools/extension-validation/Program.cs:23-26`). `ExtensionToolPayload.Arguments` is not a verifier: the harness uses it to translate the WSL `fromWorkbook` argument and then drives the front end over stdio.

**Fix:** Specify the tool:
- subcommands, at least `verify <zip>` and `arguments <zip> <tool> <json> --caller wsl|windows`;
- JSON output and exit codes;
- its runtime (net10.0-windows, win-x64);
- that it runs the same code paths as the tray;
- how its version ties to extension API 1.

Alternatively, make a small public API in `SwAgent.Extensions` and ship that. Add to U6 that Gear Generator's validation harness must move off reflection. SPEC/07 row 3 (Kit reference assembly + wrapper on the feed) and SPEC/09 X2.1 (`SwAgent.Extensions` published with Kit) are consistent with shipping these as assets; cite them.

### I9. U5.3 cites SPEC/07 row 11 but lists a subset

**Where:** U5 Contract 3.

**What is wrong:**
- Row 11 requires: live A–F on 2024, regression on 2026, the floating-panel check, clean install and a real next logon, session continuity, deferred updates during writes and recovery, failed-update recovery, reinstall and uninstall.
- U5.3 lists only update-from-0.1.4, clean installs and the extension lifecycle.
- Row 7 (data and recovery records across the swap) matters here: 0.1.4 → 0.2.0 introduces `extensions\` data, `developmentExtensions` settings and service version 2.

**Fix:** Either require all of row 11, or name the subset and record that the user waived the rest. Add a row-7 case: an update from 0.1.4 with pending recovery data and a dev-extension setting present.

### I10. U4.2 asks for rows that `StepRevisionQualification` cannot express

**Where:** U4 Contract 2 ("`FirstSaveSet` with splines … Add them to `StepRevisionQualification.Rows`").

**Evidence:** `Rows` is keyed by capability (`StepRevisionQualification.cs:51-120`). There is no "with splines" key. `FirstSaveSet` is `Open: true`, verified on 32.5.0/34.1.1 (`:107-111`).

**Fix:** Either add the spline evidence to the existing `FirstSaveSet` and `LiveAssemblyEdit` rows, or introduce a sub-capability, for example `firstSaveSet.equationCurves`, advertised in `writeCapabilities` so a client can check it before submitting. Also note that 32.5.0 evidence for `CreatePart` already exists in SPEC/09's X3.4 section (`c_01M8QV228GM3817EYH8Y6FB39S`, `c_01M8RV650B37DKN4SDT6NDB6TP`). Rerun it on the integrated build, but it is not new work.

### I11. Keep 52d8981 reachable

**Where:** U1 Contract 2 ("`codex/gear-created-part-scopes` is then closed unmerged").

**What is wrong:** Gear Generator's M0 evidence links `blob/52d8981/docs/spikes/phaseE-created-part-preferences.md` (FINDINGS-MCP-M0.md:14). A deleted branch's commits can stop resolving on GitHub.

**Fix:** Tag it (`archive/gear-created-part-scopes-52d8981`) or keep the branch. Port the spike doc to `main` (the spec already says so), and have Gear Generator relink it to `main`.

---

## Minor

- **M1. Evidence citations** (*Why this exists*, item 2). M1's LIVE-QUALIFICATION cites cleanup hosts **068ed72** and **77dc58d**. 690c698 appears in M1's CALL-LOG-2026.md and GUARD-1.md and in M2/M6 (SESSION-A.md, M6-PACKAGING.md). Say "M1 evidence cites 690c698 (SDK), 77dc58d and 068ed72 (host)".
- **M2. Base of `codex/gear-created-part-scopes`.** It is cut from `main` + aae2a9e (a merge of the SPEC/09 commit cc7e5cc), not from plain `main`. `codex/extensions` is 22 commits past `main`, a merge and the spec commit included; 21 excluding merges. Both fine, just be exact.
- **M3. "a symmetry of the gear".** The Boolean fallback accepts *any* finite non-identity transform (`LiveStepGeometry.cs:85-106`). It does not test for a symmetry. Reword so nobody reads a symmetry check into the safety argument.
- **M4. U2 Contract 5.**
  - Per-member dispositions already exist: `not-saved`, `unverified`, `saved` + `verified` (`AgentWriteAct.SaveSet.cs:40-46`, `:210`, `:298-299`, `:266`; `WriteAdmission.SaveSet.cs:70-113`). Name the new fields and values rather than restating these.
  - `query_failed` arises because `SaveNext` throws inside the snippet (`:95-104`). B2's pre-pass raises refusals outside the snippet, which fixes the classification.
- **M5. `set_refuse_act` hook.** An equation-driven curve has no free control point to move. Specify the hook: change the equation's range or text, which shows up as a differing `equation` field. Test the control-point/knot comparison as a unit test on content strings (`CheckpointCopyDiagnosticsTests`). Note that the existing state check (`:158-162`) will fire first unless the pre-pass compares content before state, or reports both.
- **M6. Missing negative cases for U2:**
  - a non-equation-driven (style) 2D spline, refused at preflight;
  - a changed dimension or relation;
  - a substituted document (same title, different model);
  - a two-body part;
  - a worker killed mid-set, with the receipt reporting partial and naming the files;
  - an assembly-only set over gear parts (Session A step 8).
- **M7. U2 and U3a share more than receipts.** Both touch `CompareCheckpointCopy`, `LiveStepGeometry` timing and `CaptureCheckpoint`. Land a shared per-stage timing primitive first, or run U3a before U2. Four SolidWorks instances at once (two worktrees × two revisions) already produced low-memory warnings in the X3 runs (`docs/spikes/09-assembly-edits.md`).
- **M8. U3a measurement deadline.** Say how the 10-minute deadline is enabled (a Debug-only setting or an environment override in development builds), so it cannot ship.
- **M9. SPEC/09 manifest example.** It requires `"kit": ">=1.0.0"` (SPEC/09:680). U5 keeps Kit 0.9.0, and Gear Generator's manifests say `>=0.9.0`. Fix the example while touching SPEC/09.
- **M10. `gear_session_a` is vague.** "Past the save … proceed … whatever then stops" is not a pass condition. Pin Gear Generator's driver commit and require steps 4–8 (see B1).
- **M11. Non-goal #20.** Its motivating case is a cleanup refusal after a later read snippet (owned-artifact proof), not batch approvals. Cite #21/U3 as what addresses the Gear Generator part.
- **M12. `evidence_links` test.** Compute GitHub's anchor slugs from headings, for example `#installed-x32-qualification`. All files linked from `Rows` exist at 068ed72. `docs/spikes/09-assembly-edits.md` is not yet on `main`, which is expected until U1 merges.
- **M13. U1 Contract 2.** Name both `writeCapabilities.isolatedPartCreation` fields, `preferences` and `batch`, and `readCreatedPartFlags`, since the acceptance runner and Gear Generator depend on them.

## Correct claims (checked)

- `SaveNext` reads with the default (strict) overloads:
  - `ReadCheckpointContent` (`SaveSet.cs:180`);
  - `CaptureCheckpoint(..., saveCopy: null, cancel)` (`:186-187`);
  - `ValidateCheckpoint(_app, checkpoint, cancel)` (`:189`);
  - `NativeMatches`: string equality plus `Matches(compared)` without `allowBooleanProof` (`:320-326`), used before `SaveAs` (`:207`) and on the reopened copy (`:258`).
- #22's message is `LivePartStructure.cs:252-253`.
- `ownedArtifact: true` → `Exact` + rebasing (`FullSupportOrigin`, `CopyComparison.Rebased`) + `allowBooleanProof`, used by cleanup (`Cleanup.cs:126-127`, `:156`).
- `RequireFirstSaveOwner` is called on every member (`SaveSet.cs:157`; preflight `AgentFirstSaveSet.cs:61`).
- Archive first, then publish per member through the snippet (`:72-104`).
- 120 s for capture and owned cleanup, raised from the 30 s default in d2ecffb, and used as the hold (`WriteAdmission.cs:1279-1281`).
- Revision rows as stated (`StepRevisionQualification.cs:98-117`).
- `git rev-list origin/main ^068ed72` is empty.
- 0.1.4 is the latest release (2026-11-29).
- Bevel and crown timeouts: 2024 bevel in backup, the others in the action. Seven kinds close on both revisions.

## Open questions for the user

1. (From the spec) Qualify 34.0.0 for the assembly routes, or move Gear Generator's 2026 runs to 34.1.1?
2. May live assembly edits read equation-driven splines with the spline APIs in protected component parts: Gear Generator's own saved gears (needed for M2), and the user's parts (M3)? Should user parts holding style or 3D splines keep blocking every live edit of their assembly?
3. What input-hold length do you accept for owned-document operations (cleanup and save sets)? Today it is 120 s for cleanup and up to 10 min for a save set. Is it worth releasing the hold during hidden-copy verification and relying on change notices?
4. X3.4 reconciliation: keep the widened route scope and 8ad67d8's abort semantics, and adopt 52d8981's one-entry rule, capability gating and `writeCapabilities` fields? Should the created part be required to stay the active window (52d8981) during a batch?
5. For U5.2: a command-line verifier, or a public verification API in `SwAgent.Extensions`?
6. Does 0.2.0 need the full SPEC/07 row 11 evidence, or a named subset?
7. After a deadline kill, cleanup cannot reprove ownership. Is "the part stays open, close it by hand" acceptable (B3 option b), or should cleanup stop itself before the deadline (option a)?
