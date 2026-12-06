# #51: the assembly event crash

**Found, and fixed.** The crash is not caused by the number of event handlers. It is caused by a **type test**:
`ReadSessionNotices.Track` classified each document with `switch (model) { case DPartDocEvents_Event: ... case
DAssemblyDocEvents_Event: ... }`. On a COM object the .NET runtime answers a type test or cast to an interop
`_Event` interface (a `[ComEventInterface]`) by calling `IConnectionPointContainer.FindConnectionPoint` for that
event interface. For an assembly, the first `case` asks the assembly for the **part** event interface
(`DPartDocEvents`). The first such lookup in a SolidWorks session faults inside SolidWorks (Application Error 1000,
`c0000005`, module "unknown", offset 0; SolidWorks catches it and keeps running) and holds the call for 6.6-13.2 s. Later
lookups in the same session return in 10-40 ms and do not fault. The subscriptions themselves, one `Advise` per
`+=` (15 on an assembly), are harmless: without the type test they never faulted, on either revision.

Measured on SOLIDWORKS 2026 SP1.1 (revision **34.1.1**) and 2024 SP5 (**32.5.0**), in fresh sessions started for
each run, on a trivial two-part assembly and on the #26-shaped fixture (73 documents, SPEC/11 S0a).

| Fresh-session runs | Faulted |
|---|---|
| Part-event type test on the first assembly, then 0, 1 or 15 `+=` handlers (11 runs, both revisions, both fixtures) | **11 of 11** |
| The same type test from the Spike11 harness (`s0a-simple` twice, `s0a-advise` once) | **3 of 3** |
| The unfixed worker through a test-instance bridge (#26 replay) | **1 of 1** |
| 15 `+=` handlers with no type test: `interop15`, `static15` (11 runs) | 0 of 11 |
| The fix: one shared sink per document, optionally beside a second STA sink (9 runs) | 0 of 9 |
| The fixed worker through a test-instance bridge (#26 replay, 2026 twice, 2024 once) | 0 of 3 |

## How it was found

Reproduced first: Spike11's `s0a-simple` and `s0a-advise` (PR #48) faulted SolidWorks 2026 three times out of three
in this session. A new harness that made the same 15 `+=` subscriptions, in the same order, from the same
documents and the same build sequence (`Spike51.EventSink`, variants `interop15` and `static15`, the latter Spike11's
code verbatim) never faulted. The one thing Spike11's `Fixture26.Subscribe` did that it did not was the `switch` on
`DPartDocEvents_Event` before `DAssemblyDocEvents_Event`, the same order as `ReadSessionNotices.Track`. Adding only
that type test (`partcast`) reproduced the fault, with no subscription at all. Its log lines place the fault inside
the type test: in `20261205-224042` the type test ran from 03:41:25.96 to 03:41:35.39 and Windows logged the fault at
03:41:26.40; the 15 `Advise` calls came after it.

The "10 s hang with one handler" S0 measured is the same type test (6.6-13.2 s here), and it occurs with no handler at
all. S0 recorded two single-handler runs without a fault; the Windows Error Reporting archive has no SolidWorks report
for those two runs either, so the type test did not fault there, or faulted without a report. Every one of the 14 type
test runs made for this issue faulted and left an `AppCrash_SLDWORKS.exe` report in
`C:\ProgramData\Microsoft\Windows\WER\ReportArchive`. (While matching Windows records to runs, note that they give the
faulting PID in upper-case hex, `0xA26C`; a lower-case match misses some.)

Not tested live: a drawing. The old `switch` asked a drawing for both the part and the assembly event interfaces
first, so drawings were exposed in the same way; the fix removes those lookups too.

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

**The first-subscription hang** is gone with the fix: the first assembly subscription of a session took 32-61 ms on
both revisions (`product`, `product+sta1`), against 39-455 ms for 15 separate `Advise` calls and 6.6-13.5 s whenever
the part-event type test ran.

## The fix

- `SolidWorksEvents` (`src/SwAgent.Host/Interop/SolidWorksEvents.cs`): every SolidWorks event subscription in the
  worker. One `SolidWorksEventSink` (a COM-visible `IDispatch` that answers QueryInterface for the event interface
  and dispatches by DISPID) and one `Advise` per event source and interface, shared by all subscribers; `Unadvise`
  when the last leaves. Handlers are checked against the event's signature in the interop dispinterface before
  anything is advised. Documents are classified by `PartDoc` / `AssemblyDoc` / `DrawingDoc` (plain QueryInterface),
  never by an `_Event` interface.
- `ReadSessionNotices` (the verified read, live-write bystanders, cleanup and created-document observation,
  measurement witnesses, FirstSave and checkpoint observers all track through it), `PartUiObservation` and
  `HiddenOpenPresentation` subscribe through it. A 73-document read now makes 73 document `Advise` calls and one
  application `Advise` instead of about 1,200 (14 per part plus 2 for part UI, 15 per assembly, and an application
  `Advise` per part plus 2).
- `AssemblyRebuildSubscription` keeps its own STA-marshaled sink (its callback reads STA-owned objects): a second
  `Advise` on the assembly, shown safe by `product+sta1`.
- Guards: `src/BannedSymbols.txt` (Microsoft.CodeAnalysis.BannedApiAnalyzers, product projects on the interop) bans
  the nine `_Event` interfaces, which catches `+=`; the analyzer does not see casts or patterns, so
  `SolidWorksEventsTests.Product_code_never_names_an_interop_event_interface` fails on any mention in `src`.
- The observed notices are unchanged: the same 14 events on parts and drawings and 15 on assemblies, with the same
  handlers (`SolidWorksEventsTests.Tracking_a_document_observes_the_same_notices_through_a_single_advise`).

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

The rest of each read is `ReadScope.Resolve` (S0a's timing section): unchanged here.

## Evidence

Under `C:\SwAgentSpikes\crash51\` (spikes root `SWAGENT_SPIKES_ROOT`): `runs\<run>\spike51.jsonl` per matrix row;
`runs\<session>\read-crash-probe.json` and `read-stages.jsonl` per replay; Spike11 reproductions
`runs\20261205-221153-spike11-s0a-simple-2026`, `runs\20261205-222319-spike11-s0a-simple-2026`,
`runs\20261205-223838-spike11-s0a-advise-2026`.
Fixtures: `fixtures\20261205-222636-spike51-build-26-2026\s0a`, `fixtures\20261205-230600-spike51-build-26-2024\s0a`,
`fixtures\20261205-220837-spike51-build-simple-2026\simple`, `fixtures\20261205-230510-spike51-build-simple-2024\simple`.

## What this means for SPEC/11

- §6.1 item 4 and §7.3 item 4 say several `+=` handlers on an assembly crash SolidWorks. They don't: the type test
  does. Document events can be subscribed safely, through `SolidWorksEvents`, which also gives §7.3's "one sink per
  document" and S0b's save veto (a pre-notify handler's non-zero answer reaches SolidWorks).
- The observed read may still skip per-document events for speed; it no longer has to for safety.
