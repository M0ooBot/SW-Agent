# #51: the assembly event crash

**Found, and fixed.** The trigger is `IConnectionPointContainer.FindConnectionPoint` for an event interface the
document does not source: `DPartDocEvents` on an assembly or a drawing, or `DAssemblyDocEvents` on a drawing. The
first such lookup in a SolidWorks session faults inside SolidWorks (Application Error 1000, `c0000005`, module
"unknown", offset 0; SolidWorks catches it, keeps running and fails the call with `RPC_E_SERVERFAULT`, 0x80010105)
and holds the call for 6.6-14.6 s on an assembly and 7.6-15.6 s on a drawing. Later lookups in the same session fail
in 3-40 ms and do not fault. The lookup of the interface a document does source is safe: `interop15`, `static15`
and `SolidWorksEvents` all call `FindConnectionPoint` with the matching IID and never faulted.

`ReadSessionNotices.Track` reached the bad lookup through .NET. It classified each document with `switch (model) {
case DPartDocEvents_Event: ... case DAssemblyDocEvents_Event: ... }`, and on a COM object the runtime answers a type test
or cast to an interop `_Event` interface (a `[ComEventInterface]`) by calling `FindConnectionPoint` for that event
interface. So an assembly was asked for `DPartDocEvents`, and a drawing for both. The number of handlers, one
`Advise` per `+=` (15 on an assembly), does not matter: without the lookup they never faulted, on either revision.

Measured on SOLIDWORKS 2026 SP1.1 (revision **34.1.1**) and 2024 SP5 (**32.5.0**), in fresh sessions started for
each run, on a trivial two-part assembly, the #26-shaped fixture (73 documents, SPEC/11 S0a) and a one-view drawing.

