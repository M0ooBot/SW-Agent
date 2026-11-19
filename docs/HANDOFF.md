# Handoff for the next session (2026-11-19)

Written at the end of the session that ran Phase 0 and Phase A. Read this first, then `AGENTS.md`,
`docs/DESIGN.md` (§19 Phases, §20 open questions) and `SPEC/01-phaseA-thin-slice.md` (the spec
style to follow). Check `git log` for anything newer than this note.

## Where things stand

- **Phase 0 (spikes): done.** All eight findings are in `docs/spikes/` and folded into DESIGN
  (§7, §8, §12, §19 status table, §20). The user did every hands-on step on 2026-11-19.
- **Phase A (thin slice): done** and verified on real SolidWorks 2026: Smoke worker 47/47, query
  41/41; acceptance 3, 5 and 15 pass. Local test counts at the end: Core 393, Host 591, Bridge 256
  (+7 skipped), Shim 205 (+2 skipped), EndToEnd 10. CI green on GitHub (incl. the Native AOT shim).
- **Engineering Harness (2026-11-19):** SW-Agent is the core CAD server of the
  [Engineering-Harness](https://github.com/MoZ200701/Engineering-Harness) stack. Folded into DESIGN
  (§1 "In the Engineering Harness", §4.1 instance slots, §19 Phase E3, §20 item 7); handoff branch
  `spec/sim-server-handoff` merged. Order: B → C → D → E1 → E2 → **E3 (clients and the study
  instance)** → F → G. Claude only for now (nothing Codex-specific).
- **Phase B — robust core: `SPEC/02-phaseB-robust-core.md` written and reviewed twice**
  (`docs/reviews/2026-11-19-r10…`, `r11…`, decisions at the end of each). Being built overnight
  2026-11-19 in batches B1–B5 (§18); see `git log` and branches `phaseB-b*` for progress. **Do not run the dev install from
  main between the B1 and B3 merges** (B1 reads only `journal\user.json`; B3 merges Phase A's
  `journal.json` into it). Tray Quit kept through a quit-by-user marker (§11.3, D§6.4): confirmed by the user 2026-11-19.
  **Elevation check (§17 item 10) done with the user 2026-11-19:** SolidWorks 2026 run as administrator
  was reported by `sw_status` (`elevation.unreachable`: `elevation-mismatch`, certain) and by a tool call
  (`sw_not_running`, `reason: "elevation-mismatch"`). Found on the way: the bridge's tray icon and balloons
  did not appear on screen (being investigated on branch `phaseB-tray`).

## The next job

1. Write `SPEC/02-phaseB-robust-core.md` in the style of SPEC/01, from DESIGN §19 Phase B and the
   sections it points to (§4.1, §6, §7.3, §7.4, journal, recycle, instance pinning, elevation,
   shim reconnect, `tools.json`, `RegisterApplicationRestart`, error codes, `status.json`).
   Pull in what the spike findings decided (spike 1 for §7.3/§7.4, spike 7 for the start path).
2. Have the spec reviewed by fresh subagents (several review rounds were used for DESIGN; see
   `docs/reviews/`), fix, commit, push.
3. Build Phase B in batches, coordinator style (below), with `SwAgent.Smoke` / acceptance runs on
   real SolidWorks where the acceptance list needs them.

## How the user wants the work done (standing)

- **Coordinator only.** The main session coordinates; **builder subagents** do the development,
  **at most 2 at once**, every subagent on model **opus**.
- **Every batch is reviewed by a fresh subagent** before merging. For throwaway spike code a quick
  safety-only review is enough (the user asked for lighter reviews there).
- **Commit and push to `main` any time** (standing OK). No agent co-author lines (AGENTS.md).
- **Automatic SolidWorks runs are consented** (spikes, Smoke, acceptance that runs alone). Anything
  that needs the user's hands, or installs into their Claude Code configs, is asked first.
- **When the user has to do UI steps:** give one action at a time, say exactly what to click, in
  plain words. Never pass on UI instructions a builder guessed without checking (the user is not a
  SolidWorks power user; e.g. the FeatureManager tree cannot float, a drawing may show no Sketch tab
  — use Tools > Sketch Entities). Say plainly when unsure.

## Build and test

- Edit in WSL (`/home/m0obot/repos/SW-Agent`, worktrees beside it); build on Windows from rsync
  mirrors under `C:\SwAgentBuild\<branch>\` (exclude bin/obj/.git).
- Merge check: `C:\SwAgentBuild\check.cmd <dir>` builds Debug and runs Core, Host, Bridge, Shim
  and EndToEnd tests.
- .NET 10 SDK and the MSVC C++ build tools (Native AOT) are installed on Windows.
- SolidWorks 2026: `C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (3)\` (Student edition). Spike
  runs: `spikes/run.ps1 -Spike spikeNN`, logs under `C:\SwAgentSpikes\runs\`. Spike 7 uses
  `SWAGENT_SPIKES_ROOT=C:\SwAgentSpikes7`.
- A backup of the user's SolidWorks 2026 UI layout (registry) from before the floating-panel tests:
  `C:\SwAgentBuild\sw2026-ui-before.reg`. Only restore it if the user asks.

## Waiting on the user (ask, don't do)

- The real `tools/dev-install.ps1` into their Claude Code configs (adds the deny hook in every
  project and a logon entry that starts the bridge), then the `claude -p` acceptance runs.
- Creating the public `SW-Agent-Releases` repo (Phase A step 9).
- Small hands-on follow-ups, none blocking Phase B (DESIGN §19 follow-up rows): spike 2 hand Ctrl+Z
  after saving an undoable edit (P2-4); spike 6 tray Stop, z-order, stalled hold-off thread,
  `CommandInProgress` clearing, floating PropertyManager; spike 4 a floating layout before the team
  release.

## Open decisions (DESIGN §20)

P8-4 (`\\wsl$` support, not adopted), P3-5 (mates not re-solving, for the E2 spec), P5-7 and P5-8
(proposed), the read-profile question for the Phase D spec (a user's hand edit during a read).
