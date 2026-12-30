# 11 — Safety modes

Implementation specification for a user-selected **safety mode**. Today every SW-Agent safety rule is absolute. When a rule blocks work the user wants done, the agent can only hand the work back to the user or leave SW-Agent for raw COM (pywin32, cscript). Raw COM bypasses the queue, the STA, the watchdog, the change record and every backup. Issue #12 shows what happens next: two SolidWorks sessions locked in rollback state and one internal crash. A strict gate that sends agents to raw COM makes the system less safe overall.

SPEC/11 gives the user three modes, chosen in the tray:

| Mode | One line | Default for |
|---|---|---|
| **Guarded** | Today's behavior. Every rule refuses as it does now. | New installs, teammates on the beta |
| **Ask** | A rule that would refuse instead asks the user once in the tray, showing what protection is skipped. | Users who want control over each exception |
| **Auto** | Rules that only protect against uncertainty become warnings and the job runs. Approvals are skipped. Backups are best effort. An **unrestricted snippet** replaces raw COM. | The author's own machine |

The protections that make SW-Agent work, the plumbing, never change. A short hard floor never relaxes. Every relaxation is recorded, so the user can always see what ran without which protection.

It closes [#20](https://github.com/M0ooBot/SW-Agent/issues/20) (overrides and batch approval) and the requestKey bug in [#43](https://github.com/M0ooBot/SW-Agent/issues/43), and in Ask and Auto it unblocks the refusals in [#5](https://github.com/M0ooBot/SW-Agent/issues/5), [#7](https://github.com/M0ooBot/SW-Agent/issues/7), [#8](https://github.com/M0ooBot/SW-Agent/issues/8), [#12](https://github.com/M0ooBot/SW-Agent/issues/12) ask 4, [#22](https://github.com/M0ooBot/SW-Agent/issues/22), [#23](https://github.com/M0ooBot/SW-Agent/issues/23), [#26](https://github.com/M0ooBot/SW-Agent/issues/26) and #43. Guarded-mode fixes for those issues remain their own work after SPEC/11.

Every stage changes SolidWorks-facing code in `SwAgent.Host` or `SwAgent.Kit`, which CI does not compile. Build and test on the Windows side. Follow [AGENTS.md](../AGENTS.md): reproduce each blocked scenario end to end through the installed MCP path before relaxing it, have a reviewer other than the author review the code, and verify review fixes before merging. Line references are to `main` at `e9c96eb`. The spec was reviewed against that code on 2026-12-05.

## 0. Principles

1. **The user sets the mode. Agents never do.** The mode is a tray setting held by the bridge. No request field, tool, environment variable, CLI flag or agent-written file can raise it. An agent can read it in `sw_status`.
2. **Relax uncertainty, not knowledge.** A rule that refuses because SW-Agent *cannot prove* something (ownership evidence, observation coverage, a geometry kind the checkpoint can't compare) may relax. A rule that refuses because SW-Agent *knows* the action would destroy user work, write the wrong file or break SW-Agent itself does not.
3. **Keep the agent inside SW-Agent.** In Auto, an agent should never have a reason to use raw COM. Anything raw COM could do, the unrestricted snippet does, with the queue, the STA, crash detection, live copies of unsaved work and a record around it.
4. **Never silent.** Each relaxed rule becomes a **waiver** on the change record, the tool result and `sw_changes_list`. The tray shows the current mode at all times.
5. **One mechanism for all three modes.** The worker reports a relaxable refusal as a waiver candidate. The bridge's mode policy decides whether a candidate refuses (Guarded), asks (Ask) or is recorded and passes (Auto). The worker never sees the mode.
6. **Guarded keeps today's behavior**, apart from the new structured fields on refusals and the requestKey fix (§5.3), which is a bug fix in every mode. Every existing acceptance runner passes unchanged in Guarded.
7. **Interactive agents only.** Modes apply to agent sessions a user runs. Extensions and service clients keep today's approval behavior (§5.2 item 6).

## 1. Rule classes

Every refusal and approval in SW-Agent belongs to exactly one class. The class decides how each mode treats it.

| Class | What it protects | Guarded | Ask | Auto |
|---|---|---|---|---|
| **plumbing** | SW-Agent working at all: the queue, the write slot, the STA, worker generation binding, plan-hash and nonce binding, deadlines, `user_busy`, interrupted-change recovery, update admission, Force stop | refuse | refuse | refuse |
| **floor** | User data that cannot be recovered, and identity correctness (§3) | refuse | refuse | refuse |
| **floor-ask** | Unsaved user work that a job would discard (§3) | ask | ask | ask |
| **contract** | Something the agent itself asked for: `recoveryPolicy: "verified-only"`, `expectedState`, `activeConfiguration`, a declared output folder | refuse | refuse | refuse |
| **revision** | The route is verified-only and has no evidence on any service pack of the attached SolidWorks year (major version) | refuse | refuse, next step names the open agent-v1 route | same as Ask |
| **proof** | Evidence SW-Agent could not establish: ownership, reference and dependency evidence, observation coverage | refuse | ask | warn |
| **scope** | The route does not cover this target kind or content (equations in STEP export, hidden loaded parts, several artifacts) | refuse | ask | warn |
| **backup** | A backup or checkpoint precondition that can't be met (splines, several configurations, external references) | refuse | ask | warn, and proceed with the weaker recovery level (§6.5) |
| **approval** | A tray confirmation the gate shows today (DESIGN §12.4) | ask | ask | skip |

"Ask" means one tray question per change, listing every waiver of that change (§8). "Warn" means the job runs, and the waiver is recorded and returned in the result.

**Revision rules don't relax.** Revisions qualify per SolidWorks year: a route verified on one service pack of a major version counts for every service pack of that major, and a revision gets its own limit only when a failure on it is demonstrated and recorded (owner's ruling, 2026-12-05; implemented in `fix/sp11-standard-routes`). Every agent-v1 route is already an `open` row in `StepRevisionQualification` (`StepRevisionQualification.cs:97-128`): it runs on any revision without a known limit. Only legacy routes are verified-only. Relaxing them would mean splitting `HasCapability` (`WriteAdmission.cs:2966-2970`), which the generation re-checks at `:1178`, `:1230` and `:1277` consult, and the worker re-checks in `ClosedStepAct.cs:34-36`, `ClosedPartEditAct.cs:152` and `LiveStepSource.cs:49`. That costs more than it gains. Instead, every legacy revision refusal gets a `nextStep` naming the agent-v1 request that does the same job. That covers #5.

**Proof, scope and backup rules relax only where a relaxed path exists** (§6): an implementation that does the job without the missing support. A rule without one is reported `overridable: false` with `reason: "no-relaxed-path"`, so the agent knows asking won't help.

## 2. The rule registry

### 2.1 Registry

Add `src/SwAgent.Core/Safety/SafetyRules.cs`: one static table of every classified rule. Each row has:

- `id`: a stable kebab-case id grouped by class, such as `proof.read-embedded-ownership`, `scope.step-equations`, `backup.checkpoint-unverifiable-geometry`, `floor.private-data-root`.
- `class` from §1.
- `summary`: one sentence for the tray and the result, saying what protection is skipped and what can go wrong. Written for the user, not for developers. At most 240 characters.
- `relaxedPath`: for proof, scope and backup rules, the §6 path that runs when the rule is waived, or null.
- `discoveredAt`: `preflight` or `act` (§2.3).
- `issues`: issue numbers, for traceability.

A unit test enumerates the registry. It fails if an id is reused, a class or summary is missing, a summary is too long, or a floor, plumbing, contract or revision rule declares a `relaxedPath`.

### 2.2 Carrying rules without changing behavior

1. **Keep today's exception types.** Bridge refusals throw `ArgumentException` (caught at `WriteAdmission.cs:1226` and `:1316`). Read refusals throw `InvalidOperationException` (`LiveReferenceInventory.cs:38, 43, 53`; `ReadScope.cs`). Worker write refusals throw `IOException`. `JobErrors.Classify` maps types to error codes. Changing a type changes catches and codes, so S1 doesn't. A rule is attached through a helper, `SafetyRules.Attach(exception, ruleId)`, that stores the id in `Exception.Data["swagent.rule"]`.
2. **Across IPC.** `JobError` (`src/SwAgent.Core/Ipc/Messages.cs:387`) carries only `Code` and `Message`. Add optional `RuleId` and `Waivers` to `JobError`, and optional `Waivers` to `ResultMessage`. A second rule id on `ResultMessage` could disagree with the error's. They are additive optional fields. S1 checks whether an older bridge rejects unknown fields; if it does, bump the protocol version.
3. **Staged classification.** A refusal without a rule is reported `ruleId: "unclassified"` and refuses in every mode. S1 classifies the floor, contract and revision rules and every rule in §4. Later stages classify rules as they add relaxed paths.
4. **Refusal shape.** Every `preflight_failed`, `verify_failed`, `not_confirmed` and capability refusal adds, through the existing `ToolResult.Failure(code, message, details)` detail fields (`src/SwAgent.Bridge/Tools/ToolResult.cs:142-172`):
   - `error.ruleId` and `error.ruleClass`;
   - `error.overridable`: `true` when Ask or Auto would let it through, else `false`;
   - `error.reason` when it is false: `floor`, `floor-ask`, `plumbing`, `contract`, `revision`, `no-relaxed-path` or `unclassified`;
   - `error.nextStep` where one exists (revision rules, `verified-only` requests);
   - the existing `diagnostic.approvalCouldProceed` (`WriteAdmission.Agent.cs:795-821`, always false today) becomes "this request would proceed in Ask mode".
   No new `ErrorCode` is needed. If one is ever added, append it at the end: the compile-server protocol sends codes as numbers.

### 2.3 Waiver candidates, at preflight and at act

1. **At preflight.** Where the worker can continue past a relaxable rule, and the request's `waivable` set (§5.2) allows it, it records `WaiverCandidate {ruleId, targets, message}` in the plan (`AgentWritePlan`, the cleanup plan) and continues, instead of throwing. Preflight waivers are in the plan hash.
2. **Act-time rules.** Some rules are only found in the act, after approval. The spline refusal is thrown while the checkpoint content is read (`AgentWriteAct.cs:70` → `AgentDocuments.Checkpoint.cs:40-41`) and in the save-set act (`AgentWriteAct.SaveSet.cs:180`). The external-reference checks run in `ClosedStepAct.cs:479-480` and `ClosedPartStepExport.RequireOwnedPart` (`:57-58`). Cleanup mutation notices can arrive between preflight and act (`AgentDocuments.Cleanup.cs:45` vs `:357-380`). Registry rows for these say `discoveredAt: act`.
3. **Preflight probes first.** Where a read-only probe can find an act-time rule up front, preflight runs it, so the rule becomes a preflight waiver. S4 adds probes for: checkpoint content (the same structural read, without saving a copy), the STEP equation and external-reference checks (§6.3 item 1), and the save-set members (§6.5 item 4).
4. **What remains at act time.**
   - In Auto, an act-time rule that is waivable appends an act waiver to the record and the act continues down its relaxed path. Act waivers are not in the plan hash. The act-time recheck (`AgentWriteAct.Recheck`, `AgentWriteAct.cs:535-540`) compares only preflight waivers.
   - In Ask, an act-time rule that wasn't probed stops the act **before its first write** and ends the change with `not_confirmed`, `reason: "waiver-found-at-act"` and the waiver. Nothing changed. The agent resubmits with `priorChangeId`, and that preflight carries the waiver up front, so the user is asked once. If a rule can only be found after the first write, it is classified `backup` and its relaxed path must say what was already written.

## 3. The hard floor

These rules refuse in every mode. The list is deliberately short. Adding to it needs a spec change.

| Id | Rule | Where today |
|---|---|---|
| `floor.private-data-root` | No target, output or destination inside SW-Agent's data root or backups | `AgentWritePreflight.cs:75-76, 143-144`; `AgentAssemblyEditPreflight.cs:57-58`; `AgentFirstSaveSet.cs:33`; `WritePreflight.cs:155, 171` |
| `floor.overwrite-undeclared` | No replacement of an existing file without an explicit `overwrite` and the original's hash, archived first | `WriteAdmission.Agent.cs:128-129`; `AgentWritePreflight.cs:160-163`; `AgentFirstSaveSet.cs` |
| `floor.foreign-instance` | No write to a document held or referenced by another SolidWorks instance | `DocumentWritePreflight.cs:128-131` |
| `floor.foreign-hidden-document` | No write to an invisible document SW-Agent didn't open and no visible document references (SW File Manager's, DESIGN §12.1) | `DocumentWritePreflight.cs:137-140` |
| `floor.path-identity` | Path identity must be proven: aliases, an identity that changed during the job, cross-volume publish | `WritePreflight.cs:169-203, 357, 387, 456-516, 552-560` (except reparse points, §4.2) |
| `floor.wsl-filesystem` | No model path on the WSL file system | `KitPaths.RequireNotOnWslFileSystem` |
| `floor.same-name-document` | SolidWorks holds one document per file name; a same-named open document is never replaced | `KitReader.cs:264-269` |
| `floor.close-unowned` | Cleanup and restores never close a document SW-Agent didn't open or create | cleanup ownership in `AgentDocuments.Cleanup.cs:57-75` |
| `floor.save-writes-bystanders` | A save that would also write unsaved changes in documents outside the declared targets | `DocumentWritePreflight.cs:194-216`; `WritePreflight.cs:392` |
| `floor.cleanup-rebuilds-bystander` | A cleanup close that could only make SolidWorks activate and rebuild another open document that waits for a rebuild (#66) | `AgentDocuments.CloseLanding.cs` (`RequireClosableWithoutRebuild` in cleanup inspection, `CloseSteer.Prepare` at each close) |

**Floor-ask** rules ask in every mode, because they discard unsaved user work. The user can still say yes. A session allowance (§8.3) never covers them.

| Id | Rule | Where today |
|---|---|---|
| `floor-ask.discard-unsaved` | A live edit with `params.discardUnsaved`; a restore that reverts a dirty document; a cleanup that would close a dirty artifact when SW-Agent can't show the changes are its own (§6.6) | `AgentWritePreflight.cs:90-93`; `AgentAssemblyEditPreflight.cs:129`; `AgentDocuments.cs:478-485` |

The plugin's file-deny hook (`.sldprt/.sldasm/.slddrw` through the file tools, `src/SwAgent.Shim/DenyCheck.cs`) is outside the mode system and doesn't change.

## 4. Inventory: what each mode changes

This is the minimum set of rules to classify. Each row names the user-visible refusal, its rule id and class, and the issue it came from.

### 4.1 Read path

| Refusal (short) | Location | Id | Class |
|---|---|---|---|
| "Embedded component 'X' has unavailable ownership evidence." | `LiveReferenceInventory.cs:37-38` | `proof.read-embedded-ownership` (#23, #26) | proof (§6.1) |
| "The occurrence 'X' in 'Y' has incomplete reference evidence." | `LiveReferenceInventory.cs:42-43` | `proof.read-occurrence-evidence` (#7) | proof (§6.1) |
| "The loaded model of occurrence 'X' is unavailable." (lightweight) | `LiveReferenceInventory.cs:52-53` | `proof.read-lightweight-occurrence` (#7) | proof (§6.1) |
| "The embedded dependency 'X^Y' of 'Z' could not be independently identified." | `ReadScope.cs:223-224` | `proof.read-embedded-dependency` (#26) | proof (§6.1) |
| "SolidWorks could not validate the dependency inventory of 'X'." | `ReadScope.cs:89-93` | `proof.read-dependency-inventory` (#26) | proof (§6.1) |
| Unresolved dependency, unproven occurrence configuration, malformed inventory | `ReadScope.cs:163-164, 182-234` | `proof.read-dependency-*` | proof (§6.1) |
| Baseline or inventory changed while arming | `VerifiedReadExecutor.cs:94-164`; `ReadModelState.cs` | `proof.read-baseline-*` | proof (§6.1) |
| A read script that names the active document, or a call that opens, creates or activates one (§6.1 item 8) | `UncheckedDocumentAccess.cs` | `proof.read-unchecked-document` | proof (§6.1) |
| Disk observation unavailable (OS version, volume type, reparse points) | `FileWriteObservation.cs:201-226` | `proof.read-disk-observation` | proof (§6.1) |
| "'X' is closed. Continuous observation across a hidden open is unavailable." | `VerifiedReadExecutor.cs:85-89` | `scope.read-closed-target` | scope (§6.1) |
| Drawing view configurations unavailable | `ReadScope.cs:44, 176-180` | `scope.read-drawing` | scope (§6.1) |
| On SolidWorks 2024, an extension read whose package can open a file | `JobRunner.cs` (`ExtensionOpenScan`) | `scope.read-extension-open` | scope with no relaxed path: an extension read is always verified |
| A query can't read a lightweight component in place | `SldWorksHiddenDocHost.cs:190-191` | `scope.read-lightweight` (#7) | scope; relaxed path depends on S0d |
| Target or dependency already loaded invisibly | `HiddenDoc.cs:185, 198` | `scope.read-loaded-invisibly` | scope (§6.1 item 3) |
| Post-run hard findings other than `solidWorksSave` and `connectionLost` | `VerifiedReadFindings.cs:24`; `VerifiedReadExecutor.cs:204-206` | `proof.read-verify-*` | proof: when waived, the value comes back with the findings instead of being withheld |
| `solidWorksSave` during a read | `VerifiedReadExecutor.cs:359-360` | `floor.read-saved` | floor: the value is withheld and the save is reported prominently |

**On SolidWorks 2024 the session is looked at, not listened to** (spike 14, `docs/spikes/14-sw2024-mate-close-crash.md`, added 2026-12-29). An advised application event sink can crash SolidWorks 2024 when a drawing and its assembly are closed, so on revision 32, or where the revision cannot be read, SW-Agent advises none (`SolidWorksEvents.ApplicationSinkAllowed`, the one place that decides); 2026 and other releases listen as before. Document sinks stay everywhere. A verified read, its temporary activations and the showing of an invisibly opened document instead compare the open documents and the active document right before and after the script and at each comparison. What a sample finds is said in the words a notice has: a new document is `inventoryChanged`, a switch moves the read's epoch. **The accepted limit:** a file opened and closed again between two samples goes unnoticed, and so does a switch away and back, so SW-Agent may rarely bring its earlier window to the front over the user's choice. Such a file has no document sink either, so **a save of it is not seen**: where 2026's open notice fails the read, on 2024 it comes back `verified`, though `floor.read-saved` is a floor rule. A snippet or packaged script that names `OpenDoc*` is refused already (item 8). An extension read has no source, so on 2024 the compiled assemblies of its package are scanned as metadata for the same members that open, reload or create a document or run a macro or command, including members declared on embedded or imported COM interfaces, and for literal strings naming them (a literal such as `NewPart`, which is also an ordinary word, counts only when an assembly of the package can call by name, through reflection or `dynamic`). It guards against ordinary code, not against code that hides a call (a computed name, P/Invoke, its own COM interface under other member names, other ways of calling by name), and the read is refused (`scope.read-extension-open`) when any is found, whichever entry calls it. What is left: a person, an add-in or another program that opens, saves and closes a file which is not part of the read while the read runs, and code that reaches an open by a name computed at run time, which no scan sees. A switch that stays, an edit, a save, a close and an open are reported as on 2026.

### 4.2 Write path

| Refusal (short) | Location | Id | Class |
|---|---|---|---|
| Legacy route not verified on this revision ("Approval cannot make this route available") | `StepRevisionQualification.cs:146-180` and its 16 `Refusal(` call sites | `revision.unverified` (#5) | revision: next step names the agent-v1 route |
| A demonstrated per-revision limit (none remain once `fix/sp11-standard-routes` removes the unproven 34.1.1 limit) | `StepRevisionQualification` known limits | `scope.revision-known-limit` | scope with no relaxed path, unless the limit names one |
| "The live target must be one visible, writable part." (hidden loaded reference) | `AgentWritePreflight.cs:73, 243-244` | `scope.live-target-hidden` (#43) | scope (§6.3 item 4) |
| Read-only live target on a save route | same | `scope.live-target-readonly` | scope with no relaxed path: SolidWorks refuses the save |
| "must be independently owned" (a part referenced by an open assembly) | `AgentWritePreflight.cs:254-261`, also through `RequireStandaloneLive` for export | `proof.live-target-referenced` (#12 ask 4, #8, #43) | proof (§6.3 item 4, §6.4) |
| "The live assembly edit changed '…', which the assembly loads" (added after S6, #64) | `AgentWriteAct.Assembly.cs` (`RestoreSession`, `SettleProtectedParts`, act time) | `scope.assembly-edit-loaded-part` (#64) | scope: the part is restored where provable and the change refused in every mode; the relaxed path is the part's own route (§6.4 item 6) |
| "The live assembly edit stopped before the snippet ran: the live copy of '…' … could not be saved" (added after S6, #64) | `AgentAssemblyEditPreflight.cs` (plan, backup room), `AgentWriteAct.Assembly.cs` (the copy, act time) | `backup.assembly-component-copy` (#64) | backup: no relaxed path; the copy of a loaded part with unsaved changes, taken when the part has no window or the snippet can reach the parts' documents, is skipped in no mode (§6.4 item 6) |
| "Parts with design tables / equations … outside the tested STEP scope." | `ClosedPartStepExport.cs:40-46` (act time) | `scope.step-equations` (#43) | scope (§6.3 item 2) |
| "Target … has external dependencies" on export | `WritePreflight.cs:544`; `ClosedPartStepExport.cs:57-58`; `ClosedStepAct.cs:479-480` | `scope.step-external-references` (#43) | scope (§6.3 item 3) |
| "depends on '…', which has unsaved changes" during an **export** (nothing is saved) | `WritePreflight.cs:541` | `scope.export-dirty-dependency` (#43) | scope (§6.3 item 3) |
| Live part with external references needs closure checkpoint support | `AgentWritePreflight.cs:248-249` | `backup.checkpoint-external-references` | backup (§6.5) |
| Checkpoint needs one configuration, a full rebuild, no What's Wrong entries | `AgentDocuments.Checkpoint.cs:167-185` | `backup.checkpoint-preconditions` | backup (§6.5) |
| "Sketch '…' includes a spline segment whose live geometry cannot be verified." (also blocks, text, non-equation splines) | `LivePartStructure.cs:93-292`, at act time | `backup.checkpoint-unverifiable-geometry` (#22) | backup (§6.5), `discoveredAt: act` with a preflight probe |
| Assembly checkpoint blockers (several configurations, nested occurrences, unverified features, external equations, lightweight components) | `AgentAssemblyEditPreflight.cs:60-66`; `AgentAssemblySnapshot.cs:415-436` | `backup.assembly-checkpoint` | backup (§6.5) |
| Disk observation unavailable for a write: Windows 11 24H2, fixed NTFS volume, no reparse points, armed on every open document's path and on output trees | `FileWriteObservation.cs:201-226`, armed at `AgentWriteAct.cs:55-59` and `AgentWritePreflight.cs:154` | `proof.write-disk-observation` | proof (§6.7) |
| Reparse point in a model or output path (OneDrive, junctions) | `WritePreflight.cs` path-identity checks | `proof.path-reparse` | proof (§6.7) |
| Cleanup: "lacks uninterrupted proof of unchanged originating content" | `AgentDocuments.cs:478-485, 533-538` | `proof.cleanup-unproven` (#20) | proof (§6.6), or floor-ask |
| Live-assembly-edit cleanup accepts exactly one artifact | `AgentDocumentTools.cs:98-101`; `AgentAssemblyEditCleanup.cs:232` | `scope.cleanup-single-artifact` (#20) | scope (§6.6) |
| `recoveryPolicy: "verified-only"` with no verified restore route | `WriteAdmission.Agent.cs:104-105` | `contract.verified-only` (#43) | contract: in Ask and Auto, the next step says to resubmit with `agent-managed` |

### 4.3 Approvals

Every point in DESIGN §12.4 that shows the tray dialog is class **approval**. The decisions are in `WriteAdmission.cs:1490-1914`, `AgentWritePreflight.cs:117-185`, `AgentDocumentTools.cs:114` and `WriteAdmission.StudyCapture.cs:64`. In Auto all of them skip, except where a floor-ask rule applies.

### 4.4 Plumbing that never changes

Update admission (`WriteAdmission.cs:619`), requestKey binding (`:626-629`; §5.3 changes only which changes keep their key), the write slot and `needs_recovery` (`:634-635`), attachment settle and `sw_not_running` (`:637-643`), worker build capabilities (`:668-689`), plan-hash and nonce binding (`AgentWriteRequest.cs:183-187`), generation re-checks (`WriteAdmission.cs:1178-1186, 1333-1370`), the `user_busy` precheck and input hold (`AgentWritePreflight.cs:26-27`), STA and compile limits (`QueryCompiler.cs`, `ScriptSynchronous.cs`), act-time revalidation (`AgentWriteAct.cs:535-540`), the Kit scope check (`runtime.Denied`) and target identity check in the act (`AgentWriteAct.cs:349-357`), deadlines, interrupted-change recovery, the hidden-open lock and journal, crash detection (`ErrorCode.SwFaulted`, `JobErrors.cs:67`; `restart_recommended`, `HealthStatus.cs:70`), and Force stop. A §6 path may go around a check by doing the job differently, but never removes one of these.

## 5. The mode setting

### 5.1 Storage, tray and status

1. **Storage.** `safetyMode` in the data root's `settings.json`, through `BridgeSettings` (`src/SwAgent.Bridge/Slots/BridgeSettings.cs`). Values `guarded`, `ask`, `auto`. A missing, unknown or unreadable value means `guarded`. The data root survives updates and reinstalls (SPEC/07), so the mode does too.
2. **Ownership.** The bridge reads the file once at start and holds the mode in memory. Only the tray changes it while the bridge runs, through a method like `BridgeHost.SetDeveloperExtensions` (`BridgeHost.cs:289-296`). An edit to the file is ignored until the next start. `BridgeSettings` refuses to write over an unreadable file (`BridgeSettings.cs:130-132`); when a mode change can't be saved, the tray says so and the mode stays as it was.
3. **Visible at all times.** The tray icon carries a badge in Ask and a distinct badge in Auto, and the tooltip names the mode. When the bridge starts in Ask or Auto, a notification names the mode with a **Switch to Guarded** action. `sw_status.safetyMode.since` shows when the mode was last set, so a mode that changed while the bridge was off is visible.
4. **Deny hook.** Extend the plugin's file-deny hook to `SwAgentData*\settings.json` under `%LOCALAPPDATA%`, and to the same file through `/mnt/c/Users/*/AppData/Local/SwAgentData*/settings.json` from WSL. Extend the shell COM hook's advisory scan to commands that write it. This matches DESIGN §2: it stops a cooperative agent from changing the mode by accident. A determined agent with a shell can still edit the file or restart the bridge, and the badge and notice show that.
5. **Tray menu.** A **Safety mode** submenu with three radio items, built like the instance list (`TrayIcon.cs:399-425`). Each item has a one-line description. Choosing Auto the first time shows a short window listing what Auto skips and the hard floor, with Cancel and an arming delay like the write dialog (`WriteApprovalWindow.xaml.cs:14`). Check the menu, badges and window at 96 and 144 DPI.
6. **First-run chooser.** The first-run agent setup window (`Tray/AgentSetupWindow.xaml.cs`) shows the mode, with Guarded selected. It doesn't make the user choose.
7. **Status.** `sw_status` gains `safetyMode: {mode, since, relaxes: [classes], floor: [rule ids], floorAsk: [rule ids], unrestrictedSnippets: "available" | "ask" | "unavailable", observedReads: "available" | "ask" | "unavailable", allowances: [...]}`. `status.json` (`Status/StatusFile.cs:180-208`) gains `safetyMode` for status bars and the monitor. `writeCapabilities[*].approvalPolicy` (`WriteCapabilityStatus.cs:153-205`) reports the effective policy in the current mode.
8. **Debug test command.** Add `safety-mode <guarded|ask|auto>` next to `developer-extensions` (`BridgeHost.cs:620-623`), Debug builds only, for headless E2E.

### 5.2 Binding the mode to a change

1. **Freeze at admission.** `WriteAdmission.Start` copies the mode into the frozen request JSON before `changes.TryAdmit` (`WriteAdmission.cs:1078-1094`). A change runs under the mode it was admitted with. A tray change mid-job doesn't affect it.
2. **The worker gets waivable classes, not the mode.** The bridge derives the request's `waivable` set from the frozen mode: empty in Guarded; proof, scope and backup in Ask and Auto. It sends the set in `AgentWriteRequest`, the cleanup request and the read `RunMessage`. It is part of the plan hash. Legacy `WritePreflightRequest` and `WriteActRequest` don't carry it, because legacy routes only refuse on revision and scope rules that have no relaxed path.
3. **Not part of the request key.** The set doesn't enter `AgentWriteArguments` or `BindKey` (`Mcp/AgentWriteArguments.cs:97-106`). §5.3 says how a key behaves after a mode change.
4. **Act-time recheck.** `AgentWriteAct.Recheck` re-runs preflight with the same `waivable` set and must reproduce the same preflight waivers. A new preflight waiver at act time fails as scope drift, as today. Act waivers follow §2.3 item 4.
5. **Moving to a stricter mode** cancels pending Ask questions and revokes session allowances (§8.3), the way turning developer extensions off revokes grants (`Mcp/ServiceGrants.cs:25-40`). Changes already admitted finish under their frozen mode.
6. **Who the mode applies to.** One mode per Windows user, for every SolidWorks instance and every interactive agent session. **Extensions and service clients** (`ServiceGrants`, DESIGN §6.2) keep Guarded behavior: their approvals still show, and they can never run an unrestricted snippet or an observed read. A grant may later name these explicitly. That is outside SPEC/11. Grants keep their effect ceilings in every mode (`ServiceGrants.cs:136-160`).

### 5.3 Request keys after a refusal (#43 item 4)

Today a replay returns any admitted change, including one refused at preflight (`WriteAdmission.cs:627-628`). After the user switches to Auto, the agent's retry gets the Guarded refusal back.

1. A change that ended with `actDispatched: false` (refused at preflight, declined, expired, cancelled before act) **releases its request key**. A later request with that key is admitted fresh, under the current mode.
2. A change that dispatched its act keeps its key as today, so acknowledgement-loss recovery is unchanged.
3. This applies in every mode. It is a bug fix, the one behavior change in Guarded.

## 6. Relaxed paths

A waived rule only helps if the job can still run. Each path below is a real implementation, tested in Ask and Auto, and never reachable in Guarded.

### 6.1 Observed read (#7, #23, #26)

An **observed read** runs a read-only snippet without `VerifiedReadExecutor`.

1. **Chosen up front.** Falling back after a failed verified preflight would still run `ReadScope.Resolve` (`VerifiedReadExecutor.cs:84`): the dependency walk, run four times per verified read, that was running on the 80-document session in #26 shortly before SolidWorks crashed. So `sw_run_snippet` with `effects: "read-only"` accepts `verification: "verified" | "observed" | "auto"`.
   - Guarded: `verified` only. `observed` is refused with `ruleId: "mode.observed-read"`, `overridable: true`.
   - Ask: `observed` asks once (item 7). `auto` means verified.
   - Auto: the default is `auto`: observed when any target is an assembly or a drawing, is loaded by an open assembly, or is closed; verified otherwise. The agent can force either.
2. **New branch.** Catching the verified executor's exceptions wouldn't work: its callback needs `plan`, `borrowed` and `liveModels`, which only exist after a successful `ReadScope.Resolve`. The observed read is a new branch in `JobRunner.RunCompiledAsync` (`JobRunner.cs:1711`) next to `ExecuteVerifiedScript` (`:1832`). It runs the compiled script on the STA through the ordinary `JobKitRuntime` (`JobRunner.cs:2056`), so `Kit.Read` keeps journaled hidden opens and the `CheapReadStamp` cleanup check. Kit write grants stay absent.
3. **Targets.**
   - Open documents, visible or not, are read in place. Invisible components of a visible assembly are read through `BorrowLoadedComponent`, as queries do.
   - Closed targets are opened hidden and read-only through `HiddenDoc` and closed afterwards. When a target or a dependency is already loaded invisibly (`HiddenDoc.cs:185, 198`), the observed read uses HiddenDoc's existing `retainedDependencies` / `allowVisibleRetainedDependencies` handling and leaves the loaded documents as they were.
   - Lightweight components are read in place through the component's own API (`IComponent2.GetBodies3` for bodies and faces, mate entities through the mates), which changes nothing (S0d). The observed read never opens a lightweight component's file with `OpenDoc6`: that resolves the component, and it stays resolved after `CloseDoc` (S0d).
4. **Observation, best effort, without document events.** The observed read subscribes to no document events, which keeps it fast. Issue #51 showed that a .NET type test of a SolidWorks document against an interop `_Event` interface crashes SolidWorks the first time in a session; event subscription itself is safe through `SolidWorksEvents` (PR #52). Before and after the script, record per open document: title, path, visibility, dirty flag, update stamp, active configuration; plus the active document, the selection count, `DocumentVisible` defaults and the working directory. It needs no dependency walk. Differences are listed as findings. Visibility defaults and the working directory are restored if they changed, as the verified read checks today (`VerifiedReadExecutor.cs:212-215`).
5. **Result.** `verification: "observed"`, the waivers, the findings and the value. A `solidWorksSave` notice during the job withholds the value (`floor.read-saved`). `verification: "verified"` is written on a successful verified read only. A failed result says `observed` when the read ran observed, and otherwise has no `verification` field: nothing was verified.
6. **No write slot.** An observed read is a job, not a change. It doesn't take the write slot or create a change record (`ChangeHistory.TryAdmit` refuses while any record is active, `ChangeHistory.cs:173-183`). Observed reads are kept in a separate recent-reads history, like `ServiceJobs.RecentExtensionReads` (`ToolDispatcher.cs:585`), which `sw_changes_list` can include with `includeReads: true`.
7. **Ask mode.** The question is held in a read-pending ledger separate from `ChangeHistory`, so it doesn't block writes. The agent gets `pending` with a read ID and polls with `sw_change`.
8. **Reads that name the active document** (`proof.read-unchecked-document`, added 2026-12-27). A verified read proves the declared targets and watches the open documents, but not which document a script picks up: the user can switch away and back, or to another part, while it runs (a switch is only counted, and a click in the other part is reported as `userActivation`, which fails nothing), and a file the script opens itself was never checked. So a read-only script that names one of the members below is never reported as `verified`, on any revision. It is a `proof` rule whose relaxed path is the observed read: Guarded refuses; Ask refuses, and the agent may resubmit with `verification: "observed"`, which asks the user; Auto runs it observed unless the request insisted on `verified`. Packaged read scripts (`sw_run_script`) are refused too, having no observed path. **Extension reads are not scanned:** they pass through the same executor but are compiled code with no source.
   - **Members** (whole names, with their `I` forms): `ActiveDoc`, `ActivateDoc*`, `Activate` (a model window or view); `OpenDoc*`, `OpenDocSilent`, `OpenModelConfiguration`, `OpenCompFile`, `SelectiveOpen`, `LoadFile*`, `LoadModel`, `CloseAndReopen*`, `ReloadOrReplace`, `ReloadWithReferences`, `FileReload`, `ComponentReload*`; `NewDocument`, `NewPart`, `NewAssembly`, `NewDrawing*`, `InsertNewPart*`, `InsertNewAssembly`, `InsertNewVirtualPart`, `MirrorPart*`; `RunMacro*`, `RunAttachedMacro`, `RunCommand`.
   - **Scan** (`UncheckedDocumentAccess`): by syntax, as item 6 of §6.4 does for assembly edits but with this shorter list: names in member access, conditional access and property patterns, and a name given to `InvokeMember`, `GetProperty` or `GetMethod` as a literal or as a string constant the script declares. Comments, other strings and the script's own names do not count. `GetOpenDocumentByName`, `FirstFeature` and the other ordinary reads stay allowed, as do Kit's own opens. Other reflection is not seen.
   - **The way that stays verified:** declare the document as a target. A snippet or packaged read script with exactly one declared target gets it as `ctx.Document` when it is open (in an observed read, also when the read itself opened it hidden); otherwise `ctx.Sw.GetOpenDocumentByName` with the declared path.
   - **What the result says.** A read that Auto ran observed for this carries an `observedByRule` finding with the rule, the members and the verified way.
   - **`Kit.Docs.FindOpenDocument`** in a verified read does not look at the active document. It takes a single exact title match (case-insensitive, with or without the file extension), else a single substring match; otherwise it fails and names the matches, by path where the exact titles are the same. An observed read keeps the old order.
   - **A read's `ctx.Document` for a `doc:` target** (observed) matches the exact title; where an untitled document and a saved one both have it, the read fails and names both.
   - The worker log names the rule and the members (`script.documentReach`), never the code.
   - **Known gaps: ways a verified read can still follow the active window.** `Kit.Read.OpenDocuments()` marks the active document; a model window's `ModelDoc`; the order of `GetDocuments`; reflection other than the names above; extension reads, which are compiled code and not scanned; and the verified executor still counts a window switch without comparing it (`userActivation` does not fail a read). `sw_query` was not reviewed.

### 6.2 Approval skip (Auto)

At `WriteAdmission.cs:1238`, when the frozen mode is Auto and no floor-ask rule applies, skip `RequestApprovalAsync` and take the existing branch `Advance(id, Preflight, Backup, approval: prepared.Payload)` (`:1280-1281`). `ChangeHistory.Advance` already accepts binding the plan before backup (`ChangeHistory.cs:255-276`), and restores key on `record.Approval`, which this path still sets.

1. Don't change `AgentWritePlan.RequiresApproval`. It is in the plan hash, and the bridge cross-checks it (`WriteAdmission.Agent.cs:70-95`). Auto skips showing the dialog, not the plan.
2. Record `consent: "mode-skipped"` on the change (§9).
3. A headless bridge with no presenter (`WriteAdmission.cs:1240`) can run Auto changes. Ask changes still need the tray.
4. Restores (`sw_undo_change`) follow the same rule. The six `presenter is null` checks in `WriteAdmission.cs:923-1040` are split, so their capability blocks stay and only the presenter requirement depends on the mode. A restore that would revert a dirty open document is floor-ask.

### 6.3 STEP export outside the tested scope (#43)

1. **Find the scope rules in preflight.** `ClosedPartStepExport.RequireConfiguration` (`ClosedPartStepExport.cs:40-46`) and the external-reference checks run at act time today, so a job can be approved and then refused. Run the same checks in preflight, read-only, in every mode. In Guarded the refusal then comes before the approval.
2. **Equations and design tables** (`scope.step-equations`). When waived, the export runs. The STEP translator writes the geometry as rebuilt when the part opens. The result warns, naming the equation count. The private-snapshot path in `ClosedStepAct` stays, so the source is untouched.
3. **External references and dirty dependencies** (`scope.step-external-references`, `scope.export-dirty-dependency`). When waived, the export runs from the saved file as it opens. The warning names the referenced files, says the exported geometry is the saved state of the in-context features, and names any dependency whose unsaved changes are not in the export.
4. **Parts loaded by an open assembly** (`scope.live-target-hidden`, `proof.live-target-referenced`, `backup.checkpoint-external-references` on the export route). `RequireStandaloneLive` applies all three to export (`AgentWritePreflight.cs:73, 248, 256-261`), so all three are waivable here. When waived, export from the loaded document by `SaveAs3` copy mode through `Kit.Docs.Export`, without making it visible and without a checkpoint. A live export today uses the checkpoint as its source (`AgentWriteAct.Files.cs:47`); this path uses the loaded model directly, so the export holds the live state. A dirty target is exported with a warning that its unsaved edits are included. S0c showed that a `SaveAs3` copy to STEP writes the hidden target's own body, including its unsaved edits, whichever document is active, on both revisions; STL, by contrast, writes the *active* document (SW-Macro-Database `files-07`, gotcha G133). So this path allows STEP only, and the output is still checked: the STEP must hold the target's body count, read back from the file as the AP214 runner does. A mismatch fails that target. S0c qualified it on both revisions.
5. **Batch.** One `writes-new-files` change may export up to 32 targets. In Ask, one question covers the batch. A failure on one target is reported for that target and doesn't stop the others.

The isolated hidden-instance export proposed in #43's comment stays a separate Guarded-mode feature. Auto doesn't need it.

### 6.4 Editing a part loaded by an open assembly (#12 ask 4, #8)

When `proof.live-target-referenced` is waived, the live edit route accepts a part that visible open assemblies reference.

1. **Start from the existing route.** `loaded-child-dimension-write-v1` (`LivePartWriteRequest.cs:27`, verified on 2026 SP0) already edits a loaded child with the parent as a bystander, including the mate-solve rehearsal in DESIGN §12.6. This path generalizes it from a dimension write to any agent-v1 live edit. It doesn't add a second mechanism.
2. **In place.** The worker edits the part's loaded model. It never opens a second copy.
3. **Parents.** After the edit, rebuild each referencing assembly once with `EditRebuild3`, never `ForceRebuild3` on an assembly (gotcha 93). The parents become dirty. They are reported as `dirtiedReferencing` (DESIGN §12.6), and the `bystandersPreserved` receipt check (`WriteAdmission.Agent.cs:523`) accepts a referencing parent whose feature count and structure match the baseline. Any other bystander change still fails.
4. **No new rollback states.** Run the `Kit.Read` health check from PR #15 (`KitReader.Health.cs`) before and after, on the part and on every referencing assembly: active sketch, rollback position, rebuild errors. Compare after against before. Users leave rollback bars up on purpose (#25), so the check fails only on a *change*: a sketch left in edit, a rollback position that moved, or a new rebuild error. The failure names the document (#12; SW-Macro-Database `assemblies/15`, G120).
5. **Recovery.** The part's disk backup is taken as today. The live checkpoint is attempted. When it can't be taken, a `backup.*` rule applies (§6.5).
6. **Never through the assembly route** (decided 2026-12-06 after the S6 acceptance, #64; amended after its two reviews, 2026-12-07). A live assembly edit's snippet can reach a part the assembly loads through `Component2.GetModelDoc2` and change it. The assembly route has none of this path's protections for that part (its disk backup, the health check, the referencing-document comparison), so it **never keeps such a change, in any mode**:
   - **What is protected.** The assembly's saved components and every declared input (third review, 2026-12-07). A declared input the worker opens itself (read-only, hidden) is protected while the assembly holds it after the edit; one the assembly does not keep is closed again, which discards whatever the snippet did to it, and is skipped.
   - **Detection.** The act checks every protected part on every way out of its verification against the read before the snippet: its content (features, the active configuration's dimensions, the custom properties), its document settings (the unit system and the units, decimals and mass-property units under Document Properties > Units), the material of every configuration, its appearance (`MaterialPropertyValues`), and its save flag. A unit-system change leaves the content and the save flag as they were (live 2026-12-06); the settings read sees it. A part that was clean and now has unsaved changes counts as changed even when every read shows no difference. **Top-down parts** (owner's decision, 2026-12-07; narrowed by the third review): a part whose immediate dependencies name this assembly (in-context references to it) may turn dirty with its content unchanged when the edit moves or rebuilds what it refers to; that is accepted and reported as `dirtiedReferencing`, listed as not checked for changes the read cannot see, only when the snippet scan below finds nothing. With a scan hit it is a change like any other. Any content or settings change stays a change. A part that cannot be read afterwards is named as not checked, and the change is refused.
   - **What the read cannot see** (a documented limit, third review, 2026-12-07). A change to a clean part that leaves every read above and its save flag unchanged is not detected and stays: document settings other than units (drafting standard, image quality, grid), the dimensions and features of configurations other than the active one, per-body materials, per-body or per-face appearances and decals, display states, and anything SolidWorks changes without marking the part dirty. No part is reloaded for a change nothing detects: an earlier design reloaded every clean part after a snippet that could reach part documents, but a reload is only safe where the file is provably the version loaded, and it discards undo history and display state.
   - **Restore.** Only a part with a detected change is reloaded from its saved file in place (`ReloadOrReplace`, discarding the change, as DESIGN §12.8 and spike 3; a `protectedPartRestoring` event marks each reload), and only when that file is provably the version SolidWorks has loaded (third review, 2026-12-07): the part was clean before the edit; it is loaded writable now; when the edit was planned it was loaded writable and its saved file refused a deny-write open with a sharing violation, so this SolidWorks held it against other writers (spike 3: a part loaded writable refuses writes and deletes by other processes; a read-only load, and a file share or drive that does not enforce share modes, do not; a part loaded read-only is not probed, since its sharing violation would come from another holder, fourth review); the file is still as preflight recorded it (identity, length, hash); and the save time SolidWorks recorded for the part (`SummaryInfo` save date) falls within two minutes before the file's last write; the save date is locale text (its long form `swSumInfoSaveDate2` too, live 2026-12-06), and a save time that parses in neither form blocks the reload (fourth review). The last two catch a load made writable after another version was saved (`SetReadOnlyState(false)`, spike 5 D4). The lock probe runs at preflight because at act it would break the oplocks the act observes the open documents with (a sharing violation breaks a handle-caching oplock; Win32 test). When any proof is missing the part is not reloaded: the refusal says it still holds the change and was not reloaded because the file on disk may differ from the version loaded, and names its live copy if it has one. The reloaded part is proven by the same reads, the assembly is rebuilt once with `EditRebuild3`, and every reloaded part is read again after that rebuild, since a part with in-context features can change with it. The refusal says the reload discards the part's undo history and display state; a reloaded part that still differs is named as holding the version on disk, with any unsaved setting that had not marked it changed discarded. It also states a failed rebuild, an assembly the rebuild left with unsaved changes, and the other open assemblies that load a reloaded part (which may need a rebuild of their own). Cancellation stops between parts: a part is either reloaded and checked, or not touched. The pass runs once per change.
   - **Parts with unsaved changes** (decided 2026-12-07, the owner may still overrule it). Their state before the edit is in no saved file, so a reload cannot bring it back. Preflight scans the snippet's syntax, like the hidden-model check: names that reach another document (`GetModelDoc2`, `GetModelDoc`, `GetDocuments`, `EnumDocuments2`, `GetFirstDocument`, `GetOpenDocumentByName`, `ActivateDoc*`, `OpenDoc*`, `GetNext`, `ActiveDoc`, `ModelWindow.ModelDoc`, `GetSelectedObject5`, `GetSelectedObject6`, `IGetSelectedObject*`, `OpenCompFile` and their variants) or change a part from the assembly (`EditPart`, `EditPart2`, `Component2.SetMaterialPropertyName2`, `Component2.FirstFeature`, `Parameter` with a name through a component or not a literal, `FeatureByName`, `ModifyDefinition` with a component). When one appears and a part the assembly loads has unsaved changes, the plan binds those parts' live states (`componentCopies`, shown in the review), preflight checks the backup volume has twice their size free, and the act saves a live copy of each (§6.5 `unverified-copy`, the same copy as §7.3) before the assembly checkpoint and the snippet, in every mode: a backup, not a waiver. Independent of the scan (amended 2026-12-25, experiment 3b), every document with unsaved changes that is hidden or without a model view, and that this assembly's components are or load, is copied the same way: deleting, suppressing or replacing a component closes its part, and what only that part loads, and drops their changes. Parts of other open assemblies only are not copied. These copies are left out only when every name the snippet uses is on the list of calls that cannot unload anything (`ComponentUnloadFreeCalls`, an allow list) and the assembly has neither equations nor a design table; `componentCopyReport` says how many were made or skipped and how long it took. A changed component missing from the document list is copied through its model. After a successful edit the copies of documents shown still open and unchanged are removed; after a failure all are kept. Every failure message and the result name the documents whose unsaved changes were dropped, closed or loaded again from disk; a copy is called the part as it was only after it was reopened and compared, otherwise an unverified copy. A copy that fails stops the change before anything is written, with `backup.assembly-component-copy` (no relaxed path; its next step says no mode skips the copy). If such a part is then changed, the refusal names it as still holding the change and names its copy. Without a scan hit there is no copy; the restore stays the backstop for snippets the scan does not see (reflection).
   - **Classification.** The change ends `verify_failed` with `scope.assembly-edit-loaded-part`, naming what changed, what was restored, what was not and why, what could not be checked, and any other failure of the act. A control failure (cancelled, interrupted at a stage budget, the user's input, SolidWorks lost) keeps its own classification; the restore still runs and reports through its events.
   - **Modes.** In Guarded it is `overridable: true`: Ask and Auto let the part's own live edit make the change (items 1-5). The next step tells the agent to report the rule and ask the user about the mode, to use the part's own live edit after a switch, and to try no other route meanwhile. In Ask and Auto the assembly route still refuses; the refusal is marked as having no relaxed path at its site (`overridable: false`, `reason: "no-relaxed-path"`) and the next step names the part's own live edit route. Auto does not let the assembly route keep the change, because the relaxed path for editing a loaded part is this one, with its backups and checks, not a second mechanism (item 1). Where the part's own route refuses the part in every mode too (a part open read-only), the refusal has no relaxed path in Guarded either.
7. **Documents derived from the part** (decided 2026-12-06 after the S6 acceptance, finding 2; amended after its reviews, 2026-12-07). An open part derived from the edited one (an inserted part, a mirror part, any part with an external reference to it), a sub-assembly that holds it below a referencing assembly, and a document with an in-context reference to a referencing assembly change with it. Preflight reads every open part's and assembly's immediate dependencies (`IModelDocExtension.GetDependencies`) in one pass and finds them transitively from the part and its referencing assemblies; the plan lists them (`loadedPart.dependents`) and the order in which every referencing document is rebuilt (`loadedPart.rebuildOrder`): a dependency order, each after every referencing document it depends on, with a reference cycle broken in plan order. Under the waiver of `proof.live-target-referenced` (Ask, Auto) they are treated as referencing documents: each may turn dirty and change its update stamp but must keep its structure (item 3) and health (item 4), each is rebuilt once with `EditRebuild3` in that order, and they are listed in `referencingRebuilt` (in that order) and `dirtiedReferencing` (those that turned dirty); the bridge accepts only the documents and the order the plan named. Their saved files are observed unchanged like every open document's; their recovery is the edited part's. The result's `undoNote` says that `sw_undo_change` restores the part only and does not rebuild them.
   - **Guarded, a visible part that only derived documents depend on** (owner's decision, 2026-12-07), with no assembly or drawing holding it: Guarded edited it before and left the derived documents as they were (a run on the base branch, docs/spikes/spec11-s6-route-gaps.md). It still does: no waiver, no rebuild, the dependents are not dirtied (`loadedPart.leaveDependents`; the act refuses, and the bridge does not accept, a result that reports one as dirtied), and the result lists them as `staleReferencing` with a warning that they show the earlier geometry until rebuilt. Rebuilding them is the Ask and Auto behaviour under the waiver. Where a referencing assembly holds the part, Guarded refuses as before with `proof.live-target-referenced`.

8. **A part an open drawing shows** (a limit). The route rebuilds each referencing assembly or derived document and compares it (items 3, 4, 7) and has no such check for a drawing, so it refuses the part in every mode. The refusal names the drawing, says nothing was changed, and says to ask the user to close it, saving it first if needed (keeping the part open in its own window), and then to submit again; an agent never closes it, which would lose its unsaved changes. It carries `proof.live-target-referenced` with no relaxed path. In Ask and Auto it also names the unrestricted snippet (§7), which takes a part with its drawing open (live check, docs/spikes/12-drawing-live-check.md), with recovery copies and no verification. A part that is only hidden because its drawing loads it is refused in Guarded as any hidden part is.

### 6.5 Weaker backups (#22)

When a `backup.*` rule is waived, the route proceeds with the strongest recovery it can still establish. The plan already has a `recoveryGuarantee` field with its own values (`manual-checked-copy`, `backup-restore`, …). The new field is called `recoveryLevel` so the two don't clash:

| `recoveryLevel` | Meaning |
|---|---|
| `verified-checkpoint` | Today's checked live copy and disk backup |
| `disk-backup` | The saved file is backed up; the unsaved live state isn't |
| `unverified-copy` | A live copy was saved but couldn't be compared (for example a spline the comparison doesn't cover) |
| `delete-outputs` | Only new files were written; recovery deletes them |
| `none` | Nothing could be captured. Only reachable for untitled documents with no disk file |

A weaker checkpoint also weakens verification: the act receipts `featureSketchAndBodyEvidenceMatched` and `stateRemapVerified` (`WriteAdmission.Agent.cs:552-553`) come from the same content reader. So the plan also has `verificationLevel: "full" | "reduced"`, and a reduced change lists which comparisons it skipped.

The validators that change, each with a test per level:
1. **Route switch.** `WriteAdmission.Agent.cs:70-97` hard-codes the recovery guarantee per route and requires non-null `recovery` for closed routes. It accepts each route's allowed levels.
2. **Live receipt.** `MatchesLiveWriteReceipt` (`WriteAdmission.Agent.cs:498-560`) requires `checkpoint`, `checkpointId` and `bystandersPreserved`. It gets a receipt shape per level, and the bridge accepts only the level the plan declared.
3. **Backup manifest.** `HasAgentBackupManifest` (`WriteAdmission.Agent.cs:455`) accepts a manifest without a checkpoint for `disk-backup`.
4. **Act paths.** LiveSave and FirstSave dereference `checkpoint!` (`AgentWriteAct.cs:88-89`). They get an explicit branch per level instead of the null-forgiving operator.

Then:
- **Undo** follows the level: `disk-backup` restores the saved file only while the document is closed, or as a reload the user confirms (floor-ask, because a reload discards the live state); `unverified-copy` offers the copy for manual recovery; `none` offers nothing.
- **First-save sets** (#22). Every member's content probe runs in preflight (§2.3 item 3), before the first destination is written. A member with unverifiable geometry gets `unverified-copy` and `verificationLevel: "reduced"` instead of failing the set mid-way. This overlaps PR #42's prepass. Build on whatever #42 merges.
- **Closed edits and exports.** Their backup is also how they publish: a private snapshot, a staged output and a same-volume rename (`AgentWriteAct.Files.cs:25-128`, `ClosedStepAct`). There is nothing to skip. The free-space and same-volume rules (`WritePreflight.cs:412-420`) stay plumbing. A single STEP export of a standalone open part takes a checked copy as its source and has no weaker level: there `backup.checkpoint-unverifiable-geometry` refuses in every mode and is reported as not overridable. Exports from the loaded model (§6.3 item 4, and every open target of a batch of two or more) take no checkpoint.

### 6.6 Cleanup and batch close (#20)

1. **Unproven agent artifacts.** When `proof.cleanup-unproven` is waived and the only reason is missing proof (no originating proof was recorded, or the comparison can't cover the content), cleanup closes the artifact without saving. It takes the checked copy when it can (`AgentDocuments.Cleanup.cs:253`), or an unverified copy, and records the level.
2. **When to ask instead.** The rule becomes `floor-ask.discard-unsaved`, in every mode, when the artifact is dirty and any of these holds:
   - the mutation notices show a change SW-Agent can't attribute to its own jobs;
   - no notices are available, for example after a worker recycle emptied the proof registry (`AgentDocuments.cs:404`), so the user's hand edits can't be told apart from agent work;
   - no copy at all could be saved (`recoveryLevel: "none"`).
   The question lists the reasons and the artifacts.
   An ownership inventory written before the null-configuration fix (2026-12-25) that holds an artifact with a null configuration stays unreadable, so a recycled worker does not adopt that generation's artifacts.
3. **Batch.** `sw_cleanup_change` already accepts 1-32 `artifactRefs` (`AgentDocumentTools.cs:57`). Lift the single-artifact limit on live-assembly-edit cleanup (`scope.cleanup-single-artifact`) in Ask and Auto. One change, one question in Ask, a result per artifact.
4. **Across changes.** Make `AgentCleanupRequest.PriorChangeId` optional (`AgentDocumentTools.cs:41`) and let `CoversRequest` (`:104`) accept artifacts from several changes owned by the current session. The agent can then close everything it made in one call. Ownership rules don't change.

### 6.7 Disk observation and reparse points

1. **Writes without oplock observation** (`proof.write-disk-observation`). Today one open document on a USB drive, a network share or a OneDrive folder fails every live write, because observation is armed on every open document's path. When waived, the write runs without oplocks on the paths that can't be observed. Verification compares those files' size, modified time and hash before and after instead, and the result lists them as observed by hash only.
2. **Reparse points** (`proof.path-reparse`). When waived, the path is resolved to its final path and the file is identified by volume serial and file ID, before preflight and again after the act. A different file ID fails the change as `floor.path-identity`. OneDrive placeholders that aren't hydrated are refused with a next step asking the user to make the folder available offline.

## 7. The unrestricted snippet

The unrestricted snippet replaces raw COM. It runs agent C# with full `ISldWorks` access on the worker STA, inside the queue, under the watchdog, with a change record and live copies of the user's unsaved work. An Auto-mode agent uses it whenever no other route fits.

### 7.1 Request

`sw_run_snippet` with `effects: "unrestricted"`, `code`, `purpose`, and optional `targets` (paths, `doc:<title>` or `documentRef`), `outputFolder` and `timeoutMinutes`. There is no `writeContract` or `recoveryPolicy`: §7.3 fixes the recovery level.

| Mode | Behavior |
|---|---|
| Guarded | Refused before admission: `ruleId: "mode.unrestricted"`, `overridable: true` |
| Ask | One tray question showing the code, purpose and targets, then it runs |
| Auto | Runs |

### 7.2 Execution

1. **Admission.** It takes the write slot: it can write, so no other write runs alongside it. It gets a change ID and a change record with `route: "unrestricted"`. Its stages are `preflight` (the inventory and copies of §7.3), `acting`, `verifying` (the after-inventory) and `done`.
2. **Compile.** As a script: interop referenced, the `ScriptSynchronous` checks applied (`QueryEmitter.cs:154`), no allowlist.
3. **Context.** `ctx.Sw` is the attached `ISldWorks`. `ctx.Document` is the first target, or the active document when there are no targets. `ctx.Params`, `ctx.SetResult` and `Kit.Read` work as in other snippets. The Kit write boundaries (`Kit.Docs.Save`, `Kit.Batch` and the rest) get grants scoped to the declared targets and output folder, so the agent can still use checked saves inside an unrestricted job. A Kit save checks that SolidWorks reports success without errors, that the save flag is clear and that a file with unsaved changes got a new write time. One case passes with the flag still set, for a part only: the file has a newer write time and, during that very save, SolidWorks reported a copy (type 3) to the document's own path. SolidWorks can do that to later saves after a save was refused (`docs/spikes/16-save-veto-state.md`); the check does not ask for an earlier refusal, the notice and the write time are the test. It was not seen in saves of assemblies and drawings, so for those the set flag fails the save. The pass shows that the file was written, not that nothing is unsaved. Its report and the receipt say so, and that the mark goes away when SolidWorks is restarted, which is for the user to decide after saving other open work, with anything changed after the save lost. A failed Kit save says whether the file was written.
4. **Input hold.** The `user_busy` precheck and the input hold-off run as for a document-profile write (DESIGN §8.4).
5. **Deadline and crashes.** The job deadline, the worker kill and recovery (DESIGN §7.4) and the existing crash handling (`ErrorCode.SwFaulted`, `restart_recommended`) apply as for any job.

### 7.3 Protection

1. **Live copies of unsaved work.** Before the act, for every open document that is dirty, save a copy with `swSaveAsOptions_Copy` into `backups\<changeId>\live\`. This reuses the checkpoint's copy step without its comparison, so it works on splines and multi-configuration parts. An assembly copy is saved with its dirty components copied alongside. The copy is best effort: a copy that fails is listed, and the job still runs.
2. **Disk backup.** (A document found by item 3's last look after these copies were chosen gets none; its saved file is listed as not copied.) A plain file copy (on up to four worker threads, file system only, every copy finished and in the manifest before the act boundary; made while the STA reads the session and ahead of the live copies only when room is clearly ample — every dirty document has a saved size, and the disk copies leave 5 GB and ten times that size free — and otherwise after the live copies, with the free space measured then) into `backups\<changeId>\disk\` of the declared targets and of every open document's saved file, dirty or clean, with the usual manifest. An assembly `Save3` also saves dirty components as a side effect, so all open documents are covered, not only the targets. When the files total more than 2 GB, only the targets and the dirty documents are copied, and the result says so.
3. **Inventory.** Before and after (one list of open documents before the snippet, shared by the target check, the baseline, the copies and the subscriptions; a last look before the act boundary, one call per clean document, adds every document that appeared or became dirty to the baseline, so it is subscribed and, when dirty and not a target, vetoed. A newly dirty one gets its live copy and another look follows, for at most three rounds of copies; what is newly dirty after that is listed as a failed live copy, which lowers the recovery level. The look never refuses the job. A saved file it turns up after the disk copies were chosen is listed as not copied), as in §6.1 item 4, plus rebuild errors per document and the health check (§6.4 item 4). `DocumentVisible` defaults and the working directory are restored after the job if they changed: raw `OpenDoc` calls bypass the HiddenDoc journal.
4. **Events.** For the length of the job, subscribe to the save, close and modify notifications of every document open when it starts, through `SolidWorksEvents` (PR #52: one sink and one `Advise` per document and interface). Never type-test or cast a SolidWorks object against an interop `_Event` interface: that calls `FindConnectionPoint`, and asking an assembly for the part event interface crashes SolidWorks the first time in a session (#51). **The job advises no application event**: on SolidWorks 2024 an advised application event sink, whether or not its event ever fires, can crash SolidWorks when a drawing and its assembly are closed (`docs/spikes/14-sw2024-mate-close-crash.md`). So nothing reports an open. The result's `opened` list comes from comparing the open documents before and after: a document open after the job that was not open before it. **A file the snippet opens and closes again is not recorded.** The result lists what the job saved, closed or dirtied among the documents open at its start, what it left open, and for each saved or closed one, which live copy or disk backup holds its earlier state. After a refused save SolidWorks reports later saves as copies and keeps marking the document unsaved, so a reported copy is listed as saved when it wrote the document's file: the one at the start of the job, the one a save-as had given it by then, or the one it has after the job. A warning says when SolidWorks still marks the document unsaved. A document closed after a save is not also reported as closed with its changes discarded. Any change made after that save is lost with the close: the breach of a protected document's save says so, and another document gets a warning when a change was noticed after its last save, or when that save was reported as a copy, since no change notice follows then. (A hidden open by `Kit.Read` or `Kit.Docs.Export` advises one briefly, only while it shows another document that appeared invisibly meanwhile; spike 14 records it.)
5. **Recovery level.** `unverified-copy` when every dirty document was copied, `disk-backup` when only files were, `none` when neither. Undo isn't automatic: the result lists the copies, and the agent or the user opens one.

### 7.4 The hard floor inside an unrestricted job

The agent holds raw `ISldWorks`, so most floor rules can only be checked at admission and detected afterwards.

- The data-root, path-identity and foreign-instance rules apply to the declared targets and output folder at admission. The attached session's component walk, which tells a loaded component from a hidden document, is made only when a target is not open visibly (an untitled `doc:` name never needs it); every other running SolidWorks is read in full. They can't be enforced on what raw COM opens by path during the job, and the result says so.
- **Saves are vetoed.** Returning non-zero from `FileSaveNotify` / `FileSaveAsNotify` cancels `Save3`, `SaveAs3` (copy, STEP, rename) and `RunCommand(Save)` on both 2024 SP5 and 2026 SP1.1, with no dialog (S0b). The job vetoes saves of documents that were dirty before the job and aren't declared targets (`floor.save-writes-bystanders`), and reports each vetoed save. `RunCommand` and an assembly `Save3` still report success while the vetoed document stays unsaved, so the result is checked on the document itself, never on the call's return.
- **Closes can't be vetoed.** `DestroyNotify2` fires, but the document closes anyway (S0b). Closing a dirty non-target document is detected through the events in §7.3 and reported as a `floorBreached` finding (`floor-ask.discard-unsaved`). The live copy from §7.3 item 1 holds its unsaved state, so the work is recoverable. `sw_status` shows a warning until the next `sw_status` read by the same session.

### 7.5 Interrupted unrestricted changes

An unrestricted change interrupted in `acting` (worker kill, SolidWorks crash) ends `partial`. Nothing is restored automatically: SW-Agent can't know what the snippet changed, and DESIGN §12.10 never restores files under open documents. The record lists the live copies and the disk backup. The write slot is released once SolidWorks is attached again; it doesn't wait in `needs_recovery`.

## 8. Ask mode

### 8.1 The override review

A new review window next to the write dialog: `OverrideReviewWindow` in the tray app. It has the write dialog's safety properties (DESIGN §12.4): topmost without taking focus, no default button, a verb that arms after 1.5 s, and a 10-minute expiry to `not_confirmed`.

It shows:
- the session and agent asking, and the purpose;
- the targets and destinations;
- each waiver: the rule's summary, its id in small text, and the specific message;
- the recovery level and verification level the job will have (§6.5);
- for a write that also needed today's approval, the existing write review in the same window, so the user sees one window per change;
- **Cancel**, **Allow once**, and a checkbox **Allow these rules for this agent session** (§8.3).

### 8.2 Flow

1. The worker's preflight runs with the `waivable` set and returns a plan with waivers instead of throwing.
2. In Ask, the bridge shows the review. The approval binds to the plan hash, which covers the preflight waivers.
3. On **Allow once**, the change continues to backup and act. The act-time recheck must reproduce the same preflight waivers (§5.2 item 4). An unprobed act-time rule follows §2.3 item 4.
4. On Cancel or expiry, the result is `not_confirmed` with the `ruleId` of the first waiver and `declined: true` or `expired: true`. A decline is final for that change, in every mode. Its request key is released (§5.3), so a new request asks again.
5. A Debug command, `approve-override`, drives the real window, as `tools/approve-dev-write.ps1` drives the write dialog (`Mcp/DevWriteApprovalCommand.cs`).

### 8.3 Session allowances

When the user ticks **Allow these rules for this agent session**, later changes from the same session that raise only those rule ids, on any target, pass without a question. The allowance lasts 8 hours, or until the session ends, the mode changes or the bridge restarts. Allowances are listed in `sw_status.safetyMode.allowances` and in the tray menu, each with **Revoke**. An allowance never covers a floor-ask rule.

An allowance for `mode.unrestricted` makes that session behave like Auto for snippets. The window says so in plain words when that rule is among the ones being allowed.

## 9. Recording

1. **Change record.** `ChangeRecord` (`Jobs/ChangeHistory.cs:75-80`) gains `policy: {mode, consent: "user" | "mode-skipped" | "allowance" | "not-required", waivers: [{ruleId, class, targets, message, foundAt: "preflight" | "act", decision: "asked" | "auto" | "allowance"}], recoveryLevel, verificationLevel}`. It is written at admission and updated at each stage, like the rest of the record.
2. **Results.** The tool result and `sw_change` carry `policy`. A change with waivers reports its `outcome` as today, plus `waived: true`.
3. **History.** `sw_changes_list` (`ToolDispatcher.cs:577-583`) gains a `mode` column and a waiver count, and `includeReads` for observed reads (§6.1 item 6).
4. **Monitor.** The live monitor and `--timing-report` count waived changes and observed reads by rule id, next to the direct-COM advisory count. A falling direct-COM count after SPEC/11 is the measure of success.

## 10. Agent-facing text

1. **MCP instructions and tool descriptions** are compiled into the bridge and the shim (`src/Shared/mcp-instructions.md`, `src/Shared/mcp-tools.json`), so they can't carry the live mode. Make them mode-neutral: check `sw_status.safetyMode`; in Ask and Auto, a refusal with `overridable: true` can proceed; in Auto, use `effects: "unrestricted"` when no other route fits, never raw COM. Keep the 2,048-character limit (`ToolCatalog.cs:33-41`).
2. **Skill.** `plugin/common/sw-agent/skills/sw-agent/SKILL.md` gets a section on modes and waivers. "Ask the user to do it by hand" becomes "report the `ruleId` and ask the user whether to allow it, or to switch mode".
3. **Shell COM hook.** `ShellComWarning.cs` keeps its raw-COM write warning in every mode. In Auto, the reminder adds that `sw_run_snippet` with `effects: "unrestricted"` does the same job with SW-Agent's protections. The hook already finds the data root (`InstalledDataRoot`, `ShellComWarning.cs:348-356`) and reads the mode the bridge holds from its `status.json` (S6: not `settings.json`, which can ask for an Auto the bridge does not apply).
4. **`kit_help`.** Document `ScriptContext` (`ctx.Sw`, `ctx.Document`, `ctx.Params`, `ctx.SetResult`) for unrestricted snippets (#8 docs gap).

## 11. Documents to amend

The S1 PR amends these in the same commit as the code they describe:

- **AGENTS.md** hard rule "Destructive operations always follow preflight → backup → act → verify → report." gains: "In Ask and Auto mode (SPEC/11), proof, scope and backup checks can be waived with the user's mode setting, backups can be weaker than verified, and the unrestricted snippet runs with best-effort copies only. The change record states every waiver and the recovery level."
- **DESIGN §2** threat model: the mode, the settings tamper path, and the badge and notice that show it.
- **DESIGN §12** intro and the last bullet of **§12.4** ("Agent permission modes and 'don't ask again' have no effect"): only the user's tray mode has effect; agent-side modes still don't.
- **DESIGN §10.1 and §10.5**: the refusal fields from §2.2 item 4.
- **DESIGN §12.7**: the `policy` field. **§12.10**: interrupted unrestricted changes (§7.5).

## 12. Build order and acceptance

Seven stages. S0 runs first. S1 changes nothing in Guarded except the requestKey fix. The unrestricted snippet comes right after S1, because on its own it unblocks #8, #12 and #20 and needs none of the waiver machinery.

### S0. Spikes

- **S0a: the #26 crash.** Reproduce on a large fixture assembly (virtual components, a STEP-derived part, about 80 documents). Run the original read-only snippet under the Debug worker with stage timing on. Record which preflight step was running when the crash event arrived. If the dependency walk caused it, open a Guarded-mode issue for the walk.
- **S0b: save veto.** As §7.4. Done: saves can be vetoed without a dialog; closes can't.
- **S0c: hidden export.** `SaveAs3` copy mode on a hidden, loaded, clean part referenced by a visible assembly, on 2024 SP5 and 2026 SP0. Confirm the output holds the target's body, not the active document's. Record the result as a SW-Macro-Database entry.
- **S0d: lightweight reads.** On both revisions, find a read of a lightweight component's geometry that leaves the user's assembly unchanged (§6.1 item 3).

### S1. Foundation

The registry seeded with the floor, contract, revision and §4 rules; `SafetyRules.Attach`; the `JobError` fields; the refusal fields; the requestKey fix (§5.3); the mode setting, tray submenu, badges and notice; the status fields; `policy` on the record; the Debug command; the document amendments; the deny-hook extension.

Acceptance:
- Every existing Windows acceptance runner passes in Guarded, unchanged.
- Bridge tests with a fake worker: for each class in §1 and each mode, the refusal carries the right `ruleId`, `overridable`, `reason` and `approvalCouldProceed`.
- `requestkey_release`: a request refused at preflight, resubmitted with the same key after the refusing condition is gone, is admitted fresh. A dispatched change's key still replays.
- A mode set in the tray survives a bridge restart, a dev-install and an update. A hand edit of `settings.json` while the bridge runs has no effect; the badge and notice show the new mode after the next start. A mode change over an unreadable `settings.json` is reported in the tray.
- The submenu, badges, Auto window and notice are captured at 96 and 144 DPI.

### S2. Unrestricted snippet and approval skip

§7 and §6.2, plus the agent text for both (§10 items 1, 3 and 4).

Acceptance, on 2024 SP5 and 2026 SP0, through the installed MCP path:
- `auto_unrestricted_basic`: an unrestricted snippet adds a sketch dimension to a part loaded hidden by an open assembly, the case from #12. The result lists the dirtied document; the health check shows no new sketch-in-edit or rollback change; no rollback dialog appears and SolidWorks stays usable. The bridge log shows no `watchdog.dialogText`.
- `auto_unrestricted_floor`: the snippet saves, then closes, a dirty bystander part. Both are reported as `floorBreached`, with the live copy named. Opening that copy shows the bystander's unsaved geometry.
- `auto_unrestricted_interrupted`: a worker kill during an unrestricted job ends it `partial`, lists the copies, and frees the write slot after reattach.
- `auto_approval_skip`: a closed native edit, a live save and a first save run with no window, `consent: "mode-skipped"`, verified backups and working undo.
- `guarded_unrestricted`: in Guarded the snippet is refused with `mode.unrestricted` and `overridable: true`.

### S3. Observed read

§6.1.

Acceptance:
- `auto_observed_read`: the #23 fixture (nested virtual component) and the #7 fixture (lightweight occurrence, per S0d) return values with `verification: "observed"`. The #26 mate audit reads every mate with `GetComponents` and `GetMates` through `ctx.Sw` on the large fixture, with no write slot held and no crash.
- A write submitted during an observed read is not blocked by it.
- `guarded_unchanged`: the same reads in Guarded refuse exactly as before, now with rule ids.

### S4. Waivers and write relaxations

§2.3, §6.3 to §6.7.

Acceptance:
- `auto_step_assembly_open` (#43): with the user's assembly open, export all 8 parts in one change, including 4 with equations, 1 with an in-context reference, and the hidden loaded ones. There are 8 STEP files, each with the right body count; the assembly stays open and unchanged; the warnings list the equations and references.
- `auto_live_edit_loaded_child` (#12 ask 4): change a feature of a part loaded by an open assembly through the live edit route. The parents rebuild once and are listed as `dirtiedReferencing`; a rollback bar the fixture left up stays where it was; the disk backup restores with the part closed.
- `auto_save_set_spline` (#22): the three-part save set with involute splines saves all three, the gears with `unverified-copy` and `verificationLevel: "reduced"`, decided in preflight.
- `auto_cleanup_batch` (#20): 13 agent-made parts from several changes, some without proof, close in one call. A part the test edits by hand triggers one floor-ask question, and so does a dirty part after a worker recycle.
- `auto_onedrive_part`: a live save of a part in a OneDrive-synced folder runs with `proof.path-reparse` and `proof.write-disk-observation` waived, and the file ID check passes.
- `step_scope_preflight`: in Guarded, the equation refusal now comes before the approval window.
- `legacy_revision_next_step` (#5): a legacy closed STEP request on an unverified revision is refused with a next step naming the agent-v1 export, which then runs.

### S5. Ask mode

§8.

Acceptance:
- Each S2, S3 and S4 case in Ask: one window per change, listing the waivers. Allow once runs it. Cancel ends it `not_confirmed` with `declined: true`, and a new request with the same key asks again.
- An unprobed act-time rule stops the act before its first write, and the resubmission with `priorChangeId` asks once.
- A session allowance lets a second change with the same rule through without a window, and **Revoke** in the tray ends it.
- Switching to Guarded while a window is open cancels it.
- The windows are captured at 96 and 144 DPI.

### S6. Measurement and full agent text

§9 item 4 and §10 item 2.

Acceptance:
- Fresh Claude Code and Codex sessions, in WSL and on Windows, given the #43 and #12 tasks in Auto, finish them through SW-Agent with no direct-COM advisory logged.
- In Guarded, the same agents report the `ruleId` and ask the user, instead of falling back to raw COM.

**Status: accepted** for Claude Code (WSL and Windows) and Codex (WSL, codex-cli 0.174.0, 2026-12-07, build `eafd4b1`). Codex on Windows was not run: it is not installed there, the owner's choice.

Results (2026-12-06, [docs/spikes/spec11-s6-acceptance.md](../docs/spikes/spec11-s6-acceptance.md)):
- **Counts.** The bridge writes one `safety` line to the timing log per change whose act ran with a waived rule and per observed read, with the rule ids. The monitor shows the local day's counts beside the day's direct-COM advisories, seeded from the day's log at start; `--timing-report` prints the same counts over all logs. Refused, declined and `not_confirmed` changes are not counted.
- **Claude Code**, WSL and Windows, 2026 SP1.1: in Auto, #43 (all 8 parts) and #12 (a loaded part's dimension) finished through SW-Agent with no raw-COM attempt and no direct-COM advisory; in Guarded, every session named the `ruleId`, offered Ask or Auto and stopped. The first rounds found an agent routing around a Guarded refusal through the assembly edit route. That was fixed in the text: Guarded refusals that a mode would waive carry `error.nextStep` (`SafetyRefusals.GuardedOverridable`), the capability scopes and the skill say the assembly route must not be used to edit a part the assembly loads, and the Kit text points agent-v1 live edits to `ctx.Document`.
- **Codex** (WSL, 2026-12-07, after the owner updated it to 0.174.0): #43 and #12 in Auto finished through SW-Agent with no raw-COM attempt and no direct-COM advisory; in Guarded both sessions named `scope.live-target-hidden` and asked whether to switch to Ask. No text fix was needed. Codex on Windows: not installed, not run.
- Fixed since by PR #65 (merged at `bfe4deb`, before the Codex round): the live assembly edit route no longer keeps a change to a loaded part (`scope.assembly-edit-loaded-part`, issue #64), and the §6.4 loaded-part edit handles parts derived from the target.

## 13. Decisions (2026-12-05)

1. **Names:** Guarded, Ask and Auto.
2. **Auto expiry:** none. Auto stays on until the user changes it.
3. **Ask for unrestricted snippets:** one question per snippet, with session allowances (§8.3) to stop repeats.
4. **Sequencing with PR #42:** S0 to S3 start from `main` now. S4 starts after #42 merges.

## 14. Informational SolidWorks dialogs (added 2026-12-05)

SolidWorks often shows a dialog with a single **OK** button while it starts, for example "Toolbar information is inconsistent, default toolbar setting will be used." The user sees it often on this machine. Today it blocks SW-Agent in two ways:

- **Before attach.** SolidWorks doesn't finish starting until someone clicks OK, so its COM object never becomes available. The watchdog only looks for dialogs owned by the main frame of an *attached* instance (DESIGN §7.3, `SlotWatchdog.MainFrame`), so nothing reports why SW-Agent isn't attaching. For a SolidWorks that SW-Agent or its tooling starts (the study slot, test instances, a future isolated export instance from #43), nobody is there to click, and the start hangs. The SolidWorks Simulation add-in prompt that stalled PR #42's 2026 starts is the same problem.
- **After attach.** The watchdog reports the dialog, but "the bridge never answers a SolidWorks dialog" (DESIGN §7.3), so a job waits until the user clicks.

The rule "never answer a dialog" exists because some answers change files: "Yes" to a save-in-new-version prompt rewrites the file (GOTCHAS §22, §100). A dialog whose only button is OK has no choice to get wrong. So:

1. **Known informational dialogs.** Add `src/SwAgent.Bridge/Watchdog/KnownDialogs.cs`, a maintained list like `UnusableDialogs`. Each entry has a text pattern, the exact expected button set, and evidence (a screenshot or log line). The first entry is the toolbar message above.
2. **Acknowledge in every mode.** When a dialog of a SolidWorks process that SW-Agent watches matches an entry, and its only enabled button is OK (checked through UI Automation at that moment, not assumed from the text), the bridge presses OK. This applies in every mode, Guarded included, and to the user's SolidWorks as well as SolidWorks processes SW-Agent starts. The acknowledgement is written to the health history and the bridge log, and shown once as a tray notification ("SW-Agent clicked OK on: …").
3. **Never anything else.** A dialog with more than one button, a text input, or text not on the list is never answered on the user's SolidWorks, in any mode. Only on a SolidWorks process that SW-Agent itself started (study slot, test instance, isolated export) may an entry name a specific button for a multi-button dialog, such as the non-loading choice of an add-in prompt. Each such entry needs its own evidence that the choice changes no file.
4. **Watch during startup.** From the moment SW-Agent starts or first sees a SolidWorks process until it attaches, the watchdog also enumerates that process's top-level dialogs and the splash window, not only those owned by the main frame. A dialog that holds the start and doesn't match the list is reported: `sw_status.connection` says `waiting_on_dialog` with the title and text, the tray notifies the user, and an attach attempt reports the same instead of timing out silently.
5. **Root cause.** The toolbar message comes from inconsistent toolbar settings in the SolidWorks 2026 user profile. Investigate (S0e) whether two 2026 processes writing settings at exit cause it, and whether SolidWorks processes started by SW-Agent can avoid writing UI settings. Any fix that changes the user's registry or profile needs the user's approval first.

Stage **S1c** builds items 1 to 4 from `main`, independently of the mode work. Acceptance:
- On 2024 SP5 and 2026, a SolidWorks process started with the toolbar message pending is acknowledged automatically, attaches, and answers `sw_status`. The health history and the tray show the acknowledgement.
- A test dialog with OK and Cancel (from a disposable fixture or test window owned by the SolidWorks process) is not answered. `sw_status.connection` shows `waiting_on_dialog` with its text.
- A save-in-new-version prompt during a job is still never answered.
