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

After the two changes below. "Alive" is when the sink is advised.

| Subscriber | Events | Alive | On 2024 | What the application sink is for | Lost without it |
| --- | --- | --- | --- | --- | --- |
| `ReadSessionNotices` in `VerifiedReadExecutor` | ActiveDocChangeNotify, FileOpenPostNotify | each verified read | yes | an open voids the comparison and reports `inventoryChanged`; a window switch moves the count that the preflight and the final passes check. Not every switch is caught: during the script a switch only raises a counter that is never compared with its value before the script | a document opened and closed again between two samples |
| `PartUiObservation` | ActiveDocChangeNotify (plus part selection events) | with every part that verified reads track (clean documents tracks parts too and asks for no application event; on 2026 the bystander does) | yes | tells the user's own window switch or pick from SW-Agent's | the same attribution across transients |
| `HiddenOpenPresentation` | ActiveDocChangeNotify | only while a hidden open shows another document that appeared invisibly (reads and writes) | yes | decides whether the previous window may be activated again | a window switched and switched back: SW-Agent could override the user's choice of window |
| `ReadSessionNotices` in `LivePartBystander`; `PairedStandaloneObservation` | same as the first | the job (paired: review to act) | no: routes verified on 2026 only | the check that nothing changed during a capture | the same transients |
| `UiOwnershipProbeJob` (Debug builds only) | through `PartUiObservation` | the probe job | test instances | evidence for the window rules | nothing in a product build |
| a snippet | whatever it subscribes | until it unsubscribes, or the worker's end | yes | the snippet's own | not SW-Agent's to remove |

A trap for later changes: `trackSession: false` also drops the notice list, which verified reads and the witnesses read. An
owner that wants no application sink passes `applicationEvents: false`.

Removed, because nothing read them: the unrestricted write job's FileOpenPostNotify sink (the receipt's `opened` is the difference
between the open documents before and after), and the application sinks of `LivePartReleaseWitness`,
`QualifiedCreatedDocumentObservation`, `OpenConfigurationSplitSource`, the version-save watch of `LivePartWriteAct` and
`CleanDocuments`, which read their documents' own notices only. On 2024 only the unrestricted job's and clean documents' changes
have any effect: the others belong to routes that `StepRevisionQualification` allows on 2026 only, so on 2026 removing their sinks
is tidying.

Document sinks only, so not exposed by this finding: the measurement witness, owned created-document witnesses (alive while idle),
assembly-create bystanders, `AssemblyRebuildSubscription`, and the unrestricted job's save vetoes and close/modify notices.

**Idle:** after a job that ended normally, failed or was cancelled, SW-Agent keeps no application sink of its own on 2024, also at
`73033956`, and a freshly attached worker advises nothing (0 / 18 with it attached). The two witnesses that do outlive their job
belong to routes refused on 2024 (`revision.unverified`). On 2026 the configuration split's watch also stays between plan and act,
up to 11 minutes. The exception: a worker killed or crashed during a job may leave a dead sink advised in SolidWorks (tested
below).

SPEC/11 §7.3 item 4 used to ask for open notifications and now says what the job records instead.

## Options

"Raw closes" is a snippet calling `app.CloseDoc` itself, or the user closing during a job; SW-Agent does not control when.

| Option | Raw closes covered | Safety | Cost |
| --- | --- | --- | --- |
| 1. Delete the unrestricted job's application sink | yes, for that job | none lost | none |
| 2. No application sink anywhere: compare the open-document list and active document at Kit calls and at the end of the snippet or read; keep document sinks | yes | loses only what opens and closes again (or switches and switches back) between two samples, by raw calls or the user. Today that voids a read, or blocks restoring a window; it backs up and refuses nothing | one document-list walk per sample (not measured) |
| 3. Unadvise around the closes SW-Agent makes (Kit) | **no** | none lost | small; leaves the crash |
| 4. Subscribe a different application event, or answer differently | n/a | n/a | does not work: any advise triggers it |
| 5. Option 2 on 2024 only | yes, on 2024 | as 2, on 2024 only | two code paths |

**Recommended:** option 1, then option 2 limited to 2024 (option 5). Option 2 gives up a check, so the owner decides it. Option 1 is
done, and the sinks nothing read are gone; nothing else has changed.

## Option 5: each application sink on 2024, before coding

Not built. 2024 only; 2026 keeps today's sinks. Document and part sinks stay everywhere. "Samples" are the open-document list and
the active document, read where the job already stops to look. **No row lets a write report something as checked that was not**:
every content, file and document-notice comparison a write rests on comes from document sinks, samples or the disk, not from an
application event. Three application sinks remain on 2024, all for reads and window restoring:

| Sink (who holds it) | What it catches today | Replaced on 2024 by | What would go unnoticed, for example | Worst consequence |
| --- | --- | --- | --- | --- |
| `ReadSessionNotices` of `VerifiedReadExecutor` | an open (`inventoryChanged`), and window switches as far as the count is compared: the preflight refuses, the final passes repeat. **Not every switch**: during the script a switch only raises a counter that is never compared with its value before the script, so a script using `ActiveDoc` can already return another document's value, on 2026 too | samples before and after arming the watch, at dispatch and in each verification pass | a read-only script that itself opens X, changes or reads it, and closes it again; the same done by the user while the read runs | **such a read comes back verified**, where today the open notice fails it |
| `PartUiObservation` of every part a verified read tracks | that the user switched window or picked, and whether SW-Agent's own activation was the only one | samples of the active document around each of SW-Agent's own activations; the "exactly one activation" test has to go | the user switches to another window and back between two samples | SW-Agent takes the window for untouched and restores its own earlier window or selection over the user's. A real switch that stays is still seen but can no longer be told from an unexplained one, so the read fails instead of keeping the user's window. No file or model changes |
| `HiddenOpenPresentation`, only while a hidden open shows another document that appeared invisibly (reads and writes) | a window switch during that moment | samples of the active document before and after | the user switches away and back meanwhile | the earlier window is activated over the user's choice. No file or model changes |

Nothing changes on 2024 for these, because their routes are allowed on 2026 only: `LivePartBystander`, both witnesses that outlive a
job, `OpenConfigurationSplitSource` (its watch also stays between plan and act, up to 11 minutes), the version-save watch and
`PairedStandaloneObservation`. The sinks that nothing read (the witnesses, the split, the version save, clean documents) are
already gone. Also advising: `UiOwnershipProbeJob` (Debug builds only), and a snippet can subscribe itself, which SW-Agent cannot
remove.

A trap for whoever builds this: do not pass `trackSession: false`. It also drops the notice list and would blind verified reads;
`applicationEvents: false` keeps it.

Cost per sample (one `GetDocuments` walk with identification, one `ActiveDoc`): to be measured on a real SolidWorks.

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
