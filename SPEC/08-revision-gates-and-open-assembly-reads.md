# 08 — Revision gates, isolated creation follow-up, and reads on open assemblies

Implementation specification for issues [#5](https://github.com/M0ooBot/SW-Agent/issues/5), [#6](https://github.com/M0ooBot/SW-Agent/issues/6) and [#7](https://github.com/M0ooBot/SW-Agent/issues/7). It builds on [SPEC/06 agent-directed writes](06-agent-directed-writes.md) and the [two-client interface](../docs/concurrent-clients.md), both merged to `main` in PR #9. Start from `main`.

Every part changes SolidWorks-facing code in `SwAgent.Host` or `SwAgent.Kit`. CI does not compile those projects because they need the SolidWorks interop. Build and test on the Windows side. Follow [AGENTS.md](../AGENTS.md): start each bug fix by reproducing it end to end through the installed MCP path, have a reviewer other than the author review the code, and verify the review fixes before merging.

H1 to H5 can be built in any order. H3 and H4 are the two halves of #7. H5 is a bug found in the PR #9 review.

### Running the Windows acceptance checks

- For H1, run the installed [export runner](../tools/e2-agent-flows.py) with `closed-step`, `closed-step-bystander` and `closed-step-ap214`. It checks published geometry and undo. The AP214 case also reads the schema from the STEP header. Use `--revision` for the attached build and keep a separate evidence file per case.
- For H2, the same runner's `guided-loft` case sends the original request, retries with the explicit creation contract, cleans up its test part and checks the loft and forced-failure workflows.
- For H3, prepare the disposable assembly described below on each revision. Run the [assembly baseline collector](../tools/e2-assembly-read-baseline.py) on the original build for the public calls. Repeat with `--worker-probe` on the instrumented Debug build to capture the raw external-reference arrays, occurrence fields and loaded-model identities. Each invocation takes a new JSON evidence path. Compare the two revisions before changing the verifier's dependency rules.
- For H4, build `SwAgent.sln` on Windows, run `SwAgent.Host.Tests` and use the [bore measurement runner](../tools/e2-bore-faces.py) on the two-bore fixture in each loading state below. It calls the installed `sw_query` and checks both diameters and the flat distance to one micrometre. The hosted CI solution excludes Host and Kit.

## H1. Qualify closed-part STEP export by mechanism, not by revision

### Where #5 stands

SPEC/06's Windows qualification results already record #5's literal ask as done:
- The plain closed-STEP export passes on `32.5.0`.
- An unsupported revision (`33.3.0`) is refused with the revision, the route, the missing qualification and a next step.

H1 goes further. The rule that SolidWorks versions a route may run on should follow the route's per-run protections, not a hand-maintained list of tested revision strings. Today every service pack that hasn't been tested is refused, even when every protection the route needs is available.

### Current behavior

Revision checks are spread through the code. There are three kinds:

1. **The shared allow-list.** `StepRevisionQualification` (`src/SwAgent.Core/Ipc/StepRevisionQualification.cs`) has three methods:
   - `AllowsCapability` is consulted by `WriteCapabilityStatus.Qualified` and `WriteAdmission.HasCapability`.
   - `AllowsExport` is consulted at act time by `ClosedStepAct.Run`.
   - `Allows` is consulted by `LiveStepSource` and `StepRestoreAct`.

   It accepts:
   - `34.0.0` for every legacy route;
   - the service open-part route on `34.1.1`;
   - since PR #9, `ClosedStep`, `ClosedStepRestore` and `ClosedStepRecovery` on `32.5.0`.

   On `32.5.0`, `AllowsExport` also refuses the variants that carry their own capabilities:
   - the AP214 `PreferenceCode` (`ClosedStepPreferences`);
   - packaged scripts (`PackagedStepExport`, `PackageStepDryRun`);
   - script roles (`ScopedFileScripts`);
   - live sources (`OpenStepSource`);
   - native edits (`NativeClosedPart`);
   - service open-STEP provenance.

   Admission checks each variant capability separately (`WriteAdmission.cs` around line 1219).
2. **Revision literals in individual routes.**
   - `"34.0.0"` checks in `CreatedPartWrite`, `FirstSavePartWrite`, `LivePartWritePreflight`, `PairedStandaloneObservation`, `ClosedPartEditAct`, `LiveAssemblyWriteScope`, `OpenConfigurationSplitSource` and `PackageStepDryRun`.
   - `"34.1.1"` checks in `StepRestoreAct`, `StudyCaptureEligibility`, `WriteAdmission.StudyCapture`, `StudyVariantAdmission` and `WriteCapabilityStatus.SupportsAgentFileCapability`.
3. **Checks on the attached revision through `34.1.1` literals or constants.** These are in `WriteAdmission` at lines 942, 2723 and 2751, which compare `supervisor.Connection?.Revision`. There is also `OpenStepRecoveryProbe.cs:174-175`, which checks `app.RevisionNumber()`, and `StudySlotLifecycle.cs:210`, which checks the attached revision against the constant `StudyInstall.QualifiedRevision`.
4. **Provenance comparisons.** These compare a *recorded* revision, not the attached one: `ServiceOpenStepProvenance`, and the provenance comparisons in `WriteAdmission` at lines 945, 1161, 2070, 2715, 2724 and 2785.

The agent-v1 routes from PR #9 have almost no revision gate:
- **Live edit, isolated creation, first save and live save:** `WriteCapabilityStatus` advertises them as `agent && documents`, and `AgentWritePreflight` reads the revision without checking it.
- **Closed edit and export:** these need backup restore. The only exclusion is `34.1.1`, in `WriteCapabilityStatus.SupportsAgentFileCapability` (`WriteCapabilityStatus.cs:15-18`), reached from `WriteAdmission.Agent.cs:67-70`.

The only revision restriction with a recorded reason is `34.1.1`: there the standard restore actor needs service STEP provenance (`StepRestoreAct.cs:96-103`).

Two things are true of the allow-list:
- **It records what was tested, not what failed.** [phaseE-closed-step.md](../docs/spikes/phaseE-closed-step.md) lists other revisions as open, not broken.
- **It contradicts SPEC/06 §1.** That section says missing exact-revision verification is not by itself grounds for refusal, and that a restriction needs a demonstrated compatibility limit or a missing safety prerequisite.

The legacy closed-STEP route also accepts only the standard export text (`ClosedStepPlan.SupportedCode` or `PreferenceCode`, in `WritePreflightRequest.FromSnippet`). That rule applies on every revision, and H1 doesn't change it. Agent-authored export code goes through the agent-v1 route.

### Contract

1. **One qualification table.** Put a single table in `SwAgent.Core` that every attached-revision decision consults: status, admission and the act-time recheck.
   - It has one row for each capability, with the legacy and agent-v1 routes listed separately.
   - The rows cover the `WriteCapabilities.*` constants and also:
     - the agent-v1 boundaries;
     - study capture and study variant;
     - configuration split;
     - paired standalone;
     - first save;
     - the created-part variants.
   - Each row gives:
     - its **policy**: `open` or `verified-only`;
     - its **verified revisions**, each with an evidence link and change IDs;
     - its **known limits**: an exact revision, the reason, and a link to the recorded failure on that revision (amended 2026-12-05, see "Per-major qualification" below).
   - Replace every kind-1, kind-2 and kind-3 check above with a table lookup. This includes `StudyInstall.QualifiedRevision`, which becomes the study rows' verified list.
   - Kind-4 provenance comparisons stay where they are. They go on an explicit allow-list with a comment saying why each is an exception.
2. **Initial policies, chosen to change only what #5 needs:**

   | Rows | Policy | Verified on | Known limits |
   |---|---|---|---|
   | Legacy `ClosedStep`, `ClosedStepRestore`, `ClosedStepRecovery`, `ClosedStepPreferences` | `open` | `34.0.0`, `32.5.0` (not `ClosedStepPreferences`). Since 2026-12-05 also `34.1.1` for `ClosedStep`, `ClosedStepRestore` and `ClosedStepPreferences`, and `32.5.0` for `ClosedStepPreferences` | — (the original `34.1.1` entry was removed on 2026-12-05: it had no recorded failure) |
   | Legacy service open-part STEP | `verified-only` | `34.1.1` | — |
   | Every other legacy row (native closed edit, packaged and scoped-script routes, `OpenStepSource`, live edit and save, created part, first save, study, split, paired) | `verified-only` | exactly the revisions it accepts today | — |
   | Agent-v1 live edit, isolated creation, first save, live save | `open` (today's behavior) | `34.0.0` | — |
   | Agent-v1 closed edit and export | `open` (today's behavior) | `34.0.0`; since 2026-12-05 also `34.1.1` and `32.5.0` | — (the original `34.1.1` entry was removed, as above) |

   - The agent-v1 rows stay `open` because their safety comes from per-run checkpoints and observation (SPEC/06), not from the revision. Making them `verified-only` would newly refuse `32.5.0`.
   - Moving any `verified-only` row to `open` is a separate change that needs its own evidence.
3. **Disclose unverified use; don't block it.** When an `open` row runs on a revision outside its verified list:
   - **Preflight result and change record:** add `qualification: {revision, release, verifiedOn: [...], state: "unverified-revision"}`.
   - **`sw_status`:** add `qualification` to each capability entry under its boundary.
   - **Release names:** add a revision-to-release mapping in Core. The major version gives the year (32 → 2024, 33 → 2025, 34 → 2026), the minor gives the SP, and a non-zero patch is appended: `34.1.1` → "2026 SP1.1".
   - **Approval dialog:** one plain sentence, for example "This export route has been verified on SolidWorks 2026 SP0 and 2024 SP5. You are on 2025 SP3." It is information only: it adds no approval step and changes no approval policy.
   - **Plan binding:** approval already binds the worker identity and revision, so the qualification needs no separate entry in the plan hash.
4. **Refusals name the limit and use `preflight_failed`.** Refuse before dispatch when:
   - a known limit applies;
   - a `verified-only` row is on an unverified revision;
   - a required protection is missing on the attached worker.

   The refusal gives:
   - the revision and release name;
   - the capability;
   - the reason and evidence, or "not yet verified";
   - that approval cannot help;
   - the supported next step.

   Move every capability-driven `bridge_unavailable` answer in `WriteAdmission` to `preflight_failed`. These are the `HasCapability` answers at lines 733, 743, 753, 828, 866, 874, 889, 893, 902, 911 and 922, and the missing-capability and missing-restore answers at lines 949-978. `bridge_unavailable` stays for transport and compatible-bridge failures only (SPEC/06 §2). Keep the existing error envelope.
5. **A verify failure on an unverified revision.** Report it as for any revision, retaining or restoring through the route's existing policy. Name the revision, so the result can become a known-limit entry.
6. **Per-major qualification (amended 2026-12-05 by the repo owner).** Evidence on one service pack counts for every service pack of the same SolidWorks major version (2024 is `32.x`, 2026 is `34.x`):
   - A `verified-only` row runs on any revision whose major has evidence in the row. A major with no evidence, such as 2025 (`33.x`), stays unverified.
   - Disclosure follows the same rule: `state` is `verified` for any revision of a verified major. `verifiedOn` still lists the exact revisions that carry the evidence. The approval sentence names the verified years, for example "This export route has been verified on SolidWorks 2026 and 2024. You are on 2025 SP3."
   - A known limit refuses only its exact revision, and only with a link to a recorded failure on that revision. A revision without recorded evidence is never a known limit by default. A limit without such a record is removed.
   - Revision literals in routes exist only where they reconstruct historical records. Typed service STEP provenance selects the service restore profile on any revision; the literal `34.1.1` remains only where the bridge reconstructs untyped Debug probe approvals from 2026-11-21, and only while attached to `34.1.1`.
   - A restore whose own approval carries no service provenance recovers through the standard restore route.
   - Consequence for older 2026 SP0 service changes: before this rule, a change with SP0 service provenance was undone and recovered by the ordinary backup actor on any SolidWorks process. It now follows the typed service profile like every service change. Its undo and interrupted-restore recovery need the original SolidWorks process generation, and a recovery whose original process has exited ends as a terminal `sw_lost` conflict instead of being replayed elsewhere. No service client ran on SP0 between the service route's introduction and this change, so no such record is expected.
   - The `34.1.1` limit on the standard backup restore had no recorded failure: its evidence link recorded successful service exports and restores on SP1.1. It was removed, and the standard closed routes were qualified on `34.1.1` through the installed `sp11` Native AOT shim against a Debug Smoke bridge and worker (`EnableHoldOffProbe` for `HOLD_OFF_PROBE`, `EnableLivePartWriteCandidate`), with the real tray confirmation. [SP1.1 standard route qualification](../docs/spikes/sp11-standard-routes.md)

### Acceptance

- **Unit tests:**
  - each row's policy, verified list and known limits;
  - an `open` row on an arbitrary revision string;
  - each known limit refusing with the required fields;
  - a `verified-only` row refusing on a new revision;
  - the act-time recheck agreeing with admission for the same plan;
  - the release-name mapping;
  - a source test that finds every SolidWorks revision literal outside the table and the kind-4 allow-list. The test matches string literals of the form `"3\d\.\d+\.\d+"` in `src/`. This leaves out product and plugin versions such as `"0.1.0"`, as well as `tests/`, `docs/` and interop assembly versions.
  - a test that `StudyInstall.QualifiedRevision` and any other revision constant is read only by the table.
- **Windows, installed MCP path, real approval dialog, disposable fixtures:**
  - On `32.5.0`, rerun the #5 reproduction (closed saved part, standard snippet), first with no documents open and then with one unrelated saved part open. Then run the AP214 preference variant. All three reach approval, produce a STEP that opens as one valid solid, and pass undo. The AP214 run adds `32.5.0` to `ClosedStepPreferences`'s verified list.
  - On `34.0.0`, the same closed export passes as a regression check.
  - On `33.x`:
    - The closed export runs.
    - The approval dialog shows the unverified-revision sentence. Take a screenshot at 100% and 150% scaling, and check wrapping, alignment and contrast against the existing dialog.
    - A legacy native closed edit there is refused as `verified-only` with the required fields. The agent-v1 closed edit is `open` and runs.
  - ~~On `34.1.1`, a closed export without service provenance is refused with the known-limit reason, on both the legacy and agent-v1 routes.~~ Superseded by contract item 6: on `34.1.1` the legacy and agent-v1 closed exports, the AP214 variant and the agent-v1 closed edit run, and backup undo restores each. [Evidence](../docs/spikes/sp11-standard-routes.md)
- Record the revisions and change IDs as evidence in the table and in SPEC/06's qualification results. The new 33.x export result replaces SPEC/06's "2025 SP3 (`33.3.0`), unsupported closed STEP boundary" row.

## H2. Close out #6 on the agent-v1 creation route

### Current behavior

PR #9 adds isolated part creation under `writeContract: "agent-v1"`. In `AgentWritePreflight` this is the `CreatePart` route: part only, with `recoveryPolicy: "agent-managed"` and recovery guarantee `retain-artifacts`. It needs no approval, because the plan is created with `false` for approval.

SPEC/06's Windows qualification results record the #6 workflow passing on `34.0.0`:
- an editable `Blend` guided loft from nine sections and 34 guides;
- one solid;
- a STEP within 0.0033% of the native volume;
- a forced failure that left the dirty reference part intact, with cleanup through `sw_cleanup_change`.

The request in #6 has `effects: "edits-open-document"`, `newDocument: "part"` and no `writeContract`, so it still takes the legacy path. That path dispatches `DocumentWriteInspection` to the worker, and `DocumentWritePreflight.Refusal` (line 142) returns: "Visible part creation needs a verified route that closes only the created document on restore."
- This refusal comes after the earlier ownership checks.
- It fires whenever the legacy creation capability isn't advertised. That capability is compiled in only under `CREATED_PART_WRITE_CANDIDATE`, and gated to `34.0.0`.
- The message names a route the product no longer plans to build, and doesn't mention the one that works.

**Why the legacy route was blocked.** It promised automatic restore, which means closing exactly the document SW-Agent created. [phaseE-created-part.md](../docs/spikes/phaseE-created-part.md) showed that an untitled document's identity is unsafe for that: titles are suffixed and reused, and there is no path. The agent-v1 route keeps the study document instead, and cleans it up through a separate gated change keyed on COM identity. The user accepted that trade on 2026-11-25.

### Contract

1. **The refusal points to the working route.** Compose the diagnostic in the bridge: in the `DocumentSubmission` branch of `WriteAdmission`, using `WriteDiagnostic`, before `DocumentWriteInspection` is dispatched. This is needed because the agent-v1 creation boundary is derived in the bridge (`AgentWriteRequest.Capability` plus `AgentDocumentTools.Capability`), which the worker can't see.
   - Applies to a legacy request with `newDocument` when the legacy creation capability isn't available.
   - **`newDocument: "part"`, with the agent-v1 boundary available:** refuse with `preflight_failed`. The diagnostic states:
     - that isolated part creation is available with `writeContract: "agent-v1"` and `recoveryPolicy: "agent-managed"`;
     - that on failure the study part is kept and named, and is removed through `sw_cleanup_change`;
     - that the next step is to resubmit with those fields.
   - **`newDocument: "assembly"` or `"drawing"`:** refuse, stating that agent-v1 creation supports parts only.
   - **The boundary unavailable:** refuse with the boundary's unmet prerequisite.
   - Never upgrade the request automatically: a different recovery guarantee needs a new decision by the agent (SPEC/06 §2).
2. **Client guidance.** Update:
   - `src/Shared/mcp-instructions.md`;
   - the `sw_run_snippet` description in `src/Shared/mcp-tools.json`;
   - the generated Claude Code and Codex `SKILL.md`.

   Each must say that new-part creation uses agent-v1, so an agent reading only the installed instructions sends the right request first time. Regenerate the plugin golden files.
3. **Advertise the full capability before dispatch.** #6 asks that an agent can tell whether the operation is supported, whether approval would help, and what the next step is.
   - Add `recoveryGuarantee` to `WriteCapabilityStatus.Boundary`. For `isolatedPartCreation` it is `retain-artifacts`.
   - Make `approvalPolicy` report the actual policy of the agent-v1 route. Creation never needs approval there, so it is `"none"`, not `"risk-based"`.
   - The legacy creation candidate (Debug builds with `CREATED_PART_WRITE_CANDIDATE` only) shares this boundary and can still show a review (`WriteAdmission.cs:1494`). When it is advertised, report its policy separately, as `legacyApprovalPolicy`.
   - Keep `unmetPrerequisite` and `nextStep` filled in when the boundary is unavailable.
   - With H1, the boundary is `open` on `32.5.0` with `qualification.state: "unverified-revision"`.

### Acceptance

- **Unit tests** for the diagnostic covering part, assembly and drawing, with the boundary both available and unavailable, and for the new `Boundary` fields.
- **On `34.0.0`, through the installed MCP path,** with the dirty imported reference part open:
  1. Send the exact #6 request without `writeContract`. It is refused with the new diagnostic.
  2. Resubmit with `writeContract: "agent-v1"` and `recoveryPolicy: "agent-managed"`.
  3. Run `tools/e2-agent-flows.py` for the guided-loft and forced-failure cases on the merged tree. All of SPEC/06's assertions must hold:
     - the reopened SLDPRT has the editable loft and one solid;
     - the STEP geometry matches within tolerance;
     - the reference document's identity, stamp and geometry are unchanged.
- **On `32.5.0`,** `sw_status` shows the boundary with the fields from contract 3.
- **Agent behavior.** Give the #6 task wording and the installed plugin to three fresh Claude Code sessions and three fresh Codex sessions. All six must choose agent-v1 for the creation, with no extra prompting. Save the transcripts with the evidence.

## H3. Read-only snippets on documents inside an open assembly

### Current behavior

A read-only `sw_run_snippet` runs through `VerifiedReadExecutor`. The executor:
- resolves a `ReadScope` by following every dependency edge from the targets (`ReadScope.cs:81-95`);
- baselines every open document;
- arms disk observation for the inputs and every saved open document;
- compares everything afterwards.

Documents in `ReadScope.Inputs` are content-fingerprinted as inputs, and a change to one is a hard `inputChanged`. A change to any other open document is a soft `changedDuringJob` (`VerifiedReadFindings.cs:24`).

When the walk reaches an open assembly, `VisitLive` (`ReadScope.cs:101-117`) does two things:
- it walks the assembly's whole active component tree through `LiveReferenceInventory.Read`;
- it queues every occurrence's path as a further input.

The walk and the dependency reader refuse the whole read on the first thing they can't fully describe:

| Check | Location | Message |
|---|---|---|
| Virtual component | `LiveReferenceInventory.cs:37-38` | Embedded component '…' has unavailable ownership evidence. |
| Missing name or referenced configuration, or file not on disk | `LiveReferenceInventory.cs:42-43` | The occurrence '…' in '…' has incomplete reference evidence. |
| Unsuppressed component with no loaded model (lightweight) | `LiveReferenceInventory.cs:50-53` | The loaded model of occurrence '…' in '…' is unavailable. |
| Loaded model at a different path | `LiveReferenceInventory.cs:57` | The occurrence '…' does not match its loaded model path. |
| Occurrence configuration differs from its model's active configuration | `LiveReferenceInventory.RequireComparable`, lines 103-104 | Occurrence '…' uses '…', but its live fingerprint is only available for '…'. |
| Embedded dependency name containing `^` | `ReadScope.cs:223-224` | The embedded dependency '…' of '…' could not be independently identified. |
| Loaded reference without a direct occurrence | `ReadScope.RequireLoadedEdges`, line 201 | Loaded reference '…' from '…' has no proven occurrence configuration. |
| Unresolved dependency | `ReadScope.cs:164` | (unresolved dependency) |
| Dependency inventory unavailable | `ReadScope.cs:93` | SolidWorks could not validate the dependency inventory of '…'. |
| Ambiguous loaded document | `ReadScope.cs:105` | Multiple loaded documents identify '…'. |
| Active component tree unavailable | `LiveReferenceInventory.cs:25` | The active component tree of '…' is unavailable. |
| Loaded occurrence outside the open-document baseline | `LiveReferenceInventory.cs:101-102` | Loaded occurrence '…' has no matching live document baseline. |
| Path not on a local volume | `ReadScope.Canonical` | '…' is not on a supported local model volume. |

**#7.** The targets were parts loaded as invisible references of the active top assembly. The read was refused by the incomplete-evidence check on a chain-pattern link inside a lightweight sub-assembly. Neither report says how a part target pulled the top assembly into the scope. The likely route is an in-context reference: Gear Generator parts can reference the assembly they were made in.

**#8.** The read-only snippet targeted the top assembly itself. It was refused on an embedded belt (`Belt1-5^…`); the `^` dependency check fits the wording best.

The incomplete-evidence message doesn't say which field was missing.

### Contract

1. **Reproduce first.** On Windows, build a disposable fixture. The visible top assembly contains:
   - a sub-assembly loaded lightweight, which contains a chain or other derived pattern of a part;
   - an embedded virtual part, loaded;
   - a part with an in-context reference to the top assembly;
   - a derived component part made from a component of the top assembly;
   - a resolved gear part with a D-bore and no external references.

   Through the installed MCP path, on `32.5.0` and `34.0.0`, run read-only snippets targeting the gear, the in-context part and the top assembly. For each run, record:
   - which check fires;
   - which edge brought the top assembly into a part's scope;
   - what the dependency APIs and `ListExternalFileReferences2` report for the in-context part and the derived component part;
   - which field was missing on the chain link;
   - whether a loaded virtual part appears in `ISldWorks.GetDocuments` and is identified by `UiDocumentScope`.

   Each refusal reason the reproduction finds must end up in one of two places: a described occurrence state (contract 3) or a documented gap (contract 4), with the evidence in the spike notes.
2. **Load edges and context edges.** Classify each dependency edge when the scope is resolved:
   - A **load edge** is an edge whose source takes geometry from the endpoint:
     - an assembly to its components;
     - a part to its base, derived or mirror parts;
     - a *derived component part* (File > Derive Component Part) to the assembly it was derived from.
   - A **context edge** is an edge from a part to an assembly where every external reference from that part to that assembly is an in-context reference, that is, a feature or sketch edited in the context of the assembly.

   `GetDocumentDependencies2` and `Extension.GetDependencies` return only (name, path) pairs, so the file type can't tell these apart. Classify a part→assembly edge from the part's external-reference listing (`ModelDoc2.ListExternalFileReferences2`, by feature and data type). Any edge that can't be classified is a load edge: strict is the safe default. An assembly's in-context references to its parent stay load edges; that is stricter, so it is safe.

   Add the kind to `ReadReference`. Then:
   - The **load closure** of the targets (the targets plus everything reachable over load edges) is `ReadScope.Inputs`, as today.
   - A **context assembly** (the endpoint of a context edge) is not an input, and its components aren't queued as inputs.
     - The assembly document itself is still baselined like every open document, and its tree is still walked, so occurrence states take part in `SameTopology`.
     - Every component path with a file is added to the disk watch set.
   - This deliberately weakens one check. A change to a context assembly's components becomes a soft `changedDuringJob` instead of a hard `inputChanged`. That is accepted, because the target's own content stays a hard input, and any change that reaches the target through the in-context reference changes the target's fingerprint.
3. **Describe occurrences instead of refusing.** `LiveOccurrence` gains a state: `resolved`, `suppressed`, `lightweight`, `virtual` or `unavailable`. An `unavailable` occurrence carries a reason that names the missing field.
   - **Lightweight:** record the path and referenced configuration with no model. It counts as fully described. Its live content doesn't exist, and its file is disk-armed.
   - **Virtual with a loaded model:** identify it by owner and `Name2` plus its live COM identity, with no file path. It counts as fully described if contract 1 shows that the model is in the open-document inventory, so that the session baseline fingerprints it. Otherwise it is `unavailable` with that reason.
   - **`^` dependencies:** map an embedded `^` dependency name to its virtual occurrence instead of throwing.
   - **Topology:** occurrence state takes part in `SameTopology`. If a snippet resolves a lightweight component, loads or edits a virtual part, or changes suppression, the read fails with `verify_failed`.
   - **Occurrence diff:** that failure now includes a diff of up to five changed occurrences, giving owner, name and the state before and after. Today only the targets are named (`VerifiedReadExecutor.cs:258-260`).
4. **Gap policy.** A *gap* is an `unavailable` occurrence, or any other refusal in the table above.
   - **Gap in the load closure:** the read is refused as today, but the message names the occurrence, its owner and the missing evidence.
   - **Gap anywhere else** (in a context assembly's tree, or an unrelated branch): the read goes ahead and returns its value together with an `observationGap` finding.
     - `observationGap` is a soft finding. Add it to the soft list in `VerifiedReadFindings`.
     - Report one finding per context assembly, not one per occurrence. It gives the number of gaps, up to five occurrence names with their reasons, and what wasn't observed. This keeps a large assembly within `SnippetWireLimits.Findings` (12).
   - **Disk observation:** a gap occurrence that has a path stays in the disk watch set. A loaded virtual part has no disk file, so the finding says its live content wasn't compared.
5. **No change to the write path.** `WriteOwnership` and `StudyCaptureEligibility` keep refusing virtual, lightweight and suppressed occurrences where they do today.
6. **Lightweight or closed targets.** A declared target that is only loaded lightweight counts as closed for the verified-read executor: a hidden open would break continuous observation ([phaseD-read-in-place.md](../docs/spikes/phaseD-read-in-place.md)). The refusal says so. If H4's acceptance shows that `sw_query` can read such a part, the refusal points there. Otherwise it points to the issue H4 files. Making a lightweight target readable in a snippet is out of scope.

### Acceptance

- **Unit tests over recorded component trees:**
  - edge classification, including the derived component part and an unclassifiable edge;
  - each occurrence state;
  - the gap policy inside and outside the load closure;
  - `^` mapping;
  - the aggregated finding with 98 components and several gaps;
  - topology change on resolution, with the occurrence diff.
- **Windows, on both revisions, through the installed MCP path, with the user's assembly left exactly as it was afterwards:** open, active, dirty state and selection unchanged.
  - **Gear target:** the snippet returns the bore geometry.
  - **In-context part target:** the snippet returns its value, with one `observationGap` finding for each context assembly that has gaps.
  - **Derived component part target:** the source assembly is a load edge. A gap in that assembly refuses the read, naming the gap.
  - **Top assembly target:** the snippet returns its value. The lightweight branch and the loaded virtual belt are described, not refused (if contract 1 shows the virtual model is inventoried). Any remaining gap is refused, naming the field.
  - **Resolving the lightweight sub-assembly:** `verify_failed`, naming the sub-assembly in the occurrence diff.
  - **Target reached only through the lightweight branch:** refused, with the contract 6 pointer.

## H4. Face geometry in `Kit.Read`

`sw_query` compiles only `Kit.Read` members, and enforces read-only use. `Kit.Read` has `MassProperties` and `BoundingBox` but no face geometry. So "is this bore a D or round, and what size", the question in #7 and throughout the #8 job, needs a full-API snippet.

There is a second gap. #7's parts were loaded as **invisible, resolved components** of the visible assembly, and `KitReader.WithDocument` refuses those:
- `FindSameName` reads in place only when the document is visible (`KitReader.cs:241-242`).
- Otherwise the read falls back to `HiddenDoc`, which throws "'…' is already loaded invisibly in SolidWorks" (`HiddenDoc.cs:148-151`).

Today every `Kit.Read` member refuses the #7 scenario.

### Contract

1. **Read loaded components in place.** In `KitReader.WithDocument`, an invisible document is also read in place when it is the loaded model of a resolved component of a visible open assembly. This agrees with DESIGN.md §12.1: an invisible document referenced by a visible one belongs to the user.
   - **Run it under the hidden-open gate.** The gate is shared across processes with SW File Manager (`HiddenOpenLock`).
     - Enter the gate with the session identity.
     - Check that the name is not in `ActiveNames()`.
     - Hold a `Claim` on the name for the whole read, as `HiddenDoc.cs:169` does, so no peer can use or close the document mid-read.
   - **Identify the document with the existing predicate.** Use `SldWorksHiddenDocHost.ReferencedByVisibleDocuments` (lines 130-155), restricted to assembly components. A model referenced only by a drawing view keeps today's behavior.
   - **Wiring.** `KitReader` lives in `SwAgent.Kit` and can't reach `HiddenDoc` or `HiddenOpenLock`. Add an `IKitRuntime` member for "borrow a loaded component model under the gate" and implement it in `JobKitRuntime`.
   - **Bracketing.** The read gets the same `CheapReadStamp` / `VerifyRead` bracketing as a visible in-place read. This covers every `Kit.Read` member, not only `Faces`.
   - **Configuration.** An in-place read uses the loaded model's active configuration, which can differ from the occurrence's referenced configuration. Results already carry `configuration`, so it must report the one actually read.
   - **Everything else.** Any other invisible document keeps today's behavior.
2. **Add `Kit.Read.Faces(SwPath part, FaceQuery? query = null)`.** Implement it in `KitReader.Measurements` on `WithSolidBodies`. It returns, for each solid body in the active configuration:
   - **Cylindrical faces:** radius, unit axis direction, a point on the axis, angular extent in degrees (360 for a full bore), axial length, area, and whether the face is concave (a bore) or convex (a boss).
   - **Planar faces:** unit normal, signed distance from the origin along the normal, area, and bounding extent.
   - **Other faces:** a count by surface type.

   All lengths are in metres (G2), in part coordinates.
3. **`FaceQuery`.** It filters by surface type and, optionally, by an axis given as an origin and a direction. With an axis, it adds:
   - each planar face's distance from the axis;
   - each cylinder's offset and angle from the axis.

   "Is there a D-flat on this bore" is then a single query.
4. **Bounded size.** At most 500 faces per call. When a result is cut, it reports `truncated` and the total count. The result stays within the existing result-size limits and hints.
5. **Wiring.** Add `FaceQuery` and the result types to:
   - `src/SwAgent.Host/Query/allowlist.txt`;
   - `QueryResultWalker.KitRecords`;
   - `KitHelp.Types`.

   Also:
   - Raise the Kit version.
   - Add a `kit_help` entry with one worked example: classify a bore as round or D, and report its diameter and flat distance.
   - Add a knowledge note in SW-Macro-Database, so that `gotchas_for`/`db_search` on "bore" or "cylinder face" finds it. Raise its `minKit` and update `knowledge.pin`.
6. **No assembly-space geometry in this change.** Component transforms, mates and interference reads belong to a separate spec, from #8.

### Acceptance

- **Unit tests** over the result types, the truncation path, and the in-place eligibility rule: visible; invisible resolved component; invisible own hidden open; a name claimed by a peer; drawing-view-only; invisible other.
- **On Windows, on `32.5.0` and `34.0.0`, through `sw_query`:** read a gear fixture with one D-bore and one round bore. Each bore is classified correctly, with diameters and flat distances within 1e-6 m of the modelled values. Run it with the part:
  - open and visible;
  - closed;
  - loaded as an invisible resolved component of the open H3 fixture assembly, including one whose occurrence references a configuration other than the model's active one (the result names the active configuration that was read);
  - loaded lightweight in that assembly.

  None of these may change the assembly's state.
- **The lightweight case** either succeeds or is refused with a reason that names the lightweight load. Record which. If it is refused, file an issue for that read route and link it from H3 contract 6.
- **Agent behavior.** Ask the #7 question ("which gears have a D-bore and which are round?") with the H3 fixture open, in three fresh agent sessions. All three must answer correctly using `sw_query` alone. Save the transcripts.

## H5. A replay refusal is reported as dispatched work

Found in the PR #9 review. The bug predates the merge: it came from the two-client branch.

**The sequence:**
1. `WorkerHost.RunJobCoreAsync` posts `RunStartedMessage` (`WorkerHost.cs:592-593`).
2. Only after that does `JobRunner.OnStaAsync` check again for a running replay on the STA (`JobRunner.cs:1989-1990`).
3. If a replay starts between the `WorkerHost` pre-check and the job reaching the STA, the job is refused with `sw_busy`.
4. Its result carries the elapsed time, including compile time (`JobRunner.cs` around line 1120).
5. `Job.MarkWorkerFinished` (`Job.cs:220-237`) keeps the job `Accepted`, so the receipt reports `workerDispatched: true` and a nonzero `executionMs` for a job that never ran.

This contradicts [concurrent-clients.md](../docs/concurrent-clients.md), which tells clients to use `workerDispatched` to tell a refusal from completed work. Write safety is not affected, because `actDispatched` comes from the change stages.

### Contract

- **A replay refusal looks like a job that never ran.** When `OnStaAsync` refuses because of a replay, return zero timings and set `ExecutionSkipped`. This satisfies the wire rule that a skipped execution has zero timings (`Messages.cs:326`).
- **What "skipped" means.** Use `ExecutionSkipped` only for a refusal that happens before any STA callback has run for that job.
- **When "started" is reported.** Post `RunStartedMessage` from inside the STA callback, after the replay check passes.
- **Phase messages don't confirm dispatch.** The Compiling and Running `PhaseMessage`s are sent before the STA replay check (`JobRunner.cs:213, 243, 396, 509, 591, 693, 752, 1117`), and `JobScheduler.cs:377` calls `ConfirmDispatch` on every phase. For a job that requests execution-start reporting, `RunStartedMessage` alone confirms dispatch, so a receipt read while the job runs is correct too. Jobs that don't request it keep today's behavior.

### Acceptance

A worker test uses the existing test-delay hooks to hold a replay open between the pre-check and the STA. It asserts:
- the refused job's receipt shows `workerDispatched: false`, `executionMs: null` and `outcome: "sw_busy"`, both while it is pending and at the end;
- a job admitted before the replay still reports dispatched, with its timings.
