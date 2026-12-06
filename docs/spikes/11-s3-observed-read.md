# SPEC/11 S3: the observed read, live acceptance

**Passed on SolidWorks 2026 SP1.1 (34.1.1) and 2024 SP5 (32.5.0), 70 of 70 checks each**, after the PR #53 review fixes and
with `origin/fix/assembly-event-crash` (#52) merged into the branch, through the installed Debug test instance `s11s3`
(`tools\dev-install.ps1 -Instance s11s3`; its bridge pinned with `--sw-pid` / `--test-allow pid@ticks`, driven through the
installed shim), each against a disposable SolidWorks the run started. Windows logged no SolidWorks Application Error or Hang
in either run. Driver: `tools/s11-s3-observed-read.py`; fixture: `spikes/Spike11.Safety <year> s3`. Distilled results:
[11-s3-evidence.json](11-s3-evidence.json).

## Fixture

`Spike11.Safety <year> s3` builds the S0a fixture (issue #26's shape, 73 documents, 10 virtual components; module 6 holds a
virtual sub-assembly with two virtual parts, issue #23's shape) in its own fixtures folder and opens it as a user would. It then
builds:

- `lw-top.SLDASM`, opened lightweight (two parts and a sub-assembly, issue #7's shape: 4 lightweight components);
- `lw-other.SLDASM`, closed, which uses `lw-a`, a part `lw-top` holds lightweight;
- `ret-asm.SLDASM`, closed, whose part `ret-part` is open in its own window;
- `drw.SLDDRW`, closed, a drawing of a closed part;
- `scratch.SLDPRT`, open in its own window, for the save, preference, cancellation and deadline cases.

76 documents are open.

## Cases (both revisions)

| Case | Mode | Result |
|---|---|---|
| `auto.virtual-top`, `auto.virtual-m6` (#23) | Auto, `verification` omitted | observed (auto picks it for an assembly); every virtual component listed with its bodies, the nested virtual sub-assembly with its two children |
| `auto.lightweight` (#7) | Auto, observed | bodies and faces of every lightweight component through `IComponent2.GetBodies3`; lightweight count 4 before and after, every component's suppression unchanged |
| `auto.lightweight-file` | Auto, observed | a lightweight part's own file as the target is refused before any open: `preflight_failed`, `scope.read-lightweight`, not overridable; the assembly stays at 4 lightweight components |
| `auto.lightweight-dependency` | Auto | the closed `lw-other`, which uses the lightweight `lw-a`, is refused before its hidden open: `preflight_failed`, `scope.read-lightweight`, `overridable: false`, `reason: no-relaxed-path`, next step "Target the assembly that holds the lightweight component…"; `lw-top` keeps 4 lightweight components and no document opened |
| `auto.audit` (#26) | Auto, observed | `GetComponents(false)` and `GetMates()` on all 119 components through `ctx.Sw`: 87 with mates, 223 mate references, 446 entities |
| `auto.retained` | Auto | the closed `ret-asm` is opened hidden with `retainLoadedDependencies` and read observed; `ret-part` stays open and visible, `ret-asm` is closed again, no finding |
| `auto.invisible` | Auto, observed | an invisible part the fixture's assembly loads (`m1-bracket`) is read under the hidden-open claim; the open documents are unchanged |
| `auto.drawing` | Auto | the closed drawing is opened hidden (`visible: false`, 1 sheet) and read observed; it and its part are closed again |
| `auto.verified-fallback` | Auto | `auto` on the open, visible `scratch` part, which no assembly holds, resolves to the verified read: `verification: verified`, SolidWorks keeps running (#52) |
| `prefs.change` | Auto, observed | the script sets the part `DocumentVisible` default to false and the working directory to %TEMP%: two `preferenceChanged` findings, both "was restored"; a later read shows the values as before |
| `auto.save` | Auto, observed | the script saves `scratch`: `verify_failed`, `floor.read-saved`, no `value`, a `solidWorksSave` finding |
| `cancel.mid-read` | Auto, observed | the same preference script, holding 240 s, cancelled with `sw_cancel` after its pending answer: `cancelled`, with both `preferenceChanged` findings; the preferences read back as before |
| `deadline.mid-read` | Auto, observed, `timeoutMinutes: 1` | the worker stops the script 30 s before the deadline kill (`ObservedReadExecutor.StopAfter`): `timeout`, "The observed read reached its deadline…", both `preferenceChanged` findings; the preferences read back as before and the worker was not killed |
| `write_during_read` | Auto | an isolated part creation submitted 4 s into a 25 s observed read is admitted (no write slot held, `writeChange` null), waits for the read and finishes `ok` |
| `guarded.virtual-top`, `guarded.audit` | Guarded | refused as before: `proof.read-embedded-ownership`, overridable, next step names the observed read |
| `guarded.virtual-m6` | Guarded | refused as before: `proof.read-embedded-dependency`, overridable |
| `guarded.observed` / `ask.observed` | Guarded / Ask | refused before any job: `mode.observed-read`, class proof, overridable |
| `guarded.lightweight` | Guarded | the verified read of the lightweight assembly (which crashed SolidWorks before #52) returns `ok`; SolidWorks keeps running |

At the end the open documents, their visibility and save state matched the start, except the part the write created
(`Part66` on 2026, `Part7` on 2024), which cleanup retained on this fixture (below). `sw_changes_list includeReads` listed the
observed reads.

## Findings

- **What an observed read still walks.** It skips the verified read scope (`ReadScope`), document events and disk observation.
  A closed target's hidden open still lists its dependencies (`GetDocumentDependencies2`) to keep what is already loaded and to
  refuse a lightweight one before opening; `auto` looks at the components of visible assemblies to decide; the lightweight check
  asks every open assembly for `GetLightWeightComponentCount` and walks only those that hold any.
- **The restore runs whatever ends the script.** Cancellation and the deadline both left the session's preferences as they were.
  A read's deadline is a worker kill on the bridge side, so the worker now stops the script itself 30 s before it (or halfway
  through a budget under a minute); the after snapshot on 76 documents took 3-5 s.
- **Calls queued behind an observed read wait for it** only once the worker reported it running observed, and at most until the
  read's deadline plus 30 s; an `auto` read that resolved to verified keeps the queue's `sw_busy`.
- **Cleanup of the created part was refused on this fixture** (an embedded dependency of `m1-structure`). That is cleanup's own
  proof rule (S4, issue #20), not the observed read.
- **Cost.** An observed read on 76 open documents took 6-15 s, almost all in its two session snapshots (about 50 ms a document,
  worker log `observed.stages`); hidden opens add their own time (`auto.retained` 23-33 s, `auto.drawing` 21-38 s).
- **2024 under memory pressure.** The first 2024 run hit SolidWorks' "critically low on memory" task dialog during the fixture
  open (three SolidWorks sessions on the machine); with it up, the hidden-open cases answered `user_busy` as designed. Answering
  it No ended that SolidWorks. The evidence run reopened the same fixture (`--reuse`) with more memory free.

## Evidence

- 2026: `C:\SwAgentSpikes\spec11-s3\runs\20261206-014617-spike11-s3-2026\` (`s3-observed-read.json`, `spike11.jsonl`).
- 2024: `C:\SwAgentSpikes\spec11-s3\runs\20261206-023508-spike11-s3-2024\`; the memory-pressure run:
  `…\20261206-021649-spike11-s3-2024\`.
- Before the review fixes: `…\20261206-003231-spike11-s3-2026\` and `…\20261206-004543-spike11-s3-2024\` (on the S0 fixture).
