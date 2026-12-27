# Spike 14: SolidWorks 2024 faults when an assembly and its drawing are closed while an application event sink is advised

Date: 2026-12-27. SolidWorks 2024 (32.5.0). Code: `spikes/Spike14.CloseCrash` (branch `sw2024-drawing-crash`).

## Finding

On 2024, a SolidWorks that has **any out-of-process sink advised on its application event interface** (`DSldWorksEvents`) usually
dies within a few cycles of: two parts, an assembly of them with a distance mate, a drawing of that assembly with its model
annotations, close the drawing, close the assembly. SW-Agent is not needed. SW-Agent contributes because it advises such sinks during
writes and during reads.

The event does not have to fire, the sink's answer does not matter, and document sinks alone are harmless. Ordinary work is exposed:
opening an existing saved assembly and its drawing and closing them is enough, without building anything. **Reads are exposed as well as
writes**, because verified reads advise application events. 2026 did not fault (0 of 21 cycles with the sink).

## Signatures

Exception `0xC0000005` in the SolidWorks main thread, in its message loop, about 2 s after the close; no COM call on the stack.

| Module + offset | Seen |
| --- | --- |
| `sldasmu.dll+0x34741b` | nearly all |
| `sldasmu.dll+0x34740f`, `+0x347423` | occasional |
| `slduiu.dll+0xe36ab8` | occasional |
| address 0 | once |

`tools/sw_crash.py` reads module+offset from the dump (`%LOCALAPPDATA%\SolidWorks\CXPD`, later zipped into `CXPA`). The
acceptance harness now records it and copies the dump whenever a SolidWorks it started has gone by itself.

## Results

"Minimal" is the sequence above, run by the spike's own out-of-process driver. "Full" is the fixture build of
`tools/s12-clean-documents-live-check.py` (8 parts, two one-component assemblies, a part drawing, the mated assembly and its
drawing, a derived part) sent as one `sw_run_snippet`. The driver never ran the full build. A count is crashes / cycles; a session ends at
its first crash.

| Sequence | Arm | Crashes / cycles |
| --- | --- | --- |
| minimal | no sink, no SW-Agent | 0 / 97 (19 sessions) |
| minimal | no sink, SW-Agent bridge attached and idle | 0 / 18 |
| minimal | sink FileOpenPostNotify | 8 / 13, then 3 / 6 |
| minimal | sink ActiveDocChangeNotify | 4 / 6 |
| minimal | sink DestroyNotify (never fires while SolidWorks runs) | 4 / 6 |
| minimal | own IDispatch sink, S_OK | 4 / 6 |
| minimal | own IDispatch sink, DISP_E_MEMBERNOTFOUND | 5 / 8 |
| minimal | application sink removed before the drawing and assembly are closed | 0 / 12 |
| minimal | application sink removed after the two part opens | 0 / 12 |
| minimal | document sinks on the parts, assembly and drawing; no application sink | 0 / 12 |
| minimal | 2026, sink FileOpenPostNotify | 0 / 21 |
| minimal | reopen a saved assembly and drawing and close them, sink FileOpenPostNotify | 3 / 6 (all 3 sessions) |
| full | write-speed head, one snippet | 7 / 18 |
| full | installed commit `73033956` (instance `wsold`), one snippet | 2 / 10 |
| full | patched worker: unchanged (control) | 3 / 9 |
| full | patched worker: no application sink | 0 / 18 |
| full | patched worker: no shield window and no keyboard hook | 2 / 5 |

So the input hold is not involved, and the installed version has the crash.

### The diagnostic patch (never committed)

Two edits to a test instance's worker, chosen by an environment variable `SWAGENT_DIAG`: `UnrestrictedEvents.Subscribe` returns
before subscribing anything (no application sink; no document was open at the start of these jobs, so no other sink either); and
`FrameInputHold` skips creating the shield window and/or installing the keyboard hook, and appends the value it saw to a file.
`agent.py --diag 'noevents;control'` alternates the arms session by session on one build.

## What the own-sink log shows

A connection point calls `IDispatch::Invoke` on the sink for every event of the interface, subscribed or not (166 to 251 calls per
session here; `JournalWriteNotify` is three quarters of them). Some arrive while `CloseDoc` of the assembly is running. A .NET
`+=` subscription behaves the same: its sink implements the whole interface. SW-Agent's own sink does too and answers S_OK.
Returning DISP_E_MEMBERNOTFOUND does not help. No single event stands out before a crash; the last to arrive is
`DestroyNotify`, which SolidWorks raises while dying.

*Hypothesis, not established:* each call is a synchronous cross-process call from SolidWorks' main thread, which pumps messages while
it waits, so work queued by the close runs in the middle of it. The sink being busy or pumping was not varied: the sinks here and
SW-Agent's are agile and are called on RPC threads.

## Where SW-Agent advises application events

