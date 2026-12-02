# Review r2 of SPEC/10 — Gear Generator unblock (verification and fresh eyes, Opus)

Reviewed: SPEC/10-gear-generator-unblock.md at spec/gear-unblock 2fbea7e. The fold commit is 7edafe0. The rulings, the library and the cold start are in 163fdda, 97e34aa and 2fbea7e.
Code checked at 068ed72, plus 52d8981, 09733e0, 8ad67d8, d2ecffb and origin/main 9c8dfb0 (git rev-list --count origin/main ^068ed72 = 0).
Gear Generator checked at 8a2558d. Issues #21 (with comments) and #22 were read through gh api.
Read-only throughout. Nothing was edited, committed or run against SolidWorks.

## Verdict

**Needs changes. The set is small and targeted, not a rewrite.** The round-1 folds are mostly complete and accurate. U1, the U2 comparison rule, the live-assembly-edit extension and the evidence work are sound. Most file:line claims check out.

Two new contracts describe behaviour that is the opposite of what the code does:
- U3b.2 says that ending the hold lets cleanup and the save set "continue".
- The acceptance cases treat **Stop now** as a cooperative cancel.

Built as written, the first would remove a safety check. The second makes an acceptance case impossible and hides what the user's escape costs.

Three more gaps would fail acceptance or strand parts:
- The act's start-of-job Recheck re-runs preflight.
- The cleanup preflight still runs on the 30 s read deadline.
- set_two_bodies asks for something the geometry capture refuses.

The U5.2 surface sketch does not yet cover the Gear Generator harness.

## Round-1 fold check

| R1 | Folded? | Note |
|---|---|---|
| B1 live assembly edit reads | Yes | U2.8–9, edit_with_spline_components, gear_session_a = steps 4–8. All the cited readers check out (AgentWriteAct.Assembly.cs:43-46, :88, :236-241, :292, :398; AssemblyVirtualCheckpoint.cs:79). See N-M7 for a rebuild-stability measurement. |
| B2 prove-all | Mostly | Preflight reads, hashes, a private copy, its own deadline, the act pre-pass and SaveNext reuse are all specified. **Missed:** the act's Recheck re-runs preflight first (N-I1), and checkpoint reuse needs the pre-pass geometry kept (N-I4). |
| B3 kill loses witness | Mostly | The cooperative stop and the kill report are there. **Missed:** Stop now is also a kill (N-B2). The kill strands *every* owned artifact in the worker, not only the target (N-I3). The cleanup *preflight* deadline is not covered (N-I2). HoldGrace is named but its behaviour is not stated (N-M3). |
| I1 U1 reconciliation | Yes | The cherry-pick, the 8-row table, the 09733e0 adaptation and the m0_replay transport check are all there. The x34_capabilities wording is wrong for preferences (N-I5). |
| I2 six check points | Yes | |
| I3 witness copy | Yes | WithCheckpointCopy and set_refused_members_cleanable are in. OwnedArtifact is a private nested class (AgentDocuments.cs:339), so the set needs an accessor (N-M10). |
| I4 hold bound | Superseded by ruling 3 | The single policy is kept. The leftover "Also measure the candidate in Contract 2b" (U3a.3) refers to the hold-shortening candidate, which was deleted in 163fdda. |
| I5 duplicate work | Yes | |
| I6 deadlines and recovery | Partly | set_bevel_pair timing, the preflight deadline and the stranded parts in *After this spec* are in. The act deadline for a set has no formula (N-I3). The single first-save route named as the recourse also refuses splines (N-M12). |
| I7 scope | Yes | |
| I8 verifier internal | Superseded (library) | See N-I6 to N-I8. |
| I9 row 11 | Yes (ruled) | The row-7 case is added. |
| I10 sub-capabilities | Yes | |
| I11 keep 52d8981 | Yes | The branch is checked out in a Windows worktree (N-M14). |
| M1, M2, M3, M4, M6–M10, M12 | Yes | |
| M5 hook and state-first | Half | The hook is specified, and the pre-pass reports state and content together. Recheck still fires first with a generic message (N-I1). |
| M6 two-body part | Folded wrongly | It became a positive case, which the code cannot meet (N-I9). |
| M11 Non-goal #20 | Wrong reference | It says "U4 and #21's fixes". Cleanup is **U3**. |
| M13 capability names | Yes | The value shape is wrong (N-I5). |

