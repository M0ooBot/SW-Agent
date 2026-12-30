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
| `sldasmu.dll+0x34740f`, `+0x347423` | occasional. `+0x34740f` is in none of this spike's session summaries: it is from one of the fixture-build faults that started the spike (dump of the session started 2026-12-27 01:12:59, in `CXPA\20261227011725_32.5.0.0048.zip`, read on the night of 26-27 December, when it showed `sldasmu.dll+0x34740f`; the zip has since been removed from the `CXPA` folder) |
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
up to 11 minutes. The exception: a worker killed or crashed during a job may leave a dead sink advised in SolidWorks (second finding below).

SPEC/11 §7.3 item 4 used to ask for open notifications and now says what the job records instead.

## A sink whose process died (second finding)

**An application sink left advised by a process that no longer exists crashes SolidWorks 2024 at the next assembly-and-drawing
close.** Tested: the driver advises FileOpenPostNotify with its own sink and is killed; another run of the driver then builds, closes
and reopens. SolidWorks died in 2 of 2 sessions at the first close (`slduiu.dll+0xe36ac4`; `ucrtbase.dll+0xa527e`, a fail-fast
`0xC0000409`). It does not matter that the owner of the sink is gone: SolidWorks stays exposed until it is restarted or the sink is
removed.

**Document sinks left behind are harmless here.** With sinks on two parts, their assembly and its drawing, and the documents built by
one process, advised by a second and closed by a third: 0 crashes in 12 closes over 6 sessions. The control for that split sequence
crashes with an application sink, one session each: left by a killed process, at the second close
(`slduiu.dll+0xe36ab8`; the first ran clean); held by a process still running, at the first. So the zeros are not a property of the
sequence. Through SW-Agent: an unrestricted write on the fixed build, its worker killed while the snippet ran, then
the closes: 0 in 6. So the write fix holds after a killed worker. That is one session of six cycles on one PC. The driver of that
time did not log what it closed. The change records list, for each cycle, that cycle's assembly and drawing as open and no earlier
cycle's, so the documents of cycles 1 to 5 were closed; that cycle 6's were closed rests on timing. That the killed worker had
subscribed the documents is known from the code only.

## Closes while a verified read runs

A verified read refuses a closed file before anything is advised (`scope.read-closed-target`; a drawing `scope.read-drawing`), so
SW-Agent's reads do not open and close files themselves. The exposure is a close by someone else while a read is in flight, and it is
real on the installed build (`73033956`): verified reads of another open part, back to back (20 s sleeping snippets), while the driver
closed a mated assembly and its drawing. **2 of 2 sessions crashed** (`sldasmu.dll+0x34741b`), at the first and third close cycle.

Idle after jobs is safe: an unrestricted write, a verified read of an open part and a checked agent-v1 edit on the installed build,
then 12 build-and-close cycles from outside: 0 crashes.

## When SW-Agent's worker ends without removing its sinks

| End | Unadvises? |
| --- | --- |
| a job's own end, failure or cancel | yes |
| deadline passed: the worker is killed | **no** |
| tray **Stop now** / **Force stop**: killed (an owned-document act is asked to cancel first) | **no** when killed |
| recycle (memory or script count, **Restart worker**, extension change), tray quit, update: asked to shut down, killed only if it does not exit | a job in flight is cancelled and ends first, so its sinks are removed; long-lived **document** sinks (measurement and owned-artifact witnesses) are not removed by a shutdown |
| the bridge dies: the job object kills the worker | **no** |
| **Esc Esc** | releases the input hold; the worker goes on |

So a dead **application** sink needs a kill while a job holding one runs: on 2024 today a verified read, or a hidden open while it shows
another document. In the owner's logs (2026-11-20 to 2026-12-27, counts only): 33 worker starts; 12 recorded ends, of which 4 were
kills, all for a passed deadline, and 8 clean exits; 3 recycles; no **Stop now**. Other starts ended with no record. **Nobody is told to
restart SolidWorks after a kill:** the call's error says a new worker is starting and restores SolidWorks.

## Removing a dead sink by its cookie

Tested once: a process advises, logs its cookie and is killed; another process calls `Unadvise(cookie)` on the application's
connection point; SolidWorks accepts it, and 12 close cycles run clean (without the removal: a crash at the first).

**It is only safe with care.** SolidWorks hands a freed cookie out again at once (removed 8, the next two `Advise` calls got 8). So
a recorded cookie may be used once, against the same SolidWorks process (PID and start time), by a worker that knows its predecessor
never removed it, and the record must be deleted afterwards. A second use would silently remove whoever advised next, another
add-in's sink included; the cookie says nothing about its owner. While the dead sink is still advised its cookie cannot be handed to
anyone else. Not tested: whether SolidWorks ever drops a dead sink by itself before being asked.

Against option 5: with no application sink on 2024 there is nothing to remove and no close during a read to crash. The cookie file
covers only the killed-worker case, not closes during a read.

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
done, and the sinks nothing read are gone. Option 5 is built (below).

### What the run records do not show

The session summaries are in `14-sw2024-mate-close-crash-evidence.jsonl`, one line per session with the arm in `source`. Six
sessions were discarded and are not in it (folder times of 2026-12-27; their lines were removed from the scratch files before the
arm was run again):

