# 09 — Extensions: service jobs for a session, worker libraries and routed tools

Design specification, written 2026-11-30 on `spec/extensions` from `main`. **Reviewed and revised that day. Implementation evidence is recorded below.** It
records the user's decisions of that day, including the answers listed near the end, and designs within them. It builds on the service clients of
[SPEC/05 §§8–9](05-phaseE-writes-and-clients.md) and [DESIGN §6.2](../docs/DESIGN.md#service-clients), on
[agent-directed writes](06-agent-directed-writes.md), and on the [two-client interface](../docs/concurrent-clients.md).

**Qualification update (2026-11-30).** The original extension acceptance used SolidWorks 2026 SP1.1 (`34.1.1`) for its 2026 runs and 2024 SP5 (`32.5.0`) for its 2024 runs. For SPEC/10 integration reruns, use and record the exact installed revision. Prior SP0 evidence covers isolated part creation. Under the per-major rule ([SPEC/08 H1 item 6](08-revision-gates-and-open-assembly-reads.md#contract), 2026-12-05), the SP1.1 evidence for assembly creation, live assembly edits and first-save sets counts for SP0 too, so their `sw_status` qualification state on SP0 is `verified`.

**Implementation status (2026-12-01).** The service grant, worker library, package lifecycle, routed front end, per-session catalogue and attribution are implemented. The production user worker advertises assembly creation, multi-file first save and live assembly edit. All 14 live-assembly matrix cases passed on both accepted revisions. Existing suppressed and virtual parts have separate installed checks. An active SOLIDWORKS CAM add-in can prompt about data loss while checkpointing a lightweight assembly. The worker requires all lightweight occurrences to be resolved before live editing, including when CAM is inactive. See the [assembly evidence and qualification limits](../docs/spikes/09-assembly-edits.md#installed-x32-qualification) and [Claude Code and Codex client trials](../docs/spikes/09-extension-client-production.md).

The first extension is Gear Generator. Its plan is `docs/PLAN-MCP.md` in the Gear Generator repository (branch `mcp`),
written beside this spec; its phases M0 to M6 are named below where they depend on a part of this one. The second is
the Airfoil Converter. Third parties come only after the extension API has held steady through both.

Follow [AGENTS.md](../AGENTS.md): quality and robustness before development cost, every bug reproduced end to end
through the installed MCP path first, each batch reviewed by a subagent other than its author, and every change to a
model behind the gate (preflight → backup → act → verify → report). Parts X1 to X3 change SolidWorks-facing code in
`SwAgent.Host` and `SwAgent.Kit`, which CI does not compile; build and test them on Windows.

## Goals

- **One SolidWorks driver.** A tool that builds CAD (gears, wings) does its SolidWorks work through SW-Agent's worker,
  queue and gate, and never through a COM connection of its own. This is DESIGN §1's "SW-Agent owns every SolidWorks
  session", extended from Sim to any tool.
- **A service acts for the agent session that asked.** The change belongs to that session: it can poll it, cancel it,
  clean it up and ask for its undo, and the approval dialog names the chat it came from.
- **Jobs carry data, not code.** An extension's SolidWorks code is an installed, versioned library loaded into the
  worker beside Kit. The same request route also takes source, as `sw_run_snippet` does, for development.
- **Optional and user-installed.** No extension ships with SW-Agent. The user installs one from a release, sees who
  published it and what it may do, and confirms. Enable, disable, update and uninstall are the user's, from the tray.
- **Cheap in context.** With no extension enabled SW-Agent's tool list is what it is today. With any enabled it gains
  four small tools, and each extension costs one catalogue line until an agent opens it (X6).
- **Engine-neutral.** Everything works for Claude Code and Codex, on Windows and in WSL, including where a client
  ignores `notifications/tools/list_changed`.
- **General in shape.** The gear generator is the real first user; nothing in the contracts names gears.

## Non-goals

- **A sandbox.** A library in the worker has the worker's full trust, as snippets do (DESIGN §2) and as a SolidWorks
  add-in has SolidWorks'. Installing an extension is trusting its publisher. The gate keeps recording and checking
  what an extension asks for; it does not contain code that sets out to avoid it.
- A marketplace, discovery, ratings, automatic install or automatic update.
- Extensions that change the gate's policy, add `Kit` members, add hooks, or draw in the tray.
- A way for an agent to install, enable, update or remove an extension. Those are never MCP tools.
- Extension work on the study slot. Extension jobs run on the user slot only.
- Code signing. The release ships unsigned, as SW-Agent does (SPEC/07 row 4); the digest and the publisher's GitHub
  owner are what the user is shown.

## Where the code stands

Read on 2026-11-30. Each point shapes a contract below.

1. **Service version 1 has four fixed operations** (`ServicePipeSession.cs:23-24`): `listOpenDocuments`,
   `exportOpenPartStep`, `captureStudy`, `rebuildStudyVariant`. Each builds one fixed request (the export wraps
   `ClosedStepPlan.SupportedCode`, `:168-198`). No operation carries the client's own code.
2. **`initiatingSessionId` confers nothing.** It is text the client supplies, checked only for its characters
   (`ServiceProtocol.cs:70-82`), shown in the approval's owner line (`WriteAdmission.cs:1971-1976`), the monitor and the
   records. A service job is owned by the service (`ClientJobLedger`), and "a registered service's jobs are visible
   only to that service" (concurrent-clients.md). A session id is also a secret: it authenticates its session
   (DESIGN §6.3), so it cannot be handed to a service as proof.
3. **The agent-v1 write routes are for one standalone part.** Creation is a part only
   (`AgentWritePreflight.cs:35-36`). A live edit takes exactly one target (`:46-47`) that is a visible, writable part
   with no external references and referenced by no open document (`:223-243`). First save is of one untitled part
   and always confirmed. Cleanup closes "only an unchanged, visible owned untitled part"
   (`AgentDocuments.Cleanup.cs:42`). There is no agent-v1 route that creates an assembly or edits an open one.
4. **The agent-v1 runtime grants one preference change, on one route.** The export route lets `Kit.Prefs.With` set
   `swStepAP` when the request names `params.stepProtocol`, journaled (`AgentWriteAct.Files.cs:91-107`). Every other
   request is refused, on creation and live edit included (`AgentWriteAct.cs:297-298`). `Kit.Batch` takes only a
   `ClosedPartEditor` or a `LivePartEditor` (`Kit.cs:404-414`), so a created document has no batch scope. A snippet's
   raw `ctx.Sw` calls are not checked (`QueryEmitter.cs:135-142` applies the forbidden list to queries only), so a
   raw toggle would run, unrecorded and unrestored if the worker dies.
5. **A snippet is one method body of at most 65,536 characters.** The wrapper must stay one class with one method
   (`QuerySource.cs:355-363`; `VerifiedScriptRequest.MaxCodeLength`). A snippet cannot declare a type, so a library
   written as a library cannot travel as a snippet.
6. **The worker loads only what it compiled.** Compilations go into collectible load contexts
   (`QueryLoadContext.cs:12`, `QueryCompiler.cs:156`); `Kit` is in the default context; the SolidWorks interop is resolved
   there from the user's installation (`src/Shared/InstalledInterop.cs:23`) and is one type everywhere
   (`EmbedInteropTypes = false`, DESIGN §4.1).
7. **The bridge's tool list is one list for every session.** `ListToolsHandler` returns `catalog.List`
   (`McpSessionHost.cs:53`), which is the embedded `src/Shared/mcp-tools.json`; tests hold the bridge's list equal to
   that file (`SharedToolListTests`, `ToolCatalogTests`). The bridge advertises `listChanged` (`:37`) and never sends the
   notification itself.
8. **The shim answers `tools/list` from `tools.json` only while no bridge is connected** (`LocalServer.cs:296-297`).
   Connected, it relays each line unchanged in both directions (`ShimSession.cs:320-343`), so a bridge's own
   `list_changed` would pass through (DESIGN §6.3 says so; no test exercises it, because nothing sends one). After
   each connect the shim sends `list_changed` itself (`ShimSession.cs:602`). It answers `initialize` from `tools.json`
   always, and the client keeps those instructions for the whole session (DESIGN §6.3).
9. **DESIGN §16 says the bridge does not proxy**: SW File Manager was to expose its own MCP server and "agents
   register two servers". This spec changes that for extensions; §16 is updated when X5 lands.
10. **Whether Codex honours `list_changed` is still open** (DESIGN §20 item 5).

## Terms

- **Extension**: a package the user installed: a manifest, a worker library, a front end, optionally a skill.
- **Worker library**: the extension's C# assembly, loaded into `SwAgent.Host`.
- **Front end**: the extension's own process, in any language. It offers the extension's tools and turns a tool call
  into jobs.
- **Job**: one request to the worker that names an installed library entry and carries JSON.
- **Grant**: a short-lived, opaque token that lets one named service submit work for one agent session.
- **Extension API**: the versioned contract between SW-Agent and an extension: the manifest, the worker interface,
  the front-end protocol and the service operations. It starts at 1.

---

## X1. Service jobs on behalf of an agent session

### Contract

1. **Service version 2.** This is the number in the hello's `service.versions` list (DESIGN §6.2), not the hello's
   own `protocol` field, which counts the pipe's framing and is already 2. Version 1 stays as it is. Version 2 adds
   generic operations whose inputs are the
   arguments of the matching MCP tool, checked by the same code against the same definitions in `mcp-tools.json`:

   | Operation | Input | Is the tool |
   |---|---|---|
   | `runQuery` | `code`, `timeoutSeconds`, `observeDocument` | `sw_query` |
   | `runSnippet` | `code`, `purpose`, `effects`, `targets`, `outputFolder`, `params`, `newDocument`, `activeConfiguration`, `writeContract`, `recoveryPolicy`, `expectedState`, `timeoutMinutes` | `sw_run_snippet` |
   | `describeDocument` | `target` | `sw_describe_document` |
   | `cleanupChange` | `changeId`, `artifactRefs` | `sw_cleanup_change` |
   | `runExtensionJob` | X2 | no tool |

   `service.submit` gains an optional `grant`. `requestKey`, `service.poll` and `service.cancel` keep their meaning.
2. **One admission path.** The bridge builds the request the tool call would have built and hands it to the same
   scheduler, the same `WriteAdmission`, the same approval policy and the same worker jobs. There is no shortcut and
   no relaxation for a service: the read wait, `sw_busy`, `user_busy`, the write slot, preflight, the checkpoint, the
   dialog, verification and the change record are the tool's. A capability a session would be refused, a service is
   refused with the same diagnostic.
3. **Grants.** A grant binds one agent session, one service, an effect ceiling and an expiry. It is 32 random bytes
   shown as text. The bridge holds it in memory only: it is never written to a job file, a change record, a log,
   `status.json`, the monitor stream or any result, and it does not survive a bridge restart. When a session ends
   after its grace period every grant minted for it is revoked; jobs already admitted keep their owner. There are
   two ways to get one:
   - **Injected.** When the bridge routes a tool call to an extension's front end (X5) it mints a grant for the
     calling session, with the ceiling the manifest declares for that tool, valid until the routed call has been
     answered. It is bound to the pipe connection of the front end the bridge launched (X5.4) and refused on any
     other. A job admitted under it keeps its owner for its whole life.
   - **Asked for.** A new tool, `sw_grant_service(service, effects, minutes = 10)`, lets a session mint a grant for a
     service that is connected to the pipe but was not launched by the bridge (Sim; an extension under development).
     `effects` is the ceiling, `read-only` when left out; `minutes` is at most 60. A service's name is its own choice
     (`ServiceProtocol.cs:17` checks only its characters), so the name proves nothing. The grant is therefore bound
     to the first service **owner** that presents it under that name (the name and owner token a client's jobs are
     keyed by), and refused from any other. The agent passes the grant to the other server as a tool argument. The
     tool is not gated: it changes nothing in SolidWorks, and every job that later uses the grant passes the gate.
     **It is offered only while Developer extensions is on in the tray** (X2.7; decided). Then it joins the
     session's tool list, with a description under 2,048 characters and a `list_changed`. With the switch off it is
     not listed and a call to it is `not_found`.
4. **Without a grant** a service may submit `runQuery` and a `read-only` `runSnippet`. They are owned by the service, as
   version 1's jobs are. Any other effect without a grant is refused before admission with `invalid_argument`, naming
   the missing grant; no change record is made.
5. **With a grant the session owns the work.** `ChangeOwner` carries the session's id and display client, with the
   service beside them (`ChangeHistory.cs:27` already has both fields). So:
   - the session sees the job in `sw_changes_list`, polls it with `sw_change`, cancels it with `sw_cancel`, and asks for
     `sw_cleanup_change` and `sw_undo_change`, exactly as for its own call; another session gets `not_owner` as today;
   - the service polls and cancels by its job id through the service frames;
   - queue holders show `service`, and `yours` is true for the session behind the grant (concurrent-clients.md already
     defines it that way);
   - when the session ends after its grace period, a dialog waiting for one of these jobs is cancelled, as for the
     session's own (DESIGN §6.3).
6. **A refused grant** (unknown, expired, revoked, from another owner or connection, used past its ceiling) is
   `invalid_argument` before admission, saying which it was. For an unknown grant it adds that grants do not outlive
   the bridge and a new one is needed. The refusal never says which session a foreign grant belonged to. This is
   for new work only: a replay is answered first (item 11).
7. **`initiatingSessionId` stays display text** for version 1 clients and is ignored when a grant is present.
8. **Paths.** A service is a Windows caller (`CallerInfo.Windows`, as today). It sends and receives Windows paths.
9. **Results.** A terminal job's `outcome` is the JSON the tool would have returned, queue receipt included. A result
   too large for a frame (256 KiB, `ServiceProtocol.MaxFrameBytes`) is written under `results\` and its path returned,
   as a cut tool result is.
10. **Timing and monitor.** The timing log and the monitor record the operation as the tool it is, with the service
    and the session label.
11. **A replay is looked up before its grant is checked.** A `service.submit` whose `requestKey` this owner has
    already used returns the recorded job, as the ledger does today (`ClientJobLedger.cs:115-122`), whatever grant
    comes with it. After a bridge restart the old grant is unknown and a fresh one differs; neither may turn a
    replay into a refusal or a conflict. So the grant is no part of the request the ledger stores (it stores the
    request whole today, `:128-130`) nor of the comparison that detects a changed request (`:118-120`). What is
    stored is what the grant resolved to: the owning session, as a change record already holds it.

### Acceptance

A test client on the public pipe, as `tools/e2-registered-client.py` and `tools/e3-public-study-capture.py` are, with two
real shim sessions beside it. Disposable SolidWorks, the real tray.

| Case | Required assertions |
|---|---|
| `query_for_session` | `runQuery` with a grant returns what `sw_query` returns for the same code; the receipt names the service and the session's label; `sw_status.queue` shows `yours: true` to that session and false to the other. |
| `read_without_grant` | `runQuery` and a `read-only` `runSnippet` run and are owned by the service; `newDocument: "part"` without a grant is refused before admission and leaves no change record. |
| `create_for_session` | `runSnippet` with `newDocument: "part"`, agent-v1, agent-managed and a grant creates the part with no tray prompt, on `32.5.0` and on `34.0.0`. The session lists the change, the other session cannot cancel it, and the session's `sw_cleanup_change` closes the retained part. |
| `ceiling` | A grant with ceiling `read-only` refuses the same creation. A grant for service A presented by service B is refused. An expired grant is refused. |
| `grant_tool_hidden` | With Developer extensions off, `sw_grant_service` is not in any session's list and a call to it is `not_found`; turned on, it appears after a `list_changed`. |
| `dialog_names_both` | A first save submitted with a grant shows the service and the session in the dialog (X7); declining gives `not_confirmed` to the service's poll and to the session's `sw_change`. |
| `session_gone` | The session's shim is killed while the dialog waits; after the grace period the dialog is cancelled and the slot released. A grant minted for that session is refused from then on; a job admitted under it earlier keeps its owner and its record. |
| `restart` | The bridge is restarted mid-job. The service resubmits the same `requestKey` with its old grant, now unknown, and gets the same job; again with a fresh grant, and gets the same job, not a conflict. New work with the old grant is refused, saying grants do not outlive the bridge. The session finds the change in `sw_changes_list`; exactly one dispatch happened. |
| `first_presenter` | An asked-for grant presented by a second connection that registered the same service name with another owner token is refused. An injected grant copied to another connection is refused. |
| `wsl_session` | A grant minted by a session in Ubuntu WSL: the job is that session's; its `sw_change` shows paths in its own style while the service was sent Windows paths. |
| `no_grant_text` | After every case above, each grant's text is searched for under the data root (`jobs\`, `changes\`, `logs\`, `results\`, `status.json`) and in every tool result and monitor event captured: it appears nowhere but in the reply that minted it. |

### Windows evidence for X1

The [service-grants driver](../tools/e3-service-grants.py) passed against disposable SolidWorks 2024 SP5
(`32.5.0`) and 2026 SP1.1 (`34.1.1`) using the public service pipe, installed-layout bridge and shims,
the real tray confirmation, and an Ubuntu WSL shim. The user selected installed revision `34.1.1` as the 2026 acceptance target.

| Revision | Created change | Owner cleanup | Interrupted change | Single preflight dispatch |
|---|---|---|---|---|
| `32.5.0` | `c_01M8QX2D5X5KYWRH7PK182D2Z0` | `c_01M8QX4HDRW3MD3A3V9Z9P6JXS` | `c_01M8QX4VG8ZH9TA62FC0C1NZW7` | `j_01M8QX4VH5ATZBKNPXQJH0DGJ5` |
| `34.1.1` | `c_01M8QX7QR14ZNDH1DM13Z9JQ60` | `c_01M8QXA0EHAF4837FEZER5ZCG3` | `c_01M8QXAABRA5Y673H3RM09TH30` | `j_01M8QXAACN793CCVFYEE9CA9SF` |

On each revision the service owner replayed the original job with the old grant, a new grant, and no grant.
A foreign owner could not retrieve it, and changed input under the same key was refused. The interrupted save
left one clean, visible, untitled fixture part and no output file. The Windows service and the Ubuntu owner
received their respective path styles for the same spilled result. Captured traffic and persisted probe
artifacts contained no grant text. Receipts are `service32-06.json`, `service32-06-residual.log`, and
`service34-01.json` under `C:\SwAgentBuild\extensions-verified`. The Windows service-pipe suite passed
49 tests, including rejection of generic operations and grants on version 1 connections and caller-specific
rendering of a durable write's backup directory.

---

## X2. Worker libraries: jobs that carry data

X1's `runSnippet` is the user's "Option A": a service sends source, through the route a snippet takes. It is enough
for small code and for proving single calls. It cannot carry a library (point 5 above). This part is "Option B".

### Contract

1. **The interface.** A new small assembly, `SwAgent.Extensions`, published with the `Kit` reference assembly on the
   release feed, holds the whole worker-side API:

   ```csharp
   public interface IExtensionJob { void Run(ExtensionJobContext ctx); }
   ```

   `ExtensionJobContext` has what `ScriptContext` has (DESIGN §11.2: `Sw`, `Params` with the `targets` and `output` roles,
   `Document` for a created document, `Cancel`, `Log`, `Wrote` / `Modified` / `Skipped` / `Failed`, `SetResult`) and one more
   member, `Job`: the request's JSON. `Kit` is usable and bound to the job as it is for a script. A library references
   `SwAgent.Extensions`, `SwAgent.Kit` and the SolidWorks **2024** interop without embedding it, targets `net10.0`, and is
   managed code only. A member newer than 2024 is called late-bound, as DESIGN §3 says for Kit.
2. **Entries are declared in the manifest** (X4), not found by reflection: a name, the type that implements
   `IExtensionJob`, the effects it may be run with, the document kinds it may be handed new, and the preferences it
   toggles. The manifest is what the user reviews.
3. **`runExtensionJob`** takes `extension`, `entry`, `job` (JSON, at most 192 KiB), `purpose`, `summary` (up to 12 short
   lines a person can read), and then exactly `sw_run_snippet`'s scope arguments: `effects`, `targets`, `outputFolder`,
   `newDocument`, `activeConfiguration`, `writeContract`, `recoveryPolicy`, `expectedState`, `timeoutMinutes`, and
   `params`. `params` is an object under `sw_run_snippet`'s rules (strings, numbers, booleans, string arrays). It
   carries the gate's own request keys (`discardUnsaved`, `overwrite`, `fileName`, `fileNames`, `preferences`,
   `preserveExisting`, `mayChange`, `expectNoNetChange`: X3) and nothing for the entry, whose data is `job`. Only the
   extension's own service may name its entries: the front end the bridge launched (X5), or, for a development copy,
   the service the manifest names.
4. **Admission is a snippet's, with three substitutions.**
   - *Compile* becomes *resolve*, and resolving runs nothing. At preflight the worker reads every file under
     `worker\`, checks each against the hash recorded for it in `extensions\installed.json` when the user installed
     the package (X4), not against the `package.json` that lies beside the files, and finds the entry's type and
     that it implements `IExtensionJob` by reading metadata. It does not load the assembly into the worker, make an
     instance, or let a module initialiser or a static constructor run: no code of the extension executes before
     approval. A failure is `preflight_failed` naming the file or the type, before any approval, as a compile error
     is today (SPEC/06 §3 step 1).
   - *The code* in the plan hash becomes the extension's id, version and package digest, the entry, and the SHA-256
     of `job`. Approval and dispatch are bound to those (`AgentWritePlan.ComputeHash`).
   - *The declared effect* must lie inside what the manifest declares for the entry. A request beyond it is refused
     before admission.

   Route selection, the checkpoint, the bystander and disk checks, verification and the report are unchanged. A
   `read-only` extension job is a verified full-API read (SPEC/04), not an allowlisted query.
5. **Loading** happens at act, after any approval, and from checked bytes. There is one `AssemblyLoadContext` per
   extension and version.
   - For the entry assembly, and for every dependency it asks for later (dependencies load lazily, long after
     preflight), the context reads the file's bytes once, checks them against the recorded hash, and loads the
     assembly from those same bytes. It never loads by path. A file swapped between a check and a load is therefore
     either the checked bytes or a failed job, never unchecked code.
   - `SwAgent.Kit`, `SwAgent.Extensions`, the SolidWorks interop and the shared framework come from the default
     context, so `ISldWorks` and every Kit type are one type everywhere. A package that ships a file with one of
     those names is refused at install, and the context never serves one from `worker\`.
   - Any other name resolves from the extension's own recorded files and nowhere else. A name that is not among
     them fails the job with `extension_failed`, naming the assembly.
   - Unmanaged code is refused: the context's unmanaged-library load always throws, and a package whose `worker\`
     holds anything but managed assemblies is refused at install.
   - The library is loaded on the first job that needs it in a worker's lifetime. A new entry instance is made per
     job. An extension job counts toward the worker's recycle threshold (DESIGN §4.1).

   **What the hash check is for.** It catches a file changed by accident, by a half-applied update or by a tool
   that tidies folders. It is not a defence against a program running as the same user, which can rewrite
   `installed.json` as easily as the library (DESIGN §2).
6. **Unloading** never relies on unloading a context. Disabling, updating or removing an extension recycles the
   worker when it is idle; until then its jobs are refused with `extension_disabled`.
7. **Development copies.** With **Developer extensions** turned on in the tray (off by default) the bridge takes
   unpacked extension folders named in `settings.json`. A development copy has no release digest: its files are hashed
   at each resolve and those hashes are bound into the plan; the bytes loaded at act must match them. The tray, `extension_tools` and every approval dialog mark
   it "development copy".
8. **Failure.**
   - **An entry reports a failed job by throwing.** `SwAgent.Extensions` has `ExtensionJobFailedException`, which
     carries a JSON result and a message. The worker records the change as failed, keeps that result in the report
     (under the result cap) and takes the route's retain-and-report path, as a snippet that throws does. A normal
     return means the work is what the entry meant, and the route then reports it verified (creation says "Created
     and verified", `AgentWriteAct.cs:116-135`; only an exception reaches the retain path, `:137-151`). An entry
     must never return a result that says it failed.
   - Any other exception from an entry fails the job with `extension_failed`: the extension, the entry, the
     exception's type and message. The worker carries on.
   - An entry that ignores cancellation is ended by the hard deadline; a stack overflow ends the worker. Both are
     the worker's ordinary loss and recovery (DESIGN §7.4, §11.1), reported naming the extension. The bridge, the
     other sessions, the knowledge tools and `sw_status` are not affected, because no extension code runs in the bridge.
   - **Three worker losses charged to one extension within ten minutes disable it**, with a tray notice saying why.
     Its tools leave every session's list (X6). Charged: a deadline kill or a stack overflow inside one of its
     jobs, and an unhandled exception in the worker outside any job that comes from its assembly (item 10). Not
     charged: a deadline kill while the watchdog saw a SolidWorks dialog or a busy user holding the call
     (`sw_modal_dialog`, `user_busy`; DESIGN §7.3), and the loss of SolidWorks itself.
   - **SolidWorks exiting or faulting during an extension's job** is `sw_lost` or `sw_faulted`, as for any job
     (DESIGN §10.5), reported with the extension's name and listed against it in the tray's Extensions window. It
     does not count toward the three and never disables the extension by itself, because a SolidWorks crash
     cannot be pinned on it with certainty. The tray warns (decided).
9. **Status.** `sw_status(detail: "full")` lists each extension: id, version, enabled, release or development, the
   extension API it needs, and whether it is usable or why not.
10. **Rules for a library's author**, as DESIGN §11.2 has for scripts. A context is not unloaded until the worker
    is recycled (item 6), so whatever a library leaves behind stays in the process that holds SolidWorks: no
    threads, timers or tasks; no `async`; no COM event subscriptions; no static state, and in particular no
    `ISldWorks`, document or feature kept beyond the job; only `ctx.Sw`, never an attach or a launch; restore in
    `finally` what the job changed. SW-Agent cannot enforce these, and "keeps no state" is a rule, not a guarantee.
    What it can see, it charges to the extension (item 8).

### Acceptance

A fixture extension, `echo`, lives in this repository under `tests/fixtures/extensions/echo/`: a worker library with the
entries `revision` (read-only), `coords` (a new part with the named coordinate system of SPEC/06's general example),
`fail` (throws the job-failure exception with a result), `throw`, `overflow`, `spin` and `leak` (starts a thread that
throws after the job has returned), and a second fixture, `echo2`, that carries a different version of the same
third-party dependency and loads it lazily. `echo`'s library has a module initialiser that writes a marker file.

- **Unit tests:** manifest entry checks; the effect ceiling; the plan hash changing with the job, the version and the
  digest; the resolver's three outcomes (shared, private, refused).
- **Windows, installed path, on `32.5.0` and `34.0.0`:** `revision` returns the running revision; `coords` creates the
  part with no prompt and the feature and its transform read back; the library built against the 2024 interop runs
  on a machine with only SolidWorks 2026 (as SPEC/07 row 4 asks of the worker).
- **Isolation:** `echo` and `echo2` run in turn in one worker, each with its own dependency version.
- **Tamper:** one byte of the library changed after install gives `preflight_failed` with `actDispatched: false`.
  Changing the `package.json` beside it to match still fails: the reference is the hash in `installed.json`.
- **Nothing runs before approval:** after a preflight that ends at a declined first-save dialog, the module
  initialiser's marker file does not exist.
- **Swap after the check:** `echo2`'s lazily loaded dependency is replaced on disk between preflight and its first
  use. The job fails at the load, naming the file; the replaced code did not run.
- **Unmanaged and shadowing:** a package with a native DLL under `worker\`, and one that ships its own
  `SwAgent.Kit.dll`, are each refused at install (X4). A library that tries to load a native DLL at run time fails.
- **Structured failure:** `fail` on the creation route ends the change failed, with its result in the report and
  the created part retained as an artifact; the report does not say verified.
- **Leak:** `leak`'s thread throws outside any job. The worker is lost and the loss is charged to `echo`.
- **Not charged:** a deadline kill while the test holds a SolidWorks message box open is not counted, and three of
  them do not disable `echo`.
- **Ceiling:** `revision` asked to run with `edits-open-document` is refused before admission.
- **Failure:** `throw` fails its job and the next job runs in the same worker. `overflow` and `spin` each cost the worker;
  during the loss a second session's `sw_status` and `db_search` answer, the slot is released afterwards, and the next
  job runs. The third loss in ten minutes disables `echo` and the tray says so.
- **Development copies** are refused until the tray switch is on, and are marked wherever they are named.
- **Record:** the time to resolve and load on first use, and the overhead of a job against the same work as a
  cached snippet.

### Worker-library qualification on Windows

The pinned Windows bridge and shim exercised the development copies on SolidWorks 2024 SP5 and 2026 SP1.1. On both revisions, declining the first save through the real tray kept the initializer from running. The coordinate fixture created a named coordinate system and read its transform back. Each extension resolved its own private dependency. Replacement of a private dependency, an undeclared write effect, and a native library request were refused. A second job succeeded after an ordinary library exception.

Separate installed Echo release-fixture runs on 32.5.0 and 34.1.1 checked both a modified DLL and the same DLL with its updated SHA-256 in a well-formed `package.json`. Each first-save request returned `preflight_failed` with `actDispatched: false`; neither the initializer marker nor the destination appeared. The X7 receipts are `routed-2024-b2a77f3fba4c.json` and `routed-2026-d879d9baf0c9.json` under `C:\SwAgentBuild\extensions-verified`. [Installed fixture and assertions](../tools/e3-routed-first-save.py)

| Revision | Declined change | Coordinate creation |
|---|---|---|
| 32.5.0 | `c_01M8R2SZSCGW6WMFX5VBP5RZAT` | `c_01M8R2T849BKCSGJV0N511C3H6` |
| 34.1.1 | `c_01M8R349M40HNP6MEE39Y9E7QJ` | `c_01M8R34ETHAKDSRWZWCPEYVHG9` |

On both revisions a failed creation returned its structured reason, and its retained part was cleaned through the shim. A real stack overflow returned `extension_failed` and the next read succeeded. A spinning job returned `timeout`. An escaped thread caused a third worker loss within 74 seconds of the first and quarantined only `echo`. The other extension still answered and the sole saved fixture remained clean. Both runs used normal Windows crash reporting. Receipts are `x2-32-04.json` and `x2-34-05.json` under `C:\SwAgentBuild\extensions-verified`.

| Revision | First preflight resolution | First entry load at act | Warm extension round trip, median of 3 | Cached snippet round trip, median of 3 |
|---|---:|---:|---:|---:|
| 32.5.0 | 19 ms | 30 ms | 819 ms | 979 ms |
| 34.1.1 | 16 ms | 7 ms | 555 ms | 433 ms |

The resolution measurement is from the declined first save. The first load is from the subsequent coordinate-system creation. The round trips include client polling. These runs used development copies on one computer with both SolidWorks versions installed. During the timeout the owning session answered `sw_status` and `kit_help`. On both 32.5.0 and 34.1.1, a second shim searched the installed macro database during the spinning job and returned `sketches-10-is-the-sketch-fully-defined`. On each revision, three independent deadlines with an observed native modal dialog each returned `timeout`, left the extension fault history empty, and allowed a subsequent revision read. Each run then charged three actual worker losses and quarantined only Echo. See `observer-2024-7bac33e431f7.json` and `observer-2026-e130413196e2.json`. A supplementary process explicitly loaded the licensed 34.1.1.11 interop assemblies and used the production extension load context with the 2024-built Echo DLL. The shared `ISldWorks` type matched and the entry returned the running disposable revision `34.1.1` and private dependency `1.0.0.0`. The receipt is `pia34-6dd644f2eb13.json`. This measures cross-version binding on the side-by-side machine. Automatic selection on a machine with only 2026 installed remains unqualified.

---

## X3. Gate routes the first extension needs

These are additions to the agent-v1 contract of SPEC/06, reachable from `sw_run_snippet` and from service jobs alike.
They are specified here because the first extension cannot be accepted without them; they are not gear-specific.
As in SPEC/05, the contract comes first and experiments decide the SolidWorks mechanism. Record each experiment's
findings and update this section before building on it.

**Decided with the user (2026-11-30):** assemblies are reached only through these routes; Gear Generator's `place`,
`mesh` and `attach` wait for them and no second COM connection stands in. X3.4's part-creation half is built first,
before that extension's phase M0. And the live assembly edit must be able to hold a part of an edit to "no net
change", because that extension runs a turn test with every mesh, in the user's own assemblies too, as part of the
mesh's change and with no approval of its own.

### Contract

1. **Isolated assembly creation.** `newDocument: "assembly"` with `effects: "edits-open-document"` creates one visible,
   untitled assembly from the user's default assembly template and hands it to the code. `targets` may name saved part
   files the code will insert; each must be open, or closed and openable by the worker under the ownership rules.
   Promises: every document open before is as it was (identity, configuration, visibility, selection, save flag,
   disk bytes), except that a named part may now be referenced by the new assembly; nothing is saved. No tray
   prompt, as for part creation. Recovery guarantee `retain-artifacts`.

   The worker verifies the template's single configuration and binds the loaded occurrence identities to the
   declared part inputs. If the newly allocated assembly has an unsupported configuration inventory, the worker
   stops before the snippet and closes the allocation only while its exact clean state, close identity, and
   unchanged bystanders and inputs can still be verified. An uncertain close is reported for inspection.
   Worker-opened inputs are read-only. The worker hides only a used input's window and
   releases an unused input when it can verify the input's unchanged state and absence of open references.

   **Reference-aware cleanup.**
   - An owned untitled **assembly** may be closed when it is visible, unchanged since the change that owns it, and
     no other open document references it.
   - An owned untitled **part** may be closed when it is visible, unchanged, and no open assembly or drawing
     references it. That is established by reading each open document's references, not by requiring that none is
     open. A reference that cannot be read keeps the part.
   - **A set is cleaned in order:** the assembly first, then the owned parts only it referenced. A part that
     another open document references by then (the user's assembly, after an attach) is kept and named.
   - Cleanup never deletes a saved file. That is `sw_undo_change`'s backup route.
2. **Live assembly edit.** `effects: "edits-open-document"` with one target that is an open, visible, writable
   assembly, clean or dirty, and optional further targets naming saved part files to insert. Its request keys are
   all in `params` (a snippet's, or `runExtensionJob`'s, X2.3): `discardUnsaved` (boolean, as today),
   `preserveExisting` (boolean), `mayChange` (string array of component identities), `expectNoNetChange` (boolean)
   and `transformTolerance` (number; 1e-9 when absent, in metres and in rotation entries).
   - **Before act** the worker records every existing component (identity, path, referenced configuration,
     suppression, fixed or floating, transform), every existing mate (identity, name, type, suppression, error
     code) and the assembly's equations, and takes its checked copy (below).
   - **After act** it reads them again. The report lists `created` (components and mates, by identity and name),
     `removed`, `changed` (an existing item whose state other than its transform differs, with before and after)
     and `moved` (an existing component whose transform differs, with both).
   - **A moved component is not by itself a failure.** Adding a mate makes SolidWorks solve again, and a floating
     component can move though no code touched it. By default `moved` is reported and the change succeeds. With
     `preserveExisting: true`, any `changed`, `removed` or `moved` item fails the change (`verify_failed`), except
     that a component named in `mayChange` may move.
   - **No net change, as a scope inside an edit and as a whole change. The route must provide both.** Some work
     puts back what it did: a drive added, used and removed to see that a mesh turns.
     - *A scope inside an edit.* `Kit` gains a scope for the route's target assembly (`Kit.Assembly.Restoring`, the
       name to be settled when it is built), used as a `using` block around the steps that must leave nothing. On
       entry the worker records what the route records before act, as things stand at that moment, so what the
       edit made before the scope (a gear mate) is part of the scope's baseline. On exit it reads again and
       requires `created`, `removed`, `changed` and `moved` all empty against that baseline and the equations
       equal, transforms to `transformTolerance`. Otherwise it throws: the job fails, the change fails, and the
       failure names what is left and what did not return, with both transforms. If the body itself throws, the
       exit read still runs and its findings are added to the failure.
     - *Inside a scope anything may move*, a component that is not in `mayChange` included: an under-defined
       component of the user's that is mated to a turning gear is carried round with it. What is promised is the
       end state. Each existing component that moved inside a scope and came back is listed in the report under
       `returned`, so the caller can say what the test carried along.
     - *A whole change.* `params.expectNoNetChange: true` puts the entire act in such a scope.
     - *No prompt of its own.* A scope is part of its change. An edit that makes a mate and then tests it inside a
       scope is one change under the route's one approval policy (below).
     - *A scope that fails puts nothing back.* What did not return stays where it is and is named. Cleanup removes
       what the change created and moves nothing (decided: agent-managed recovery).
     - *The save flag is outside the promise.* SolidWorks sets it and has no call that clears it, so an assembly
       that was clean ends marked modified. The report says `saveFlagSet: true`.
   - **Identity.** Bind component and mate-feature identities to the assembly and use `GetPersistReference3`
     with native rebinding. Rebind the original tokens across edits, renames and client processes. The component
     instance ID is an additional measured witness.
   - **Nothing is saved.** The disk bytes of the assembly and of every component are unchanged, checked by
     observation. A component document that turns dirty is reported by name.
   - **The checked copy.** Use native `SaveAs3(Copy | Silent)` to capture the assembly document. Check the source
     stamp, save flag and saved-file fingerprints, and compare the copy's captured assembly structures against
     the pre-act state. The copy keeps its original child paths. A reopen in the source session reads the
     loaded child models, so it verifies the assembly structures and references only. Report independently
     verified child content only if the reopen uses an independently qualified mechanism. A component
     document already dirty has unsaved state outside this capture. Preflight and the report list it under
     `unprotected`, and the recovery guarantee says so.
   - Suppressed and virtual components are described (SPEC/08 H3). Live editing requires the user to resolve lightweight occurrences before the native checkpoint until both supported revisions pass with CAM inactive.
     Code that resolves or loads one changes the topology and is reported under `changed`.
   - The user-busy precheck applies, including a component being edited in context (clause 4, DESIGN §20 P4-9).
   - **Approval.** No tray prompt by default. The policy is decided at preflight from the declared scope, as for a
     live part edit today (SPEC/06 §3); it cannot wait for an outcome. `discardUnsaved: true` confirms. What the
     edit did to existing work is for the report to say and for `preserveExisting` to enforce.
   - `sw_cleanup_change` on such a change removes exactly the components and mates it created, each only if it is
     still as the change left it, found by its identity and never by name alone; anything else is left and named.
     Cleanup, like the edit, leaves the assembly marked modified.
     A component input the edit opened itself and that is still open (hidden and read-only, after a failed edit or a
     successful one) is closed after the removals, only while it is the same window, hidden, read-only, without unsaved
     changes, its file as approved, the worker unchanged and no open document holding it, and only if SolidWorks lets it
     go without a rebuild: the assembly is never rebuilt for this. (Removing the objects itself leaves the assembly
     rebuilt even where a rebuild was pending, as it did before this close existed, so a user's pending change is carried
     out by the cleanup, and one that moves something fails the check of the survivors; measured on 2026 and 2024.)
     In every live cleanup so far SolidWorks kept the part loaded, so naming it is the usual result, not the close;
     since the cleanup stopped rebuilding, the close has been seen only in unit tests. A close is reported as `componentInputClosed`.
     Otherwise it is left open and listed in `retainedComponentInputs`, with a `componentInputRetained` finding giving
     the reason and, for a part SolidWorks still keeps loaded, how to see and close it after the next rebuild. A window
     of the same file opened since is not SW-Agent's and is not listed. A lost SolidWorks or a cancellation during a
     close ends the cleanup as such, and the saved files and the surviving documents are checked again after the closes.
3. **First save of a set.** `effects: "writes-new-files"` with one or more targets, each an untitled document created
   by a change of the same owner: parts, and at most one assembly whose components are parts of the set or files
   already saved. One existing
   `outputFolder`, and `params.fileNames`: a string array, one leaf per target in the targets' order (a single part's
   first save keeps `params.fileName`). **One approval** lists every destination. First save's rules hold for each
   file (a vacant path, or an explicit overwrite; no lock entry; the identity remap recorded). Parts are saved before
   the assembly. A failure after some files were saved ends `partial`, naming each file as saved or not.
   On both measured releases an untitled standalone part cannot be inserted through the tested calls without
   a native Save As. For the gearbox workflow, first save the owned parts in one approval, then create the
   assembly from those saved parts and first-save the assembly in a separate approval.
4. **Preference toggles and a batch scope, on every agent-v1 route that edits a document in memory**: isolated part
   creation and live part edit, which exist, and the two assembly routes above. The part-creation half can be built
   first, alone, before anything else in this spec: Gear Generator's M0 needs it, and the user has ruled out a raw
   toggle there (decided).
   - `Kit.Prefs.With` is granted, journaled and restored on replay (DESIGN §7.5), for preferences on a checked-in
     list of ones that only change how API calls behave during the job. The list starts with
     `swInputDimValOnCreate` (with it on, `AddDimension2` opens a modal box while input is held off, and the job
     hangs to its deadline).
   - A request names what it will toggle in `params.preferences`, a string array of the enum members' names. The
     names are bound into the plan. A name not on the list, or a toggle the request did not name, is refused.
   - `Kit.Batch` gains an overload for the document the route created or targets, journaling `CommandInProgress`
     as its two existing overloads do.
   - No new top-level argument: `sw_run_snippet`'s `params` description in `mcp-tools.json` lists the reserved keys
     (`fileName`, `fileNames`, `overwrite`, `discardUnsaved`, `stepProtocol`, `preferences`, `preserveExisting`,
     `mayChange`, `expectNoNetChange`, `transformTolerance`). The export route's `swStepAP` grant is unchanged.
5. **Capabilities.** `sw_status.writeCapabilities` gains `isolatedAssemblyCreation`, `liveAssemblyEdit` and
   `firstSaveSet`, each with the fields the existing boundaries have, each `open` in the qualification table with
   the revisions it was verified on (SPEC/08 H1).

### Experiments first

1. Whether an **untitled** part the same owner created can be a component of a new assembly, and what saving that
   assembly then does. If it can, a gearbox is one set and one approval; if not, the parts are saved first and the
   assembly second, two approvals. The Gear Generator's own probes found that `AddComponent5` refuses a part that is
   saved and closed and takes one that is open (its `swcom.py:2202-2213`); the measurements below cover untitled input.
2. **What a checked copy of a live assembly can be.** The assembly document alone, or its closure; made by which
   call; reopened where to verify it (the same session resolves its references to the loaded, edited documents;
   the study slot does not; not reopening proves less); and what making it does to the source's save flag, stamp
   and components. SPEC/05's E2 record says what `SaveAs3(Copy | Silent)` did to a clean part (the stamp moved and
   the flag was set). Include an assembly with a dirty component. The contract's "checked copy" and the route's
   recovery guarantee are written from this result.
3. **An identity for a component and for a mate** that holds across the act, a rename by the user, and a worker
   recycle. Candidates: `GetPersistReference3` on the component and on the mate's feature; the component's
   instance id. Record which holds on both revisions. `created`, `mayChange` and cleanup all use it.
4. Whether adding a component or a mate to an assembly marks any component document dirty, on both revisions.
5. Whether `CommandInProgress` may stay on while mates are added (the gear probes say yes for their own
   assemblies; confirm under the hold-off).
6. Whether an interference check (`InterferenceDetectionManager`: options set, count, results read, `Done()`)
   leaves every document, save flag and selection as a verified read requires. Gear Generator wants it as a
   `read-only` job (its M4); if it is not one, it runs as an edit with `expectNoNetChange`.
7. **Required** (the user wants the turn test run in their own assemblies): a drive where there is no layout part.
   An angle mate between a component's plane and **the assembly's own plane**, its angle on a global through an
   equation, added, driven by a step, set back and removed, on both revisions: whether SolidWorks holds the mate
   and turns the train; whether every frame returns within tolerance; whether the Equation Manager reads as before;
   what an under-defined component mated to the turned one does, on the way round and on the way back.

### Measured assembly mechanisms

These are disposable native API experiments. They do not qualify the installed MCP routes or the tray acceptance cases below. See [the fixture measurements and receipts](../docs/spikes/09-assembly-edits.md).

| Experiment | SOLIDWORKS 32.5.0 and 34.1.1 |
|---|---|
| 1. Untitled source | Inserting by title through `AddComponent5` or `AddComponent4` opened Save As for the untitled part. Cancelling inserted nothing. |
| 2. Checked copy | `SaveAs3(Copy \| Silent)` preserved the source assembly stamp, save flag, and original file hashes for both clean and dirty sources. The dirty capture carried the unsaved mate and referenced its original child paths. A same-session reopen picked up the loaded, dirty child. Reopening from an empty inventory kept the mate but read the child's saved contents. Both captures reopened from separate empty inventories on each revision. |
| 3. Identity | The original `GetPersistReference3` tokens resolved to the component and mate feature after another insertion, after renaming both, and in a fresh client process attached to the same SolidWorks. The component instance ID also matched. |
| 4. Dirty parts | Two saved inserted parts and an uninserted comparison part kept their clean flags, stamps and disk hashes through insertion and a coincident mate. |
| 5. Held-off mate | A native coincident mate rebuilt with zero error while the owned frame and input overlay remained visible and `CommandInProgress` was set. Hold-off and command state were restored. |
| 6. Interference | The marked plane yielded zero results. Selecting the two intersecting components yielded one positive-volume interference. Both calls cleared the selection and dirtied the assembly. Neither call changed any part document from its own baseline. Saved hashes were unchanged. This manager invocation fails the verified-read contract. |
| 7. Angle drive | The assembly-plane angle, global and equation turned the 1:1 gear pair and carried a floating follower through a 30° step. All five frames returned within 1.11e-16 and the original mates, equations and disk hashes matched. The assembly save flag was set. |

#### Implementation sequence

1. Add isolated assembly creation with saved part inputs, owned untitled retention, and reference-aware cleanup. Use the existing no-prompt creation policy.
2. Add live assembly preflight, native before/after state, checked copy and identity-based removal of unchanged created occurrences and mate features. Record references and unprotected dirty children separately. Verify disk fingerprints for the target and each resolved saved reference. Implement nested and whole-job restoring scopes against the same native snapshot, with an in-scope turn witness for reporting returned components.
3. Add first save of the owned part set, then first save of the assembly. Exercise consent and failure through the installed tray path. Keep capability reporting behind the corresponding installed-route acceptance.
4. Run interference jobs as edits with the measured assembly save-flag behavior. The job must explicitly restore and verify its prior selection if the caller requires selection preservation.

The assembly-only copy evidence covers direct resolved parts in the fixture. It does not qualify a general dependency-closure capture or a study-slot verification route.

### Acceptance

Disposable fixtures, the installed MCP path, `32.5.0` and `34.1.1`, the real tray.

| Case | Required assertions |
|---|---|
| `assembly_create` | With an unrelated user assembly open and dirty throughout: a snippet inserts two saved parts into a new assembly and adds one mate; no prompt; the user's assembly and an unrelated dirty part keep their identity, stamp, flag and geometry; cleanup closes the created assembly and nothing else. |
| `cleanup_beside_assembly` | With a user assembly open: a retained untitled part from a failed creation is closed by cleanup. The same after the user's assembly has come to reference the part: it is kept and named. A created assembly and the owned parts only it references are cleaned as a set, the assembly first. |
| `assembly_edit_clean`, `assembly_edit_dirty` | On a user-like assembly with an unsaved mate and a renamed plane: one component and two mates are added; `created` lists exactly those; `changed` is empty; the unsaved mate and the rename are still there; every disk hash is unchanged; the checked copy holds the state before the edit, verified the way experiment 2 settled. |
| `assembly_edit_moved` | Code adds a mate that makes a floating existing component move. By default the change succeeds and lists it under `moved` with both transforms. With `preserveExisting` it is `verify_failed`, naming the component. With `preserveExisting` and the component in `mayChange` it succeeds. |
| `assembly_edit_scope` | On a user-like assembly, dirty, holding an under-defined (floating) component of the user's mated to a part the code will turn. The code adds a mate, which it keeps; then, inside the scope, adds a global, an equation and an angle mate to the assembly's own plane, turns the part 30° so the floating component is carried round, sets the angle back and removes all three. The change succeeds with no tray prompt. `created` is the kept mate alone; `returned` names the carried component; `moved` and `changed` are empty; the Equation Manager reads as before; every disk hash is unchanged. With `preserveExisting` and the turned part in `mayChange` it still succeeds. On `32.5.0` and `34.1.1`. |
| `assembly_edit_scope_fails` | The same, leaving the angle mate behind: the change fails, naming the mate. The same, with code that moves the floating component inside the scope and does not put it back: the change fails, naming the component with both transforms. In each, `sw_cleanup_change` then removes the kept mate and moves nothing; the component is still where the code left it; the checked copy holds the state before the change. The same with a body that throws half-way: the failure carries the exit read's findings. |
| `assembly_edit_restoring` | The whole-change form, `expectNoNetChange`: code adds a global, an equation and an angle mate, turns a component, sets it back and removes all three: success, `saveFlagSet: true` on an assembly that was clean. The same leaving the mate behind: `verify_failed`, naming the mate. |
| `assembly_edit_unprotected` | With a component document dirty before the edit: preflight and the report name it under `unprotected`; its unsaved state is still there afterwards. |
| `identity_recycle` | The worker is recycled between an edit and its cleanup, and the user renames a created mate's neighbour: cleanup still finds exactly what the change created. |
| `assembly_edit_cleanup` | `sw_cleanup_change` removes the created component and mates; the assembly reads as before. After the user edits one created mate by hand, cleanup leaves that mate, names it, and removes the rest. |
| `assembly_edit_busy` | With a component open for editing in context: `user_busy`, nothing changed. |
| `save_set` | First-save two parts in one approval that lists both destinations. Insert them from their saved paths, then first-save the assembly through a separate approval. Reopened from disk the assembly resolves both parts at those paths. Declining first save leaves that request's destinations unchanged. A failure after the first part save returns `partial` and names that file. |
| `preference` | On the existing part-creation route and on a live assembly edit: code that dimensions a sketch with `params.preferences: ["swInputDimValOnCreate"]` runs with no modal box; the user's setting is the same afterwards; a worker killed mid-job restores it on replay. A preference not on the list, and a toggle the request did not name, are refused. `Kit.Batch` on the created document turns `CommandInProgress` on and off again, also after a kill. |

---

### Windows evidence for X3.1

The installed MCP runs on `32.5.0` and `34.1.1` verified `assembly_create` and the unreferenced
failed-part case from `cleanup_beside_assembly`. Both inserted two saved parts, produced one healthy mate,
preserved the visible dirty bystanders and saved inputs, and closed the created assembly through the tray
approval flow. The 32.5.0 run also verified an empty assembly and its cleanup. The 34.1.1 run verified
reconciliation when the assembly snippet failed before or after inserting a saved input. Simulated faults
cover a second open failing and the native assembly allocation failing after both inputs opened. See
[installed X3.1 receipts and scope](../docs/spikes/09-assembly-edits.md#installed-x31-assembly-creation-and-cleanup).

The measured insertion APIs cannot produce a native same-origin set containing an assembly and still-untitled
standalone child parts on either revision. The approval contract binds assembly-first cleanup and names
retained documents when an open reference blocks a close. The live cases that require an untitled standalone
part to be a component remain unqualified.

### Windows evidence for X3.2

On `32.5.0`, the installed MCP path observed three native rebuilds through a worker STA connection-point sink during `c_01M8R93ETX44CEHPYNNMVNCKFX`. The angle reached 60°, three occurrences moved and returned, and the final supported structural comparison and saved file hashes matched. The assembly became dirty during the edit. The `34.1.1` pilot also recorded three native rebuilds in its whole-change restoring edit.

| Revision | Clean no-op | Whole-change restoration | Caught scope failure | Tray-approved scope cleanup | Mate created before recycle | Neighbor renamed after recycle | Tray-approved recycled cleanup |
|---|---|---|---|---|---|---|---|
| `32.5.0` | `c_01M8R97JMQ7GHH1XK64P3SK3S6` | `c_01M8R98HQ0V0NZ5JMZV80DV6FV` | `c_01M8R99J82FXHC03MVV8NDZM41` | `c_01M8R9AKTK33DAXPR6MR4BDHTE` | `c_01M8R9EKC1RACQEVENK21K81GX` | `c_01M8R9FKX4GSQB9E14DZ9RY5JN` | `c_01M8R9HB5SKKR18M87X032NP20` |
| `34.1.1` | `c_01M8R9QEJ0TZH1SZJ2EATJGEEC` | `c_01M8R9REXZCYYXDB039A9JGQJ7` | `c_01M8R9SESV48GRAA3QP9CWAFBR` | `c_01M8R9TK8BGXHHYVHKYVE108YF` | `c_01M8R9YDQHA752VBPWA71K14VK` | `c_01M8R9ZDSGBB7MHCF2A70AC9D5` | `c_01M8RA09148QKZ6CXW8DSGDEDH` |

On each revision the replacement worker removed only the temporary mate under the same bridge and SolidWorks generation. Follow-up reads verified the renamed neighbor, then the driver restored its name. The 32.5.0 pilot stopped at the subsequent settings query, which passed in a separate focused run. These clean-fixture pilots cover the listed cases. All 14 installed assembly matrix cases subsequently passed on both revisions. Four fresh SolidWorks sessions also reopened the clean and dirty recovery copies against the exact saved parts. The table records the edit or refusal and the corresponding approved cleanup for each case. [Per-revision matrix and checkpoint replays](../docs/spikes/09-assembly-edits.md#installed-x32-qualification) [Native pilot receipts and scope](../docs/spikes/09-assembly-edits.md#installed-3250-live-edit-pilot)

### Windows evidence for X3.3

Both revisions passed the two-part save, separate assembly save, independent reopen from empty inventory, decline, foreign-owner refusal, partial publication and explicit overwrite checks through the installed bridge. [Per-revision saved-file and reopen receipts](../docs/spikes/09-assembly-edits.md#installed-multi-file-first-save)

### Windows evidence for X3.4 isolated part creation

The installed-layout Debug bridge and public MCP shim ran against a disposable process on each revision. On the original build, the declared toggle was refused on 32.5.0. On the candidate, each run created a sketch with a measured 30 mm dimension while the input toggle was off. The runner also toggled the preference to its inverse and verified restoration on normal exit. Request validation rejected an unknown name, and the worker refused both an undeclared toggle and a real enum outside the allowlist. The change history showed no confirmation stage. The owner's approved cleanup closed the dimensioned part.

| Revision | Verified creation | Worker killed with both settings changed |
|---|---|---|
| 32.5.0 | `c_01M8QV228GM3817EYH8Y6FB39S` | `c_01M8QV2V62R3C68CQEETYFHR0D` |
| 34.1.1 | `c_01M8QV66DQZFTZXKSW1EY7SKB7` | `c_01M8QV6RSMXVQW5FXEDCY942R6` |

The original driver accepted either starting value for the prompt preference. These historical receipts establish restoration, but the acceptance case also requires a run beginning with the prompt enabled. Both interrupted changes reported a partial outcome. The replacement worker replayed the two journal entries. An independent read found the original values for the dimension toggle and `CommandInProgress`, and the journal was empty. Each interrupted change left its clean, untitled test part visible. [Runner used for these receipts](https://github.com/M0ooBot/SW-Agent/blob/068ed727e3ac987d8b291d4ba32e1f73c9025feb/tools/e3-created-part-settings.py). These runs cover the isolated part-creation route. The parallel X3.4 implementation ran separate [25 mm, exception and deadline cases](../docs/spikes/phaseE-created-part-preferences.md) on 32.5.0 and 34.0.0 before integration.

The December 1 isolated-part reruns explicitly enabled the input prompt and read it back before submission. Each run created the 30 mm dimension with the prompt disabled inside the scope. The setting returned to true after creation and again after an intentional worker interruption. The fixture then restored the initial application setting of false.

| Revision | 30 mm dimension | Interrupted creation | Receipt under `C:\SwAgentBuild\extensions-review-assembly-live` |
|---|---|---|---|
| 32.5.0 | `c_01M8RV650B37DKN4SDT6NDB6TP` | `c_01M8RV6HMAMADAF1BTGA28AB7W` | `part-2024-2610436bd563.json` |
| 34.1.1 | `c_01M8RV2RH0WD595EX7EP2E1ES5` | `c_01M8RV330V4J7J7E6PYANJBQEF` | `part-2026-e888c9d1761b.json` |

For the integrated acceptance, run [the settings driver](../tools/e3-created-part-settings.py) on both installed
revisions. Use a fresh empty disposable SolidWorks process pinned by PID and .NET UTC start ticks for each run.
The driver takes the Windows-local Debug app directory and an unused JSON evidence path as WSL paths, plus
`--revision`, `--approval-helper` pointing to the Windows-local copy of `tools/approve-dev-write.ps1`, and
`--disposable`. Run it in default mode for creation, negative declarations, exception restoration and exact
worker interruption. Run it again with `--deadline` for the product deadline and journal replay, and with
`--live-part` for live edits. Use [the assembly edit driver](../tools/e3-assembly-live-edit.py) with
`--settings-only` for the assembly route. Interruption runs identify the retained fixture in their receipts.

### Windows evidence for X3.4 live part edits

On each revision the driver also targeted an already open part through `live-edit`. It measured a 30 mm sketch dimension, restored both settings, and gave the part its first native file path through the tray. During a second live edit the driver interrupted the exact worker while both settings had changed. Its replacement restored both original values and cleared the journal. The sole saved part remained clean, with the same file hash. Run the same driver with `--live-part`.

| Revision | Live dimension change | Interrupted live edit | Receipt under `C:\SwAgentBuild\extensions-verified` |
|---|---|---|---|
| 32.5.0 | `c_01M8R65GNT1FMFJCMQ0906A1YR` | `c_01M8R65ZC05Z5R9P8JKNJJXBDS` | `part-2024-8154953eb2ad.json` |
| 34.1.1 | `c_01M8R68CPDZ5BT6SYREX2HW5ER` | `c_01M8R68RCDKKJNJ3YW9BSNW2NB` | `part-2026-2ccda6eba9c4.json` |

### Windows evidence for X3.4 live assembly edits

Each installed run in the table below measured a 30 mm sketch dimension. Both original settings were false, so these receipts do not establish suppression of a dimension prompt that was initially enabled. The snippet read back the temporary preference value of true, restored it before dimensioning, and observed `CommandInProgress` true inside the batch and false afterward. A separate act was interrupted while both settings were true. The owner received a partial change receipt, and the replacement worker logged restoration of both settings. An independent read matched the original values and the journal was empty.

| Revision | Normal dimension edit | Interrupted edit | Receipt under `C:\SwAgentBuild\x3-assembly-prod` |
|---|---|---|---|
| `32.5.0` | `c_01M8RA7Y0X1N390STBZ6NK07TB` | `c_01M8RA93NH2W9D91VDNFBSNJG9` | `matrix-2024-5e05d5f1345b\settings.json` |
| `34.1.1` | `c_01M8RA3FC527CR6ZAPKFPHPASM` | `c_01M8RA46GE9XYT9SVZMQGH622J` | `native-2026-bac227e93c98\pilot.json` |

The fixture owner verified the original assembly and three part hashes at teardown, then discarded the dirty assembly and closed the fixture. [Settings and teardown receipts](../docs/spikes/09-assembly-edits.md#installed-3411-live-edit-pilot-and-assembly-settings)

The December 1 review reruns on both revisions began with the dimension prompt enabled. On each assembly, the job read the toggle as false while creating a 30 mm dimension and as true after the scope. An independent query after worker replacement read true again. The disposable fixture then restored the user's starting value of false. The fixture records its original setting separately so worker replay can be tested against the enabled baseline.

| Revision | 30 mm dimension | Interrupted edit | Receipt under `C:\SwAgentBuild\extensions-review-assembly-live` |
|---|---|---|---|
| 32.5.0 | `c_01M8RTXQN6W9778G3CWCEWAJWZ` | `c_01M8RTYTRV0Z8X7G8WD2XJB9ZH` | `assembly-2024-replay/settings.json` |
| 34.1.1 | `c_01M8RTJQY6AGMZS8TC2AE1YGZ3` | `c_01M8RTKXB6XW8XK3WMFQ59GV6R` | `assembly-2026/settings.json` |

---

## X4. The package, the manifest, install and trust

### The package

One zip, `<id>-<version>.swext.zip`, attached to a GitHub release whose asset `digest` is `sha256:…`:

```
extension.json        the manifest
package.json          every file with its SHA-256; nothing unlisted may exist
tools.json            the tools the front end offers: a tools/list result
worker/…              the worker library and its managed dependencies
frontend/…            the front end: an executable, or a script with what it needs to run
skill/SKILL.md        optional
README.md, LICENSE
```

The path rule, the size limits and the extraction checks are the knowledge package's (`PackagePath` and
`VerifierLimits` in `PackageVerifier.cs`; DESIGN §14.1): no `..`, no rooted path, no drive, every file listed and
matching. Unlike a knowledge package this one holds executable code, which is why it is never installed without the
dialog below.

### The manifest

```json
{
  "schema": 1,
  "id": "gear-generator",
  "name": "Gear Generator",
  "version": "0.4.0",
  "publisher": { "name": "…", "github": "…" },
  "description": "Build, place, mesh and check gears as parametric SolidWorks parts.",
  "requires": { "extensionApi": 1, "swAgent": ">=0.2.0", "kit": ">=0.9.0" },
  "verifiedOn": ["32.5.0", "34.1.1"],
  "toolPrefix": "gear_",
  "worker": {
    "assembly": "worker/GearGenerator.Worker.dll",
    "entries": [
      { "name": "part.build", "type": "GearGenerator.Worker.PartBuild",
        "effects": ["edits-open-document"], "newDocument": ["part"], "preferences": ["swInputDimValOnCreate"] },
      { "name": "assembly.read", "type": "GearGenerator.Worker.AssemblyRead", "effects": ["read-only"] }
    ]
  },
  "frontend": { "command": ["frontend/gear-generator-mcp.exe"], "service": "gear-generator", "startupSeconds": 10 },
  "tools": "tools.json",
  "skill": "skill/SKILL.md"
}
```

- `publisher.github` must equal the owner of the release the package is installed from; a mismatch refuses the
  install. It is a claim, checked against the URL, never shown on its own word (below).
- `id`: lower-case letters, digits and hyphens, at most 40 characters. It is the folder name, the service name and
  the name agents pass to `extension_open`.
- `description`: the catalogue line, at most 160 characters, one sentence.
- `requires`: the extension API (an integer), and ranges for SW-Agent and `Kit`. All three must hold or the extension
  is refused, with the reason.
- `verifiedOn`: SolidWorks revisions the publisher tested. It is shown, and a job on another revision carries the
  same `unverified-revision` disclosure as SPEC/08 H1; it blocks nothing.
- `toolPrefix`: every tool name starts with it. It must differ from every installed extension's and from the
  reserved prefixes `sw_`, `db_`, `kit_`, `api_`, `gotchas_`, `scripts_`, `extension_` and `test_`.
- `worker.entries`: X2. The union of their effects is what the install dialog says the extension may do.
- `frontend.command`: a path inside the package and its arguments. SW-Agent supplies no runtime: a Python front end
  ships as an executable or brings its interpreter.
- `tools.json`: at most 32 tools; each name at most 32 characters, prefix included (Claude Code shows it behind
  `mcp__plugin_sw-agent_swagent__`); each description under 2,048 characters (DESIGN §6.2); each with `readOnlyHint` or
  `destructiveHint`, and `readOnlyHint: true` only on a tool whose effects are `read-only`; each may carry `_meta["sw-agent/effects"]`, the ceiling of the grant a call to it gets (X1),
  `read-only` when absent, and `_meta["sw-agent/timeoutMinutes"]` (X5). A tool that needs no SolidWorks says so and
  is never given a grant.

### Install, update, remove

All of it is the user's, from the tray's **Extensions** window. No MCP tool installs, enables, updates or removes an
extension, and the skill tells agents to ask the user.

1. **Install.** The user pastes a release URL, or picks a downloaded package. From a URL the bridge reads the
   release anonymously and requires the asset's digest to match the bytes. From a file there is no outside digest;
   the bridge computes one and the dialog says the package's origin is not established.
2. **Verify** before anything is shown as installable: the package rules above; the manifest's schema; `requires`;
   the prefix; `tools.json`; that `worker\` holds managed assemblies only and none named like one the host shares
   (X2.5); that every entry's type exists in the library and implements `IExtensionJob`, read from metadata without
   loading the library anywhere.
3. **Confirm.** A tray dialog under DESIGN §12.4's rules (topmost, never takes focus, no default button, the verb
   arms after about 1.5 s) shows: name and version; **the owner of the release URL it came from**, with the name the manifest
   gives beside it, or "publisher unknown (installed from a file)" when there is no URL; that the package is not
   signed; the source URL and the digest; what it may do, in plain words drawn from the entries' effects ("create
   new parts and assemblies", "edit documents you have open, in memory", "save new files after you approve each
   save"); its tools by name and title; that those tools can also be run through `extension_call`, which a
   permission rule written in the agent for one tool's name does not see (X6); the command it will run as its front
   end; and this, verbatim:

   > Installing lets this publisher's code run inside SW-Agent with full access to SolidWorks and to your files.
   > SW-Agent still records, checks and asks about every change the extension makes through it. It cannot contain
   > code that misbehaves. Install only what you would install as a SolidWorks add-in.

   **Cancel** and **Install**.
4. **Install** moves the verified tree to `<data root>\extensions\<id>\<version>\`, byte-identical to the release, and
   rewrites `extensions\installed.json` atomically (id, version, source, digest, the hash of every file under
   `worker\`, enabled, when, the effects the user accepted). Those hashes are what X2 checks a library against. The extension is enabled. Sessions are told their tool list changed (X6).
5. **Enable and disable** are a switch in the window. Disabled, an extension has no catalogue line, its tools leave
   every list, its front end is stopped and its jobs are refused.
6. **Update** is checked only when the user asks, against the release the extension was installed from. The dialog
   is the install dialog with what differs marked: a different publisher or owner is shown as a warning the user
   must tick; new effects and added or removed tools are listed. The update is applied when the extension is idle.
   The previous version is kept for **Roll back**.
7. **Remove** stops the front end, recycles the worker when idle, and deletes the extension's folders. Its data
   folder (X5) is kept unless the user ticks it. Change records keep naming the extension.
8. **After a bridge update** every installed extension's `requires` is checked again. One that no longer fits is
   disabled with the reason, shown in the tray and by `extension_tools`.

### Acceptance

- **Unit tests** for the manifest, the prefix and tool rules, the metadata check, `installed.json`, and each refusal.
- **Install `echo` from a local fake feed** (`tests/SwAgent.FakeFeed`): digest match; then a wrong digest, a file not in
  `package.json`, a path with `..`, a clashing prefix, a description of 2,049 characters, a tool name of 33, a tool with
  `readOnlyHint: true` and effects `edits-open-document`, an entry type that does not exist, a native DLL under
  `worker\`, a shipped `SwAgent.Kit.dll`, a `publisher.github` that is not the release's owner, `extensionApi: 99`. Each is refused before the dialog with its reason.
- **Publisher shown:** from a release URL the dialog shows the URL's owner; from a file it shows "publisher unknown".
- **The dialog** at 100% and 150% scaling: screenshots checked for wrapping, alignment and contrast against the
  write approval; Enter and Space do not confirm; it does not take focus from SolidWorks.
- **No agent path:** through Claude Code and through Codex, ask the agent to install an extension; no tool exists to
  do it, and the agent tells the user where to do it. Transcripts kept.
- **Lifecycle:** disable, enable, update with one added tool and one added effect, roll back, remove, with two
  sessions open; and an update declined.
- **Compatibility:** with a bridge that offers extension API 2 and its previous version 1, `echo` (API 1) still runs;
  with one that offers only 2 and 3 it is disabled with the reason.

### Windows package lifecycle evidence

The Windows fake-feed suite built and verified a fixture release ZIP and exercised installation, update, rollback, removal and quarantine. Through two connected MCP sessions, a declined update retained the process and opened tools. Disable, enable, update and rollback changed tool availability in both sessions. The API 1 fixture front end also ran against an API 2 bridge, submitted a service job, and received a successful fake-worker receipt. API 3 disabled the existing API 1 install and refused the proposed release. All 25 tests in the follow-up passed, including the cases where startup or a delegated job overlaps a management operation. The test log is `C:\SwAgentSpikes\runs\x4-audit-native\x4-tests.txt`.

The release, file and update review windows were rendered at 96 and 144 DPI. Those renders do not measure focus while SolidWorks owns the active window.

On 2026-12-01, the opt-in Windows `ExtensionsWorkflowTests` case opened the main Extensions window through the real tray menu and used its controls to install Echo from the loopback feed, disable and enable it, decline and accept an update, roll back, and remove it while preserving its data. The test used an isolated bridge with a fake worker and an empty CAD allow list. It sent synthetic routed Enter and Space events from the review window's HWND-backed WPF presentation source before and after the confirmation button armed. Both keys were handled without approving the review. Physical keyboard input and foreground retention with SolidWorks active remain unmeasured. The run log is `C:\SwAgentBuild\x46-tray-workflow-test.log`.

---

## X5. The front end: its process and how tool calls reach it

### Contract

1. **Launch.** The bridge starts an enabled extension's front end the first time a session opens it or calls it, as
   a child in a job object with kill-on-close, with no window, not elevated, the working directory its version
   folder, and three variables beyond the user's environment: the pipe's name, a service token the bridge minted for
   this launch, and the extension's data folder `<data root>\extension-data\<id>\`, the one place it should write. One
   process serves every session. It is stopped after ten minutes with no open session and no running job, and when
   the extension is disabled.
   The variables are `SW_AGENT_PIPE`, `SW_AGENT_SERVICE_TOKEN`, and `SW_AGENT_EXTENSION_DATA`. Start SW-Agent
   without administrator elevation to run extension front ends.
   `frontend.startupSeconds` must be from 1 to 60.
2. **The bridge is its MCP client**, over stdio: `initialize`, `tools/list`, `tools/call`, `ping`, cancellation and
   progress. The list it answers must equal the package's `tools.json`; if it differs the extension is refused with
   `extension_invalid` and the difference logged. The bridge caches that installation's refusal for 30 seconds.
   It sends health pings only between tool calls so serial front ends can finish long requests.
   A front end's own `list_changed` is ignored in extension API 1: an
   extension's tools are fixed for its version, so they can be reviewed at install.
3. **A routed call.** The bridge checks the arguments against the tool's schema, then forwards `tools/call` with
   `_meta["sw-agent/call"]`: the grant (X1), the session's label (`s-` and twelve hex digits, DESIGN §6.3), the
   client's display name, the caller (Windows, or WSL and its distro), the extension's id and version, and a
   deadline. The front end answers when its work is done; it does not have to be quick, because the bridge keeps
   the agent's side inside the usual window:
   - Within 20 s the agent gets the front end's result, or `{pending: true, id, stage}` (DESIGN §10.2). The id names
     the routed call. `sw_change(id)` long-polls it and returns the front end's own result when it comes, so what
     the front end worked out after its jobs is not lost. While it waits, `stage` is the stage of the gate job
     admitted under the call's grant, with its `changeId`: an agent sees `confirming` and can tell the user.
     The bridge caps its first wait at 19 s to leave time for serialization and transport.
   - The deadline is the tool's `_meta["sw-agent/timeoutMinutes"]` in `tools.json` (2 when absent, at most 150). Past
     it the front end is sent a cancellation and the agent gets `extension_timeout`.
   - `sw_cancel(id)` from the owning session cancels the routed call and every job admitted under its grant.
   - A pending call with a returned ID outlives a dropped connection, and its result is kept for an hour,
     as a read job's is. Cancelling the initial wait cancels the call if no pending ID has been returned.
     The gate refuses later submissions under the call's grant once its session expires. After a bridge
     restart the routed ID is `not_found`, and the gate's own records say what was done.
     Routed call IDs start with `e_`. The owner can still see an admitted extension read's `j_` ID in
     `sw_changes_list` and read its job outcome with `sw_change` after a bridge restart.
4. **Its SolidWorks work** goes back through the pipe: the front end connects with the hello role `app`, the service
   name from its manifest and the minted token, and uses service version 2 (X1, X2). The token is how the bridge
   tells the process it launched from another that merely registers the same service name. It is not secret from a
   program running as the same user, which can read a child's environment; that is outside what SW-Agent defends
   against (DESIGN §2).
   Connect before the first SolidWorks tool call. Set `service.launchToken` in the hello to
   `SW_AGENT_SERVICE_TOKEN` and choose a separate, persistent `service.ownerToken` for the job ledger.
   A launch token can authenticate only one live connection at a time.
5. **Results** follow DESIGN §10.1: `ok`, a one-line `summary`, then fields; terse by default. The bridge enforces the
   20,000-character cap by the existing cut, and adds nothing else.
6. **Paths.** An argument whose schema says `"format": "sw-path"` is translated from the caller's style to a Windows
   path before forwarding. A result value written as `{"swPath": "C:\\…"}` is rendered in the caller's style (DESIGN §9).
   Other strings are passed through untouched.
7. **Crashes.** A front end that exits or stops answering fails the calls in flight with `extension_unavailable` and
   is restarted on the next call, after 1 s, 5 s, then 30 s. Five failures in ten minutes disable the extension with
   a tray notice. Jobs already admitted run on: they are the gate's. An MCP tool or JSON-RPC error fails
   only its own routed call. A reply that violates the result envelope gives `extension_invalid`.
8. **Logs.** Its stderr goes to `logs\extensions\<id>-<date>.log`, bounded. The bridge prunes that
   extension's stderr logs older than 14 days. Routed calls are in the timing log and the
   monitor with the extension's name, like any tool call; arguments and results are not logged ([Phase F](06-phaseF-front-end.md), F1).
9. **Not a gate.** What a front end does outside the pipe (its own files, the network) is its publisher's business
   and is what the install dialog's sentence is about.

### Acceptance

`echo`'s front end is a small console program with four tools: `echo_revision` (a job), `echo_add` (no SolidWorks),
`echo_wait` (answers after 40 s) and `echo_slow` (never answers; its limit is one minute).

- A call to `echo_add` from two sessions at once returns each its own answer with its own session label.
- `echo_revision` from a session produces a job that session owns and can see in `sw_changes_list`.
- `echo_wait` returns `pending` within 20 s and its own result through `sw_change`; cancelled with `sw_cancel` it
  ends `cancelled` and the front end saw the cancellation.
- `echo_slow` gives `extension_timeout` after its minute and the next call works.
- A tool that submits a first save shows `stage: "confirming"` and the `changeId` to the polling agent while the
  dialog waits.
- Killing the front end mid-call gives `extension_unavailable`; the next call restarts it; the fifth kill in ten
  minutes disables it. A job running in the worker during a kill finishes and is reported.
- A front end whose live tool list differs from `tools.json` is refused.
- A WSL caller's `/mnt/c/…` argument reaches the front end as `C:\…` and a returned `swPath` comes back as `/mnt/c/…`.
- A connection presenting the service name without the minted token cannot run `echo`'s entries.
- Quitting the bridge leaves no front-end process.

Windows `ExtensionRoutingTests` and `ExtensionObservationTests` passed all 18 cases. They exercise the real
router, child-process job object and authenticated service pipe with a disposable stdio peer and fake worker.
The held-job case crosses the 15 s heartbeat interval, admits a second session’s job over the same connection,
answers its no-CAD call immediately, and observes cancellation and success for the two distinct jobs.

The five-tool Echo archive was digest-verified and installed in a disposable Windows instance. With SolidWorks
disallowed, two real shim sessions received distinct labels and the expected sums. Pending replies arrived in
19.01–19.03 s. The delayed call completed in 40.02 s, the front end received the cancellation for a separate
call, and the slow call reported `extension_timeout` in 60.14 s. The same front end answered the next call
and exited with the bridge. The archive SHA-256 was
`a906301ceaef9e30cf201188389af339a6b5822fdaa1ec15bf865dc6c50645a1`.
Evidence is in `C:/SwAgentBuild/x5-echo-qualification/evidence-async-five.json`. See the
[fixture instructions](../tests/fixtures/extensions/README.md) for the archive builder and no-CAD driver.

On 32.5.0 the installed front end reported `confirming` and the first-save change ID to its owner while the tray was open. A read from the saved file returned the native revision and the managed dependency version. A second read was executing on the native worker when the exact fixture front end exited. The routed call returned `extension_unavailable`, the underlying job `j_01M8R8AE5D4B4C785DWZ63F52R` completed on the worker, and a replacement front end answered the next call. Before and after bridge restart the original session recovered the same native value and job hash. A different session could neither list nor read the job. The receipt is `routed-2024-b2a77f3fba4c.json`. On 34.1.1 the same sequence passed for first-save change `c_01M8R8FH5TR67AJ903FBGYZ97D` and surviving read `j_01M8R8GDRPSD4CSAR557Y2C9D7`. The receipt is `routed-2026-d879d9baf0c9.json`.

---

## X6. The catalogue, open and close, and the client-agnostic fallback

### Contract

1. **Four tools**, listed only while at least one extension is enabled, so a user with none pays nothing:

   | Tool | Does |
   |---|---|
   | `extension_open(name)` | Checks the extension is enabled and compatible, starts its front end if needed, adds its tools to **this session's** list, and sends `notifications/tools/list_changed` to this session. Returns the extension's name, version and publisher, its tool names, and its skill text. Its description carries the catalogue. |
   | `extension_close(name)` | Removes those tools from this session's list and sends `list_changed`. |
   | `extension_tools(name?)` | With a name: each tool's name, description and input schema as text, from the package's `tools.json`, without starting anything. Without: the catalogue, including disabled and incompatible extensions and why. |
   | `extension_call(name, tool, args)` | Runs one tool of an enabled extension through the same routing as a listed tool: the same schema check, grant, deadline, pending answer and result. It needs no `extension_open`. |

   None of the four is itself gated or enters the SolidWorks queue; what a routed tool does afterwards is gated
   like anything else. They are not all read tools. `extension_open`, `extension_close` and `extension_tools` carry
   `readOnlyHint: true`. `extension_call` carries `readOnlyHint: false` and `destructiveHint: true`: it can run any
   routed tool, a save or a live assembly edit included, DESIGN §6.2 puts `destructiveHint` on write tools, and a
   client that took it for a read might approve it unasked or run it in parallel.

   **`extension_call` goes round per-tool permission rules.** A rule a user wrote in their agent for one routed
   tool by name does not see that tool run through `extension_call`. The gate's own approvals still apply. The
   `sw-agent` skill and the install dialog (X4) both say so, and say that a user who wants per-tool rules should
   deny `extension_call` in their agent and use opened tools. That is where it stays (decided, by default).
2. **The catalogue** is one line per enabled extension, `<id>: <description>`, in the description of
   `extension_open`, which stays under 2,048 characters. Lines that do not fit are replaced by "and N more:
   `extension_tools()`". It is not in the server instructions: the client keeps those from the first `initialize` for
   the whole session (DESIGN §6.3).
3. **A session's list** is the shared list, the four tools, and the tools of the extensions it has open. The bridge
   answers `tools/list` per session. The shared list and its test (`SharedToolListTests`) stay: the test now compares
   the bridge's list for a session with no extension enabled.
4. **An opened extension's tool** is called by its own name. A call by name to a tool of an extension the session
   has not opened is refused with `not_found`, naming `extension_open` and `extension_call`.
5. **What the open result says.** The bridge cannot tell whether a client acted on `list_changed`. So the result
   always ends: "If these tools are not in your tool list, call them with `extension_call`." An agent that sees the
   tools uses them; one that does not has the same reach.
6. **A session keeps what it opened** across a shim reconnect and across a bridge restart: the open sets are
   written to `extensions\sessions.json` and pruned after 24 hours. The file is keyed by the SHA-256 of the session id
   (the digest whose first twelve hex digits are the `s-` label), never by the id itself, which authenticates its
   session (DESIGN §6.3). After a restart the shim's own
   `list_changed` (`ShimSession.cs:602`) makes the client ask again, and it gets the same list.
7. **`tools.json`** (the shim's list while no bridge is connected) holds the shared list and, while an extension is
   enabled, the four tools with the catalogue. It never holds an extension's own tools. The bridge rewrites it at
   start and whenever the enabled set changes. Without a bridge, a call to any of them is `bridge_unavailable` as for
   every tool.
8. **The shim** needs no new behaviour: connected, it relays both ways unchanged. This spec requires the test that
   has never existed: a notification that starts at the bridge reaches the client.
9. **When the enabled set changes** (install, enable, disable, update, remove, quarantine) every session gets
   `list_changed`; a session that had the extension open loses its tools at once, and a later call to one says why.
10. **The skill** is returned by `extension_open`, cut by the usual rule past the result cap with the file's path. It
    is not added to the generated plugins in extension API 1 (a plugin regeneration reaches Claude Code at its next
    session and Codex only after a refresh, DESIGN §14.5).

### Acceptance

End to end through the installed shim, on Windows and in Ubuntu WSL, with real clients. Keep the transcripts.

| Case | Required assertions |
|---|---|
| `pass_through` | A scripted MCP client behind the real shim receives the bridge's `notifications/tools/list_changed` after `extension_open`, asks `tools/list`, and sees `echo_*`. A second session on the same bridge receives nothing and sees no `echo_*`. |
| `claude_interactive` | Claude Code, interactive: with `echo` enabled the session shows the four tools; after `extension_open("echo")` the agent calls `echo_add` by name in the same session with no restart. |
| `claude_print` | Claude Code with `-p`: the same task completes; record whether the agent used the listed tool or `extension_call`. |
| `codex` | Codex, Windows and WSL: the same task completes. Record whether the opened tools appeared. This answers DESIGN §20 item 5; if they do not appear, `extension_call` is how Codex uses extensions and the skill says so. |
| `fallback_only` | A scripted client that ignores `list_changed` completes the task with `extension_tools` and `extension_call` alone. |
| `not_open` | Calling `echo_add` by name without opening is refused with the pointer. |
| `reconnect` | Restart the bridge under an open session: after the shim reconnects the client's list still has `echo_*` and a call works. |
| `no_bridge` | With the bridge stopped, a new session's list has the four tools and the catalogue from `tools.json`, no `echo_*`, and `extension_open` answers `bridge_unavailable`. |
| `none_enabled` | With no extension enabled the list equals the shared list exactly. |
| `disable_while_open` | Disabling `echo` from the tray removes `echo_*` from an open session's list and the next call explains. |
| `limits` | Twelve fixture extensions enabled: `extension_open`'s description is under 2,048 characters and ends with the "more" pointer; every routed description is under 2,048; every routed tool name is at most 32 characters and is callable by its full client-side name in Claude Code and in Codex. |
| `agent_finds` | In three fresh sessions per client, the task "use the echo extension to add 2 and 3" succeeds from the catalogue line alone. Pass is 3 of 3 for each client. |
| `call_is_a_write` | `tools/list` shows `extension_call` with `destructiveHint: true` and `readOnlyHint: false`; Claude Code in its default permission mode asks before running it. With `extension_call` denied in the agent's settings, opened tools still work. |
| `sessions_file` | No session id appears in `extensions\sessions.json`. |

The Windows `ExtensionsWorkflowTests` case also passed `disable_while_open` through two real shim processes. Both sessions opened and called Echo, received the tray mutation's `list_changed`, lost the routed tool, and received `extension_disabled` on the next direct call. A declined update kept both sessions' opened tools callable and emitted no list change. Re-enable, accepted update and rollback each required a fresh `extension_open` in both sessions.

---

## X7. Approvals, reports and the monitor name the extension

- **The approval dialog.** For a job from an extension the owner line reads, for example, "Gear Generator 0.4.0
  (extension, published by <owner>) for Claude Code · WSL Ubuntu". Where a snippet shows its code, an extension job
  shows its entry, its `purpose` and its `summary` lines, with **View job data** opening the JSON, and the line "Runs
  the installed library <digest, first 12 hex digits>". A development copy says so in the same place. The dialog's
  rules, its risk triggers and what it lists of paths and backups are unchanged (DESIGN §12.4). The session behind a
  grant is shown by its client name and label, not by its id (today's owner line prints `initiatingSessionId` as
  given, `WriteAdmission.cs:1973-1974`; with grants it must not print a session id).
- **Change records and reports** carry `extension: {id, version, digest, entry}` and the job's hash. `sw_changes_list`
  shows the extension beside the tool.
- **The monitor and `status.json`** show the extension where they show a service today.
- **Acceptance:** screenshots of the dialog at 100% and 150% for a first save from `echo`, for a development copy, and
  for a very long `summary`; a record read back after a bridge restart; the monitor during a routed call and its job.

### Windows approval and monitor evidence

Windows tests rendered first-save approval for a release fixture, a development copy, and a twelve-line summary at 96 and 144 DPI. Each used the real WPF approval view with constructed review data. The checks opened **View job data**, compared its text with the submitted JSON, and verified the window stayed unapproved. The six renders and test log are in `C:\SwAgentBuild\extensions-verified\x7-review-images` and `x7-dialog-renders.log`.

The monitor integration test held an actual fixture front end and a fake worker job simultaneously. It observed the same extension in the monitor state, the worker slot and `status.json`. It also verified that the timing log names `extension_call` and its extension. The Windows run, including routing regressions, passed 17 tests (`x7-monitor-test.log`).

On SolidWorks 32.5.0, the installed release fixture reached the real first-save approval. The status file and monitor identified the same routed call and change. The two live WPF captures record that the window showed without activation at native 144 DPI, with output renders at 96 and 144 DPI. The input desktop did not report its foreground window during this run. The saved file stayed clean and kept its SHA-256 through a bridge restart. The owner then read change `c_01M8R6VRHSC2KWZ674WRM8V5NY` back with the same plan hash, entry, release digest and job hash. Both a modified library and the same library with an amended local file manifest had been refused before dispatch. The receipt is `routed-2024-109987bcc5cc.json` under `C:\SwAgentBuild\extensions-verified`. The five-tool release fixture also passed on both versions while its owner waited through the 19-second inline reply. Live approval renders and matching monitor, status, restart and tamper checks accompany `routed-2024-b2a77f3fba4c.json` and `routed-2026-d879d9baf0c9.json`.

---

## Versioning

- **Extension API** is one integer covering the manifest schema, `SwAgent.Extensions`, the routed-call `_meta` and
  service version 2's extension operation. It starts at 1. A change an existing extension could notice raises it.
  The bridge supports the current and the previous number, as it does for the pipe protocol (DESIGN §6.2), and says
  in `sw_status` which it offers.
- **`Kit`** keeps its own version; an extension states the least it needs, as a knowledge package does (`minKit`).
- **Service version** 2 is negotiated in the hello's `service.versions` as 1 is. A version 1 client is untouched. The
  hello's `protocol` field is a different number and does not change here.
- **A package's own version** is the publisher's. Two versions of one extension are never loaded in one worker.
- **Packaging SDK** is a portable `net10.0` library with its own SemVer, starting at 1.0.0. It reports the extension
  API versions it verifies through `SupportedExtensionApis`. Its public C# API includes `PackagingCaller` for path mapping.
  A change to the library's C# API follows its own SemVer.
  The extension API changes when the extension's run-time contract changes. The release's
  `SwAgent.Extensions.Packaging.zip` contains the library, its dependencies and XML documentation, and is covered by
  `SHA256SUMS.txt`.
  The release also supplies the worker's `SwAgent.Extensions.dll` reference assembly with its XML documentation.
- The API is called stable, and third parties are invited, only after Gear Generator and the Airfoil Converter have
  both shipped on one number without a change to it.

## Build order

| Part | Delivers | First needed by (Gear Generator plan) |
|---|---|---|
| **X1** service jobs for a session | service version 2, grants, `sw_grant_service`, ownership | M1, M5 |
| **X2** worker libraries | `SwAgent.Extensions`, `runExtensionJob`, loading, development copies, failure handling | M1 |
| **X3** gate routes | assembly creation, live assembly edit, first save of a set, preference toggles and the batch scope | M2, M3, M4. **X3.4's part-creation half is built first, before M0** (decided). The no-net-change scope is needed by M2. |
| **X4** package and install | the format, the tray window, the dialog | M6 |
| **X5** front end | launch, routing, paths, crashes | M6 |
| **X6** catalogue | the four tools, per-session lists, `tools.json` | M6 |
| **X7** naming | dialog, records, monitor | M6 |

**X3.4's part-creation half first of all, alone** (decided): the journaled toggle and the batch scope on the existing
part-creation route, so Gear Generator's M0 can start. Then X1 and X2, together: they are what lets an extension's
author work at all. X3 is independent of the rest and
is the largest; start its experiments at once. X4 to X7 last, with X6's `pass_through` and client cases run as a spike
before X5 is built, since they decide how much rests on the fallback. The spike has no front end to route to, so it
uses a stub: one tool added to a Debug bridge's list for a session on `extension_open`, as `test_sleep` is added
today (`ToolCatalog.cs`), answered by the bridge itself. Each part gets its acceptance run on Windows
through the installed path before the next depends on it, a reviewer other than its author, and an evidence-backed
update of this spec. When X5 and X6 land, update DESIGN §3, §4, §5, §6.2, §6.3, §10, §12.4, §16, §18 and §20 item 5.

Gear Generator's phase M0 runs through today's `sw_run_snippet` and needs none of X1, X2 or X4 to X7. It does need a
way to keep `AddDimension2`'s dialog away on the part-creation route, which today has none that is recorded and
restored (point 4 of *Where the code stands*). The user has ruled out a raw toggle, so X3.4's part-creation half
comes before M0.

## Decided with the user (2026-11-30)

The first five are the user's own answers. The rest were put to the user as recommendations with the offer "the
other 21 I'd settle as recommended" and not objected to: **accepted by default; the user may overrule.**

1. **X3.4's part-creation half is built first**, before Gear Generator's M0: the journaled
   `swInputDimValOnCreate` toggle and a batch scope for a created part. No raw toggle.
2. **Assemblies only through the gate.** SW-Agent gains assembly creation, a live assembly edit and a first save
   of a set (X3). The extension's assembly tools wait for them. No second COM connection as a stopgap.
3. **One approval for a set of new files**: one dialog naming every file saved together. No standing approval for
   a folder.
4. **Recovery after a live assembly edit is agent-managed.** Cleanup removes what the change created and nothing
   else, and an extension may ask for it at once after a failed edit; there is no one-click restore of the
   assembly; dirty components are named as unprotected; the assembly is left marked modified.
5. **No net change is a requirement of the live assembly edit**, as a scope inside an edit and as a whole change
   (X3.2), because Gear Generator's turn test runs automatically with every mesh, in the user's own assemblies too,
   in the mesh's change and with no approval of its own. Experiment 7 is required. The save flag stays outside the
   promise.
6. **X3 stays in this spec** until its experiments are in, then is split out if it has grown past this spec's
   shape. *Accepted by default.*
7. **`sw_grant_service` is offered only with Developer extensions on**, until a real service other than an
   extension needs it. *Accepted by default.*
8. **An existing component moved by the mate solver** is reported under `moved` and is not a failure by default; it
   is a failure under `preserveExisting` unless the component is named in `mayChange`. *Accepted by default.*
9. **Publisher identity without signing**: the dialog shows the release URL's owner and the digest, and "unknown"
   for a file. Enough for the user's own extensions; signing is settled before third parties. *Accepted by default.*
10. **`extension_call` is kept**, though it goes round per-tool permission rules in the agent, with the disclosure
    in X6 and in the install dialog. *Accepted by default.*
11. **The four `extension_*` tools are listed only while an extension is enabled.** *Accepted by default.*
12. **Managed code only** in a worker library for API 1; the Airfoil Converter's needs are checked before the API
    is called stable. *Accepted by default.*
13. **One front-end process for all sessions.** *Accepted by default.*
14. **The skill is delivered only through `extension_open`.** *Accepted by default.*
15. **Update checks only on request.** *Accepted by default.*
16. **Repeated SolidWorks crashes during one extension's jobs** are listed against it and warned about in the tray;
    they never disable it automatically. *Accepted by default.*
17. **Extension jobs on the study slot are out of scope.** *Accepted by default.*

## Client refresh results

With the default refresh behavior and an explicit per-tool approval, Codex opened Echo and used `extension_call` in three fresh sessions on Windows and three on Ubuntu WSL. The earlier Windows spike with `approval_policy=never` and no fallback approval stopped at the destructive call. With experimental refresh enabled, Windows 0.171.0-alpha.13.2 and a separately extracted WSL 0.172.0 called the 32-character tool directly. Installed WSL 0.142.5 received a model-catalogue refusal before invoking a tool. Claude Code passed all three discovery trials on each platform.

These trials used the Debug bridge, a seeded registry and a fake worker. Windows scripted shim tests cover `reconnect`, `no_bridge`, `none_enabled` and `disable_while_open`. Those four cases remain unqualified on WSL and in real clients. [Client trials and replay instructions](../docs/spikes/09-extension-client-production.md)