---

## Blocker

### N-B1. U3b.2 "ending the hold mid-act fails safe … cleanup continues … a save set continues" contradicts the code, and building it would open a hole

**Where:** U3b.2, its last bullet; acceptance cleanup_release_input ("The same without an edit closes the part"); *Where the code stands* ("…Release input, which both hand input back while the job carries on").

**Evidence (068ed72):**
- Cleanup does not continue when the hold ends. Its RequireHold() throws "SolidWorks input was released. Remaining artifacts were kept." (AgentDocuments.Cleanup.cs:253-258). It is called before every stage: :112, :122, :142, :146, :180, :228, :234. The last call sits inside requireUnchanged, immediately before RequireNoMutationBeforeClose and CloseDoc (:175-183).
- CaptureCheckpoint throws on a released hold too (AgentDocuments.Checkpoint.cs:97-102).
- The save set stops in the same way: RequireHolding() throws (AgentWriteAct.cs:501-506), called at SaveSet.cs:114, :150, :209, :226, :238, and through the checkpoint's isHolding at :186.
- DESIGN §8.4 P6-3 ("act carries on") describes snippets. These owned-document routes deliberately deviate from it.
- What "continues" would cost:
  - Cleanup: today the hold is what guarantees that no user edit lands between the last notice check and app.CloseDoc. CloseDoc discards unsaved changes without prompting. Without the hold, a user edit in that window would be silently destroyed.
  - Save set: a user edit between the pre-SaveAs NativeMatches (:207) and SaveAs (:239) would be written to the approved path. It would only be caught afterwards, as saved + unverified, with unapproved bytes on disk.

**Fix:**
- Replace the bullet: "Ending the hold mid-act stops the route at its next hold check, as today. Cleanup leaves the part open and unchanged, with the witness intact, and a later sw_cleanup_change can close it. The save set ends partial, with earlier members published and verified and the rest not-saved. The receipt says how the hold ended (the LiveStepInputHold reason)."
- Change cleanup_release_input's second sentence to: "Without an edit, the receipt says not closed (input released) and a retry closes the part."
- Add set_release_input: Release input between members leaves earlier members saved + verified, the rest not-saved and cleanable.
- Correct *Where the code stands*: these routes stop at their next check; they do not carry on.
- Note the deviation from DESIGN P6-3 in DESIGN §8.4.

### N-B2. Stop now kills the worker, so cleanup_stop_now cannot pass, and the user's escape strands every owned artifact

**Where:** acceptance cleanup_stop_now ("the job is cancelled, the part stays open and owned, and a retry closes it"); *Where the code stands* ("Stop now, which cancels the job"); ruling 3's rationale.

**Evidence:**
- The tray notification's Stop now calls Supervisor.StopNowAsync (TrayIcon.cs:504, ReleaseInputNotification.cs).
- That goes to KillWhenNoHoldAsync(…, TimeSpan.Zero) → worker.Kill(), ending as WorkerEndKind.StoppedFromTray (WorkerSupervisor.cs:1257-1271, :1391-1410).
- SPEC/05:36 and DESIGN §12.9/:570 class Stop now with worker failure.
- The ownership registry is process-wide (AgentDocuments.cs:309-337). After a kill, RequireOwnedArtifact refuses with "stale or ambiguous ownership" (Cleanup.cs:50-55), and RequireFirstSaveOwner refuses set members (AgentDocuments.cs:241-248).
- #21's 2024 comment observed exactly this: after recovery, all four test parts were still open.

**Fix (choose one, and state it):**
- (a) For owned-document jobs (cleanup, save set), Stop now first sends a cooperative CancelMessage. Every RequireHold/RequireHolding already calls cancel.ThrowIfCancellationRequested(). It then kills only if the job has not ended within a short wait, as EndJobBeforeShutdownAsync already does with StopJobWait (WorkerSupervisor.cs:1349-1383). cleanup_stop_now then stands as written: the job is cancelled, the worker survives, and a retry closes the part. This changes SPEC/05's and DESIGN's Stop now semantics, so record it there.
- (b) Keep the kill. Then rewrite cleanup_stop_now: "the worker is killed; the receipt says the ownership proof is lost for this and every other owned artifact of the worker; the parts stay open for the user." Ruling 3's note should then say that Stop now during an owned-document job costs the agent its ability to clean up or save those parts.

