# SPEC/11 S0a: the #26 crash

**Reproduced, and found.** On a fixture shaped like issue #26 (73 open documents, virtual components, a STEP-linked
part, a 48-link chain), issue #26's read-only snippet through a Debug test-instance bridge refused every assembly
with virtual components or the STEP source exactly as #26 reported, and the first assembly that passed preflight
crashed SolidWorks (Application Error 1000, `c0000005` in module "unknown", fault offset 0, then a 12-18 s hang),
in **every fresh session tried: two on 2026 SP1.1 and one on 2024 SP5**. The Debug stage trace placed the crash inside
`ReadSessionNotices.Track` on the **first assembly document it subscribed** (`top.SLDASM`), not in the
dependency walk: `ReadScope.Resolve` had finished, twice, without incident.

Isolated without SW-Agent: a plain out-of-process C# client that adds **two or more** handlers to an assembly
document's events (`DAssemblyDocEvents_Event`; each `+=` is its own connection-point `Advise` in the interop's
event provider) **for the first time in a SolidWorks session** crashes SolidWorks the same way, on a trivial
two-part assembly too, on **both 2026 SP1.1 (34.1.1) and 2024 SP5 (32.5.0)**. One handler: a 10 s hang, no crash.
Later subscriptions in the same session (other assemblies, later reads) neither hang nor crash. Parts are
unaffected (the read subscribes 14 handlers on each of 57 parts first without incident). SolidWorks keeps
running after the fault; SW-Agent's health turns `restart_recommended`, as in #26.

So the crash is not specific to virtual components, STEP sources, chains or 80 documents: **any** verified read
that runs while an assembly is open does it once per SolidWorks session. #26's other details (the virtual
refusals, the STEP refusal, the chain passing) are why the chain was the first job to reach event subscription.

## Fixture (`spikes/Spike11.Safety/Fixture26.cs`)

Built through the API in the spike's own SolidWorks under `C:\SwAgentSpikes\spec11\fixtures\<run>\s0a\`:

- `project\top.SLDASM`: eight module sub-assemblies `m1`-`m8`, each a housing, two shafts and two gears with
  11 mates (coincident, two distance, concentric with Lock rotation, concentric, gear 20:12).
- Structure sub-assemblies (`mN-structure`) in modules 1, 2, 4, 5, 6 and 8, each with a bracket and a **virtual
  frame part**; **virtual belt parts** directly in modules 2 and 5; in module 6 the whole structure was made
  virtual, so it is a **virtual sub-assembly holding a virtual part** (nested). Virtual parts were made by
  inserting a saved part and `IComponent2.MakeVirtual2` (see "Fixture notes").
- Module 3: `m3-gearbox-imported.SLDPRT` from `vendor\gearbox.step` **outside the project folder**
  (`LoadFile4` with `GetImportFileData`; 3D Interconnect on, so its feature is `gearbox.step<1>`, type
  `MBimport`, and `GetDocumentDependencies2` lists the STEP), plus `m3-gearbox-derived.SLDPRT` derived from it
  (`InsertPart3`).
- Module 7: `m7-chain.SLDASM`, 48 links on an oval, each mated to the chain's Top plane.
- Opened like a user would: `top.SLDASM` (resolved), then windows on `m7-chain` and `m1`, top active.
  **73 documents** (16 assemblies, 57 parts), 10 virtual components, open in 11 s.

## Replay (`tools/s11-read-crash-probe.py`)

Debug bridge and worker from the Smoke build output of this branch, `--instance s11s0 --test-headless --sw-pid <pid>
--test-allow <pid>@<ticks>`, with `SWAGENT_READ_STAGE_TRACE` set (Debug-only marks before every stage of
`VerifiedReadExecutor` and `ReadScope.Resolve`, `src/SwAgent.Host/Verification/ReadStageTrace.cs`). For each of the
16 assemblies, `sw_run_snippet`, `effects: "read-only"`, one target, the #26 code:

```csharp
var doc = Kit.Docs.FindOpenDocument(ctx.Params.GetString("title")) ?? throw new InvalidOperationException("The assembly is not open.");
ctx.SetResult(((AssemblyDoc)doc).GetComponents(true) is object[] components ? components.Length : 0);
```

then two more rounds on the assemblies that passed. After each call: is the process alive, and which SLDWORKS
Application Error / Hang records Windows logged since the call started (matched to the PID in the record).