| Session | Case | Why discarded |
| --- | --- | --- |
| 08:48:43 | idle | the verified read was refused: the script passed `timeoutSeconds`, which `sw_run_snippet` does not take. The write and the checked edit ran, and 12 outside cycles were clean |
| 08:52:55 | reads | the same argument, all 12 reads refused |
| 09:02:41 | beside | the long query did not parse, so no read ran; 12 outside cycles clean |
| 10:49:36 | reads | every read of the closed assembly was refused (`scope.read-closed-target`). This is the run behind that statement above; later idle reads of the closed assembly were refused the same way |
| 10:51:57 | beside | the looping query described below |
| 11:29:13 | killed | the script failed ending the worker (`Stop-Process` on a process already gone), before any close |

- **The patched arm (0 of 18).** No record survives that the setting reached the worker: the file the patch wrote it to was deleted,
  and the receipts of the two arms do not differ. It is supported by the control arm of the same build and rounds (crashes) and by
  the fixed build (0 of 18).
- **The killed worker had document sinks.** This comes from the code (`UnrestrictedEvents` subscribes every document open at the
  job's start); no record of that run shows the sinks. The arm is one session of six cycles; its driver did not log its closes. The
  change records show each cycle's assembly and drawing, and only that cycle's, open at the write, so cycles 1 to 5 were closed;
  cycle 6 rests on timing.
- **The outside closes beside a verified read** took four tries. In the first two the read never ran (the query did not parse; then
  `System.DateTime` was not on the query allow list), so their 12 clean cycles say nothing about reads. In the third a looping
  query ran: the outside build got `RPC_E_SERVERFAULT` (SolidWorks did not crash; not investigated), the query passed its deadline
  and its worker was killed, and the run's SolidWorks was left open with one unsaved document, later closed without saving. The
  fourth, with back-to-back sleeping snippets, is the 2 of 2 above.

## Option 5: each application sink on 2024

Built on branch `fix-2024-read-sinks` (the table is the plan it was built from; SPEC/11 §4.1 is the contract). 2024 only; 2026 keeps today's sinks. Document and part sinks stay everywhere. "Samples" are the open-document list and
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

Measured cost on 2024: about 0.2 s on a read and 0.6 to 1.2 s on a read that borrows a window (table below).

### Live test of option 5

Commits `4f120f91` and `d9e05acd` (they differ only on the extension-read refusal path, in the live tooling and in tests: no
event sink, gate, attach or close code), each installed from a `git archive` with its install record checked. 2024, a mated
assembly and its drawing closed from outside 12 times a session while verified reads of another part run back to back; the arm
with the gate off (`readsnew`, below) alternated in the same holds:

| Build | Sessions crashed | Closes that fell inside a read |
| --- | --- | --- |
| `4f120f91` | 0 of 6 | 76 of 78 |
| `d9e05acd` | 0 of 2 | 26 of 26 |
| gate off, beside them | 6 of 8 (`sldasmu.dll+0x34741b`) | all |

The control is not certain: two of its sessions ran 12 cycles clean. Also: the worker killed during a verified read on
`d9e05acd`, then the assembly and drawing closed, 6 cycles, SolidWorks alive throughout. 2026 on `4f120f91`, the same closes
beside reads: 0 of 2 crashed. Changes made during a verified read (`s12-reads-flag-live-check.py --cases changes`, 42 rows a
build): every row has the same verdict and error code as on the old build `33a89700` on both years; on 2024 the rows where a
file is opened now also carry `inventoryChanged`.

Read times, median of 6, the two builds alternating in one SolidWorks, a CFD run active on the PC:

| 2024 | 16 documents, old → new | 50 documents, old → new |
| --- | --- | --- |
| trivial read | 3.38 → 3.60 s | 7.45 → 7.66 s |
| read with one window borrow | 7.29 → 7.87 s | 15.32 → 16.55 s |

2026, where nothing changes, run the same way: within 0.05 s (2.37 → 2.34, 5.40 → 5.42, 5.25 → 5.23, 10.93 → 10.82 s).

**Remaining limit, on 2024:** a file that someone else opens, saves and closes while a read runs goes unnoticed, and so does an
open a script or extension hides behind a computed name.

### Claims withdrawn: the gate was off in the build under test (2026-12-29)

For about five hours this work reported that the option 5 build still crashed. **It did not. The installed build had the 2024 gate
switched off.** To show that the unit tests catch the fault, `ApplicationSinkAllowed` was replaced by `return true` in the Windows
mirror folder and built there. The mirror was then restored by `rsync`, which keeps the source file's older time, so MSBuild took
the broken output as up to date, and the test instance `readsnew` was installed from that folder. Its `SwAgent.Host.dll` returns
`true` from the gate, so it advised application sinks as the old build does: the crashes were this spike's crash.

Withdrawn, do not use:

- "option 5 does not stop the crash" and "the new build crashes";
- every conclusion drawn from arms compared with `readsnew`: that document sinks, COM reads in flight, the reads'
  `CommandInProgress` flag, sampling, or the diagnostic driver caused or hid a second crash, and that a second cause exists;
- "the crashing build no longer reproduces" (those runs also had a quoting fault: the driver never started).

What still holds: `readsnew` crashed 8 of 8 and 4 of 4 sessions beside real option 5 builds that crashed 0 of 4 and 0 of 4 in the
same holds, which is one more control of this spike's finding. No other installed build was made after a deliberate break: the
instances of the Kit save fix and of the unrestricted write fix were installed before it, and their DLLs contain what they should.

Since then `tools/dev-install.ps1` builds into a fresh artifacts folder every time and writes `app/install-record.json` (commit and
assembly hashes), and the live check records it. A build broken on purpose is never made in a folder installs come from.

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