(a) is the better design and needs the user (see Open questions).

---

## Important

### N-I1. The act's Recheck re-runs preflight before the pre-pass. set_refuse_act cannot name the field, and every owned-mode read is done twice

**Where:** U2.3–4, acceptance set_refuse_act, set_refuse_dimension and set_refuse_substituted.

**Evidence:**
- AgentWriteAct.Run() calls Recheck() first for every route, the set included (AgentWriteAct.cs:27-35).
- Recheck re-runs AgentWritePreflight.Inspect → AgentFirstSaveSet.Inspect (AgentWritePreflight.cs:56) and requires DeepEquals with the approved plan, or throws "The approved scope changed after preflight…" (:494-499).
- Once preflight records per-member content hashes in the plan evidence (U2.3), Recheck will:
  - (i) refuse a changed member with that generic message before the pre-pass can run FirstContentDifference. A curve-equation edit also moves the stamp, which is already in the plan's saveSet scope;
  - (ii) repeat every owned-mode content read and solid capture inside the act's deadline;
  - (iii) re-write the private preflight content file if Inspect writes it.

**Fix:** For the set route, make Recheck compare everything except the per-member content evidence. The pre-pass then does the content and state comparison itself and reports state and content differences together, as U2.4 says. Alternatively, let the pre-pass replace Recheck for the set. Have the preflight content file written by preflight only. State where the set_refuse_act hook fires (after Recheck, before the pre-pass), or require Recheck's refusal to carry the named difference.

### N-I2. The cleanup preflight runs the expensive proof under the 30 s read deadline, and a kill there strands everything

**Where:** U3 (the "one rule for every owned-document route"), U3a.1–2.

**Evidence:**
- The cleanup preflight runs AgentDocuments.InspectCleanup (JobRunner.AgentDocument.cs:47-57). That calls witness.RequireUnchanged on each artifact: content, geometry, and Booleans when the coincidence transform is missing (Cleanup.cs:31; AgentDocuments.cs:437-483).
- Its deadline is ToolDispatcher.ReadToolDeadlines, 30 s, chosen at WriteAdmission.cs:1083-1084. Only paired and capture preflights get 60 s.
- Bevel and crown parts that need Booleans are exactly the parts at risk. A preflight kill loses ownership of every owned artifact (N-B2).

**Fix:**
- Include the cleanup preflight in U3a's timing table, measured by call site.
- Give it its own deadline under U3b.2's rule.
- Either apply U3b.3's cooperative budget there too, or cut it: preflight checks change notices and content, and leaves geometry to the act's RequireUnchanged.
- Add a bevel case that passes preflight on both revisions.

### N-I3. "Slowest fixture × factor" is the wrong basis for a hang guard. The kill's blast radius is understated, and the set's deadline has no formula

**Where:** U3b.2, U3b.3, U2.7.

**Problems:**
- The deadline is set at admission from nine gear fixtures on one machine. A larger agent-created part, or a slower machine, legitimately exceeds it.
  - With U3b.3, cleanup then stops cooperatively ("not closed") on every retry, because the budget is the same. Such parts can never be cleaned up.
  - Without U3b.3, the job is killed.
- A kill strands every owned artifact of every session in that worker, not only the target. The registry is per process (AgentDocuments.cs:331-337, :296-305). U3b.3's receipt speaks only of "the part".
- For the save set, "the same rule for the save set's members" does not say how a set of N members of varying kinds becomes one act deadline. Nor does it say what happens to the request's timeoutMinutes, which sets the act deadline today (WriteAdmission.cs:1270-1277).

**Fix:**
- Derive each artifact's budget from its own measured cost. The witness's Track already captures content and geometry at creation (AgentDocuments.cs:383-435): record those milliseconds.
- Have the cleanup and set preflights report them, and have the bridge set the deadline as a stated multiple of the sum of member costs plus fixed overhead. Use U3a's fixtures to calibrate the multiple and to confirm it bounds the slowest kind. Add a ceiling only as the hang guard.
- State that the request's timeoutMinutes no longer governs a set act, or is capped by this.
- Make U3b.3's kill receipt list every artifact whose proof was lost.
- Note that d2ecffb's 120 s branch also serves study capture (running.Capture, WriteAdmission.cs:1280). Remove only the owned-cleanup arm.