| Assemblies | Result (both 2026 sessions) |
|---|---|
| `top`, `m1`, `m4`, `m8` | `preflight_failed`: "Embedded component '…/Copy of frame-…^mN-structure-1' has unavailable ownership evidence." |
| `m1-structure`, `m2`, `m2-structure`, `m4-structure`, `m5`, `m5-structure`, `m6`, `Copy of m6-structure^m6`, `m8-structure` | `preflight_failed`: "The embedded dependency '…^…' of '….SLDASM' could not be independently identified." |
| `m3` | `preflight_failed`: "SolidWorks could not validate the dependency inventory of '…\vendor\gearbox.step'." |
| `m7` (first to pass) | **ok, value 6, and SolidWorks crashed during the job** (session A 01:32:39 UTC, B 01:44:12 UTC; event 1000, `c0000005`, unknown module, the session's PID), hang 18 s / 12 s, health `restart_recommended` |
| `m7-chain`, later rounds of `m7` | ok (6 and 48 components), no further fault |

Where the crash fell (session A; B is the same): the trace's last mark before the fault is
`01:32:38.562 notices.track top.SLDASM`; the next is `01:33:00.994 notices.track m1.SLDASM`, 22 s later. All 57
parts had been tracked before it in 2.1 s. The dependency walk for `m7` (`resolve.1`, `resolve.2`) had completed
at 01:32:33 and 01:32:36.

## Isolation (`Spike11.Safety <year> s0a-advise | s0a-simple`)

The same handlers `ReadSessionNotices.Track` adds, from the spike (no bridge, no worker), one document at a time:

| Session | Subscribed | Result |
|---|---|---|
| 2026, #26 fixture | `ModifyNotify` only, on m7-chain, m7, m1-structure, m1, top | no fault; 108 ms then ~10 ms each |
| 2026, #26 fixture | 15 handlers on top | **fault** 0.7 s in; call took 14.2 s |
| 2026, #26 fixture | first 7 of the 15 on top | **fault**, 13.5 s |
| 2026, #26 fixture | last 8 of the 15 on top | **fault**, 13.9 s |
| 2026, #26 fixture | `ModifyNotify` + `DestroyNotify2` on top | **fault**, 15.5 s |
| 2026, #26 fixture | 15 handlers on m7 (no virtual components), then m7-chain, m1 | **fault** on m7 (22 s); m7-chain and m1 then 25-28 ms, no fault |
| 2026, fresh 2-part assembly, nothing else open | 15 handlers | **fault**, 16.4 s |
| 2026, same | 15 handlers, after `UnloadAddIn` of SOLIDWORKS CAM and `{85914DF7-…}` (both returned 0; whether they unloaded is not verified) | **fault**, 14.5 s |
| 2026, same | `ModifyNotify` only | no fault, 10.1 s |
| 2026, same | `ModifyNotify` + `DestroyNotify2` | **fault**, 12.2 s |
| 2024 SP5, same | 15 handlers | **fault**, 16.9 s |

## ReadScope.Resolve timing

Per verified read, `ReadScope.Resolve` runs four times (`resolve.1` before arming, `resolve.2` after, `resolve.3` before
dispatch, `resolve.final` in verification). On this fixture, milliseconds per call (A and B are the two 2026 sessions;
the first `m7` read includes the 22 s and 17 s fault hangs under notices):

| Session | Target | Round | Total (s) | Resolve 1 / 2 / 3 / final (ms) | Notices (ms) | Live baseline (ms) | Final compare (ms) |
|---|---|---|---|---|---|---|---|
| A | m7.SLDASM | 1 | 51.746 | 3082 / 3047 / 3273 / 2652 | 25320 | 6158 | 5167 |
| A | m7-chain.SLDASM | 1 | 17.497 | 1448 / 1405 / 1335 / 1414 | 2266 | 3390 | 3836 |
| A | m7.SLDASM | 2 | 34.432 | 4830 / 3776 / 3160 / 3648 | 2964 | 5485 | 6078 |
| A | m7-chain.SLDASM | 2 | 32.454 | 2094 / 1700 / 2983 / 2896 | 2645 | 6736 | 8245 |
| A | m7.SLDASM | 3 | 49.853 | 6189 / 4447 / 2824 / 12029 | 4009 | 5903 | 7524 |
| A | m7-chain.SLDASM | 3 | 44.207 | 4635 / 5152 / 3155 / 2782 | 5288 | 7769 | 8979 |
| B | m7.SLDASM | 1 | 47.083 | 3437 / 3504 / 2753 / 3323 | 19715 | 5389 | 5668 |
| B | m7-chain.SLDASM | 1 | 19.967 | 1632 / 1623 / 1614 / 1688 | 2575 | 3409 | 4425 |
| B | m7.SLDASM | 2 | 30.763 | 3361 / 3213 / 2705 / 4251 | 2707 | 4828 | 5786 |
| B | m7-chain.SLDASM | 2 | 22.978 | 2739 / 2845 / 1537 / 1257 | 2666 | 3769 | 4534 |
| B | m7.SLDASM | 3 | 28.068 | 3248 / 3188 / 3074 / 3082 | 2352 | 4651 | 5420 |
| B | m7-chain.SLDASM | 3 | 18.794 | 1501 / 1398 / 1737 / 1500 | 2470 | 3206 | 4173 |

`m7` (7 parts plus the 48-link chain) costs 2.7-6.2 s per resolve, so 12-26 s of each 28-52 s read; most of it is
`LiveReferenceInventory.Read` walking the component tree (`scope.componentTree` 1.3-1.5 s per assembly, per
resolve). Assemblies with virtual components or the STEP part refuse inside the first resolve, 0.7-1.9 s after
dispatch, so the walk never completes on `top`.

### 2024 SP5 (32.5.0)

The same fixture built by SolidWorks 2024 (run `20261205-220239-spike11-s0a-2024`; 73 documents, 16 assemblies, 10 virtual components)
and the same replay gave the same refusals on the same 14 assemblies, and `m7` crashed SolidWorks 2024 the same way:
event 1000 at 03:16:25 UTC, `c0000005` in "unknown", the session's PID
(0x4300), a 6 s hang, health `restart_recommended`. Last trace mark before the fault:
`03:16:24.989 notices.track top.SLDASM`; next `03:16:35.896 notices.track m1.SLDASM`. Later reads: no further fault.

| Target | Round | Total (s) | Resolve 1 / 2 / 3 / final (ms) | Notices (ms) |
|---|---|---|---|---|
| m7.SLDASM | 1 | 27.05 | 1541 / 1411 / 1641 / 1639 | 12143 |
| m7-chain.SLDASM | 1 | 10.615 | 1060 / 735 / 727 / 822 | 1141 |
| m7.SLDASM | 2 | 14.235 | 1660 / 1513 / 1415 / 1354 | 1172 |
| m7-chain.SLDASM | 2 | 9.342 | 696 / 698 / 851 / 689 | 796 |
| m7.SLDASM | 3 | 19.117 | 1458 / 1664 / 1669 / 2452 | 1417 |
| m7-chain.SLDASM | 3 | 18.549 | 1614 / 1752 / 1260 / 1256 | 1988 |

## What this means for SPEC/11

- **The observed read (§6.1) must not subscribe assembly document events the way `ReadSessionNotices` does,** or it
  will crash SolidWorks once per session exactly as the verified read does now. §6.1 item 4's observation needs no
  per-document events at all (before/after snapshots). §7.3 item 4 (unrestricted snippet events) and S0b's save veto
  need assembly events: subscribe them **once per assembly with a single sink** (one `Advise`; one handler did not
  fault here), or prove another route first. A single-sink rewrite was not built or tested in S0.
- **This is a Guarded-mode bug too** (SPEC/11 S0a says to open an issue if the walk caused it; the walk did not, but
  the read path did): every verified read on a session with an open assembly faults SolidWorks once. Proposed issue:
  "First verified read with an assembly open crashes SolidWorks (c0000005) in ReadSessionNotices.Track; one
  connection-point Advise per handler", with this document as the reproduction. Not opened by this spike; the
  coordinator decides.
- The walk itself is slow, not dangerous: 3-6 s per resolve on a 55-occurrence module, run four times. The observed
  read skipping it (§6.1 item 1) is worth it for time alone.

## Fixture notes and gaps

- `InsertNewVirtualPart` wants the `RefPlane` object (`IFeature.GetSpecificFeature2()`), not the `IFeature`:
  the feature returned `swInsertNewPartError_NotAFaceOrPlane` (6). Sketching into the new virtual component's hidden
  model then threw `RPC_E_SERVERFAULT` (0x80010105) on 34.1.1 each time (the hidden-part fault of SW-Macro-Database
  assemblies/15), so the fixture inserts saved parts and calls `MakeVirtual2` instead.
- `AddComponent5` inserted nothing for parts or sub-assemblies that were not open (imported STEP part, modules);
  the builder opens them first (GOTCHAS §99).
- Not reproduced from #26: the "rebuild errors, save anyway?" save on a virtual frame, per-configuration mates,
  and the exact job ending (`query_failed: Object reference not set` at 58 s in #26; here the read completed).

## Evidence

- 2024 SP5: `C:\SwAgentSpikes\spec11\runs\20261205-220239-spike11-s0a-2024\` (same files; fixture built in the same run's `fixtures` folder).
- 2026 SP1.1 session A: `C:\SwAgentSpikes\spec11\runs\20261205-203125-spike11-s0a-2026\` (`read-crash-probe.json`, `read-stages.jsonl`,
  `driver.log`, `spike11.jsonl`); session B: `…\20261205-204300-spike11-s0a-2026\`. Fixture built in `…\fixtures\20261205-201331-spike11-s0a-2026\s0a\`.
- Isolation runs: `…\runs\20261205-2048*` to `…\20261205-2105*-spike11-s0a-*` (one per table row, in order).
- Bridge: Debug `SwAgent.Smoke` output of this branch (`C:\SwAgentBuild\spec11-s0`), data root `SwAgentData-s11s0`.