| Subscriber | Events | Alive | What the application sink is for | Lost without it |
| --- | --- | --- | --- | --- |
| `UnrestrictedEvents` (**removed**, option 1) | FileOpenPostNotify | the write job | recorded "opened" notices that **nothing read**: the receipt's `opened` is the difference between the open documents before and after | nothing |
| `ReadSessionNotices` (session tracking) in `VerifiedReadExecutor` | ActiveDocChangeNotify, FileOpenPostNotify | each verified read | a transient open or activation voids the comparison and reports `inventoryChanged` | a document opened and closed again, or a window switched and switched back, between two samples |
| same, in `LivePartReleaseWitness` | same | **after the job**, until the dirty result is released | nothing app-wide is read; only the model's own notices | nothing (needs a code change: session tracking also holds the model notice list) |
| same, in `QualifiedCreatedDocumentObservation` | same | **after the job**, while the created part's lease lasts | as above | as above |
| same, in `LivePartBystander`, `OpenConfigurationSplitSource`, `PairedStandaloneObservation` (2026 only), `LivePartWriteAct` (upgrade) | same | the job (paired: review to act) | the epoch check that nothing changed during a capture | the same transients |
| `CleanDocumentShadow` | same | the write job; off unless `clean-documents.txt` says shadow | a shadow measurement only | nothing that decides |
| `HiddenOpenPresentation` | ActiveDocChangeNotify | only while a hidden open shows another document that appeared invisibly (reads and writes) | decides whether the previous window may be activated again | a window switched and switched back: SW-Agent could override the user's choice of window |
| `PartUiObservation` | ActiveDocChangeNotify (plus part selection events) | with each tracked part, as long as its owner | tells the user's own window switch or pick from SW-Agent's | the same attribution across transients |

Document sinks only, so not exposed by this finding: the measurement witness, owned created-document witnesses (alive while idle),
assembly-create bystanders, `AssemblyRebuildSubscription`, and the unrestricted job's save vetoes and close/modify notices.

**Idle:** a freshly attached worker advises nothing (0 / 18 with it attached). After the two writes marked above, an application sink
stays advised while SolidWorks is idle, so the user's own closes on 2024 are exposed until it is released.

The unrestricted job's application sink feeds no backup, no refusal rule and no receipt field. SPEC/11 §7.3 item 4 does ask for open
notifications, so removing it needs that sentence changed.

## Options

"Raw closes" is a snippet calling `app.CloseDoc` itself, or the user closing during a job; SW-Agent does not control when.

| Option | Raw closes covered | Safety | Cost |
| --- | --- | --- | --- |
| 1. Delete the unrestricted job's application sink | yes, for that job | none lost | none |
| 2. No application sink anywhere: compare the open-document list and active document at Kit calls and at the end of the snippet or read; keep document sinks | yes | loses only what opens and closes again (or switches and switches back) between two samples, by raw calls or the user. Today that voids a read, or blocks restoring a window; it backs up and refuses nothing | one document-list walk per sample (not measured) |
| 3. Unadvise around the closes SW-Agent makes (Kit) | **no** | none lost | small; leaves the crash |
| 4. Subscribe a different application event, or answer differently | n/a | n/a | does not work: any advise triggers it |
| 5. Option 2 on 2024 only | yes, on 2024 | as 2, on 2024 only | two code paths |

**Recommended:** option 1, then option 2 limited to 2024 (option 5), including the two idle witnesses. Option 2 gives up a check, so
the owner decides it. Option 1 is done (the unrestricted job advises no application event, SPEC/11 §7.3 item 4); nothing else has
changed.

## How to repeat

On a PC with no SolidWorks running, from WSL; the harness starts each SolidWorks with a temporary folder of its own and ends it when
idle. Build the driver on the Windows side (`dotnet build spikes\Spike14.CloseCrash`), then:

    python3 spikes/Spike14.CloseCrash/run.py --year 2024 --exe <exe> --sessions 4 -- --cycles 3
    ... -- --cycles 3 --event-sink fileopen
    ... -- --cycles 3 --event-sink raw --raw-reply member-not-found
    ... -- --cycles 3 --event-sink fileopen --unadvise before-close
    ... -- --cycles 3 --event-sink document
    ... -- --cycles 6 --event-sink fileopen --reopen
    python3 spikes/Spike14.CloseCrash/agent.py --instance <test instance> --sessions 8 --cycles 3   # full build through SW-Agent

The driver refuses an option it does not know and logs the sequence it ran (`"ev":"sequence"`).

## Limits

One PC, one 2024 service pack. Small samples except where a count is 0 out of 12 or more. Other documents, mates and drawing contents
were not varied, so nothing says this sequence is the only one that faults.

## Draft gotcha for SW-Macro-Database (not submitted)

> **SolidWorks 2024: an external application-event sink can crash SolidWorks on close.** With any out-of-process sink advised on
> `DSldWorksEvents` (a .NET `+=` on `SldWorks`, or `IConnectionPoint.Advise`), closing a drawing of a mated assembly and then the
> assembly can fault `sldasmu.dll` (`+0x34741b`) or `slduiu.dll` a couple of seconds later. The event need not fire and the sink's
> answer does not matter. Unadvise before closing documents, or do not subscribe application events on 2024. Document events
> were not affected. Opening and closing existing files is enough. Verified on 2024 (32.5.0); 2026 did not fault in 21 cycles.
