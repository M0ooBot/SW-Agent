# 08 — Revision gates, isolated creation follow-up, and reads on open assemblies

Implementation specification for issues [#5](https://github.com/M0ooBot/SW-Agent/issues/5), [#6](https://github.com/M0ooBot/SW-Agent/issues/6) and [#7](https://github.com/M0ooBot/SW-Agent/issues/7). It builds on [SPEC/06 agent-directed writes](06-agent-directed-writes.md) and the [two-client interface](../docs/concurrent-clients.md), which reach `main` through PR #9. Start from `main` after PR #9 is merged.

All four parts change SolidWorks-facing code in `SwAgent.Host` or `SwAgent.Kit`. CI does not compile those projects because they need the SolidWorks interop. Build and test on the Windows side. Follow [AGENTS.md](../AGENTS.md): start each bug fix by reproducing it end to end through the installed MCP path, have a reviewer other than the author review the code, and verify the review fixes before merging.

H1 to H5 are independent and can be built in any order. H3 and H4 are the two halves of #7.

## H1. Qualify closed-part STEP export by mechanism, not by revision

### Current behavior

`StepRevisionQualification` (`src/SwAgent.Core/Ipc/StepRevisionQualification.cs`) is an allow-list of exact revision strings. Three places consult it:

- `AllowsCapability` decides what `sw_status.writeCapabilities` advertises, through `WriteCapabilityStatus.Qualified`, and whether admission proceeds, through `WriteAdmission.HasCapability`.
- `AllowsExport` rechecks the concrete plan at act time in `ClosedStepAct.Run`.
- `Allows` is called directly by `LiveStepSource` and `StepRestoreAct`.

The allow-list accepts `34.0.0` for every route, the service open-part route on `34.1.1`, and, since PR #9, only the plain closed-STEP export on `32.5.0`. On `32.5.0`, `AllowsExport` also excludes:

- the AP214 `PreferenceCode` variant;
- packaged scripts;
- native edits;
- script roles;
- live sources.

`WriteCapabilityStatus.SupportsAgentFileCapability` separately excludes `34.1.1` from the agent-v1 restore capability. This is the only exclusion with a recorded reason: the standard restore actor on `34.1.1` needs the service STEP provenance.

The allow-list records what has been tested, not what is known to fail. [phaseE-closed-step.md](../docs/spikes/phaseE-closed-step.md) lists "other revisions" as open, not as broken. SPEC/06 §1 states that missing verification on the exact revision is not by itself grounds for refusal, and that exact-revision restrictions need "a demonstrated compatibility limit or a missing safety prerequisite". The current gate contradicts that rule. A SolidWorks service pack that has never been tested, such as 2024 SP5.1, 2025 or 2026 SP2, is refused even though every per-run protection of the route is available.

Recognising the standard export text (`ClosedStepPlan.SupportedCode` and `PreferenceCode` in `WritePreflightRequest.FromSnippet`) is a separate rule of the legacy closed-STEP route on every revision. H1 does not change it. Agent-authored export code goes through the agent-v1 general path.

### Contract

1. **One qualification table.** Replace the revision conditions spread across `StepRevisionQualification`, `WriteCapabilityStatus.SupportsAgentFileCapability` and the hard-coded `"34.1.1"` checks in `WriteAdmission` with one table in `SwAgent.Core`.
   - The table maps each write capability (`WriteCapabilities.*` and the agent-v1 boundary capabilities) to:
     - its **verified revisions**, each with the evidence document and change IDs;
     - its **policy** for other revisions: `open` or `verified-only`;
     - its **known limits**: a revision or revision range, the reason, and a link to the evidence.
   - Everything that consults revisions today asks the table, including the act-time recheck.
   - No other code compares revision strings.
2. **Closed-STEP capabilities are `open`.** `ClosedStep`, `ClosedStepRestore` and `ClosedStepRecovery` are available on any attached revision that has no known limit for that capability.
   - The route's per-run protections carry the safety on every revision: preflight scope, backup, source preservation, output observation, verification, and restore.
   - If any of those checks is unavailable on the attached worker, refuse with the existing structured diagnostic.
   - The current `32.5.0` exclusions in `AllowsExport` are not known limits; nothing showed those variants failing. They follow the same rule as on `34.0.0`.
   - The `34.1.1` standard-restore exclusion becomes the first known-limit entry, with its existing reason.
3. **Other capabilities keep their current behavior in this change.** Native closed edits, live edits, isolated creation, first save and live save depend on undo, identity and checkpoint mechanisms that the spikes found revision-sensitive.
   - Move them into the table as `verified-only`, keeping exactly the revisions they accept today.
   - Moving any of them to `open` is a separate change with its own evidence.
4. **Disclose unverified use, don't block it.** When an `open` capability runs on a revision outside its verified list:
   - Add `qualification: {revision, verifiedOn: [...], state: "unverified-revision"}` to the preflight result, the `sw_status` boundary and the change record.
   - The tray approval dialog shows one plain sentence, for example "This export route has been verified on SolidWorks 2026 SP0 and 2024 SP5. You are on 2025 SP3."
   - It is information only: it adds no approval step and does not change the approval policy.
5. **Refusals name the limit.** A known limit, or a `verified-only` capability on an unverified revision, refuses before dispatch. The refusal gives:
   - the revision and the capability;
   - the limit's reason and evidence, or "not yet verified";
   - whether approval could help (it cannot);
   - the supported next step.

   Keep the existing error envelope. `bridge_unavailable` stays reserved for transport and compatible-bridge failures (SPEC/06 §2).
6. **A verify failure on an unverified revision.** Report it as for any revision: retain or restore through the route's existing policy. The report names the revision so the result can be turned into a known-limit entry.

### Acceptance

- **Unit tests for the table:**
  - every capability's policy and verified list;
  - an `open` capability on an arbitrary revision string;
  - a known-limit entry that refuses with the required fields;
  - a `verified-only` capability that refuses on a new revision;
  - the act-time recheck agreeing with admission for the same plan;
  - no code path that compares a revision string outside the table, checked by a test that searches the source for revision literals.
- **Windows, installed MCP path, real approval dialog, disposable fixtures:**
  - On `32.5.0`, rerun the #5 reproduction (closed saved part, the standard snippet), first with no documents open and then with one unrelated saved part open. Also run the AP214 preference variant. All three reach approval, produce a STEP that the reader opens as one valid solid, and pass undo.
  - On `34.0.0`, rerun the same closed export as a regression check.
  - On any third revision available (`34.1.1` or `33.x`), the closed export runs and the approval dialog shows the unverified-revision sentence. Take a screenshot at 100% and 150% scaling and check wrapping, alignment and contrast against the existing dialog.
  - On `34.1.1`, agent-v1 standard restore is refused with the known-limit reason.
- Record the revisions and change IDs as verified-revision evidence in the table and in SPEC/06's qualification results.

## H2. Close out #6 on the agent-v1 creation route

### Current behavior

PR #9 adds the isolated part-creation route under `writeContract: "agent-v1"` (`AgentWritePreflight`: the `CreatePart` route, `recoveryPolicy: "agent-managed"`, recovery guarantee `retain-artifacts`). SPEC/06's Windows qualification results record the #6 workflow passing on `34.0.0`:

- an editable `Blend` guided loft built from nine sections and 34 guides;
- one solid;
- a STEP within 0.0033% of the native volume;
- a forced failure that left the dirty reference part intact, with cleanup through `sw_cleanup_change`.

The request in #6 (`effects: "edits-open-document"`, `newDocument: "part"`, no `writeContract`) still goes down the legacy path. It reaches the unconditional refusal at `DocumentWritePreflight.Refusal`: "Visible part creation needs a verified route that closes only the created document on restore." That message names a route the product no longer plans to build, and it doesn't mention the route that works.

The legacy route was blocked because it promised automatic restore, which means closing exactly the created document. [phaseE-created-part.md](../docs/spikes/phaseE-created-part.md) showed that untitled identity is unsafe for that: titles are suffixed and reused, and there is no path. The agent-v1 route instead keeps the study document and cleans it up through a separate gated change keyed on COM identity. The user accepted this trade on 2026-11-25.

### Contract

1. **The legacy refusal names the working route.** When the attached worker advertises `isolatedPartCreation` for agent-v1, a legacy request with `newDocument` is still refused before dispatch, with `preflight_failed`. Its diagnostic states:
   - that isolated creation is available with `writeContract: "agent-v1"` and `recoveryPolicy: "agent-managed"`;
   - that on failure the study document is kept and named, and removed through `sw_cleanup_change`;
   - that resubmitting with those fields is the next step.

   When the worker doesn't advertise the capability, give the capability's unmet prerequisite from `sw_status`. Do not upgrade the request automatically: a different recovery guarantee needs a new agent decision (SPEC/06 §2).
2. **Client guidance.** Check `src/Shared/mcp-instructions.md`, the `sw_run_snippet` description in `src/Shared/mcp-tools.json`, and the generated Claude Code and Codex `SKILL.md`. Each must say that new-part creation uses agent-v1, so an agent reading only the installed instructions sends the right request the first time. Regenerate the plugin golden files.
3. **The capability is advertised before dispatch.** `sw_status.writeCapabilities.isolatedPartCreation` reports:
   - its state;
   - its approval policy;
   - its recovery guarantee (`retain-artifacts`);
   - its unmet prerequisite and next step when unavailable.

   This is #6's third requested outcome. Confirm the field is present and correct on `32.5.0` and `34.0.0`.

### Acceptance

- On `34.0.0`, through the installed MCP path with the dirty imported reference part open:
  1. Send the exact #6 request, without `writeContract`. It is refused with the new diagnostic.
  2. Resubmit with `writeContract: "agent-v1"` and `recoveryPolicy: "agent-managed"`. Run `tools/e2-agent-flows.py` for the guided-loft and forced-failure cases on the merged tree. All of SPEC/06's assertions hold: the reopened SLDPRT has the editable loft and one solid, the STEP geometry matches within tolerance, and the reference document's identity, stamp and geometry are unchanged.
- A fresh Claude Code session and a fresh Codex session, given only the #6 task wording and the installed plugin, both choose agent-v1 for the creation without being prompted.
- Unit tests cover the legacy diagnostic with the capability available and unavailable.

## H3. Read-only snippets on documents inside an open assembly

### Current behavior

A read-only `sw_run_snippet` runs through `VerifiedReadExecutor`, which:

- resolves a `ReadScope` from the targets' dependency inventory;
- baselines every open document;
- observes disk and SolidWorks notifications during the callback;
- compares everything afterwards.

When the dependency walk reaches an open assembly, `ReadScope.Resolve` calls `LiveReferenceInventory.Read`, which walks the assembly's whole active component tree. The walk and the dependency reader refuse the entire read on the first occurrence they can't fully describe:

| Check | Location | Message |
|---|---|---|
| Virtual component | `LiveReferenceInventory.Read`, `component.IsVirtual` | Embedded component '…' has unavailable ownership evidence. |
| Missing name, referenced configuration, or file on disk | `LiveReferenceInventory.Read` | The occurrence '…' in '…' has incomplete reference evidence. |
| Unsuppressed component without a loaded model (lightweight) | `LiveReferenceInventory.Read` | The loaded model of occurrence '…' in '…' is unavailable. |
| Embedded dependency name containing `^` | `ReadScope.ReadPairs` | The embedded dependency '…' of '…' could not be independently identified. |

#7 hit the second check on a chain-pattern link in a lightweight sub-assembly. #8 hit the first check on an embedded belt. In both cases the read's declared targets were parts, and the failing occurrence was elsewhere in the user's open top assembly. Neither report says how a part target pulled the top assembly into the scope; in-context references from Gear Generator parts are the leading suspect. The incomplete-evidence message doesn't say which field was missing.

### Contract

1. **Reproduce first.** On Windows, build a disposable fixture and record which check fires and why the assembly entered the scope. Fix that path, not a guess. The fixture is a visible top assembly containing:
   - a sub-assembly loaded lightweight;
   - a chain or other derived pattern of a part;
   - an embedded virtual part;
   - a part with an in-context reference to the top assembly;
   - a standalone gear part with a D-bore.

   Run a read-only snippet targeting the gear, through the installed MCP path, on `32.5.0` and `34.0.0`.
2. **Describe, don't refuse.** `LiveOccurrence` gains a state: `resolved`, `suppressed`, `lightweight`, `virtual` or `unavailable`, with a reason that names the missing field.
   - A virtual component is identified by owner and `Name2`, with no file path. When its model is loaded, record the live identity.
   - A lightweight component records its path and referenced configuration with no model.
   - An embedded `^` dependency becomes a reference with no file, owned by its parent, not an exception.
   - Occurrence state takes part in `SameTopology`. If the snippet resolves a lightweight component, loads a virtual part, or changes suppression, that shows up as a topology change, and the result is a `verify_failed` naming the occurrence, as with other changes today.
3. **Gap policy.**
   - A declared target, or a document whose content the target's value depends on (its downward dependency closure), must be fully described. A gap there refuses the read, naming the occurrence, its owner and the missing evidence.
   - A gap anywhere else (an unrelated branch of the user's assembly) does not block the read. It becomes an `observationGap` finding with:
     - the occurrence;
     - the owner;
     - the state;
     - the reason;
     - what could not be observed, for example "live content of the virtual part 'Belt1^SubAsm' was not compared".

     The value is returned with the finding.
   - A gap never weakens disk observation: every saved file in scope stays armed.
4. **No change to the write path.** `WriteOwnership` and `StudyCaptureEligibility` keep refusing virtual, lightweight and suppressed occurrences where they do today.
5. **Lightweight or closed targets.** A declared target that is only loaded lightweight counts as closed for the verified-read executor, because a hidden open breaks continuous observation ([phaseD-read-in-place.md](../docs/spikes/phaseD-read-in-place.md)). The refusal says so and points to the `sw_query` geometry reads in H4, which are the supported route for that case. Making a lightweight target readable in a snippet is out of scope.

### Acceptance

- **Unit tests** over recorded component trees for each occurrence state, the gap policy on and off the target closure, the `^` dependency, and topology change on resolution.
- **Windows, on both revisions, through the installed MCP path:**
  - A read-only snippet targeting the gear returns the bore geometry with `observationGap` findings for the virtual belt and the lightweight branch, and the user's assembly is left exactly as it was: open, active, dirty state and selection unchanged.
  - A snippet that resolves the lightweight sub-assembly returns `verify_failed` naming it.
  - A snippet targeting the virtual part itself is refused, naming the missing evidence.
  - A snippet targeting a part reached only through the lightweight branch is refused, pointing to `sw_query`.

## H4. Face geometry in `Kit.Read`

`sw_query` compiles only `Kit.Read` members and enforces read-only use. `Kit.Read` has mass properties and bounding boxes but no face geometry. So questions like "is this bore a D or round, and what size", asked in #7 and needed throughout the #8 job, require a full-API snippet.

### Contract

1. **Add `Kit.Read.Faces(SwPath part, FaceQuery? query = null)`.** Implement it in `KitReader.Measurements` on the same `WithSolidBodies` / `WithDocument` path as `MassProperties`, so it inherits the existing open, closed and identity handling. It returns, for each solid body in the active configuration:
   - **Cylindrical faces:** radius, axis direction (unit vector), a point on the axis, angular extent in degrees (360 for a full bore), axial length, area, and whether the face is concave (a bore) or convex (a boss).
   - **Planar faces:** unit normal, signed distance from the origin along the normal, area, and the face's bounding extent.
   - **Other faces:** counted by surface type only.

   All lengths are in metres (G2), in part coordinates.
2. **`FaceQuery` filters by surface type and by an axis.** Given an origin and a direction, it adds each planar face's distance from that axis and each cylinder's offset and angle from it. "D-flat on this bore" is then a single query.
3. **Bounded size.** At most 500 faces per call, with `truncated` and the total count when cut. The result fits the existing result-size limits and hints.
4. **Documentation.** Add a `kit_help` entry with one worked example (classify a bore as round or D and report its diameter and flat distance). Add a knowledge note so `gotchas_for`/`db_search` on "bore" or "cylinder face" finds it.
5. **No assembly-space geometry in this change.** Component transforms, mates and interference reads are a separate spec from #8.

### Acceptance

- Unit tests over the result types and the truncation path.
- On Windows (`32.5.0` and `34.0.0`), a gear fixture with one D-bore and one round bore is read through `sw_query`. The query classifies each correctly and gives diameters and flat distances within 1e-6 m of the modelled values. Run it with the part:
  - open;
  - closed;
  - loaded lightweight inside the open H3 fixture assembly.

  The lightweight case either succeeds without changing the assembly's state or is refused with a reason that names the lightweight load. Record which, and if it is refused, file an issue for the hidden read route.
- A fresh agent session asked the #7 question ("which gears have a D-bore and which are round?") answers it with `sw_query` alone.

## H5. A replay refusal is reported as dispatched work

Found in the PR #9 review. The bug predates the merge: it came from the two-client branch. `WorkerHost.RunJobCoreAsync` posts `RunStartedMessage` before `JobRunner.OnStaAsync` checks again for a running replay on the STA. If a replay starts between the `WorkerHost` pre-check and the job reaching the STA, the job is refused with `sw_busy` but never marked `ExecutionSkipped`. `Job.MarkWorkerFinished` then keeps the state as `Accepted`, and the queue receipt reports `workerDispatched: true` and a nonzero `executionMs` for a job that never ran. That contradicts [concurrent-clients.md](../docs/concurrent-clients.md), which tells clients to use `workerDispatched` to tell a refusal from completed work. Write safety is unaffected, because `actDispatched` comes from the change stages.

### Contract

Mark a job as started only once it has passed the replay check on the STA. Either post `RunStartedMessage` from inside the STA callback, after the check, or mark the result `ExecutionSkipped` whenever `OnStaAsync` refuses because of a replay. The receipt for a refused job must then show `workerDispatched: false`, `executionMs: null` and `outcome: "sw_busy"`.

### Acceptance

A worker test holds a replay open between the pre-check and the STA, using the existing test delay hooks. It asserts the receipt fields above, and that a job admitted before the replay still reports dispatched.