| Fresh-session runs | Faulted |
|---|---|
| `FindConnectionPoint(DPartDocEvents)` called directly on the first assembly, no .NET cast (`rawfcp`, 4 runs, both revisions, both assembly fixtures) | **4 of 4** |
| The same on a drawing, with `DPartDocEvents` or `DAssemblyDocEvents` (4 runs, both revisions) | **4 of 4** |
| The part-event type test on the first assembly, then 0, 1 or 15 `+=` handlers (11 runs, both revisions, both fixtures) | **11 of 11** |
| The old `switch` on a drawing (`partcast`: part, then assembly type test; 2 runs) | **2 of 2** |
| The same type test from the Spike11 harness (`s0a-simple` twice, `s0a-advise` once) | **3 of 3** |
| The unfixed worker through a test-instance bridge (#26 replay) | **1 of 1** |
| `FindConnectionPoint` for the document's own interface (`rawfcp-own`, 2 runs) | 0 of 2 |
| 15 `+=` handlers with no type test: `interop15`, `static15` (11 runs) | 0 of 11 |
| The fix (`product`), on assemblies and drawings, optionally beside a second STA sink (14 runs) | 0 of 14 |
| The fixed worker through a test-instance bridge (#26 replay; 2026 three times, 2024 once) | 0 of 4 |

## How it was found

Reproduced first: Spike11's `s0a-simple` and `s0a-advise` (PR #48) faulted SolidWorks 2026 three times out of three
in this session. A new harness that made the same 15 `+=` subscriptions, in the same order, from the same
documents and the same build sequence (`Spike51.EventSink`, variants `interop15` and `static15`, the latter Spike11's
code verbatim) never faulted. The one thing Spike11's `Fixture26.Subscribe` did that it did not was the `switch` on
`DPartDocEvents_Event` before `DAssemblyDocEvents_Event`, the same order as `ReadSessionNotices.Track`. Adding only
that type test (`partcast`) reproduced the fault, with no subscription at all. Its log lines place the fault inside
the type test: in `20261205-224042` the type test ran from 03:41:25.96 to 03:41:35.39 and Windows logged the fault at
03:41:26.40; the 15 `Advise` calls came after it. Calling `FindConnectionPoint(DPartDocEvents)` on the assembly
directly, with no .NET cast (`rawfcp`), faults the same way and returns `RPC_E_SERVERFAULT`, which pins it on the
lookup itself rather than on anything .NET adds.

The "10 s hang with one handler" S0 measured is the same lookup, and it occurs with no handler at all. S0 recorded
two single-handler runs without a fault; the Windows Error Reporting archive has no SolidWorks report for those two
runs either, so the lookup did not fault there, or faulted without a report. Every one of the 24 bad-lookup runs made
for this issue faulted and left an `AppCrash_SLDWORKS.exe` report in
`C:\ProgramData\Microsoft\Windows\WER\ReportArchive`. (While matching Windows records to runs, note that they give the
faulting PID in upper-case hex, `0xA26C`; a lower-case match misses some.)

## Direct lookups and drawings

`Spike51.EventSink <year> matrix --variant rawfcp | rawfcp-assembly | rawfcp-own --target simple | fixture26 | drawing`.
The drawing is `build-drawing`'s one-view A4 drawing of a box part, opened alone. "Lookup" is the first
`FindConnectionPoint` of the session; on the fixture, three later lookups on `m7`, `m7-chain` and `m1` follow.

| Revision | Target | Variant | Interface asked | Lookup (ms) | Result | Later (ms) | Fault | Run |
|---|---|---|---|---|---|---|---|---|
| 34.1.1 | simple | `rawfcp` | DPartDocEvents | 14629 | RPC_E_SERVERFAULT |  | **fault** 05:09:32 | 20261206-000854-spike51-matrix-rawfcp-simple-2026 |
| 34.1.1 | fixture26 | `rawfcp` | DPartDocEvents | 6763 | RPC_E_SERVERFAULT | 4 / 3 / 5 | **fault** 05:10:59 | 20261206-001013-spike51-matrix-rawfcp-fixture26-2026 |
| 34.1.1 | simple | `rawfcp-own` | DAssemblyDocEvents | 4 | found |  | none | 20261206-001145-spike51-matrix-rawfcp-own-simple-2026 |
| 34.1.1 | drawing | `partcast` | (part, then assembly type test) | 15582 | false |  | **fault** 05:14:18 | 20261206-001339-spike51-matrix-partcast-drawing-2026 |
| 34.1.1 | drawing | `rawfcp` | DPartDocEvents | 9358 | RPC_E_SERVERFAULT |  | **fault** 05:15:33 | 20261206-001501-spike51-matrix-rawfcp-drawing-2026 |
| 34.1.1 | drawing | `rawfcp-assembly` | DAssemblyDocEvents | 7566 | RPC_E_SERVERFAULT |  | **fault** 05:16:40 | 20261206-001608-spike51-matrix-rawfcp-assembly-drawing-2026 |
| 34.1.1 | drawing | `product` | DDrawingDocEvents | 74 (subscribe) | subscribed |  | none | 20261206-001714-spike51-matrix-product-drawing-2026 |
| 32.5.0 | simple | `rawfcp` | DPartDocEvents | 9470 | RPC_E_SERVERFAULT |  | **fault** 05:18:40 | 20261206-001813-spike51-matrix-rawfcp-simple-2024 |
| 32.5.0 | fixture26 | `rawfcp` | DPartDocEvents | 7180 | RPC_E_SERVERFAULT | 3 / 3 / 3 | **fault** 05:19:53 | 20261206-001916-spike51-matrix-rawfcp-fixture26-2024 |
| 32.5.0 | simple | `rawfcp-own` | DAssemblyDocEvents | 5 | found |  | none | 20261206-002050-spike51-matrix-rawfcp-own-simple-2024 |
| 32.5.0 | drawing | `partcast` | (part, then assembly type test) | 8286 | false |  | **fault** 05:23:16 | 20261206-002217-spike51-matrix-partcast-drawing-2024 |
| 32.5.0 | drawing | `rawfcp` | DPartDocEvents | 8263 | RPC_E_SERVERFAULT |  | **fault** 05:24:24 | 20261206-002352-spike51-matrix-rawfcp-drawing-2024 |
| 32.5.0 | drawing | `rawfcp-assembly` | DAssemblyDocEvents | 8561 | RPC_E_SERVERFAULT |  | **fault** 05:25:38 | 20261206-002500-spike51-matrix-rawfcp-assembly-drawing-2024 |
| 32.5.0 | drawing | `product` | DDrawingDocEvents | 108 (subscribe) | subscribed |  | none | 20261206-002616-spike51-matrix-product-drawing-2024 |

Parts were not tested with a foreign interface: the old `switch` matched a part on its first `case`, so it never
asked a part for anything else.

## Matrix (`Spike51.EventSink <year> matrix --variant V --target T --reuse <fixture>`)

One fresh SolidWorks per row. The variant subscribes the first assembly (`simple.SLDASM`, or `top.SLDASM` of the
#26 fixture, opened with Spike11's `Fixture26.Run` and `--reuse`), waits 8 s, raises custom-property and
selection events and counts the callbacks, then subscribes `m7`, `m7-chain` and `m1` (fixture only), then
unsubscribes everything. Variants:

- `interop15`: the 15 `+=` of `ReadSessionNotices.Track` on an assembly, through the interop's `_Event` interface
  (reflection `AddEventHandler`); `static15`: the same as compiled `+=` of typed lambdas (Spike11's code).
- `partcast`: only `doc is DPartDocEvents_Event` and `doc is DAssemblyDocEvents_Event`; `partcast+interop1`,
  `partcast+interop15`: the old `Track` shape.
- `product`: the fix, `SolidWorksEvents` (`src/SwAgent.Host/Interop/SolidWorksEvents.cs`, compiled into the spike
  unchanged), with the 15 handlers `Track` subscribes; `product+sta1`: plus a second, STA-marshaled sink for
  `RegenPostNotify2` on the same assembly, as `AssemblyRebuildSubscription` does during assembly edits.
- Targets `simple` (a saved two-part assembly, opened alone), `simple-built` / `simple-s0` (built in the session
  first, the latter in Spike11's exact sequence), `fixture26`.

"First" is the first subscription call in milliseconds (type test included), "type test" the part-event type test
alone, "later" the next three assemblies.

| Revision | Target | Variant | First (ms) | Type test (ms) | Later (ms) | Fault | Run |
|---|---|---|---|---|---|---|---|
| 34.1.1 | simple | `interop15` | 455 |  |  | none | 20261205-221014-spike51-matrix-interop15-simple-2026 |
| 34.1.1 | simple | `interop15` | 132 |  |  | none | 20261205-221419-spike51-matrix-interop15-simple-2026 |
| 34.1.1 | simple | `interop15` | 253 |  |  | none | 20261205-221544-spike51-matrix-interop15-simple-2026 |
| 34.1.1 | simple-built | `interop15` | 169 |  |  | none | 20261205-221744-spike51-matrix-interop15-simple-built-2026 |
| 34.1.1 | simple-built | `static15` | 70 |  |  | none | 20261205-221943-spike51-matrix-static15-simple-built-2026 |
| 34.1.1 | simple-s0 | `static15` | 39 |  |  | none | 20261205-222213-spike51-matrix-static15-simple-s0-2026 |
| 34.1.1 | simple-s0 | `static15` | 94 |  |  | none | 20261205-222438-spike51-matrix-static15-simple-s0-2026 |
| 34.1.1 | fixture26 | `interop15` | 164 |  | 199 / 202 / 227 | none | 20261205-223702-spike51-matrix-interop15-fixture26-2026 |
| 34.1.1 | fixture26 | `partcast+interop15` | 9666 | 9438 | 153 / 138 / 127 | **fault** 03:41:26 | 20261205-224042-spike51-matrix-partcast_interop15-fixture26-2026 |
| 34.1.1 | fixture26 | `partcast` | 7659 | 7654 | 19 / 20 / 22 | **fault** 03:42:53 | 20261205-224217-spike51-matrix-partcast-fixture26-2026 |
| 34.1.1 | simple | `partcast` | 8183 | 8166 |  | **fault** 03:43:58 | 20261205-224330-spike51-matrix-partcast-simple-2026 |
| 34.1.1 | fixture26 | `partcast+interop1` | 7467 | 7437 | 52 / 21 / 24 | **fault** 03:45:25 | 20261205-224452-spike51-matrix-partcast_interop1-fixture26-2026 |
| 34.1.1 | fixture26 | `partcast+product` | - | 6912 |  | **fault** 03:46:33 | 20261205-224601-spike51-matrix-partcast_product-fixture26-2026 |
| 34.1.1 | fixture26 | `partcast+interop15` | 6694 | 6580 | 102 / 95 / 90 | **fault** 03:47:22 | 20261205-224650-spike51-matrix-partcast_interop15-fixture26-2026 |
| 34.1.1 | fixture26 | `product` | 39 |  | 15 / 15 / 15 | none | 20261205-224952-spike51-matrix-product-fixture26-2026 |
| 34.1.1 | simple | `partcast+interop15` | 13486 | 13240 |  | **fault** 04:17:14 | 20261205-231639-spike51-matrix-partcast_interop15-simple-2026 |
| 34.1.1 | simple | `product` | 52 |  |  | none | 20261205-231827-spike51-matrix-product-simple-2026 |
| 34.1.1 | simple | `product+sta1` | 49 |  |  | none | 20261205-231925-spike51-matrix-product_sta1-simple-2026 |
| 34.1.1 | fixture26 | `product+sta1` | 39 |  | 28 / 21 / 24 | none | 20261205-232015-spike51-matrix-product_sta1-fixture26-2026 |
| 34.1.1 | fixture26 | `interop15` | 114 |  | 124 / 152 / 216 | none | 20261205-232122-spike51-matrix-interop15-fixture26-2026 |
| 34.1.1 | fixture26 | `product` | 32 |  | 14 / 15 / 32 | none | 20261205-232230-spike51-matrix-product-fixture26-2026 |
| 32.5.0 | simple | `interop15` | 193 |  |  | none | 20261205-232349-spike51-matrix-interop15-simple-2024 |
| 32.5.0 | simple | `partcast` | 9824 | 9796 |  | **fault** 04:24:57 | 20261205-232436-spike51-matrix-partcast-simple-2024 |
| 32.5.0 | simple | `partcast+interop15` | 7684 | 7496 |  | **fault** 04:25:58 | 20261205-232532-spike51-matrix-partcast_interop15-simple-2024 |
| 32.5.0 | simple | `product` | 54 |  |  | none | 20261205-232632-spike51-matrix-product-simple-2024 |
| 32.5.0 | simple | `product+sta1` | 61 |  |  | none | 20261205-232723-spike51-matrix-product_sta1-simple-2024 |
| 32.5.0 | fixture26 | `interop15` | 156 |  | 161 / 142 / 297 | none | 20261205-232810-spike51-matrix-interop15-fixture26-2024 |
| 32.5.0 | fixture26 | `partcast` | 7502 | 7498 | 40 / 35 / 35 | **fault** 04:29:59 | 20261205-232923-spike51-matrix-partcast-fixture26-2024 |
| 32.5.0 | fixture26 | `partcast+interop15` | 7524 | 7249 | 189 / 281 / 221 | **fault** 04:31:30 | 20261205-233051-spike51-matrix-partcast_interop15-fixture26-2024 |
| 32.5.0 | fixture26 | `product` | 38 |  | 15 / 18 / 15 | none | 20261205-233219-spike51-matrix-product-fixture26-2024 |
| 32.5.0 | fixture26 | `product+sta1` | 35 |  | 15 / 17 / 17 | none | 20261205-233323-spike51-matrix-product_sta1-fixture26-2024 |

`partcast+product` stopped after the type test: the spike's counting delegates were expression-compiled closures,
which the first `SolidWorksEvents` draft refused (it checked `Delegate.Method` rather than the delegate's `Invoke`
signature). Fixed, with a unit test.

Every subscribing variant received the same callbacks for the raised events (`AddCustomPropertyNotify` 2,
`ChangeCustomPropertyNotify` 1, `DeleteCustomPropertyNotify` 1, `ModifyNotify` 1, `NewSelectionNotify` 2) on a COM RPC
thread, not the STA: the shared sink is agile, as the interop's sink helpers are. In `product+sta1` SolidWorks also
calls the STA sink for every event; it answers only `RegenPostNotify2`.

**The first-subscription hang** is gone with the fix: the first assembly or drawing subscription of a session took
32-108 ms on both revisions (`product`, `product+sta1`), against 39-455 ms for 15 separate `Advise` calls and
6.6-15.6 s whenever a foreign event interface was looked up.

## The fix

- `SolidWorksEvents` (`src/SwAgent.Host/Interop/SolidWorksEvents.cs`): every SolidWorks event subscription in the
  worker. One `SolidWorksEventSink` (a COM-visible `IDispatch` that answers QueryInterface for the event interface
  and dispatches by DISPID) and one `Advise` per event source and interface, shared by all subscribers; `Unadvise`
  when the last leaves. It looks up only the interface the caller names for that document. Documents are classified
  by `IPartDoc` / `IAssemblyDoc` / `IDrawingDoc` (plain QueryInterface), never by an `_Event` interface.
  - Handlers are checked against the event's signature in the interop dispinterface before anything is advised;
    events with by-reference parameters are refused.
  - SolidWorks always gets S_OK and the first non-zero handler answer, so a pre-notify veto survives a handler that
    throws. A handler failure, or arguments that cannot be decoded, go to the subscription's failure callback;
    `ReadSessionNotices` turns that into `noticeCoverageLost` and moves the model's epoch, so a read or witness
    in flight is invalidated instead of silently missing a notice.
  - COM-object arguments (DimensionChangeNotify's display dimension) are released after the handlers return.
  - Subscribe and dispose throw unless called on an STA thread.
- `ReadSessionNotices` (the verified read, live-write bystanders, cleanup and created-document observation,
  measurement witnesses, FirstSave and checkpoint observers all track through it), `PartUiObservation` and
  `HiddenOpenPresentation` subscribe through it. A 73-document read now makes 73 document `Advise` calls and one
  application `Advise` instead of about 1,200 (14 per part plus 2 for part UI, 15 per assembly, and an application
  `Advise` per part plus 2).
- `AssemblyRebuildSubscription` keeps its own STA-marshaled sink (its callback reads STA-owned objects): a second
  `Advise` on the assembly, shown safe by `product+sta1`.
- Guards in product code, which never names an `_Event` interface:
  - `src/BannedSymbols.txt` (Microsoft.CodeAnalysis.BannedApiAnalyzers, product projects on the interop) bans the
    nine `_Event` interfaces. That catches `+=`, including through a coclass-typed variable
    (`PartDoc p; p.ModifyNotify += ...`), and `typeof`, but not casts or patterns.
  - `SolidWorksEventGuardTests` runs that analyzer on samples to prove what it catches. It also scans `src` with
    Roslyn for identifiers naming an `*Events_Event` interface and for `+=`/`-=` on members named `...Notify`.
    Comments and strings are never identifiers, and negative cases cover them.
- Scripts (`sw_run_snippet` and packaged scripts) get the same rule. `ScriptEventInterfaces`, beside
  `ScriptSynchronous` in the script contract, refuses `is`, `as`, casts, type patterns and `typeof` against any
  `[ComEventInterface]` type, as a compile error citing #51 and naming `IPartDoc`/`IAssemblyDoc`/`IDrawingDoc`.
  `kit_help ScriptContext` says so. Extension workers are compiled by their authors and are not checked.
- The observed notices are unchanged: the same 14 events on parts and drawings and 15 on assemblies, with the same
  handlers (`SolidWorksEventsTests.Tracking_a_document_observes_the_same_notices_through_a_single_advise`).
  `ReadSessionNoticeTests` (a managed stand-in) now exercises the managed-event fallback; the COM sink path of
  `ReadSessionNotices` is covered by three `SolidWorksEventsTests` cases that raise events through the sink's
  native IDispatch.

## #26 replay through a test-instance bridge (`tools/s11-read-crash-probe.py`)

Test instance `crash51` (`tools/dev-install.ps1 -Instance crash51 -SkipTask -SkipWsl -SkipWindowsClaude
-SkipWindowsCodex`, Debug), its bridge started by the probe with `--test-headless --sw-pid <pid> --test-allow
<pid>@<ticks>` against a fixture held by `Spike11.Safety <year> s0a --reuse <fixture> --hold-minutes 40`. Each run:
the #26 snippet on all 16 assemblies, then two more rounds on the two that pass preflight. The 14 refusals are the
same as in S0a (virtual components, the STEP source). "Notices" is the stage trace's `notices.track` phase.

| Build | Revision | Session | m7 (first read) | m7-chain | Later rounds | Notices per read | Fault | Health at end |
|---|---|---|---|---|---|---|---|---|
| Unfixed (`0ea16e5`) | 34.1.1 | `20261205-225244-spike11-s0a-2026` | 57.6 s | 42.3 s | 29-44 s | 14.5 s first (11.2 s on `top.SLDASM`), then 3.9-5.7 s | **03:54:07**, during the first m7 read | `restart_recommended` (crash, 6 s hang) |
| Fixed (`fd00d90`) | 34.1.1 | `20261205-225925-spike11-s0a-2026` | 47.2 s | 31.2 s | 30-48 s | 1.2-1.4 s | none | `ok`, no warnings |
| Fixed (`c6916f3`) | 34.1.1 | `20261205-234742-spike11-s0a-2026` | 39.9 s | 25.4 s | 25-44 s | 0.9-1.5 s | none | `ok`, no warnings |
| Fixed (`c6916f3`) | 32.5.0 | `20261205-234040-spike11-s0a-2024` | 53.4 s | 33.9 s | 34-88 s | 1.3-2.7 s | none | `ok`, no warnings |
| Fixed after review (`38c1f93`) | 34.1.1 | `20261206-003727-spike11-s0a-2026` | 65.2 s | 41.1 s | 38-67 s | 1.3-3.2 s | none | `ok`, no warnings |

The last session's longer reads are `ReadScope.Resolve` under a busier machine (other builders' SolidWorks sessions
were running); its notices phase stayed at 1.3-3.2 s.

The rest of each read is `ReadScope.Resolve` (S0a's timing section): unchanged here.

## Evidence

Under `C:\SwAgentSpikes\crash51\` (spikes root `SWAGENT_SPIKES_ROOT`): `runs\<run>\spike51.jsonl` per matrix row;
`runs\<session>\read-crash-probe.json` and `read-stages.jsonl` per replay; Spike11 reproductions
`runs\20261205-221153-spike11-s0a-simple-2026`, `runs\20261205-222319-spike11-s0a-simple-2026`,
`runs\20261205-223838-spike11-s0a-advise-2026`.
Fixtures: `fixtures\20261205-222636-spike51-build-26-2026\s0a`, `fixtures\20261205-230600-spike51-build-26-2024\s0a`,
`fixtures\20261205-220837-spike51-build-simple-2026\simple`, `fixtures\20261205-230510-spike51-build-simple-2024\simple`,
`fixtures\20261206-000711-spike51-build-drawing-2026\drawing`, `fixtures\20261206-000802-spike51-build-drawing-2024\drawing`.

## What this means for SPEC/11

- §6.1 item 4 and §7.3 item 4 say several `+=` handlers on an assembly crash SolidWorks. They don't:
  `FindConnectionPoint` for an event interface the document does not source does, and a type test on an `_Event`
  interface is how .NET makes that lookup. Document events can be subscribed safely, through `SolidWorksEvents`, which also gives §7.3's "one sink per
  document" and S0b's save veto (a pre-notify handler's non-zero answer reaches SolidWorks).
- The observed read may still skip per-document events for speed; it no longer has to for safety.
