---
name: sw-agent
description: How to work with SolidWorks through the SW-Agent tools (sw_*, db_*, api_status, gotchas_for, kit_help). Use whenever a task involves SolidWorks models, drawings, the SolidWorks API, or SW-Macro-Database.
---

# SW-Agent

SW-Agent's bridge owns the connection to SolidWorks. It reads models, looks up automation recipes
and runs supported file changes through its write gate. In Claude Code, use
`mcp__plugin_sw-agent_swagent__<tool>`. In Codex, use the tools listed for the SW-Agent plugin.
Knowledge package: SW-Macro-Database 2.0.0.

- **Start with `sw_status`.** It answers at once: whether SolidWorks is attached, its version, the
  active and open documents, and whether a call is running.
- **Check for an extension before writing a CAD snippet.** If available, call `extension_tools()`
  to see which extensions are enabled. Use `extension_open(name)` with a matching extension's ID
  to read its skill and expose its tools. If the client keeps its initial tool list,
  use `extension_tools(name)` for descriptions and schemas, then `extension_call(name, tool, args)`.
- **Never touch SolidWorks files or COM yourself.** `.sldprt`, `.sldasm` and `.slddrw` are binary:
  file tools on them are denied. Check that one exists with Glob or `ls`/`Test-Path`, and read its
  references with `sw_references`. Do not drive SolidWorks COM from a shell or script; go through
  the bridge.
- **Never edit through raw COM a document an open assembly references.** It can lock the assembly
  in rollback state and crash SolidWorks, losing the user's work. The shell hook warns every time a
  command, or the script it runs, makes SolidWorks write calls (`EditSketch`, `AddDimension2`,
  feature edits, rebuilds, saves). When SW-Agent refuses the change, report the refusal's `ruleId`
  and ask the user whether to allow it, or to switch the safety mode (see below). The
  hook's general direct-COM reminder comes once per session; where the user has authorized native
  COM for a project, an empty `.sw-agent-native-com` file in its folder turns that reminder off.

## Safety modes and waivers

The user sets SW-Agent's safety mode in the tray. Agents must never change it: no request field or
tool sets it, and an edit of SW-Agent's settings file takes effect only when SW-Agent restarts, and
the tray then announces it. Read it in `sw_status.safetyMode`: `mode` (`guarded`, `ask` or `auto`),
and whether `unrestrictedSnippets` and `observedReads` are `available`, `ask` or `unavailable`.
Whatever the mode, try the supported route first (`writeCapabilities`, `agent-v1`, checked Kit
saves and exports): in Ask and Auto it handles what it cannot prove by recording a waiver instead
of refusing.

