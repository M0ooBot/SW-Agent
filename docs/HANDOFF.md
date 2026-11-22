# SW-Agent handoff

## Current work

At Phase C acceptance, the bridge and knowledge package v2.0.0 were installed for
Windows and Ubuntu WSL, with both Claude Code and Codex verified on each.
The owner accepted Phase D's verified reads and moved the remaining latency work to
follow-up during everyday CAD use. Phase E1 covers the file-change gate. See the
[Phase C acceptance and live installation record](reviews/2026-11-19-phasec-smoke-verification.md).
The Codex file guard still needs the user's trust decision on each platform.

**Phase E1 file gate.** The supported closed-file profiles passed on SolidWorks 2026 SP0.
The local integration branch is `codex/phase-e`. Use the [Phase E specification](../SPEC/05-phaseE-writes-and-clients.md#5-e1-build-and-acceptance) for acceptance and the next session's E2 scope. The E1 Kit and database candidate were installed in isolated profiles. The distributed knowledge pin is still v2.1.0.

The final Windows Debug and Release builds each had zero warnings. The six default
suites recorded 2,734 passes, 26 skips and zero failures. Eighteen of the skips
require a machine without a running SolidWorks process. The opt-in live tests
are recorded alongside the individual change IDs. The disposable SolidWorks
instance exited with zero documents. The original instance remained running.

The bridge can persist and poll write records across restart. The Windows
[closed-part STEP experiment](spikes/phaseE-closed-step.md) passed for one self-contained
part. The worker observed the original, opened a private copy invisibly and exported the
correct solid while an unrelated part remained active. Byte-identical replacement of the
original invalidated verification. The worker now backs up and publishes a single STEP
on the same NTFS volume. The bridge offers a guarded export through `sw_run_snippet`
and a separately confirmed backup restore through `sw_undo_change`. Its approval binds
the selected output and the existing folder contents. Windows tests exercised replacement,
undo of an overwrite, undo of a newly created file, undo of a restore, and takeover just
before either rename. An isolated real shim and bridge advertised both write tools and
rejected an unsupported undo route before creating a change record.

The attended E1 STEP round trip passed on SolidWorks 2026 SP0. A user approved a new export,
an overwrite, restoration of the original bytes, undo of that restore and removal of the
newly created file. The final approval survived a 60-second client read timeout. SolidWorks
finished with zero documents open and the bridge released its write slot.
[Attended results and change IDs](spikes/phaseE-closed-step.md#attended-public-step-export-and-restore) ·
[E1 acceptance](../SPEC/05-phaseE-writes-and-clients.md#5-e1-build-and-acceptance)

The pinned v2.1.0 `convert-step` dry run passed through the Windows and Ubuntu WSL shims
on SolidWorks 2026 SP0. Both returned the same plan hash and three verified backups. A
transient output entry failed verification even after its directory timestamp was restored.
A competing writer received `write_busy`, and an owner cancellation completed its empty-diff
check before releasing the slot. The older v2.0.0 package also passed its flat traversal.
The attended export by package ID produced the expected solid. Backup undo restored
its original absence. Registered Windows and Ubuntu clients for Codex and Claude Code
all obtained the same packaged dry-run plan and verified change report.
[Packaged script evidence](spikes/phaseE-packaged-writes.md)

The worker also changed a closed native part from 20 to 25 mm and restored its
original bytes. A second run used the exact packaged dimension recipe. The
AP214 export ran with the user's original STEP preference restored and produced
one independently measured solid. These cases used worker-owned private fixtures.
The public packaged edit also passed. A test-owned second SolidWorks process,
two-file restart recovery and a late takeover have since passed live checks.
The user approved one two-part native edit through the tray. Both parts measured
25 mm afterward and retained their individual backups. Dirty, suppressed and
lightweight dependencies each produced a named preflight refusal on real fixtures.
The actual tray Stop now action restored an interrupted public export and released the slot for a verified successor. A medium-integrity bridge also refused a file held read-only by an elevated SolidWorks instance. Closing that instance restored exclusive access to the original file without changing its bytes or identity.
[Native edit and AP214 measurements](spikes/phaseE-packaged-writes.md#closed-native-dimension-and-ap214-recipes)
· [Multi-file and process-loss evidence](spikes/phaseE-closed-step.md#multi-file-recovery-and-solidworks-process-loss)
· [Dependency ownership evidence](spikes/phaseE-dependency-ownership.md)
· [Elevated lock and read overlap](spikes/phaseE-elevation-and-read-overlap.md)

Reads now retain the active change ID and stage when their declared paths
overlap. The Kit helpers have six new C# recipe sidecars with SolidWorks 34.0.0
smoke evidence. The Windows and Ubuntu installations resolve their major-34
status through `kit_help`. The packaged write scripts have separate execution
evidence.
[Kit recipe and help results](spikes/phaseE-kit-recipe-smoke.md)

A verified package edited a closed part with a clean external dependency on
SolidWorks 2026. An independent reopen found the new 25 mm dimension and
resolved the original dependency. The worker also restored both versions of
the target from backup. [Linked part and restore evidence](spikes/phaseE-closed-step.md#closed-linked-native-part)

The guarded `convert-step-part` package imports one supported standalone AP214
solid in an empty attached session. If the worker dies while SolidWorks holds
an unsaved import, recovery names the disputed part, leaves it open and holds
further writes. A fresh disposable SolidWorks generation passed the next
conversion. The original `convert-step` folder script retains its dry run.
[Supported geometry and recovery](spikes/phaseE-neutral-import-ownership.md)

One-off C# file writes bind the exact approved source to declared paths and
operations. The worker checked a role-based AP214 export, a native feature edit,
a missing write, inconsistent script claims and an independent writer changing
the output folder. Errors preserve the original cause and report which files
the worker could verify or restore. The acceptance evidence distinguishes
continuous file observation from sampled namespace checks at publication.
[One-off writes and recovery](spikes/phaseE-closed-step.md)

The E2 hands-on session verified a committed edit through a floating PropertyManager while model
input was held off. Double Esc released input. The clean-flag hand-undo fixture also exposed a
backup limitation: silent SaveAs copied the live geometry correctly and dirtied the original.
Later tests below verified a preserving backup for the standalone fixture. Loaded
components and restore through the public tool have separate acceptance checks.
The attended `AvoidRebuildOnSave` trial produced a copy with the 20 mm volume and warning 2
(`NeedsRebuild`). The live source's post-copy state remains unknown for that trial. The later
diagnostic build records warning bits and both state samples when available. Its latest precheck
found the 20 mm source already dirty and declined to save. [Capture evidence](spikes/phaseE-live-part-capture.md#attended-hand-undo-november-20)

The latest opt-in Smoke layout is under
`C:\SwAgentBuild\e2-component-rebuild-166b139\src\SwAgent.Smoke\bin\x64\Debug\net10.0-windows\win-x64`.
The recorded API Undo reproduced a clean 20 mm part with 25 mm saved in four unattended
trials. The standard copy dirtied the original. With `AvoidRebuildOnSave`, the copy
preserved its immediate state and returned `NeedsRebuild`. A subsequent live-volume
read dirtied the original. Measuring only private copies preserved the clean original
through verification and cleanup. A hidden clone subsequently rebuilt and reopened with
zero warnings, and its exact bytes passed the generated restore and undo control.
The attended Ctrl+Z trial also passed. The live part stayed clean at 20 mm,
its disk file reopened at 25 mm, and the restore control used the exact
rebuilt baseline from the hand Undo. [Attended evidence](spikes/phaseE-live-part-capture.md#attended-private-rebuild-and-restore)

The new open-assembly trial verified actual movement of the mated component and preserved
an unsaved mate and plane rename. The in-place rebuild dirtied a previously clean parent.
A loaded-component Undo subsequently left a 20 mm dimension, a 25 mm body in the assembly
and a follower at the 20 mm position. The capture preserved the discrepancy and reported
`assemblyCaptureInconclusive`. Rebuilding the disposable parent first resolved the face
but set the child's save flag and advanced its stamp. The known-edit restore control independently recovered
both the 25 mm disk file and the dirty 22 mm component. [Assembly restore trials](spikes/03-saveas-copy-replace.md#phase-e2-assembly-restore-probe)
The user confirmed that rotation resumed after both tray actions. **Release input** let the probe
finish, while **Stop now** cancelled the call and replaced its worker. Public snippet preflight
reported `user_busy` with the Modify box open and returned to ordinary live-backup refusal after
Esc. [Input evidence](spikes/06-input-holdoff.md#reproduce-the-probe)

The user approved the isolated public STEP export through **Create STEP**. The
part retained its unsaved 22 mm edit and its saved 25 mm bytes. Open CASCADE
verified the exact published solid. The worker also rejected a stale approval
after a change to 23 mm. [Open-part STEP evidence](spikes/phaseE-live-part-capture.md#open-source-step-export)

The Debug live-edit candidate changed the open part from 20 to 22 mm and preserved
the saved file's identity, bytes and independently measured 20 mm geometry. A confirmed
restore subsequently reached verification and timed out during compensation. A fresh worker
read the live part at 20 mm with a clear save flag and independently measured the 22 mm
pre-restore archive. That change is recorded as partial. On a fresh fixture, the corrected
Debug worker completed both confirmed restores. The first reopened the part clean at 20 mm.
Undoing that restore returned the unsaved 22 mm edit and the byte-identical 20 mm saved file.
The release worker still withholds live edits. [Live edit trial](spikes/phaseE-live-part-write.md)

The opt-in new-document trial recovered the renamed untitled part's two sketches in
a new visible, dirty part and protected a bystander that reused the old title. The
Debug worker also passed public creation, confirmed close, and recovery through the
shim. A dirty untitled bystander and the unrelated part with its unsaved 22 mm edit
kept their measured state. The release worker still withholds the creation route.
[Untitled part trial](spikes/phaseE-created-part.md#attended-public-result)
The standalone restore control passed twice on SOLIDWORKS 2026 SP0, including a rerun after
ownership review. Undo restored byte-identical 25 mm disk contents while the open part showed
the known dirty 22 mm edit. The public assembly-save preflight now names dirty loaded components
outside the request. A visible assembly passed the live refusal and both negative controls.
The loaded-subassembly branch has unit coverage. [E2 evidence](../SPEC/05-phaseE-writes-and-clients.md#7-e2-restore-and-acceptance)

The checkpoint built in Windows Debug and Release with zero warnings. The six default Debug
suites recorded 2,765 passes, 26 skips and zero failures. Eighteen cases skip while SolidWorks
is running. All five capture classifier tests passed. In attended expiry and five-second
stall trials, SOLIDWORKS blocked rotation during the hold and accepted keyboard and mouse
input after release. During the stall, the user estimated a half-second delay typing in
Codex. The fresh hand-Undo trial again found 20 mm live with the save flag set and 25 mm
on disk. The live backup gate remains in place. [Input trial results](spikes/06-input-holdoff.md#bounded-stall-and-expiry-trials)
E3's visible edit during an actual Sim study follows the working client integration.
[Hold-off observations](spikes/06-input-holdoff.md#2026-11-20-host-owned-hold-off) ·
[Live backup observations](spikes/phaseE-live-part-capture.md)

**Phase D batch 1.** The [UI ownership investigation](spikes/phaseD-ui-ownership.md)
and reviewed worker foundation merged at `664aec2`. The live worker saw an interactive-only
selection event when the user picked Right Plane. Programmatic picks and a raw clear produced
generic notifications. A subsequent automated run interrupted a two-pick restoration after
the first pick. The worker preserved the changed selection and closed its fixtures. The
original hand run and the revised automatic guard exercised separate paths. Production
integration and the later hands-on checks are recorded in the Phase D UI ownership report.
The reviewed compiler fix that cleared the Windows Host suite merged at `6bfca7e`.

**Phase D hidden-open recovery.** Both applications now journal the original visibility
defaults under the shared mutex. Recovery can restore the defaults after a worker crash.
Closing a document requires a durable record that the worker opened it. A crash before
that record commits leaves disputed documents open and reports them. The reviewed changes
are on `codex/phase-d` in SW-Agent (`30c8cf6`) and SW File Manager (`2c7a00d`).
See the [hidden-open evidence](spikes/05-hidden-docs.md).

The takeover and two-application checks merged through `e2d6133` in SW-Agent and
`d6f15b9` in SW File Manager. A live run exposed a File Manager path comparison that
left three disposable documents hidden after an open. The corrected run read all
three through the normal File Manager scanner while SW-Agent read a different part.
A fresh worker confirmed an empty session and the original visibility defaults.

**Phase D file observation.** The reviewed Windows observer merged at `6db2b7e`. It
covers ordinary files on local fixed NTFS volumes on supported Windows builds and refuses
preflight when it cannot establish coverage. The verification pass waits for pending write
notifications before declaring a watched file clean. The [observer tests and timing
samples](spikes/09-file-observation.md) cover ordinary files and the first hidden-open
failure on a real model. Keep coverage active across loading. A closed target refuses
preflight whenever that coverage is unavailable.

**Phase D read-in-place verification.** The Debug worker verifier merged at `818f905`.
The [SolidWorks run](spikes/phaseD-read-in-place.md) returned 0.020 m after an unrelated
unsaved edit. It withheld the value after a save, an edit to the target, and an edit to a
loaded dependency. A nested assembly and an edit reversed during the final comparison
were also exercised. Drawing inputs and references whose measured configuration cannot
be established refuse preflight.

**Phase D public reads.** `sw_run_snippet` and `sw_run_script` now execute trusted read-only
C# on the verified worker. A real hand undo during a public snippet withheld the measured
value even when SolidWorks left the update stamp and save flag unchanged. Separate public
jobs returned the shaft measurement and named an unsaved edit to the unrelated bracket.
Saving the bracket or changing the shaft withheld the result. See the
[hand-undo record](spikes/02-undo.md) and [concurrent edit runs](spikes/phaseD-read-in-place.md).
The [measurement report](spikes/phaseD-whole-part-measurements.md) records the known geometry,
SI units and tolerance checks. Ordinary Kit reads support closed parts. Full-API jobs refuse
a closed target on the tested system because SolidWorks breaks continuous file observation
during its hidden open.

**Release verification.** The reproducible [recipe-evidence smoke](../README.md) runs four
exact recipe bodies and the installed `measure-part` script on the reserved test instance.
The database candidate records passing C# evidence on SolidWorks 2026 revision 34.0.0.
The owner authorized publication after local review. The public
[Kit 0.2.0 release](https://github.com/M0ooBot/SW-Agent-Releases/releases/tag/kit-v0.2.0)
contains the verified reference assembly, wrapper and checksums. The published
[database 2.1.0 ZIP](https://github.com/M0ooBot/SW-Macro-Database/releases/tag/v2.1.0)
matched the tested archive byte for byte. Live SolidWorks 2024
acceptance is due before the Phase G team release.

**Client and recovery acceptance on November 20.** The reviewed integration at `9423897`
ran the final local 2.1.0 ZIP through Claude Code and Codex on Windows and Ubuntu WSL.
Each native client read the Kit help, measured the selected two-body part through the
installed script and a snippet, polled the snippet to completion, and received the
expected refusal for all three write/export scripts. Measurements returned 0.0702 kg,
0.000009 m³, the expected approximate box, and the caller's own path spelling. The
Claude CLI tests used a loopback model fixture to issue the tool calls. The Codex runs
used the app-server MCP client interface. Both ran under isolated profiles.

A separate client polled the live job stage while the snippet staged a measurement.
The harness terminated only the isolated bridge's child worker during `verifying`. The
public result was `verify_incomplete`, included `comparisonInterrupted`, and withheld the
measurement. A replacement worker attached and completed the next read. The fixture
owner confirmed the selected smaller body, original save flag and stamp, then closed the
part. The final inventory showed zero open documents and three enabled visibility defaults.
Local evidence is under `C:/SwAgentBuild/phaseD-local-review/final/`.

**Latency follow-up.** On the final 274-occurrence assembly repeat, the first query took
150.84 ms at p95. Cached-query overhead was 115.60 ms against a 20 ms target, and ordinary
reference-read overhead was 61.22 ms against a 50 ms target. The owner chose to assess the
wait during real workflows before setting further performance priorities.
The merged code preserves the read checks and per-job status behavior. See the
[timing report and individual samples](spikes/phaseD-large-assembly-timing.md) and the
[supplemental negative acceptance runs](spikes/phaseD-negative-acceptance.md).

Follow the coordinator and independent Sol review rules in `AGENTS.md`. The sections below
record the earlier Phase B handoff.

Read this first, then `AGENTS.md`, `docs/DESIGN.md` (§14 knowledge package, §15 what SW-Agent needs from
SW-Macro-Database, §19 Phase C, §20) and `SPEC/02-phaseB-robust-core.md` (the latest spec style). Check
`git log` for anything newer.

## Where things stand

- **Phase 0, A and B: done.** Phase B (robust core) was specced (`SPEC/02`, two review rounds), built in
  batches B1–B6 (each reviewed and verified by fresh subagents; records in `docs/reviews/2026-11-19-*`),
  and accepted: `SwAgent.Smoke --acceptance` 170/170 twice on SolidWorks 2026, elevation and `claude -p`
  checked with the user (`docs/phaseB-acceptance-2026-11-19.md`). Tray Quit kept through a quit-by-user
  marker: confirmed by the user.
- **Engineering Harness:** SW-Agent is the core CAD server of the harness stack (DESIGN §1 "In the
  Engineering Harness"). Order: C → D → E1 → E2 → **E3 (clients and the study instance)** → F → G. Claude
  was the initial client. The current scope includes Codex.
- **Tray (merged 2026-11-19):** the icon showed all along (under ^); now the SW-Agent icon (design C, light
  tile), diagnostics, tooltip and elevation status line.
- **Host compiler diagnostic (fixed):** The compiler-only interpolation handler check now compares symbol
  identity without formatting unrelated inferred types. The existing anonymous-type doubling case allocated
  about 6.82 GB during the semantic checks before the fix and about 270 KB after, on Windows. The type-size
  diagnostic, compiler limits and process isolation are preserved.
- **Tray follow-ups** (docs/reviews/2026-11-19-tray-code-review-opus.md, last section): with no taskbar yet,
  skip the re-add and log it truthfully; the tray line when SolidWorks runs but none is reachable; the elevation
  line cut at 120/127 characters (instruction first); record which path the live tray test took on CI.
- **Small follow-ups:** a stale comment in `tests/SwAgent.Bridge.Tests/Slots/SlotsTests.cs:128` ("its state
  follows its ready": the state now comes first).
- **Disk:** C: (1.9 TB) ran full on 2026-11-19 (11 GB free after deleting old build mirrors). Keep
  `C:\SwAgentBuild` lean: delete a branch's mirror once it is merged.

## The next job: Phase C (knowledge package)

1. Write `SPEC/03-phaseC-knowledge-package.md` in the style of SPEC/02, from DESIGN §19 Phase C, §14, §15 and
   `docs/SW-MACRO-DATABASE-PLAN.md` (the database restructure to v2.0.0, done in the public SW-Macro-Database
   repo). Spec edits are written by the main session itself; subagents only review.
2. Review it with independent subagents (two rounds were used for B), fold the findings, commit, push.
3. Build in batches, coordinator style (below).

## How the user wants the work done (standing)

- **Coordinator only.** The main session coordinates; **builder subagents** do the development,
  **at most 2 at once**, every subagent on model **Sol**.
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

- **At the real install:** ask the user to turn the tray icon on (Settings > Personalization > Taskbar >
  Other system tray icons > SW-Agent): Windows lets only the user promote an icon, and remembers it per
  install folder. Decided 2026-11-19: no automatic registry write.

- The real `tools/dev-install.ps1` into their Claude Code configs (adds the deny hook in every
  project and a logon entry that starts the bridge), then the `claude -p` acceptance runs.
- Creating the public `SW-Agent-Releases` repo (Phase A step 9).
- Spike 2’s hand-undo follow-up is complete. [Results and Phase D snapshot rule](spikes/02-undo.md#hand-undo-after-saving-a-dimension).
- Remaining hands-on follow-ups include spike 6 tray Stop, z-order, stalled hold-off thread,
  `CommandInProgress` clearing, floating PropertyManager; spike 4 a floating layout before the team
  release.

## Open decisions (DESIGN §20)

P8-4 (`\\wsl$` support, not adopted), P3-5 (mates not re-solving, for the E2 spec), P5-7 and P5-8
(Phase D dispositions in SPEC/04 §5). The read-profile hand-edit rule and undo check are recorded in SPEC/04 §§2–3.