### N-I4. Checkpoint reuse in SaveNext is safe only if the pre-pass's geometry and content baseline are kept

**Where:** U2.4–5.

**Analysis:** The snippet runs between the pre-pass and SaveNext.
- ValidateCheckpoint re-proves the state (stamp, dirty), the copy's SHA and the live content hash (Checkpoint.cs:122-132). It does not re-prove geometry.
- The pre-SaveAs and post-SaveAs NativeMatches compare against geometry and partContent captured *in SaveNext*, after the snippet ran (SaveSet.cs:179-180, :320-326).
- CaptureCheckpoint disposes its own LiveStepGeometry (Checkpoint.cs:39).

If SaveNext keeps capturing them fresh, the saved file is proven equal to the post-snippet state. Its equality to what the pre-pass verified then rests only on the stamp. The reservation bytes come from the pre-pass copy (SaveSet.cs:194), which is fine, because SaveAs overwrites them.

**Fix:**
- State that the pre-pass keeps each part member's LiveStepGeometry and owned-mode content string until the set ends.
- SaveNext uses them for the pre-SaveAs check, the reopened copy and the post-SaveAs live check, and does not re-capture.
- Dispose them in the act's finally.
- The pre-pass's own content hash can come from the checkpoint's LiveContentSha256, rather than an extra read.

### N-I5. x34_capabilities: preferences is a list of names, not true

**Where:** U1 acceptance x34_capabilities, and U1 row 2.

**Evidence:**
- 52d8981 WriteCapabilityStatus.cs:189-192 sets isolatedPartCreation.preferences = ["swInputDimValOnCreate"] (an array) and batch = bool.
- Gear Generator checks name membership: offered = tuple(route.get("preferences") or ()) … if name not in offered (transport.py:546-551).

**Fix:** "preferences lists swInputDimValOnCreate and batch is true on a capable worker. On a worker without the capability, preferences is empty, batch is false, and a request declaring them is refused at admission." When generalising to the live-edit routes (row 2), name the new fields: liveAssemblyEdit.preferences and the live part edit equivalents.

### N-I6. U5.2's surface sketch does not cover what Gear Generator's harness does

**Where:** U5.2, the code sketch.

**What the harness does** (tools/extension-validation/Program.cs):
1. Verify with an explicit extraction folder (tree), no release, no installed set, and API 1.
2. Reads extension.json and tools.json from tree, and **launches the packaged front end from tree** (Start(Path.Combine(tree, command[0]), tree, …)).
3. Arguments(tool, payload, CallerInfo(Wsl, "Ubuntu", "/mnt")): WSL translation needs the distro and the automount root (CallerInfo.cs).
4. Relies on a schema mismatch surfacing as ArgumentException "… do not match its input schema".

**Gaps in the sketch:**
- Verify(zipPath) returns no extracted folder or front-end command.
- PrepareArguments takes CallerKind, which lacks the distro and automount root.
- The sketch defines no error contract for schema mismatch versus path-translation failure.
- "One code path" with the tray requires inputs the sketch omits: the release binding (asset digest, size, owner, file name; ExtensionPackageVerifier.cs:29, :133-139), the installed set for the prefix clash (:52, :110-117), and the current API.
- "Each problem (file, rule, message)": the verifier stops at the first InvalidDataException, and several checks cannot continue after a failure (extraction, manifest parse).

**Fix:**
- Add VerifyOptions { ExtractTo, Release?, Installed?, ExtensionApi }.
- Return the extracted root and the manifest's front-end command in PackageReport.
- Take CallerInfo, which is already public in Core.
- Define PrepareArguments' failures: a typed ArgumentsRejected result or exception, naming the schema or path problem.
- Say "the problems found before the first check that cannot continue" rather than "each problem".
- Add an acceptance case: Gear Generator's harness logic, rewritten against the library, passes on Windows and from WSL against the 0.4.0 preview zip.

### N-I7. The worker-library check's verdict depends on the process that runs it

**Where:** U5.2 "one code path", "net10.0 … from Linux or WSL".