- **Read a refusal's rule.** A refusal carries `error.ruleId`, `error.ruleClass` and
  `error.overridable`. With `overridable: true`, Ask or Auto would let the request through. With
  `overridable: false`, no mode does; `error.reason` says why (`floor`, `floor-ask`, `plumbing`,
  `contract`, `revision`, `no-relaxed-path`, `caller`, `unclassified`, or the user's `declined` or `withdrawn`). Follow `error.nextStep` when there is one.
- **Guarded** refuses as always. For an overridable refusal, report the `ruleId` and what it
  protects, and ask the user whether to allow it by switching the tray to Ask (asked once per
  change) or Auto, or to do something else. Do not work around it with raw COM, a script or
  another route, and do not ask the user to do the change by hand instead.
- **Ask** asks the user once per change in the tray, listing every check it would skip (each a
  waiver). The call returns `pending`; tell the user a question is waiting in the SW-Agent tray and
  poll `sw_change(id)`. This covers writes with waivers, unrestricted snippets and observed reads
  (an observed read returns an `r_` read id). If the user allows the rules for the session, later
  requests raising only those rules pass without a question (`sw_status.safetyMode.allowances`).
- **Auto** records each waiver and runs the change without asking. A read-only snippet that
  can't be verified runs as an observed read (`verification: "observed"`, its findings listed);
  send `verification: "observed"` to choose it up front.
- **Read the declared document, not the active one.** A read-only script that names `ActiveDoc`, or a
  call that opens, creates or activates a document (`OpenDoc6`, `ActivateDoc3`, `RunCommand`, …), is
  never verified (`proof.read-unchecked-document`). Declare the document in `targets` and use
  `ctx.Document` (one target) or `ctx.Sw.GetOpenDocumentByName(path)`.
- **Unrestricted snippets replace raw COM.** When no route fits (Auto, or Ask with the user's
  answer), send `sw_run_snippet` with `effects: "unrestricted"`, `code`, `purpose`, and
  `targets` and `outputFolder` when known; no `writeContract` or `recoveryPolicy`. `ctx.Sw` is
  the attached `ISldWorks` and `ctx.Document` the first target (`kit_help` on
  `SwAgent.ScriptContext`). It runs in SW-Agent's write slot under its watchdog, makes best-effort
  copies of unsaved documents first, refuses saves of other unsaved documents, and reports what it changed, saved
  or closed (`floorBreached` names a closed unsaved document and its copy). Never use pywin32,
  PowerShell, VBScript or another COM client on the user's SolidWorks instead.
- **A decline is final** (`reason: "declined"`), and so is a question the user withdrew by switching
  to a stricter mode (`reason: "withdrawn"`): do not resubmit it and never suggest a mode change to
  get past it. Ask the user what they want instead. Only an expired question asks again on a new request.
- A change that stops with `reason: "waiver-found-at-act"` changed nothing: resubmit the same
  request with `priorChangeId` so the user is asked up front.
- Results and `sw_change` carry `policy` (mode, consent, waivers, recovery and verification
  levels) and `waived: true`; tell the user which checks were skipped and how the change can be
  recovered (`recoveryLevel`).

## Always-list

The SW-Macro-Database gotchas to keep in mind in any SolidWorks code. `gotchas_for` finds the
others, by API member or by topic.

- **G1** [The unversioned ProgID can point at the wrong SolidWorks](../sw-macro-database/gotchas/001-the-unversioned-progid-can-point-at-the-wrong-solidworks.md)
- **G2** [The API is in metres, always](../sw-macro-database/gotchas/002-the-api-is-in-metres-always.md)

## Speed

SolidWorks calls from a snippet are slow, one by one. Correct results come first. In any snippet:

- Read a model once with `Kit.Read.Model(path, parts, filter)`, or `Kit.Docs.ReadModel(ctx.Document!, parts)`
  for one in hand (features, dimensions, bodies, components; `kit_help` gives the limits). Ask only for
  the `parts` needed, and do not walk the tree before and after each step. A dimension with a null value
  could not be trusted: do not treat it as 0.
- Rebuild with `EditRebuild3`, except: `ForceRebuild3(false)` on a part after equation or global variable
  changes (`EditRebuild3` can leave the old geometry), and on every sheet of a drawing before exporting
  section views (hatching is missing otherwise; drawings/08). Never `ForceRebuild3(false)` on an assembly: it
  marks every component modified.
- In an agent-v1 snippet read only `ctx.Document` (`Kit.Docs.ReadModel(ctx.Document!)`) or a visible open
  target. Reading anything else through `Kit.Read`, also a target that is open but not visible (a part loaded
  only through an assembly), fails the write and loses the whole change: read it first with `sw_query`.
- In other snippets, open a file you only read as read-only and hidden.
- No `ActivateDoc3`, view change or redraw per file unless an operation needs it.
- Do not re-list which documents were dirtied, saved, opened or closed: the result says. It does not prove
  the model is right: its health changes cover only documents open before the snippet and only rising error
  counts. Check errors and the intended result in each file the snippet opened, close it, then end with one
  `Kit.Read.Health()`.
- Put one document's small steps in one call. Do not pile heavy work on many files into one call
  without need.

## Working

- **Look things up before writing SolidWorks code.** `db_search` first, then `db_entry` for the
  entry's C# recipe (or the whole entry), `api_status` for whether a member is known to work,
  `gotchas_for` for its pitfalls. Trust an entry no further than its status: `verified` was seen
  working on the listed majors (32 = SolidWorks 2024, 34 = 2026); the C# recipe has its own status;
  an entry with no recipe needs translating, and the translation is unverified until it runs.
- **Choose the tool for the operation.** Use `sw_feature_tree` or `sw_references` for those reads.
  Check `scripts_list` for an installed script, its parameter roles, effect and evidence. Run a
  supported script by ID with `sw_run_script`. Use `sw_query` for other verified reads. The
  discovery text for `sw_run_snippet` gives the supported write scope on the attached worker.
- For an agent-authored write, read `sw_status.writeCapabilities`. When the route advertises
  `agent-v1`, send `writeContract: "agent-v1"` with `recoveryPolicy: "agent-managed"` for an
  authorized attempt, or `"verified-only"` when the user needs verified reversal. Use the
  returned `documentRef` to identify a live target across calls. Include a unique `requestKey`
  and reuse it with the identical request if the first acknowledgement is lost.
- `unchangedByNotices` in a write's result: for those documents, their content was not read again; SolidWorks reported no
  change. `bystandersPreserved` rests on that for them.
- **A SolidWorks user option (`swUserPreference...`) you need changed for a moment:** use
  `Kit.Prefs.With(swUserPreferenceToggle_e.swInputDimValOnCreate, false, () => { })` around the calls that need it,
  with the option declared in `params.preferences`.
  Never call `SetUserPreference...` for a temporary change: the option belongs to the user, and a throw or a crash leaves it
  changed. A raw change is reported in the result; tell the user the old value and where to set it back.
- **Edit an open part with agent-v1** (`effects: "edits-open-document"`, the part as the target): change
  `ctx.Document` inside `using (Kit.Batch(ctx.Document!))`. Never set `CommandInProgress` yourself; that batch does it:
  SolidWorks counts the flag, and a `true` without its own `false` stays on in the user's session. `Kit.Docs.EditOpenPart` belongs to the legacy live
  route and has no grant in an agent-v1 snippet. The assembly edit route (`liveAssemblyEdit`) is for the assembly
  itself (components, mates, assembly features). It never keeps a change to a part the assembly loads: such an
  edit is refused (`scope.assembly-edit-loaded-part`) and the part reloaded from its saved file where SW-Agent can
  show that file is the version loaded; otherwise the message says the part still holds the change and why, and
  names its live copy if it has one: tell the user. Avoid `GetModelDoc2`, `GetDocuments`, `EditPart2` and the like
  in assembly snippets: they cost live copies of parts with unsaved changes. A result's `dirtiedReferencing` lists
  parts with in-context references the edit left unsaved. Edit a loaded part through its own live edit, and never
  use the assembly route as a way around a refusal of the part's own edit. A checked part edit is also
  refused while a drawing of the part is open: ask the user to close the drawing, saving it first if needed (keep the part open),
  then submit again. Never close it yourself: its unsaved changes would be lost. In Ask and Auto the refusal also offers the unrestricted snippet.
- **Create an isolated new part with agent-v1.** Check `sw_status.writeCapabilities.isolatedPartCreation`
  and send `sw_run_snippet` with `effects: "edits-open-document"`, `newDocument: "part"`,
  `writeContract: "agent-v1"`, and `recoveryPolicy: "agent-managed"`. Edit the worker-created part
  through `ctx.Document`. Creation needs no tray approval. A study part retained after a failure
  is named in the result and can be removed through `sw_cleanup_change`.
- Use the checked Kit save or export method for the chosen effect. Inspect the reported
  geometry and retained artifacts. `sw_checkpoint_document` captures a supported live part,
  and `sw_cleanup_change` submits owned artifacts for guarded cleanup.
- **Before a write**, explain the intended change and name its targets and output folder. Prefer
  a new output folder. Supply the declared effect and use the tray for any required approval.
  A supported packaged dry run takes a backup and verifies an empty diff.
- **`sw_query` code reads through `Kit.Read`:** `OpenDocuments()`, `Health()`, `References(path)`,
  `FeatureTree(path, filter)`, `Properties(path, configuration)`, `Configurations(path)`. `kit_help`
  documents them and their result types.
- **Keep every call self-contained.** Name the document in each call; do not rely on what an
  earlier call left active or selected.
- **Pass paths to `Kit.Read` as you have them:** Windows paths, or POSIX paths from WSL; Kit
  converts them.
- **With sub-agents,** run lookups and planning in parallel, but keep SolidWorks calls to one agent.
- **On `{pending: true, id}`, poll with `sw_change(id)`** until the result arrives; `sw_cancel(id)`
  stops a call you started.
- **Check the outcome and verification** before reporting success. On `write_busy`, wait for the
  active job, then read the current state and plan again. After a restart or lost response, use
  `sw_changes_list` to find the original change before retrying. An eligible file change has a
  backup undo route through `sw_undo_change`, with a separate confirmation.
- **Manage extensions from the tray.** Ask the user to open **SW-Agent → Extensions** to install,
  enable, update or remove an extension. The `extension_call` fallback bypasses agent rules keyed
  to individual tool names. SolidWorks approvals still apply. To use per-tool rules, deny
  `extension_call` in your agent and open the extension's tools.
- **Heed `sw_status.health`.** `restart_recommended` means SolidWorks showed a dialog known to leave it
  unusable, failed inside a call (`sw_faulted`) or crashed: make no further changes and tell the user to
  save their work and restart it. Before reporting a change finished, run `Health()` in `sw_query` for
  documents left in sketch edit, rolled back or with rebuild errors, hidden ones included.
