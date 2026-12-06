# SPEC/11 S3: the observed read, live acceptance

**Passed on SolidWorks 2026 SP1.1 (34.1.1) and 2024 SP5 (32.5.0)** through the installed Debug test instance `s11s3`
(`tools\dev-install.ps1 -Instance s11s3`; its bridge pinned with `--sw-pid` / `--test-allow pid@ticks`, driven through the
installed shim), each against a disposable SolidWorks the run started, with no crash record from any observed read. Driver:
`tools/s11-s3-observed-read.py`; fixture: `spikes/Spike11.Safety <year> s3`. Distilled results: [11-s3-evidence.json](11-s3-evidence.json).

## Fixture

`Spike11.Safety <year> s3 --reuse <S0a fixture>` opens the S0a fixture (issue #26's shape, 73 documents, 10 virtual components;
module 6 holds a virtual sub-assembly with two virtual parts, issue #23's shape) as a user would, then builds and opens
`lw-top.SLDASM` lightweight (two parts and a sub-assembly, issue #7's shape: 4 lightweight components). 74 documents open.

## Cases (both revisions)

| Case | Mode | Result |
|---|---|---|
| `auto.virtual-top`, `auto.virtual-m6` (#23) | Auto, `verification` omitted | observed (auto picks it for an assembly); every virtual component listed with its bodies, the nested virtual sub-assembly with its two children |
| `auto.lightweight` (#7) | Auto, observed | bodies and faces of every lightweight component through `IComponent2.GetBodies3`; lightweight count 4 before and after, every component's suppression unchanged |
| `auto.lightweight-file` | Auto, observed | a lightweight part's own file as the target is refused, `sw_busy` with `scope.read-lightweight`, before any open; the assembly stays at 4 lightweight components |
| `auto.audit` (#26) | Auto, observed | `GetComponents(false)` and `GetMates()` on all 119 components through `ctx.Sw`: 87 with mates, 223 mate references, 446 entities |
| `write_during_read` | Auto | an isolated part creation submitted 4 s into a 25 s observed read is admitted (no write slot held, `writeChange` null), waits for the read and finishes `ok` |
| `guarded.virtual-top`, `guarded.audit` | Guarded | refused as before: `proof.read-embedded-ownership`, overridable, next step names the observed read |
| `guarded.virtual-m6` | Guarded | refused as before: `proof.read-embedded-dependency`, overridable |
| `guarded.observed` / `ask.observed` | Guarded / Ask | refused before any job: `mode.observed-read`, class proof, overridable |

At the end the open documents, their visibility and save state matched the start, except the part the write created
(`Part4`), which cleanup retained on this fixture (below). `sw_changes_list includeReads` listed the observed reads.

## Findings

- **Observed reads never crashed, also as the first read of a fresh session.** The observed cases run first on a fresh
  SolidWorks; Windows logged no Application Error or Hang for them on either revision.
- **The Guarded verified read of the lightweight assembly is not refused** (S0d: lightweight occurrences describe as suppressed)
  and so reaches `ReadSessionNotices`, which crashed SolidWorks (c0000005, unknown module) on both revisions: issue #51, fixed
  separately by PR #52. The driver runs it last and records it without checking it.
- **Calls queued behind an observed read now wait for it.** The first 2026 run showed the write's preflight job answering
  `sw_busy` after the scheduler's 5 s queue wait behind a long read. A call queued behind a running observed read now waits for it,
  bounded by the read's own deadline (`JobScheduler.QueueWaitExpired`); behind a verified read it answers `sw_busy` as before.
- **Cleanup of the created part was refused on this fixture** (2026: an embedded dependency of `m1-structure`; 2024: the STEP
  source's unreadable external reference path). That is cleanup's own proof rule (S4, issue #20), not the observed read.
- **Cost.** An observed read on 74 open documents took 7-14 s, almost all in its two session snapshots (3-5 s each, about 50 ms a
  document, worker log `observed.stages`). The verified read of one module on the same session took 28-52 s in S0a.
- The second 2026 run is the evidence; a later 2026 rerun could not open the S0a fixture any more (its owner had removed it).

## Evidence

- 2026: `C:\SwAgentSpikes\spec11-s3\runs\20261206-003231-spike11-s3-2026\` (`s3-observed-read.json`, `spike11.jsonl`); first run
  (before the queue change, with Guarded first): `…\20261206-002123-spike11-s3-2026\`.
- 2024: `C:\SwAgentSpikes\spec11-s3\runs\20261206-004543-spike11-s3-2024\`.
