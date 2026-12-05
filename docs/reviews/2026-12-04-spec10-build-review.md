# SPEC/10 build review — 2026-12-04

State reviewed: main e9c96eb (U1 #24, U3a #27, U5.2 #28, U3b #30–#33 merged); U2 open as draft PR #42 (7f2c6ef) with superseded stack #29 #34–#41. Four static Opus reviews, key claims spot-checked.

# Review: SPEC/10 U1 (integration) and U5.2 (packaging library), plus U4/U5 state on main

Reviewer scope: static review only. Refs: `origin/main` = e9c96eb; U1 = PR #24 (merge eb84d36); U5.2 = PR #28 (merge 3caf57c); U2 branch `origin/codex/spec10-u2-assembly-qualification` (PR #42, open). Spec = `origin/main:SPEC/10-gear-generator-unblock.md`. The 4d9cd72 → main spec diff is only the 34.1.1 → 34.0.0 ruling (a6b8cbb), as authorized.

## Verdict

- **U1: acceptable as merged.** The 8-row reconciliation was hand-ported (92fb7ab is a hand-resolved cherry-pick of 52d8981, not a diff). 02bc333 is 09733e0 adapted to `compiled.Query.ExecuteScript` as the spec asked. The tag exists. The SPEC/09 manifest is fixed and the evidence-link test is in. I found no correctness bug. The gaps are evidence precision and test coverage, plus one narrowing of the row-3 batch ownership check that the PR text does not disclose.
- **U5.2: acceptable as merged.** The public surface matches the spec's intent, with reasonable deviations. The tray and the bridge run the same code. The framework list is generated from the worker runtime packs and embedded. There is a working tray-vs-console parity test. The findings are latent nits.
- **U4: not done.** On main, the `CreatePart` rows lack the integrated rerun IDs, and no row links `docs/spikes/10-extension-integration.md`. On the U2 branch both equation-curve rows are empty, and the production worker does not advertise `liveAssemblyEdit.equationCurves` at all.
- **U5: not started.** Beyond the packaging asset, nothing is done: no version bump, release workflow, release notes, row-11 or row-7 evidence, or packaged X4 run. The only 0.2.0 candidate is a local, unsigned build at 77462f5, which predates U3b (#30–#33) and U2.

## U1 acceptance

| Case | Status | Evidence |
|---|---|---|
| `single_x34` | **met** | One `JournaledPreferences` path and one `JournaledPartBatch` (`src/SwAgent.Host/Jobs/AgentWriteAct.cs:421-505`, `JournaledPartBatch.cs:56-77`). The 52d8981-only test is present at `tests/SwAgent.Host.Tests/Journal/JournalReplayerSettingsTests.cs:60`. The pending-CommandInProgress refusal is at `JournaledPartBatch.cs:59-60`, with a test (`JournaledPartBatchTests.A_created_part_batch_refuses_to_inherit_an_unrestored_command_flag`). |
| `x34_live_edit` | **met** | Duplicates are refused (`AgentWriteRequest.DeclaresInputDimensionToggle`, `names.Count > 1`). `WriteAdmissionTests.A_live_assembly_edit_binds_its_preference_and_batch_to_the_approved_plan` and the duplicate InlineData cover it. The live pilot on both revisions is described in 10-extension-integration.md, *Assembly editing and first saves*. |
| `x34_capabilities` | **met** | `WriteCapabilityStatus.cs` `AddInMemoryEditFeatures` puts `preferences` (array) and `batch` on isolatedPartCreation, isolatedAssemblyCreation, liveEdit and liveAssemblyEdit. Admission refusal is `MissingInMemoryEditCapability` (`WriteAdmission.Agent.cs`), rechecked before act (`WriteAdmission.cs` ~1334, ~1402). Tests: `Status_reports_supported_in_memory_edit_features`, `An_in_memory_preference_requires_an_attachment_that_can_restore_it`, `A_declared_batch_is_refused_before_act_…`. Gap: `isolatedAssemblyCreation` has no status assertion. |
| `m0_replay` | **partly / only claimed** | Both revisions read 25 mm with the prompt restored (change IDs in the doc). Two gaps. (a) The "transport admission check passes" is recorded only for 32.5.0; the 34.0.0 M0 row does not mention it. (b) "Settings recovered after a killed worker" comes from the SW-Agent X3.4 runner, not from Gear Generator's M0 driver. All receipts are local (`C:\SwAgentBuild\…`) and identified only by SHA-256. |
| `m1_replay` | **met (claimed)** | Counts 2111/2109/2104, 7 differences explained, 27/27 on both revisions. These match Gear Generator's `probe/results/csharp/m1/LIVE-QUALIFICATION.md` at 8a2558d. Caveats: on SP0 the edited-build receipt passed only through the "raw-wire comparison" mode after the production-receipt mode rejected it. The doc never names `parts_qualification.py` as the driver. |
| `evidence_links` | **met** | `tests/SwAgent.Core.Tests/Ipc/RevisionEvidenceLinkTests.cs` walks every Verified and KnownLimit link, checks case-exact paths and computes GitHub slugs, with a slug unit test. |

### U1 contract checks

- **Port, not diff: met.** 92fb7ab rewrites the integration's `AgentWriteAct`, `WriteAdmission`, `AgentWriteRequest` and `WriteCapabilityStatus` by hand. 52d8981's Kit/`JournalReplayer`/`Directory.Build.props` edits were correctly dropped as already identical. 02bc333 differs from 09733e0 only in the `ExecuteScript` adaptation.
- **Row 1: met.** At most one entry; `preferences` is refused off `edits-open-document` (`AgentWriteRequest.ValidatePreferences`) and on legacy snippets (`ToolDispatcher.cs` ~284).
- **Row 2: met**, generalized to live routes. `batch` is validated per route at parse and again in `AgentWriteActRequest.Parse`.
- **Row 3: partly (nit, undisclosed narrowing).** `ReferenceEquals(document, model)` and "created part stays the active window" apply only when `requireCreatedPart` is true. That is isolated *part* creation only (`AgentWriteAct.cs:230` passes `!createAssembly`). Live part edits (`:340`), live assembly edits (`AgentWriteAct.Assembly.cs:94`) and assembly creation get identity, title and visibility only (`:461`, `:499-503`). The active-window check is arguably wrong for live edits. But PR #24's row 3 says flatly "verifies the runtime object, COM identity, title, visibility and active window", and SPEC/06 does not state the scope.
- **Row 4: met.**
- **Row 5: met.** `Abort(primary)` keeps the primary first in the `AggregateException` (`JournaledPartBatch.cs` `CompleteOrThrow`).
- **Row 6: met in code, untested.** `runtime.Deny()`, the `preferenceUnrestored` finding, and the post-snippet throw are at `AgentWriteAct.cs:443-452` and `:478-479`. No unit or runner test asserts the finding (`git grep preferenceUnrestored -- tests tools` is empty).
- **Row 7: met.** `readCreatedPartFlags` is kept (`TestJobs.cs`). The e2 runner is gone. `tools/e3-created-part-settings.py` covers 25 mm after batch disposal, callback exception, deadline, live part and worker interruption.
- **Row 8: met.** `CreatePart` links both `SPEC/09…#windows-evidence-for-x34-isolated-part-creation` and `docs/spikes/phaseE-created-part-preferences.md` (ported).
- **Tag: met.** `refs/tags/archive/gear-created-part-scopes-52d8981` is lightweight at 52d8981. The remote branch `codex/gear-created-part-scopes` still exists, which the spec allows until Gear Generator releases its worktree.
- **SPEC/09 manifest: met.** `SPEC/09-extensions.md:689-690` reads `"kit": ">=0.9.0"` and `["32.5.0", "34.1.1"]`.
- **PR table: met**, but see row 3.
- **Merge gates: partly / claimed.** The build-of-record (02bc333) is the merged product: every later integration commit touches only docs, tools or CI, which I checked. "Independent review" exists only as a PR sentence; there is no review artifact. X4 "lifecycle" was exercised as 52 WPF tests with a *fake worker*, not on the installed path. X6's four lifecycle cases ran at shim level. Both facts are disclosed in the doc but summarized as "exercised" in the PR. Per `docs/spikes/10-extension-packaging.md`, the U1 `check.cmd` logs "explicitly skipped 19" End-to-End cases because SolidWorks was running, yet the PR says "full check.cmd run passed".

## U5.2 acceptance

| Item | Status | Evidence |
|---|---|---|
| Public API (`ExtensionPackage.Verify`, `PrepareArguments`, `VerifyOptions`, `PackageReport`) | **met, acceptable deviations** | `src/SwAgent.Extensions.Packaging/PublicAPI.Shipped.txt`. Deviations: identity fields on `PackageReport` are nullable, which is needed for refusals. `CallerInfo` is wrapped as `PackagingCaller`, which the spec allowed. Added types: `ToolInfo`, `PackageProblem`, `ArgumentsResult`, `ReleaseBinding`, `InstalledPackage`. No Core type leaks onto the public surface. |
| One code path | **met** | Tray install → `ExtensionManagement.cs:103` → `ExtensionPackageVerifier.Verify` → `ExtensionPackage.Verify(…, BridgeVersions.Current().Bridge, BuiltKit.Version)` (`ExtensionPackageVerifier.cs:25-31`). Call-time arguments → `ExtensionToolPayload.cs:14-24` → `ExtensionPackage.PrepareArguments`. No duplicated verifier remains. |
| Zip helpers out of the knowledge verifier | **met** | `PackageArchive.cs` (`VerifierLimits`, `PackagePath`, `Extract`, `ExtractedFiles`, `Sha256File`). `Bridge/Knowledge/PackageVerifier.cs` delegates (`:173`, `:198`, `:285`). Sqlite stays in the bridge. |
| `SemanticVersion`, API constants, `Compatibility`, `ValidEntry`, JsonSchema | **met** | `ExtensionCompatibility.cs`, `SemanticVersion.cs` moved. `JsonSchema.Net` was removed from the bridge csproj. |
| Framework list from the worker runtime | **met** | `SwAgent.Core.csproj` targets `EnsureWorkerRuntimePacks` and `CreateWorkerFrameworkNames` read the win-x64 NETCore and WindowsDesktop `RuntimeList.xml`. The result is embedded and read at `WorkerLibraryFiles.cs:13-22`. Parity test: `ExtensionInstallTests.ConsoleAndTrayVerifierAgreeOnTheSameZip` (`:23-91`), accepted and refused cases. |
| Refusal is data | **met** | `ExtensionPackage.cs:132-143`: content exceptions become problems, and independent checks accumulate. Tests: `IndependentPackageProblemsAreReportedTogether`, `SemanticManifestRefusalsKeepIdentity…`. I/O faults and bad arguments throw (`:38-54`). |
| SemVer 1.0.0, PublicApiAnalyzers, `SupportedExtensionApis`, SPEC/09 *Versioning* | **met** | csproj sets `<Version>1.0.0</Version>` with RS0016/RS0017 as errors. `SPEC/09-extensions.md:1003-1009`. |
| `net10.0`, portable | **met** | csproj. A Linux/WSL author run is claimed in the doc. |
| Release asset with XML docs and SHA-256 | **met (script)** | `tools/package-release.ps1` builds `SwAgent.Extensions.Packaging.zip`, refuses Windows bridge/worker dependencies, and covers it in `SHA256SUMS.txt`. No NuGet, which the spec allowed. |
| `library_gear_harness` | **met (claimed, local)** | `tests/SwAgent.Extensions.Packaging.Harness/Program.cs` reproduces every check in Gear Generator's `tools/extension-validation/Program.cs`, with no reflection. It is a console that needs the external Gear Generator zip, so it is not a CI test. The Windows and WSL runs are local receipts. |

## Findings (most severe first)

No blockers in the merged U1/U5.2 code. The following are blockers **for the release (U5)**, not for what is merged:

1. **Important: U4.2 not done on main.** `StepRevisionQualification.cs` (main, `CreatePart` row ~:113-120) still cites only historical IDs. The SP0 entries carry *no* change IDs (`Evidence(Sp0, AgentEvidence)`, `Evidence(Sp0, X34DeadlineEvidence)`), and the integrated reruns (e.g. `c_01M8V1MTKA96Z819JR1AXX4B8E`, `c_01M8YGVJ0KS3C7PSCCC6DDFR0H`) are not added. The SP0 runs of X3.1 and X3.2 (`c_01M8V6EA0G22FZG283T9KGCSCY`, `c_01M8V2RA6AJFJAB6T11KGSXCBZ`, …) are not added to `CreateAssembly` or `LiveAssemblyEdit` on main or on the U2 branch. So `sw_status` reports `unverified-revision` on 34.0.0 for the routes Session A uses. That falls short of the goal of "Evidence for each route Gear Generator uses on each revision it runs on".
2. **Important: `liveAssemblyEdit.equationCurves` can never become true on the U2 branch.** The production worker capability list adds only `AgentWritePlan.FirstSaveSetEquationCurves` (`git show origin/codex/spec10-u2-assembly-qualification:src/SwAgent.Host/Program.cs`, line 127). `SupportsEquationCurves` requires the worker capability (`WriteCapabilityStatus.cs:16-22` on that branch), so U4 evidence rows alone will not turn it on. Both rows are `new(false, [], [])` (`StepRevisionQualification.cs:128-129` on the branch). This may be deliberate while U2.10 (range moves after rebuild, PR #42) is unresolved. If so, say it in the code or the PR.
3. **Important: no test of `preferenceUnrestored` (row 6) or of the batch-ownership refusals (row 3).** The new paths at `AgentWriteAct.cs:443-452`, `:461-462` and `:499-503` have no unit, fake-worker or e3 runner assertion. Both are safety paths: a lost preference restore, and a batch on the wrong document.
4. **Important (evidence): PR #24 overstates some gates.** It says "full check.cmd run passed", but 19 End-to-End cases were skipped (per `docs/spikes/10-extension-packaging.md`, *Windows build and verifier parity*). It calls X4 lifecycle "exercised", but that ran against a fake worker. For `m0_replay`, transport admission is evidenced on 32.5.0 only. The independent review has no artifact. The detailed doc is mostly honest; the PR summary is not.
5. **Nit: row-3 scope is undisclosed** (see contract checks). Either state in SPEC/06 that the RCW and active-window checks apply to isolated part creation only, or apply `ReferenceEquals` on every in-memory route. It is cheap and route-independent.
6. **Nit (latent): `SupportedExtensionApis` and the `ExtensionApi` option.** `ExtensionPackage.cs:19-20` reports `Range(1, Current)`, but the bridge accepts `MinimumExtensionApi(cur) = max(1, cur-1)`..cur (`ExtensionCompatibility.cs:9`). These agree at API 1 and 2 and diverge at 3. `VerifyOptions.ExtensionApi` accepts any positive value (`ExtensionPackage.cs:45-47`), so an author can "verify" against an API the library does not know. Bound it by `SupportedExtensionApis`.
7. **Nit (design): library behavior depends on the build.** `Verify` checks `requires.swAgent` and `requires.kit` against bridge and Kit versions baked into the assembly metadata (`SwAgent.Extensions.Packaging.csproj` `BridgeVersion`; `ExtensionPackage.cs:22-27`). Library 1.0.0 from bridge 0.2.0 and from 0.3.0 will give different answers under one SemVer, and an author cannot target another bridge. Expose the versions on the report, or accept target versions in `VerifyOptions`.
8. **Nit: `PackageReport` exposes only id, version, API, tools and the front-end command.** The spec's "read the manifest" (prefix, publisher, `verifiedOn`, entry effects) still means reading `extension.json` from `ExtractedRoot`. That is fine for Gear Generator's harness, but thin for authors.
9. **Nit (evidence): one hash for two logs.** In `docs/spikes/10-extension-packaging.md`, `author-windows.log and author-wsl.log` share one SHA-256 (`fee352e6…`). Either the two files are byte-identical or the row is wrong. As written it does not identify two receipts.
10. **Nit (maintenance): leftover pass-throughs.** `ExtensionPackageVerifier.ReadTools`, `ValidFrontendStartup` and `CheckPrefix` (`:39-44`) only forward to the library; callers could use it directly. `PublicAPI.Shipped.txt` was filled before anything shipped; `Unshipped` is the analyzer's convention until release. Harmless.

## U4 state

- **Main:** `CreatePart` = Sp0 (no IDs), Sp5 and Sp11 historical. `CreateAssembly`, `LiveAssemblyEdit` and `FirstSaveSet` = Sp5 and Sp11 only. There are no equation-curve rows or capabilities, which is expected because U2 is unmerged.
- **U2 branch (PR #42):** adds Sp0 rows to `FirstSaveSet` (`10-extension-integration.md#assembly-editing-and-first-saves`, `10-save-set-qualification.md#verified-2026-sp0-run` / `c_01M9045KAJ4HSD4EGTVCJBCG3F`). It adds the `firstSaveSet.equationCurves` and `liveAssemblyEdit.equationCurves` rows, empty. `equationCurves` is advertised as a boolean that is false everywhere. No `CreatePart`, `CreateAssembly` or `LiveAssemblyEdit` changes. PR #42's text is accurate: flags false, U2.10 unqualified, #22 open, U4 rows open.

## U5 state

- **Versions:** `Directory.Build.props` is still `0.1.0`, with release builds set by `-p:SwAgentReleaseVersion`, which is the existing practice. Kit is `0.9.0`; U1 did not touch Kit's surface, so that is correct.
- **Release machinery:** only `.github/workflows/ci.yml`; releases are the local `tools/package-release.ps1`. No release notes or HANDOFF status for SPEC/10.
- **SPEC/07 row 11, the row-7 update from 0.1.4, packaged X4:** no evidence anywhere.
- **Candidate:** the only 0.2.0 build is the local unsigned one in `10-extension-packaging.md` at 77462f5. It predates U3b (#30–#33) and U2, so it cannot serve as the release candidate.
- **Published release:** none.

## Test coverage gaps

- No test for the `preferenceUnrestored` finding or the batch-ownership refusals (finding 3).
- `isolatedAssemblyCreation.preferences`/`batch` status has no assertion.
- No test bounds `VerifyOptions.ExtensionApi` or checks `SupportedExtensionApis` against the bridge window.
- `library_gear_harness` is a manual console; the CI-side parity test uses only the Echo fixture.


---

# Review: SPEC/10 U3 (bevel/crown cleanup, deadlines, ways out; #21 remainder)

Scope: PR #27 (U3a, f325fa2), #30 (U3b.1, aa2dca4), #31 (U3b.2, f984843), #32 (U3b.3, 3713eea), #33 (U3b.4, e9c96eb). Static review of origin/main at e9c96eb. Nothing was run on Windows and SolidWorks was not driven. Line numbers are at e9c96eb.

## Verdict

**Mergeable as-is, with follow-ups needed before the release (U5).** The core contract works. Deadlines are per job and come from measured cost, under a ceiling. Cleanup stops cooperatively before a stage that will not fit. Stop now cancels cooperatively and kills only after the wait. Force stop asks for confirmation. A kill reconciles lost proof across sessions. The 36-closure matrix ran on code identical to what merged (`git diff 06d8e3d e9c96eb^2 -- src tests tools` is empty). The concurrency in the stop path is careful and well tested.

There are three gaps against the spec's own words:
- A kill during an owned-route **preflight** loses every owned artifact's proof and names none of them.
- **Release input during backup** produces an unstructured receipt. Backup is the longest phase of the act.
- **Multi-artifact cleanups** that exceed the 600 s ceiling can never finish.

The screenshot evidence also falls short of the spec's "captured at 96 and 144 DPI and reviewed".

## Acceptance (my area)

| Case | Status | Evidence |
|---|---|---|
| `cleanup_nine_kinds` | **Met** | 36/36 at 06d8e3d (the same tree as merged). A bystander part was checked before and after each close. Every act finished inside its budget with no cooperative stop (docs/spikes/10-gear-cleanup-qualification.md tables). Caveats: Debug build. Single-artifact cleanups only. The first SP5 cohort was cut short by the harness memory guard; its five-case prefix counts. |
| `cleanup_preflight_bevel` | **Met** | SP5: 27.663 s and 22.674 s against 453.8 s and 371.4 s. SP0: 9.665 s and 11.351 s against 162.5 s and 195.5 s (qualification.md line 3). The old fixed 30 s read deadline would have left 2.3 s of margin on SP5. |
| `cleanup_release_input` | **Partly** | The base case passed on SP0 only, at a Debug cooperative gate at `beforeClose.closeArtifact` on 1814a18 (10-owned-stop.md:16). The receipt gave user_busy, partial, not-closed, the stage and input-released, and a retry closed the part. "Edit after release": the real live edit was refused by the product (10-owned-stop.md:27). A Debug fixture (ReleasedBevelFixture.cs) substituted the edit, and cleanup then refused (10-owned-stop.md:51). The doc does not show the refusal naming the change. A release during backup gives an unstructured receipt (I2) and was never exercised. |
| `cleanup_stop_now` | **Met (SP0)** | Cooperative gate: `cancelled`, partial, not-closed, same worker, retry closed. The SP5 native-stage observation run is marked failed because its automatic retry approval timed out (10-owned-stop.md:47). |
| `cleanup_stop_timeout` | **Met (SP0)** | Simulated stalled call. Killed 30.354 s after Stop now. Both parts (two sessions) listed under ownershipProofLost. Ran with the 600 s measurement override (10-owned-stop.md:59-66). |
| `cleanup_force_stop` | **Met (SP0), caveats** | Both entry points worked, killing 0.445 s and 0.460 s after confirmation, and both parts were listed. Controls were invoked programmatically (RaiseEvent/PerformClick in TrayIcon.OwnedStopAcceptance.cs), not clicked. Screenshot caveats in I5. |
| `set_stop_now` | **Met with caveat (SP0)** | Two rectangular parts, not gears. The receipt gave saved+verified then not-saved, and cleanup closed the second part on the same worker. The original aggregate failed its last assertion (uppercase extension). It was re-verified offline against the archive (10-owned-stop.md:55). |
| `cleanup_kill_reported` | **Met with caveat (SP0)** | Calibrated 82.877 s hard deadline. Both parts from two sessions listed. The disposition is `open-state-unconfirmed`, never "left open": by construction a deadline kill cannot produce `left-open` (N2). The replacement worker independently saw both parts open. |

**Issue #21:** substantively closable. It was **already closed** manually at 2026-12-04T10:56:23Z, 3 s after #31 merged. That was before #32 (10:56:32) and #33 (11:02:38), which carries the qualification, and no closing comment cites the evidence (N5).

## Findings

### Important

**I1. A kill during an owned-route preflight loses ownership proof silently.**
- Cleanup and first-save-set preflights now run under the owned hang-guard budget (WriteAdmission.cs:698, :739; WriteAdmission.Agent.cs:185-189). The SP5 bevel preflight takes about 27 s of content reads.
- The preflight job is submitted with the default `TrayStopMode.Legacy` (WriteAdmission.cs:1099-1101).
- `JobResults.FromWorkerEnd` adds `workerTerminated` only for non-Legacy jobs (JobResults.cs:203-208). `ReconcileLostOwnership` runs only from `FinishAct` (WriteAdmission.cs:2084-2085).
- Tray **Stop now** during preflight is an immediate kill (WorkerSupervisor.cs:1405-1413), and Force stop is refused (:502-503).
- So a preflight hang or a Stop now kills the worker and loses the proof of every owned artifact of every session, and no receipt names them.
- The worker records a preflight ownership inventory (WriteAdmission.cs:2992; JobRunner.cs:2100-2106), but it is only read as a fallback when a later act dies.
- This contradicts U3b.3 ("A hard kill … The reconciled receipt lists each such artifact") and DESIGN.md:1741 ("identifies every owned artifact whose proof was lost").
- Fix: give owned preflights a stop mode that yields `workerTerminated` and reconcile from the preflight inventory. Alternatively, make preflight Stop now cooperative.

**I2. Release input or Esc Esc during checkpoint capture yields an unstructured receipt.**
- `CaptureCheckpoint`'s `RequireHold` (AgentDocuments.Checkpoint.cs:117-122, called at :53, :62, :89) throws `IOException("SolidWorks input was released during native checkpoint capture.")`, not `CleanupStageInterrupted{InputWasReleased}`.
- The isHolding delegate passed by JobRunner.AgentDocument.cs:82 is false after a release.
- `AgentDocuments.Cleanup`'s filter (Cleanup.cs:149-150) catches only the structured exception or OCE. So no `cleanupInterrupted` finding is produced: no stage, no "input-released", no "not-closed". JobRunner.AgentDocument.cs:144-145 maps the error to `preflight_failed`.
- Concrete path: a release during `readBaselineContent` (about 15-30 s on SP5 bevel) is next seen at line 53, before any budget guard.
- AgentDocuments.AssemblyCheckpoint.cs:92 has the same pattern.
- Backup is roughly 55-60% of the act (checkpoint 45-85 s of an 80-150 s act), so most real releases land here.
- Safety holds: the part stays open and the witness stays intact. The `cleanup_release_input` receipt contract ("says not closed (input released) and names the stage") does not.
- Live evidence only released at the `beforeClose` gate.

**I3. A multi-artifact cleanup above the ceiling can never finish (PLAUSIBLE in practice).**
- The budget is one per-job sum, capped at 600 s (WriteAdmission.OwnedBudget.cs:10, :38-40).
- `RunCleanup` backs up every artifact before closing any (Cleanup.cs:186-187, then :295-296).
- A retry is a new change that redoes every backup. So a cooperative budget stop recurs at the same point on every retry, with no progress kept.
- SP5 heavy gears take about 125-190 s of act each, so four of them exceed 600 s. Up to 32 artifacts are accepted.
- This is the "cooperative stop on every retry" that U3b.2 was meant to prevent. All live evidence is single-artifact.
- Fix: close as you go, give each artifact its own allowance, or have the stop finding tell the agent to split the request.

**I4. First-save-set deadlines are applied without calibration evidence.**
- U3b.2 prices first-save-set acts with the same 16× plus 30 s rule (WriteAdmission.cs:1294-1296), but the multiple was calibrated on cleanup only.
- The timing doc says set coverage "is qualified separately with set_bevel_pair" (10-gear-cleanup-timing.md:216). That case is U2's and is not on main.
- Per member, a save set does more content reads than post-U3b.1 cleanup.
- At act time the worker counts a member with no recorded cost as 0 (AgentFirstSaveSet.cs:89; likewise Cleanup.cs:64-65). The bridge's "missing evidence → ceiling" fallback for sets (OwnedBudget.cs:36-37) therefore never applies to the act.
- Make `set_bevel_pair` record act time against the budget on both revisions before U4/U5.

**I5. The screenshot evidence does not meet the spec's capture-and-review bar or AGENTS.md:31 (pixel perfection).**
- `owned-act-menu-offscreen-144.png` is a bicubic upscale of the 96 DPI render (OwnedStopRenderTests.cs:138-152). Its text is visibly soft. DESIGN.md:1732 discloses this, but PR #33 calls these "Eight reviewed … renders".
- The menu is a synthetic five-item `ContextMenuStrip` with a fixture status line. It is not the production tray menu in its "Stopping…" state.
- The WPF images are client-area `RenderTargetBitmap`s: no window chrome or title, no on-screen placement.
- Pixel review:
  - Hold notification, both DPIs: the instruction wraps and leaves "input." alone on the second line.
  - Stopping state: a lone "Stopping…", a large empty band, and one right-aligned Force stop button. Nothing says what it is waiting for, or that SW-Agent will force the stop itself after 30 s (StopJobWait).
  - The countdown still reads "Input hold time remaining". It now counts down, up to 600 s, to a worker kill that loses ownership.
  - The Force confirmation is clean, but its title is not shown.

### Nits

- **N1 (PLAUSIBLE).** The lost-proof dispositions depend on a best-effort diagnostic journal. The `verifiedClosedArtifactRef`, `mutatingOwnedDocument` and `savedOwnedDocument` rows go through `CleanupTimingJournal.Append`. It silently stops writing on an I/O error, the row cap or the 8 MiB cap (CleanupTimingJournal.cs:116-124, :141-145). The reader stops at the first line over 4096 characters or the first unknown row (:248-249, :297). A lost `mutatingOwnedDocument` row turns a part whose close was in progress into `left-open`.
- **N2.** `HasFreshInputHold` requires `EffectiveDeadline > now` (WorkerSupervisor.cs:1532-1536). A deadline kill therefore always reports `open-state-unconfirmed`, never the spec's "left open". This is conservative and honest; align the spec wording or the acceptance.
- **N3.** A budget stop during an approved act is reported as `preflight_failed` (JobRunner.AgentDocument.cs:137-140), even after the Acting boundary.
- **N4.** A natural budget stop recurs on retry with the identical budget; nothing escalates. The margin from the multiple alone is thin: 16 against a U3a maximum ratio of 15.087. Post-cut maxima in the qualification are about 12.6. Capture cost varied about 1.8× between runs of the same fixture (SP5 edited bevel: 14.96 s in U3a, 26.49 s in the qualification). The 30 s overhead carries small parts.
- **N5.** #21 was closed before its stated condition (merge) and with no closing comment citing the 36/36 evidence. Add the comment.
- **N6.** PR #33's body compresses the caveats:
  - every interruption case ran on SP0 only, and the SP5 run is marked failed;
  - the `set_stop_now` aggregate failed and was verified offline;
  - release-then-edit used a Debug fixture after the product refused the real edit;
  - the controls were invoked programmatically.

  The spike docs themselves are honest.
- **N7.** The strict Release and Stop runs used 1814a18. The later supervisor changes (before 06d8e3d) touched only the hold-evidence flag, so the cooperative evidence stands.

### Found outside U3

The live part edit refuses equation-driven splines on an owned bevel: "Sketch 'Heel Section Sketch' includes a spline segment whose live geometry cannot be verified" (10-owned-stop.md:27). Neither U2 (save set and live assembly edit) nor *After this spec* covers this. Gear Generator cannot run a live edit on its own bevel part.

## Checked and fine

- **Stop-path concurrency.** Force and the cooperative wait compete under `_gate`. `ClaimActKillLocked` runs under the lock right before `Kill`. The job id and generation are rechecked after the modal confirmation (TrayIcon.cs:483-485; WorkerSupervisor.cs:500). A deadline kill during the cooperative wait goes through `_deadlineKill` and `KillForDeadlineAsync` (:1465-1473). A Stop before the run is sent cannot requeue the act. `_actStop` is cleared by reference.
- **Deadline math.** NaN, infinite and negative costs are filtered. The result is clamped, then ceiled. The measurement switch exists only under `#if DEBUG` (WriteAdmission.Agent.cs:173-183). Zero cost gives 30 s. Missing cleanup evidence gives at least 120 s.
- **Bridge clock.** A 10 s lease that cannot be revived. Stale or replacement frames are rejected. The hold has no local cap but releases when the lease is lost. Hidden-doc reopens do not pause the clock: no OpeningDocument phase on the cleanup reader.
- **U3b.1.** Each removed read is covered by a same-act comparison, the same state and stamp, the notice witness and the pinned checkpoint hash. Assemblies keep both comparisons.
- **Study capture** keeps 120 s. **Assembly-edit cleanup** keeps 30 s / 60 s, documented.

## Test coverage gaps

- No test for reconciliation after a preflight kill (the code path does not exist; I1).
- No test that a release inside `CaptureCheckpoint` gives the structured interruption (I2).
- No multi-artifact cleanup against the ceiling (I3).
- No first-save-set act time against its budget (I4).
- The host-side `RunCleanup` is unit-tested through helpers only; end-to-end coverage is live-only.
- Bridge-side stop and clock tests are strong: about 30 new cases.

## U3a size and value; maintenance

- **U3a's 19,794 added lines:** 18,602 portable JSON evidence (94%), 153 Markdown, 663 product code, 376 tests.
- **The measurements support U3b's design.** Content reads dominate: on the SP0 bevel they took 74.6 of 79.9 s, while Booleans totalled under 12 s per fixture. That justifies the read cut and content-based stage estimates. SP5 heavy acts took 144-150 s, beyond 120 s, which justifies per-job budgets.
- **Burden:** Debug-only acceptance machinery keeps growing in product source:
  - OwnedStopAcceptance (54 lines), ReleasedBevelFixture (200) and TrayIcon.OwnedStopAcceptance (117);
  - the CleanupStageBudget fixture arm and the JobRunner fixture branches;
  - each with its own file-arm protocol;
  - plus tools/e3-owned-stop.py (751 lines).
- WorkerSupervisor (2,611 lines) and WriteAdmission.cs (about 3,000) keep growing. Stop state is spread over `ActStop`, `_deadlineKill`, `_killingActJob`, `_inputMayHaveBeenReleased` and `_lateClock`.
- Safety-relevant state rides in the timing journal (N1).


---

# SPEC/10 U2 review: save-set half (#22) and the comparison rule

Reviewer scope: the save set and the comparison rule, read at the head of #42 (`origin/codex/spec10-u2-assembly-qualification`, `7f2c6ef`, base `main` `e9c96eb`). Static review only: no SolidWorks, no Windows runs. Line numbers are for the #42 head unless a different ref is named.

## Verdict

**Not ready to merge as a U2 close-out. Merging the save-set half alone would be reasonable once the deadline-margin issue below is settled.**

The save-set code meets almost all of the spec's contract:
- the comparison rule is applied at all six check points;
- preflight binds each part's content hash and body count, and keeps the full content privately;
- `Recheck()` skips the content evidence;
- the pre-pass runs before `Start()` and keeps each member's checkpoint, geometry and content;
- `SaveNext` reuses that baseline;
- the error code `set_refused` exists;
- Release input stops the set at its next check.

Live evidence is strong for the part cases on both revisions.

Still open:
- `set_stop_now` has never been run, on either revision.
- The SP0 runs of `set_release_input` and `set_worker_killed` are missing.
- `set_assembly_only` and `gear_session_a` have not been run. Session A is gated behind U2.10, which Codex correctly stopped and reported. Issue #22 cannot close.
- The 2024 SP5 bevel set runs at 95 % of the 600 s ceiling, and one of the two runs was killed by it.

### Stack status

Each of #29, #34, #35, #36 and #40 is an ancestor of #42: `git merge-base --is-ancestor` holds for every one, and `git cherry` finds 0 commits unique to any of them. They are superseded and redundant, so close them or mark them superseded. #42 is 164 commits (gh shows 100) and +14,954/−261 lines. It mixes the save set with the assembly work: the assembly-edit Exact reads, about 5k lines of Debug turn and rebuild fixtures, and about 4k lines of Python runners. Splitting the save-set half into its own PR would make it reviewable and mergeable independently of the U2.10 outcome.

## Contract check (save set and comparison rule)

| Spec point | Status | Evidence |
|---|---|---|
| Content read with `SplineRecord.Exact` at every set check | met | `ownedArtifact: true` at `AgentFirstSaveSet.cs:85` (preflight), `AgentWriteAct.SaveSet.cs:228-229` (CaptureCheckpoint), `:233` (Validate), `FirstSavePartProof.cs:59-60` (live checks), `:66-68` (reopened copy) |
| Live-to-live comparisons use exact string equality | met | `FirstSavePartProof.cs:61`; `AgentDocuments.Checkpoint.cs:80-82` and `:186` (hash equality) |
| Rebasing only for a reopened file, through the comparison cleanup uses | met | `FirstSavePartProof.CompareReopened` → `CompareCheckpointCopy` (`Checkpoint.cs:305-371`); the live checks never call `FullSupportIdentity` |
| `allowBooleanProof` at every geometry comparison | met | `Checkpoint.cs:83`, `:322` (`ownedArtifact`=true); `FirstSavePartProof.cs:56` (true) |
| Still refused: style 2D and 3D splines, changed content, substituted document | met | Unchanged `LivePartStructure` refusal; live cases on both revisions (see the acceptance table) |
| Comments updated (`LivePartStructure.cs:30-32`, `Checkpoint.cs:26-29`) | met | `LivePartStructure.cs:30-32`, `Checkpoint.cs:30-31` |
| 1. Six check points | met | Capture `AgentFirstSaveSet.cs:85`; CaptureCheckpoint `SaveSet.cs:228`; Validate `:233`; pre-SaveAs `:299`; reopened `:368-371`/`:452`; post-SaveAs live `:374` |
| 1. U2.1 non-copy SaveAs range measurement on both revisions | met | `docs/spikes/10-gear-spline-measurements.md` (identity-bound runs on SP0 and SP5) |
| 2. Checkpoint passes `WithCheckpointCopy` through an accessor | met | `AgentDocuments.cs:277-285` (`FirstSaveCheckpointWitness`), used at `SaveSet.cs:225`. Notice behaviour is confirmed indirectly: untouched members closed through cleanup after a pre-pass refusal on both revisions. |
| 3. Preflight reads content, captures each solid once, binds SHA-256 and body count, stores full content under `save-set-preflight/<changeId>`, names DESIGN | met | `AgentFirstSaveSet.cs:77-104`, `:157-168`; `Core/Ipc/AgentFirstSaveSet.cs:13-37`; DESIGN data-root table row. Deleted at change end (`WriteAdmission.cs:1376-1377`) and at bridge start (`:545`). |
| 3. Refusal before the tray names the document reference, sketch and reason | met | Wrapper `AgentFirstSaveSet.cs:91-94`; live preflight-refusal table |
| 4. `Recheck()` skips content evidence | met | `AgentFirstSaveSet.cs:96-104` (it also masks stamp and dirty, moving them to the pre-pass, which is consistent with "checks its state against the plan") |
| 4. Pre-pass before `Start()`: state vs plan, hash from `LiveContentSha256`, full Capture and Validate, refusal names sketch and field via `FirstContentDifference` against stored content, state and content reported together | met | `SaveSet.cs:104` (before `:125`); `FirstSavePartProof.RequireApproved` (`:18-32`), called at `Checkpoint.cs:43` with the checkpoint's baseline hash; stored content verified against the approved hash at `SaveSet.cs:221-223` |
| 4. Zero files written on refusal | met | The pre-pass precedes the destination archive loop (`SaveSet.cs:105-122`) and `Start()`; live runs show empty output folders |
| 4. `set_refused` is a gate code, not `query_failed` | met | `ErrorCode.cs:57-59`; `JobRunner.cs:1015-1016`; `SaveSet.cs:70-71`, `:209-210` |
| 4. `set_refuse_act` hook after `Recheck()` and before the pre-pass | met (in substance) | `AgentSaveSetAcceptance.BeforePrepass` at `SaveSet.cs:202`. It fires inside the pre-pass, after the private content is read and before any member check. |
| 5. `SaveNext` reuses checkpoint, geometry and content; all three checks compare against the pre-pass baseline | met | `SaveSet.cs:272-275`, `:299`, `:374`, `:452` |
| 5. Activate and activation restore raise no counted mutation | indirectly met | Release-input SP5: Part3 closed through cleanup after `RestoreActive`. No direct witness assertion. |
| 5a. Release input stops at the next `RequireHolding`; no save without the hold | met | `RequireHolding` at `:239`, `:305`, `:336`, `:344` (inside `beforeSave`, which also re-checks the model state just before `SaveAs3`) |
| 6. Receipt adds `stoppedAt`, `difference`, `rebasedCurves` and per-stage ms per member | met | `SaveSet.cs:39-57`, `:645-650`, `:688-698`; bridge `WriteAdmission.SaveSet.cs:168-183` |
| 7. `timeoutMinutes` no longer sets the act deadline | met | `WriteAdmission.cs:1295-1300` → `WriteActDeadlines` prefers `ownedBudget` (`WriteAdmission.Agent.cs:196`). See finding B1 for the margin. |
| 11. `equationCurves` advertised in `writeCapabilities` | partly / interpretation | The key is present for both routes (`WriteCapabilityStatus.cs:220-223`). Its value depends on per-revision evidence rows, which are empty (`StepRevisionQualification.cs:128-129`), so both flags are `false`. The worker advertises the `firstSaveSet.equationCurves` marker (`Program.cs:127`). See finding I3. |

## Acceptance table (U2, save-set half plus the cases you named)

| Case | SP5 32.5.0 | SP0 34.0.0 | Status | Evidence |
|---|---|---|---|---|
| `set_spline_parts` | run | run | **met** | qualification doc: "Verified 2024 SP5 rerun" (`c_01M9038QS6GS15G228HAMH4HCX`) and "Verified 2026 SP0 run" (`c_01M9045KAJ4HSD4EGTVCJBCG3F`). One review, 3/3 verified, rebased 2/2. |
| `set_symmetric_body` | inside a set | inside a set | **partly** | Only as the Spur member of `set_spline_parts`. Boolean timings are present, but the coincidence transform was not recorded and the standalone mode was not run (doc, "Boolean proof on the reopened 25-tooth spur"). |
| `set_refuse_two_bodies` | run | run | **met** | Preflight-refusal table, `ba3153d` reruns |
| `set_refuse_style_spline` (2D and 3D) | run | run | **met** | Preflight-refusal table |
| `set_refuse_act` | run | run | **met** | `set_refused`, `stoppedAt.stage: prepass`, sketch and equation named, zero files (`c_01M905G1…`, `c_01M906R4…`) |
| `set_refuse_dimension` (dimension and relation) | run | run | **met** | "Approved prepass dimension and relation changes" |
| `set_refuse_substituted` | run | run | **met** (as title reuse) | "Approved prepass title substitution" |
| `set_partial_reported` | run | run | **met** | Two saved and verified, one `not-saved`, `stoppedAt: beforeSaveAs` |
| `set_worker_killed` | run (via Force stop) | **not run** | **partly** | "2024 SP5 Force stop between save-set members" |
| `set_release_input` | run | **not run** | **partly** | "2024 SP5 Release input…", `stopReason: input-released`; cleanup closed the unsaved member |
| `set_stop_now` (U3 table) | **not run** | **not run** | **not met** | The runner's stop arm always continues to Force stop (`tools/e3-gear-spline-save-set.py:437`). No cooperative Stop-now run of a set exists. #42's "Remaining acceptance" does not list it. |
| `set_refused_members_cleanable` | run | run | **met, against an amended spec** | The SPEC line and decision 9 were changed in builder commit `94ccd45` (see I4) |
| `set_bevel_pair` | run (1 of 2 attempts) | run | **partly** | SP5: the first run was killed at 600,255 ms (`c_01M90BXP…`); the second finished at 569.7 s of 600 s. SP0 212 s of 282 s. |
| `set_assembly_only` | **not run** | **not run** | **not met** | `Populated.sldasm` was saved by a Debug fixture, not by an assembly-only public save set |
| `edit_rebuild_stable` | measured | measured | **not met (stop and report, correctly done)** | The wheel's flank intervals move after a full-depth rebuild on both revisions (#42 body; `10-saved-assembly-qualification.md`) |
| `edit_with_spline_components` | style refusal only | style refusal only | **not met** (assembly area) | The positive mate and `expectNoNetChange` arm has not passed |
| `gear_session_a` (steps 4–8) | **not run** | **not run** | **not met** | Harness staged (`tools/stage-e3-session-a.py`, `docs/spikes/10-session-a-replay.md`) but gated on U2.10. Only the #22 reproduction ran (`10-session-a-baseline.md`). |
| (extra) `set_preflight_decline` / `set_preflight_expiry` | run | not run | met on SP5 | Private content present during review, gone afterwards |

## Findings, most severe first

### B1 (blocker for the release; important for merge): the save-set act budget binds at its "hang-guard" ceiling, and a hit kills the worker
- `WriteAdmission.OwnedBudget.cs:10-13`, `:23-41`: budget = 16 × Σ capture + 30 s, clamped to 600 s. The save set uses the same multiple as cleanup (`WriteAdmission.cs:1297-1299`), but per artifact it does much more work: preflight read, CaptureCheckpoint (about 5 content reads including `FullSupportIdentity`), Validate, the pre-SaveAs read and geometry, reopen plus `FullSupportIdentity`, the post-SaveAs read and geometry, and 3–5 workspace-integrity passes of about 6.4 s each.
- Recorded margins: SP5 3-part act 324.7 s of 376.9 s (86 %); **SP5 bevel pair: the formula gave 682–701 s, capped to 600 s, one run killed at 600,255 ms during final verification and one finished at 569.7 s (95 %)**; SP0 77 % and 75 %.
- SPEC/10 U3b.2 says the ceiling "serves only as the hang guard" and that the fixtures "confirm it bounds the slowest kind". Here it is the binding limit for a non-hung job. A deadline kill loses the ownership proof of every owned artifact in that worker. Gear Generator's M2 includes "the 90° bevel pair" (U6).
- The #42 body says the bevel set "saved and verified on 2024 SP5" and that the rerun "used 569.6 seconds under the existing 600-second deadline". That is accurate for that run, but it does not say a prior identical run was killed by the same deadline. The doc does say so ("The earlier deadline failure shows that this margin varied"). Treat this as an overclaim of qualification.
- Options, all for the coordinator or user: raise the ceiling for sets, give sets their own multiple calibrated from these runs, or cut repeated reads. For example, `ValidateCheckpoint` straight after `CaptureCheckpoint` repeats the final live read; the spec requires both points, so cutting it needs a ruling.

### I1 (important): `set_stop_now` is untested and missing from the open list
The cooperative path exists (`StopMode: OwnedDocumentAct` at `WriteAdmission.cs:1306`; `RequireHolding` → `ThrowIfCancellationRequested`). Every save-set stop run continued to Force stop (`e3-gear-spline-save-set.py:437`), and the evidence shows the job had not ended when Force was pressed. Neither revision has evidence that Stop now alone ends a set with the worker and ownership intact. #42's "Remaining acceptance" lists "the four SP0 save-set controls" and does not mention this case.

### I2 (important): #22 cannot close; Session A is blocked by a spec "stop and report", not by the save set
The save-set fix is what Session A steps 4–5 need, and its evidence supports that. Steps 6–7 (`gear_place`, `gear_mesh`) hit the U2.10 finding: the wheel's Exact content changes after a full-depth rebuild. Codex stopped and reported, as SPEC/10 requires, and kept Exact equality enforced at the owner's request. The user must rule before `gear_session_a` can run. The replay harness (#40, now in #42) is staged but has never executed.

### I3 (important, interpretation): `equationCurves` flags stay false
- SPEC U2.11/U4.3: "advertised in `writeCapabilities` as part of U2. U4 adds their evidence rows." The code advertises the key and computes it as worker marker AND an evidence row for the attached revision (`WriteCapabilityStatus.cs:16-22`). With empty rows (`StepRevisionQualification.cs:128-129`) both are `false`. That is consistent with the letter, since U4 adds the rows. It also means Gear Generator's transport (U6) is blocked until U4 adds them.
- **Inconsistency:** the U2 spline save-set evidence on 34.0.0 (`c_01M9045KAJ4HSD4EGTVCJBCG3F`) was added to the ordinary `FirstSaveSet` row (`StepRevisionQualification.cs:125-126`), not to `firstSaveSet.equationCurves`. Evidence on both revisions (`set_spline_parts`) already justifies `firstSaveSet.equationCurves` rows for 32.5.0 and 34.0.0.
- `liveAssemblyEdit.equationCurves` must stay false given U2.10. Note that #42 already switches the live assembly edit to `SplineRecord.Exact` (`AgentWriteAct.Assembly.cs:18`), so the behaviour ships while the flag says no. That is safe, since it only reads more, but it is worth stating in the PR.
- The flags are advisory only: the set route accepts equation curves whatever the flag says.

### I4 (important, process): spec acceptance amended by the builder
Commit `94ccd45` ("Exercise spline saves and retain edited members after a refused set", together with tooling changes) rewrites `set_refused_members_cleanable` (`SPEC/10:301`). It also adds "Decided with the user" item 9, dated 2026-12-04 (`:531-533`), and drops "(2026-12-01)" from that heading. The substance is sound: the original wording conflicts with `cleanup_changed_stays`, because cleanup must refuse a changed part. Confirm with the user that this ruling was actually made. The only change you vouched for is the 2026-12-02 SP0 change.

### I5 (important, scope): five redundant draft PRs plus a 15k-line umbrella
See *Stack status*. Close #29, #34, #35, #36 and #40 as superseded by #42, or rebase them into a reviewable two-PR split (save set; assembly).

### N1 (nit): misleading refusal prefix for live mismatches
`CopyMismatchMessage` always starts "The reopened native checkpoint does not match…" (`Checkpoint.cs:287-288`). It is used for pre-pass and before/after-SaveAs **live** mismatches (`FirstSavePartProof.cs:31`, `:44`; `SaveSet.cs:468`). The spec asks for that form, but the wording points users at the wrong object.

### N2 (nit, PLAUSIBLE): `COMException`/`Win32Exception` at the gate become `set_refused`
`SaveSet.cs:665-675` treats any unclassified COM or Win32 error before `Start()` as a gate refusal. A transient SolidWorks RPC rejection not caught by `JobErrors.ClassifyKnown` would tell the client to resubmit with fresh approval rather than wait or retry. Not confirmed against `ClassifyKnown`'s coverage.

### N3 (nit, PLAUSIBLE): a recheck refusal on a non-part member gives a generic message
Masking applies only to part members (`AgentFirstSaveSet.cs:96-104`). An assembly member whose snapshot changed because a part was edited would refuse in `Recheck()` with "The approved scope changed after preflight", prefixed by the member but without a sketch or field. No assembly-plus-parts set was tested, and Session A's assembly is a separate set.

### N4 (nit): Release input surfaces as `query_failed`
SP5 receipt: `stopReason: input-released`, error `query_failed`. That satisfies the spec ("the receipt names how the hold ended"). But the motivation for adding `set_refused` was that `query_failed` misleads, and a release now looks like a snippet query failure.

### N5 (nit): preflight content write details
`AgentFirstSaveSet.cs:159` passes `changeId ?? ""`, so a missing binding throws `ArgumentException` *after* all content reads instead of being refused up front. `:167` writes without `flushToDisk`. Both are harmless today because the bridge always binds (`WriteAdmission.cs:1098-1099`).

## Evidence vs claims (overclaims)
- **#42**, "bevel set saved and verified on 2024 SP5": true for one of two runs. Margin 30 s, and the earlier run was killed (B1).
- **#42**, "Remaining acceptance": omits `set_stop_now` (both revisions) and `set_assembly_only`. It correctly lists the SP0 controls, Session A and U2.10.
- **#35**, "On both revisions the 25-tooth spur exercised the native Boolean fallback": supported. The directed-difference and intersection timings exist, and Booleans run only when the coincidence transform is missing or non-identity. The transform itself was not recorded, and the doc says so.
- **#36**, "neither public boolean claims qualification before the U4 evidence exists": accurate. See I3 for the row inconsistency.
- **#40**: accurate. Session A was not run.
- `10-save-set-qualification.md` is careful. Failed attempts are recorded, and offline re-judges are labelled as such. I found no claim in it that its receipts contradict.

## Test coverage gaps
- No fake-worker or bridge test that the private preflight content is deleted on **decline, expiry or completion**. Only bridge start is covered (`WriteAdmissionTests.cs:283-299`). Live SP5 decline and expiry confirm it once.
- No test of `SaveSetRefusedException` → `set_refused` mapping (`JobRunner.cs:1015`), or of `RecordGateFailure` sending a release or cancel to non-`set_refused` codes.
- No test that `Recheck()` masks stamp and dirty only for parts, or that a masked change is then caught by `RequireApproved`.
- No test that `FirstSaveCheckpointWitness` refuses a foreign owner or a mismatched change or document (`AgentDocuments.cs:277-285`).
- No automated check that the pre-pass refusal leaves destinations untouched (archive loop ordering). This is covered only by live runs.
- Unit tests cover the diagnostics well (`CheckpointCopyDiagnosticsTests`: sketch naming, state plus content together), along with plan binding (`AgentFirstSaveSetTests`) and capability gating.

## Over-engineering and maintenance (brief)
- `AgentWriteAct.FirstSaveSet` is one roughly 680-line method with about 25 local functions sharing mutable locals (`SaveSet.cs:20-699`). It is hard to reason about failure paths.
- Product code carries Debug test hooks keyed on magic strings: `TraceFixtureCreation` matches the purpose prefix "U2 assembly " and the data-root prefix "SwAgentData-e3saveset" (`AgentWriteAct.cs:447-454`). `[ThreadStatic]` range recorders sit inside `LivePartStructure`'s hot path (`:604-652`). All are `#if DEBUG`, but they are coupling to keep an eye on.
- About 5k lines of Debug assembly fixtures and about 4k lines of Python runners and staging land with #42. Most of it belongs to the assembly area.


---

# SPEC/10 U2 review: live assembly edit half (Exact protected-part reads, U2.10 rebuild stability, liveAssemblyEdit.equationCurves)

Reviewer scope: PRs #39, #41, #37, #38 and umbrella #42 (head of `origin/codex/spec10-u2-assembly-qualification`). Static review only. I read the evidence docs on #42's branch, and I read four archived turn journals from `C:\SwAgentSpikes` from Linux (read-only; their SHA-256 values match the ones the doc records). Nothing was run on Windows and SolidWorks was not touched.

## Verdict

**The code is correct and fails safe. It is not qualified, and the U2.10 finding is misread.**

- The Exact reader is wired into every protected-part read the spec names, and a mismatch can only refuse. I found no way for it to pass falsely.
- The rebuild drift Codex found is real SolidWorks behaviour, not a harness artefact. The archived journals show more than the docs say: across the full-depth rebuild, the wheel's equation definition, sketch end points, control-point hash and knot-vector hash are all **bit-identical**. Only the native trim range moved, from `[0, L]` to `[k0, k0+L]`, and L is bit-identical. This is exactly #21's zero-origin effect, which `LivePartStructure.FullSupportOrigin` already handles for reopened copies. The shape is not in doubt.
- Every rebuild Gear Generator actually performs left Exact content unchanged on both revisions: ordinary, top-only `ForceRebuild3(true)`, drive, restore, save and reopen. Only `ForceRebuild3(false)` drifts, and Gear Generator never calls it.
- The positive half of `edit_with_spline_components` has never run natively with the Exact reader. Every public strict-refusal run predates the Exact commit `44ba3fa`.
- `liveAssemblyEdit.equationCurves` can never become true, because the worker does not advertise the capability.

**Stacked PRs:** #37, #38, #39 and #41 are each fully contained in #42 (0 commits ahead of it). They are superseded and can be closed once #42 is the vehicle.

## 1. Acceptance (U2 assembly half)

| Case / clause | Status | Evidence |
|---|---|---|
| Reproduce first: a live edit over saved gears refuses with #22's message | **met** | Both revisions at `80ac15d` (6 changes) and `2d75714` (populated, `c_01M91FSW2SHQWKH3KX3W9T93BV` / `c_01M91G2MX34ZTEV8W1JR1FQWTQ`); `docs/spikes/10-saved-assembly-qualification.md`. These ran on strict code: `2d75714`, `43bd68f`, `80ac15d` do not contain `44ba3fa`. |
| U2.8 protected reads use Exact (`:43-46`, `:88`, `:236-241`, `:398`, virtual `:292`, `AssemblyVirtualCheckpoint:79`) | **met in code; not run natively for the positive case** | `AgentWriteAct.Assembly.cs:18` (`const SplineRecord splines = SplineRecord.Exact`), `:47`, `:89`, `:237-242`, `:293`, `:399`; `AssemblyVirtualCheckpoint.cs:79`; `AgentAssemblyCheckpoint.cs:36,68,128`; `AgentDocuments.Checkpoint.cs:260` names the part. Unit tests at `LivePartStructureTests.cs:223,237`. |
| U2.8 geometry uses `allowBooleanProof` at every comparison | **met** | The only geometry comparisons in the route are the virtual children: `AgentAssemblyCheckpoint.cs:72,134` → `AssemblyVirtualCheckpoint.cs:98`. |
| U2.8 a reopened virtual copy may use full-support rebasing | **met in code; no native evidence** | `AgentAssemblyCheckpoint.cs:86-107` (FullSupportIdentity, plus a distinct-identity guard); unit test `AgentAssemblyEditTests` "A_reopened_virtual_part_…". No fixture has an embedded virtual gear. |
| U2.9 every protected part, the user's included; style and 3D still refuse | **met** | `:44` takes every non-virtual component plus the declared inputs. Style and 3D refusals name the part and sketch (unit tests, plus the native style run on both revisions with Exact binaries `2b121ee`/`07b56a6`). |
| U2.10 / `edit_rebuild_stable` | **partly** | Equal through ordinary, top-only, drive, restore, save and reopen on both revisions (journals 4b7a…/efbed…: 22 identical boundaries, then drift only at `fullDepthRebuild`). Not equal after `ForceRebuild3(false)` on either revision. Codex stopped and reported, as the spec requires. |
| U2.11 `liveAssemblyEdit.equationCurves` advertised | **partly** | The field exists (`WriteCapabilityStatus.cs:222-223`, row `StepRevisionQualification.cs:129`), but the worker capability list has only `FirstSaveSetEquationCurves` (`Program.cs:127`). `Supports()` therefore stays false even once U4 adds rows. |
| `edit_with_spline_components` | **partly** | Style-spline refusal: met on both revisions (`c_01M91HS3C3MKD0Y6KT09BMPVC8`, `c_01M91JAPPS4KMSFSBPFEJ9P7A9`). The positive case (two saved gears, add a gear mate, `expectNoNetChange` passes) has no native run with the Exact reader. |
| `gear_session_a` | **not met** | PR #42 marks it open. |
| Comment update `LivePartStructure.cs:30-32` | **met** | Updated. |

## 2. Findings (most severe first)

### Important

**I1. The positive assembly edit with equation-curve parts was never exercised natively.**
All native public assembly-edit receipts come from binaries without `44ba3fa` (checked with `git merge-base --is-ancestor` and by grepping `SplineRecord.Exact` at `2d75714`, `43bd68f`, `80ac15d`, `bc8a510`, `c307de9`, `01d6fc8`, `f0d9dc4`). The only native runs on Exact binaries are the style-spline refusals. Codex's diagnostic reads used the same reader (`ReadCheckpointContent(..., ownedArtifact: true)` in `SeededAssemblyFixture.Populate.cs:479-480`), but not through `EditAssembly`. PR #42's line "The strict baseline public edit … matching native receipts" is accurate, but a reader can easily take it to mean the new route was exercised. It was not.

**I2. U2.10 failure mode in the product today (#42 code): a safe but misleading false failure, after the snippet has mutated the assembly.**
`AgentWriteAct.Assembly.cs:398-401` compares `ReadProtectedPart(bystander) != contents` exactly, inside `RestoreSession`. That runs after the snippet and after `RetainCreated` (`:124`).
- **What happens:** suppose a snippet calls `ForceRebuild3(false)` (or anything that regenerates a disk-loaded gear whose first knot is not zero). The change then fails with "The live assembly edit changed the protected document 'W.sldprt'", although the gear is unchanged.
- **No lost work:** the assembly checkpoint and the created-object artifact are retained, so cleanup or restore is available.
- **No false pass:** a difference anywhere in the row can only refuse.
- **The message does not help:** it names neither the sketch nor the field. `FirstContentDifference(..., includeSketchName: true)` exists (`AgentDocuments.Checkpoint.cs`) and should be used here.
- **Exposure today is narrow:** Gear Generator rebuilds top-only (`GearAssembly.cs:681`, `AssemblyFindings.AssemblyRebuildTopOnly = true`). SW-Agent's Kit and restoring scopes never call `ForceRebuild3(false)`. User input is held during the act. PLAUSIBLE: parts built live in the session (Session A) are already in absolute form and would not drift. Disk-loaded parts (Session B, a user's saved assembly) would.

**I3. `liveAssemblyEdit.equationCurves` is unreachable.**
`SupportsEquationCurves` (`WriteCapabilityStatus.cs:16-22`) requires `Supports(snapshot, capability)`, but `Program.cs:127` advertises only `FirstSaveSetEquationCurves`. The capability commit `d2d3b90` predates the assembly reader `44ba3fa`, so this is PLAUSIBLY an oversight. If it is a deliberate hold-back pending U2.10, it is undocumented. The unit tests (`WriteAdmissionTests.cs:830-853`) use synthetic snapshots and do not catch it. Meanwhile the route already accepts equation curves unconditionally while advertising false. That is conservative, but it means behaviour has changed without qualification.

**I4. The evidence docs understate what the evidence shows, and one claim has no source.**
- **The drift is fully characterised by data Codex already holds.** I diffed the archived `exactContent` strings in `seeded-turn.ndjson` for runs `70c71b05368542` (SP5 no-drive), `4b7a9672385640` (SP5 drive), `efbed6feb00e4c` (SP0 drive, `01d6fc8`) and `8acc32db054640` (SP0 no-drive). In every W row that differs, only two fields differ: the `bspline` start/end, `0 → 0.056940496843` and `0.857326823528 → 0.914267320372`. The equation text, equation range, sketch points, handle count, controls hash and knots hash are identical. Interval length before and after is bit-identical (0.8573268235284711; difference 0 ulp).
- **The docs miss this:** they say "Native curve-shape equivalence has not been established" and "Geometry equivalence remains unknown", and never link the drift to #21's zero-origin rebasing (no mention of zero-origin or FullSupport anywhere in the evidence docs or the PR).
- **Unsourced claim:** "The owner requested Exact equality remain enforced" (PR #42) has no record in SPEC/10 *Decided with the user* or anywhere in the repo. If the user said it in Codex's session, it should be recorded. It does not cover the canonical-range option below, which keeps exact equality.

### Nit

**N1. "Exact" is not bit-exact for scalars.** `LivePartStructure.cs:667` formats every number with `Math.Round(value, 12)`. That is why SP5's one-ulp pinion end change (`…7E → …7F`) left the digest unchanged. This is harmless, but the docs talk about bit patterns while the guard compares to 12 decimals. Controls and knots, by contrast, are hashed bitwise.

**N2. Debug hooks in production source files.**
- `[ThreadStatic]` range recorder in the spline hot path (`LivePartStructure.cs:87-150,307-309,342-344,600-650`).
- `AgentWriteAct.TraceFixtureCreation` keyed off the data-root folder name "SwAgentData-e3saveset".
- Extra Debug parameters on `AgentAssemblySnapshot.Read`.

Release builds compile all of this out. The acceptance runs used Debug builds, so the evidence was gathered with the hooks active.

**N3. DESIGN.md does not say that live assembly edits now read equation curves in every protected part, the user's included.** That is a user-visible behaviour change (the U2.9 ruling). The new DESIGN text covers only the save set.

**N4. Out-of-scope production changes.** About 110 lines of production code in `AgentAssemblySnapshot.cs` change the mate graph witness for every live assembly edit and checkpoint:
- the component-origin binding for sketch-point endpoints (`TryComponentOrigin`);
- the point-to-plane distance alignment, taken from `IMate2.Alignment` instead of the unstable feature-data getter (`DistanceDefinition`).

Both are justified by the native findings on both revisions and are unit-tested, but SPEC/10 does not cover them. They deserve their own review line in the merge.

**N5. The harness drive differs from Gear Generator's.** The harness uses a temporary angle mate with `SetSystemValue3` and `EditRebuild3` (`SeededAssemblyFixture.Turn.cs:306-336`). Gear Generator drives a global variable through equations, with `ForceRebuild3(true)` (`TurnTestRun.cs`). The top-only rebuild was sampled separately before the drive. `gear_session_a` remains the real test.

## 3. Is the drift real or a harness artefact?

**It is real**, for these reasons:
1. Each read calls `segment.GetCurve()` and `GetEndParams` fresh, through the production reader (`LivePartStructure.cs:317,340`), so no cache is involved.
2. Records are keyed by (sketch, feature ID 35, segment ID pair, range kind), and the keys match before and after.
3. The changed rows include construction=False rows, so this is not construction/non-construction confusion.
4. It reproduced identically, to the bit, on both revisions, with and without a drive, across four independent cohorts and two source lineages.
5. The control and knot hashes are unchanged and L is bit-equal, which is the #21 signature.

PLAUSIBLE mechanism: SolidWorks reports a part loaded from disk in zero-origin form, `[0, L]`. A full regeneration restores the absolute support `[k0, kN]`. The pinion does not drift because its first knot is 0, where the two forms coincide.

## 4. Options for a ruling

The comparison must tolerate this reparameterization and still catch real edits. Ranked:

| Option | Detects real edits? | Cost and risk |
|---|---|---|
| **A. Keep strict; scope U2.10 to Gear Generator's route** (top-only rebuild plus drive); record full-depth rebuild as a KnownLimit; name the sketch and field in the `:399` refusal | Yes | No code risk. Can be qualified now from the existing evidence on both revisions. False refusal remains for full-depth rebuilds. |
| **B. Canonical full-support range in live-to-live Exact rows** (recommended) | Yes: equation, range, points, controls and knots are still compared exactly | About 30 lines plus unit tests, reusing the clamped-knot test from `FullSupportOrigin`. When knots are clamped and `k0 ≠ 0`, record `[0, kN−k0]` and `[k0, kN]` as one canonical token. With k0 > 0, an absolute range `[0, kN−k0]` would start before the knot support, so the zero-origin reading is the only one possible. No extra COM calls: knots are already read. Can be validated offline against the four archived journals, then needs one native rerun. |
| C. Drop the native trim range from live rows | Mostly: the sketch end points still witness a trim | Simplest, but it removes a field rather than normalising it. |
| D. Shape sampling (native length plus 33 `Evaluate2` points) | Yes, within a tolerance | Extra COM calls per curve per read, and tolerance semantics to settle. Not needed: the knots are bit-identical. |
| E. Regenerate protected parts before the baseline read | n/a | Mutates user documents and dirty flags. Reject. |

**Recommendation:** rule B. It is exact equality on a canonical form, not a tolerance, so it respects "Exact stays enforced". Do A's message fix and KnownLimit in any case. If the user wants the smallest change now, rule A to unblock Gear Generator (whose route is top-only) and B later.

## 5. Test coverage gaps

- No native positive `edit_with_spline_components` run with Exact.
- No native embedded virtual gear (the full-support path in `AgentAssemblyCheckpoint.cs:86-107`).
- No test that the worker capability list includes `LiveAssemblyEditEquationCurves` (I3).
- No unit test for the `:399` refusal detail.
- `Protected_assembly_part_content_compares_the_live_native_range_exactly` (`LivePartStructureTests.cs:223`) pins the strict behaviour and must change if B is ruled.
- No timing evidence for Exact reads of many-part user assemblies. The reads use `CancellationToken.None` (`:241`, `:293`).

## 6. Harness proportionality

**The harness is out of proportion to the product change.**
- **Product change in this area:** about 120 lines (plus about 110 lines of mate-graph changes).
- **Debug-only C# fixtures in SwAgent.Host:** about 4,600 lines (SeededAssemblyFixture ×3 at 2,114; U2StyleAssembly 867; U2Populate 517; U2Assembly 462; SavedGearPairFixture 421; PopulationProgress 168; U2GearMateEvidence 52).
- **Python and PowerShell runners:** about 3,000 lines (e3-saved-gear-pair-baseline 997, launch-saved-gear-pair-baseline.ps1 652, e3-u2-assembly 496, seeded-turn-evidence 483, replay_evidence 268, readiness scripts).
- **Their tests:** about 1,000 lines.
- **Evidence docs:** `10-saved-assembly-qualification.md` is mostly run logs, failures included.

Much of it serves one 20/60 fixture tied to Gear Generator `8a2558d`. SavedGearPairFixture and the external 20/40 attempts never produced a result (PLAUSIBLY dead code). The fixture dispatch also adds branches to `JobRunner`.

**Recommendation:**
- Keep the style-spline acceptance fixture and the population journal (or a slim version).
- Move the seeded turn and rebuild study, the saved-pair fixture and launcher, and the offline adjudication tooling to an archive branch.
- Split #42 into a product PR and an evidence PR.
- Close #37, #38, #39 and #41 as superseded.