**Evidence:**
- WorkerLibraryFiles.IsShared (Core, called through Resolve from ExtensionPackageVerifier.cs:64) builds its framework-name list from the *host process's* APP_CONTEXT_DEPS_FILES runtime-pack entries: Microsoft.NETCore.App.Runtime.* and Microsoft.WindowsDesktop.App.Runtime.* (WorkerLibraryFiles.cs, ReadFrameworkNames).
- A framework-dependent harness, or any Linux or WSL host, lists different names from the self-contained tray. A worker DLL that shadows a framework assembly could then pass for the author and be refused by the tray. It could also be refused on neither while the worker, whose runtime is what matters, still conflicts.

**Fix:** Generate the shared-name list at build time from the *worker's* runtime (net10.0-windows, NETCore plus WindowsDesktop), embed it in the library, and stop reading the host's deps file. Add a test that verifies the same zip under the tray and under a framework-dependent net10.0 console with identical results.

### N-I8. What moves out of the bridge, and versioning against SPEC/09

**Where:** U5.2 "The internals move out of SwAgent.Bridge with it", "Versioning", "Runtime".

**Evidence:** The extension verifier's dependencies are spread across the bridge:
- Bridge/Knowledge/PackageVerifier.cs: VerifierLimits, PackagePath, Extract, ExtractedFiles, Sha256File. That file also holds the SW-Macro-Database package verifier, with Microsoft.Data.Sqlite and KnowledgeIndex (:7, :510).
- Bridge/Knowledge/SemanticVersion.cs and KnowledgeFiles.Read.
- Bridge/Mcp/ExtensionJobs.cs: CurrentExtensionApi, Compatibility, ValidEntry. That class otherwise runs jobs (:24).
- JsonSchema.Net and Core.Paths for the arguments.
- Core is already net10.0 (SwAgent.Core.csproj:9), and JsonSchema.Net and System.Reflection.Metadata are portable. **So net10.0 is feasible** once the zip helpers are split from the knowledge verifier.

**On versioning:** SPEC/09 *Versioning* defines extension API as what an *extension* can notice at runtime (manifest, SwAgent.Extensions, _meta, service v2). A C# signature change in an author's build-time helper is not that. Binding the two would force an ecosystem-wide API bump for a helper change.

**Fix:**
- List the moves explicitly. Split the zip-safety helpers into the library and leave Sqlite and knowledge code in the bridge. Move the extension-API constants and validation into the library.
- Give SwAgent.Extensions.Packaging its own SemVer, like Kit, with the analyzer, and SupportedExtensionApis reporting which extension-API numbers it verifies.
- Update SPEC/09 *Versioning* to name it.
- If Core types appear on the public surface, Core.dll becomes a shipped dependency. Either keep the surface to the library's own types, or include those Core types in the analyzer's shipped-API file.

### N-I9. set_two_bodies cannot pass. Geometry capture accepts exactly one solid

**Where:** U2 acceptance set_two_bodies ("A two-body owned part saves and verifies").

**Evidence:**
- LiveStepGeometry.Capture throws unless there is exactly one visible solid and no sheets (LiveStepGeometry.cs:52-54). SaveNext calls it for any part with bodies (SaveSet.cs:179).
- The witness's Track does too, so such a part has no cleanup proof (AgentDocuments.cs:416).
- Multi-body support is a new capability that no contract specifies.

**Fix:** Make it set_refuse_two_bodies: refused at preflight, naming the body count, with no tray review and no file. Alternatively, specify multi-body geometry as new work, which is out of scope here.

### N-I10. The cold start is not enough for a session with no memory to run acceptance

**Where:** *For the executing session*.

**Missing or wrong:**
1. **What "the installed MCP path" means for a branch build.** HANDOFF: the real tools/dev-install.ps1 into the user's Claude Code configs waits on the user (HANDOFF "Waiting on the user"). Gear Generator's evidence ran on an "isolated development host": a Debug test bridge reached with --instance (SESSION-A.md; parts_qualification.py --instance/--pipe). Say which bridge each acceptance targets and how to start it from C:\SwAgentBuild\<branch>.
2. **The approval driver.** AGENTS.md permits it but the spec does not name it: tools/approve-dev-write.ps1, tools/e2-dev-write-approval.py. SPEC/09's acceptance runners are tools/e3-*.py (e3-assembly-save-set.py, e3_assembly_live_matrix.py, e3-created-part-settings.py, e3-service-grants.py, …).
3. **How to run Gear Generator's drivers.** They run with Windows Python. m2_session_a.py needs:
   - --status: a fresh sw_status capture;
   - --owner-token-file;
   - --grant-file: a modifies-models grant minted with sw_grant_service in an owning MCP session;
   - --output and --evidence;
   - the development extension gear-generator-m2-dev registered.

   parts_qualification.py needs --package ID=FOLDER, --grant-file and --instance. None of this is in SPEC/10. Gear Generator's docs do not give a runbook either. Since its repo is not this session's to edit, U6 or the cold start should require Gear Generator's session (or the user) to supply the exact invocation and the pinned commit before U1's m0_replay and m1_replay.
