# Handoff: other MCP servers as bridge clients, and a hidden study instance

Status: **reviewed and folded into `docs/DESIGN.md` on 2026-11-19** (§1 "In the Engineering
Harness", §4.1 instance slots, §7.2, §7.3, §19 Phase E3, §20 item 7); DESIGN.md is the authority.
Kept as the record of the proposal. Original status: **proposal, 2026-11-18. Nothing here is decided in this repo.** It comes from a design
discussion with the user that spanned several projects and captured ideas only. A session in
this repo reviews it against the code and `docs/DESIGN.md`, decides, and records the result
there with dates (§19 for a phase, §20 for what stays open). Where this file and DESIGN.md
disagree, DESIGN.md wins until that session has run.

**2026-11-21 update.** [Sim D27](https://github.com/M0ooBot/SW-Agent-Sim/blob/2e3a35d4fd5b60efca88e5741b9b7fe7d7fd353d/DESIGN.md#L547-L568)
supersedes this proposal's SolidWorks CFD workflow. Sim runs headless OpenFOAM. The hidden
SolidWorks instance rebuilds and exports CAD variants. The current bridge contract and acceptance
cases are in [the Phase E spec, §§8–9](../SPEC/05-phaseE-writes-and-clients.md#8-e3-bridge-contract-and-study-ownership).

Background, in other repos:

- [Engineering-Harness](https://github.com/M0ooBot/Engineering-Harness): `CHARTER.md`. The
  principles shared by all the projects, and the architecture (Part 1b, A1–A5), and the open design questions from a 2026-11-18 review (Part 2b, OQ-…).
- [SW-Agent-Sim](https://github.com/M0ooBot/SW-Agent-Sim): `DESIGN.md`. FEA and CFD (D13
  study instance, D16 verification first, D18 CFD loads into FEA, D19 its own MCP server).
- [Plane-Builder](https://github.com/M0ooBot/Plane-Builder) branch `handoff-terminal-first`:
  `docs/HANDOFF-TERMINAL-FIRST.md`, the same direction seen from Plane-Builder.

---

## 1. What the user decided (direction, not design)

1. **Terminal first.** You talk to Claude only in the terminal SW-Agent sets up (Codex: not
   for now, see §1d). No
   tool has a chat of its own. This matches DESIGN §1's non-goal (no chat UI).
2. **Each tool is its own MCP server.** SW-Agent (core CAD), **Sim** (FEA and CFD, one server),
   Plane-Builder, Plane Slicer, and later the Optimizer. A session switches on the servers it
   needs.
3. **SolidWorks has one owner: SW-Agent's bridge.** The other servers do not attach to
   SolidWorks themselves; they go through the bridge. Plane-Builder keeps its own Python bridge
   until SW-Agent can take its work, then switches.
4. **Simulation runs in a second, hidden SolidWorks**, so the user keeps doing CAD in their own
   SolidWorks while a study solves. The licence allows two sessions at once (the user checked);
   the licence includes full Simulation and Flow Simulation.
5. **The order of work stays:** Phase A first. Nothing here should pull work forward into it.

## 1b. Changed later the same day: FEA no longer runs in SolidWorks

After a review, the user decided that **FEA is custom, on CalculiX, for every part**
(SW-Agent-Sim D22). What that changes here:

- **The hidden study instance (§2.2) is for CFD** (Flow Simulation): setup, solve, results.
  *Amended by §1e: it also rebuilds variant copies.*
  The spike items about SolidWorks Simulation fall away; those about Flow Simulation stay.
- **A new need: exporting solid parts for FEA.** A solid part designed in SolidWorks is exported
  through the bridge and meshed outside it. Loads set on its faces, and hot spots found on them,
  must map back to SolidWorks faces and the features behind them. How face and feature identity
  survives an export is to decide.
- Everything else in §2 stands, as amended by §1c.

## 1c. Decided by the user the same day (Engineering-Harness OQ-C1–C5)

- **SW-Agent owns every SolidWorks session,** the user's and the hidden CFD one. How it runs two
  at once (§2.2) is this repo's to design. Plane-Builder's and Plane Slicer's own bridges move
  under SW-Agent later.
- **Re-check takes a copy from the user's open session,** unsaved edits included: an export for
  FEA, or a saved copy opened in the hidden instance for CFD. The user's file is never opened in
  another SolidWorks. This settles the open item in §2.2 "Files".
- **The Sim server is an always-on background service** (this repo's shim-and-tray pattern). It
  owns a study's lifetime; SW-Agent runs the CFD jobs it is handed, with time limits suited to
  long solves (a change to §10.2's deadlines for that job type, to design).
- **The first FEA slice does not depend on SW-Agent** (it runs CalculiX on hand-exported parts),
  so Phase A is unaffected; connecting the two comes later.
- **Home machine:** the Windows PC with SolidWorks runs every server.

## 1d. Also decided (Engineering-Harness OQ-D2, OQ-D4, A1b, A1c)

- **The stack runs Claude only for now;** Codex is looked at again once it works. Whether that
  changes SW-Agent's own Codex scope (§1, §14.5) is this repo's call.
- **Protections belong in the servers, not the agent** (the change gate already does this).
- **Agent instructions live in `AGENTS.md`;** `CLAUDE.md` becomes the single line `@AGENTS.md`.
- **Staleness uses fingerprints** (content hashes) of every input, not revision numbers.

## 1e. Decided after a second review (Engineering-Harness OQ-E2, E4, F2, F3)

- **The study instance also rebuilds variant copies** of solid parts (changed dimensions,
  rebuilt, exported for FEA), not only CFD. The user's own session is never used to rebuild or
  solve; a Re-check only exports a copy from it. A rebuild is a different job type from a CFD
  solve in the study worker.
- **Systems becomes a bridge client** (add it to §2.1's list): it reads the user's SolidWorks
  assembly for component positions in 3D (OQ-E2, F2: the whole plane is an assembly the user
  owns, with Plane-Builder's part in it).
- **The shared frame is the SolidWorks frame** (OQ-F3), so positions and geometry the bridge hands
  out need no conversion.
- **Mates and a datum** (OQ-H5, H8, after a third review): Systems reads which component is
  mounted on which part from the assembly's mates, through the bridge. Positions are measured from
  a fixed datum per plane rather than the nose, so the bridge hands out positions relative to that
  datum (how it is declared is open).

## 2. What that asks of SW-Agent

### 2.1 Clients: other servers using the bridge

DESIGN §4 already shows SW File Manager on the bridge's pipe (Phase H, §16). This generalises
that into a rule: **any server that needs SolidWorks is a bridge client**.

To decide:

- **The interface a client gets.** The same tools an agent gets (`sw_query`, `sw_run_snippet`,
  packaged scripts) over the pipe, or a separate client protocol. A Sim server mostly needs:
  open a copy, set up and run a Simulation or Flow Simulation study, read results, export images.
  Plane-Builder needs a fixed set of writes and reads (§2.3).
- **The gate for client writes.** Who the confirmation dialog names, how change records and
  backups attribute a write to the client and to the agent session behind it, and whether a
  client's writes share the one write slot (§12.2).
- **Identity and the monitor.** How a client shows in `sw_status`, the monitor and
  `status.json`, beside agent sessions (§8.5).
- **Costs to the user** (§8.4, "status never costs the user anything"). Plane-Builder polls a
  change key once a second today (its SPEC §8.1). Routing that through the bridge must not
  break §8.4.

### 2.2 The study instance

SW-Agent-Sim D13 asks for a hidden SolidWorks that the bridge starts and owns for simulation
only. That is an **exception to §7.2** ("the bridge never launches SolidWorks on an agent's
request"), and it touches §7 broadly. *Review 2026-11-18 (OQ-C1):* it goes further than §7.2.
It means two attached SolidWorks sessions, against the premises "exactly one worker is attached
at any time" (§4.1) and "one write slot (only one SolidWorks is ever attached)" (§12.2). Plane
Slicer also has its own SolidWorks bridge (its D4), which §1's "one owner" does not yet cover.

To decide:

- **Who launches it and when:** the bridge, on the Sim server's request; how long it idles before
  closing; what happens if the user closes it.
- **Which worker.** The worker holds one connection (§4, §7.1). A solve keeps its SolidWorks
  busy for minutes, so the study instance probably needs **its own worker**, or the user's
  instance would wait behind it. Its watchdog, deadlines (§10.2) and recovery (§7.4).
- **Instance selection both ways.** §7.2's ranking must never attach ordinary tools to the study
  instance, and the study worker must never attach to the user's. A launch flag, a pinned
  process, or the ROT moniker of the process it started.
- **Dialogs.** No one can answer a dialog in a hidden instance. Suppress what can be suppressed,
  and report the rest as an error on the study (§7.1 `ModalDialog`), never left waiting.
- **Long-lived studies (OQ-C3).** A solve or a queued overnight batch can run for hours and
  outlive the agent's session. Who owns a study's lifetime (the bridge or the Sim server), and how
  it fits §10.2's hard deadlines and one-job-at-a-time worker.
- **Files.** It only opens copies in a study's run folder. *Open (OQ-C2):* SW-Agent-Sim D13's
  Re-check of the user's real part contradicts this, and §12's table refuses an open in a
  SolidWorks other than the attached one; a read-only open would also miss unsaved edits. Write preflight (§7.2, every
  running SolidWorks) must count it.
- **Spike items** (Phase 0 style): Simulation and Flow Simulation load and solve in a hidden
  instance driven from code; the user's own SolidWorks stays responsive during a solve; which
  dialogs appear; Flow Simulation's export of pressure and temperature into Simulation can be
  driven from code (SW-Agent-Sim D18).

### 2.3 Plane-Builder through the bridge (later)

Plane-Builder's `swbridge` (Python, pywin32) does a fixed set of work (its SPEC §3.3, §8; D10):

- writes: `PB_` curve insert and reload, folders, rollback, composite curves, the Boundary
  Surface (`InsertNetBlend2`), a revolve from a `CreateSpline2` sketch, trims, knit, planar cap;
- reads: tessellation (`GetTessPts`), closest points (`GetClosestPointOn`), keep-in bodies,
  the selection (click-to-pick), sketches for import;
- a once-a-second poll key: `(pid, path, GetFeatureCount, GetUpdateStamp)`.

To decide: whether these become packaged scripts, `Kit` functions, or a client protocol; how
Plane-Builder's interactive push (latency) fits the gate and the write slot; and click-to-pick
while §8.4 forbids clearing a selection the user is making. Not before SW-Agent's own phases
need it.

### 2.4 Agent setup for several servers

§14.3 and §14.5 install one plugin (`sw-agent`). With several servers, does agent setup also
install the Sim and Plane-Builder servers, or does each install itself? And how does the
WezTerm profile (§14.5) present them?

## 3. What not to take from this file

- Nothing here changes Phase A.
- The examples above (tool names, file names) are illustrations from a discussion, not designs.
- The user's direction in §1 is settled; everything in §2 is for this repo to work out after
  reviewing the code.