4. **SolidWorks install paths.**
   - 2024 SP5: C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (2)\, which is also the interop source in Directory.Build.props.
   - 2026: C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (3)\, a Student edition (HANDOFF "Build and test").
   - State what to do if 2026 reports 34.0.0: stop and ask the user to update, and do not qualify it.
5. **"docs/HANDOFF.md *working conventions*"** does not exist. The content is under "Build and test" and "How the user wants the work done", which also say "at most 2 builder subagents" and "commit and push to main any time". Those conflict with AGENTS.md (four) and with U1's PR. Say that AGENTS.md and this spec win.
6. **Windows worktrees.** codex/gear-artifact-proof (068ed72) and codex/gear-created-part-scopes (09733e0) are checked out at /mnt/c/Users/M0obo/source/Gear-SWAgent-GeometryProof and …-X34, and 690c698 at …-M1SDK. These are the hosts Gear Generator's evidence ran on. git refuses to delete a branch that is checked out, and these belong to Gear Generator's work. Ask before removing them (U1.3).
7. A minor confirmation: it is true that the main clone ~/repos/SW-Agent is on codex/two-client-state-and-queue [gone] with uncommitted edits.

---

## Minor

- **N-M1. Stale wording after ruling 3.**
  - Goals: "inside one stated hold".
  - cleanup_nine_kinds: "inside the stated hold". Write "within the hang-guard deadline, with no cooperative stop".
  - U3a.3: "the candidate in Contract 2b", which no longer exists.
  - The U3 heading's "one hold policy" can stay.
- **N-M2. Non-goal #20** says "U4 and #21's fixes". Cleanup is U3.
- **N-M3. HoldGrace.**
  - U3b.3 only says HoldGrace "is stated". State what it is: the deadline clock stands still while a SolidWorks *dialog* holds the call, and a job past its deadline when the dialog closes gets 30 s more (Job.cs:144-145, :390-402; WorkerSupervisor.cs:1251-1253). It is unrelated to the input hold, and the name invites confusion.
  - The worker's budget and the input hold both use the worker's own stopwatch, ComputeMs − elapsed (JobRunner.AgentDocument.cs:30; JobRunner.AgentWrites.cs:126). They do not see dialog time. After a dialog, the hold ends with maxDuration and RequireHold stops the job before the bridge's deadline.
  - State that the budget and hold use the bridge's adjusted deadline, or accept and document the early stop.
- **N-M4. "Capture and owned cleanup get 120 s (raised from 30 s in d2ecffb)."** Study capture already had 120 s. d2ecffb only joined owned cleanup to that arm. The assembly-edit cleanup has its own 60 s (WriteAdmission.cs:1284-1285). Say whether U3b's rule covers it.
- **N-M5. Preflight content storage.**
  - The worker does not compute the plan hash; the bridge does. Key the private preflight content by change ID.
  - State its retention when approval is declined or expires.
  - Preflight writing into the private data root is a new preflight side effect. Name it.
- **N-M6. Preflight deadline circularity.** "Measured with set_bevel_pair plus a margin": the case needs a deadline before it can run. Use U3a's development-only measurement deadline for the first run.
- **N-M7. Exact under component regeneration.**
  - The live assembly edit allows unprotected child regeneration (AgentWriteAct.Assembly.cs:50, allowUnprotectedChildRegen: true).
  - Exact records raw parameter values. If an assembly rebuild, or the turn test's drive, re-solves a gear's curve with a different raw range (#21's zero-origin effect), the :398 comparison falsely refuses gear_mesh.
  - Add a measure-and-stop item like U2.1's SaveAs check: after a ForceRebuild3 of the assembly and a turn test, each protected gear's Exact content is unchanged.
- **N-M8. Build order.**
  - U5.2's library depends only on U1 and can run beside U2 and U3 as its own batch. That would also unblock Gear Generator's harness migration earlier.
  - Advertise U4.3's equationCurves bits in U2, with the evidence rows in U4. If Gear Generator's pinned driver checks them, gear_session_a cannot pass before U4.
- **N-M9. U4.3 says "Gear Generator's transport requires them".** That is a change for Gear Generator's session. Phrase it as "Gear Generator's session will require…" and add it to U6.
- **N-M10. The save set needs an accessor** to the member's OwnedArtifact.WithCheckpointCopy (a private nested type, AgentDocuments.cs:339, :495). Also confirm that Activate (SaveSet.cs:163) and the post-save activation restore raise no model notices the witness counts as mutations. Otherwise set_refused_members_cleanable fails for members that were activated but not saved.
- **N-M11. set_worker_killed.** Also require the receipt to say that the unsaved members' ownership is lost: neither the set route nor cleanup will take them, as in *After this spec*.
- **N-M12. *After this spec*, stranded parts.** The single first-save route that admits ownerless parts (CanFirstSaveSingle) also reads with Refused: AgentWriteAct.cs:64-71 and AgentWriteAct.Files.cs:317, :453. So a stranded gear cannot be saved there either. Say so, or extend U2's rule to that route for owned-untitled sources.
- **N-M13. SPEC/09's manifest example** also says "verifiedOn": ["32.5.0", "34.0.0"]. Update it to 34.1.1 with the kit fix in U1.6.
- **N-M14.** Once the tag exists, U1.3 "before the branch is closed" should say that closing means deleting the remote branch only. The local Windows worktree stays until Gear Generator's session releases it (N-I10 item 6).
- **N-M15. U2.4 classification.** "Classified as a gate refusal, not query_failed": name the error code the receipt will carry (preflight_failed or a new set_refused), so Gear Generator's transport can match it.

## Claims verified correct at 068ed72

- SaveSet.cs:180, :186-187, :189, :207, :258-259 and :320-326, as stated.
- LivePartStructure.cs:249-253 (#22's message) and :289-293 (style spline), and the :30-32 comment.
- Checkpoint.cs:26-29, :37, :60-72, :175-177, and :296-329 (FullSupportIdentity and its verdict).
- LiveStepGeometry.cs:85-89 and :85-106: any finite non-identity transform, or none, with no symmetry test.
- Cleanup.cs:113→:31, :126-127, :156, :165, :177.
- AgentDocuments.cs:236-239, :241-248, :340-352, :383-480, :403-407, :495-500.
- AgentFirstSaveSet.cs:19-111 and :61.
- AgentWriteAct.Assembly.cs:43-46, :88, :236-241, :292, :398; AssemblyVirtualCheckpoint.cs:79.
- ToolDispatcher.cs:98; WriteAdmission.cs:1083-1084, :1270-1290, :1279-1281; JobScheduler.cs:634.
- Job.HoldGrace is 30 s (Job.cs:145).
- StepRevisionQualification rows (:98-117; CreatePart = AgentOpen() on 34.0.0, :112).
- JobRunner.AgentWrites.cs:73 calls compiled.Query.ExecuteScript.
- ExtensionPackageVerifier and ExtensionToolPayload are internal static. The harness reaches them by reflection (Program.cs:23-26).
- transport.py:536-555 requires batch.
- FINDINGS-MCP-M0.md:14 links blob/52d8981.
- 52d8981's parent is aae2a9e. 8ad67d8's parent is 7ea11b3.
- SPEC/09:680 kit ">=1.0.0".
- SPEC/07 rows 3, 7 and 11 as cited.
- #21 timings and stages (2024 bevel in backup, the rest in the action) and #22's receipt, as stated.

## Open questions for the user

1. **Stop now during an owned-document job (N-B2).** May Stop now first ask the job to stop at its next check and kill only after a short wait (a few seconds)? That keeps the agent able to clean up or save the parts. The alternative is that Stop now stays an immediate kill, and the receipt tells you those parts are now yours to close by hand. Today it is an immediate kill, and it strands every agent-created part in that worker, not just the one being worked on.
2. **Release input during cleanup or a save (N-B1).** Confirm the fail-safe reading: releasing input stops the operation at its next check (part left open; set ends partial) rather than letting it continue without the hold. Continuing would let a click or keystroke of yours be discarded by the close, or written into a saved file.
