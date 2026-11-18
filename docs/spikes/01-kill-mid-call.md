# Spike 1 — Kill mid-call

**Status: finished 2026-11-18.** Outcome for the held reference: the first of SPEC/00's three,
**"closes within about a minute"**; in fact a new client closed everything on its first try,
0.2 s after the kill. The heartbeat signal is proven, so §7.3's refinement becomes the rule.

## Answers

| Question | Answer |
|---|---|
| What SolidWorks does when its COM client is killed during a call | **It runs the call to completion and carries on.** In all 9 counted kills (`OpenDoc6` hidden, `OpenDoc6` visible, `ForceRebuild3`, each killed at 10%, 50% and 90% of T) the document ended as the whole call leaves it, and SolidWorks never exited. Kill time plus time to answer equals T plus 18–184 ms every time (open visible: killed 2.7 s into a 26.8 s open, answered 24.2 s later). |
| How soon it answers a new client | **As soon as the dead client's call ends, not before:** 177–322 ms after the kill for the hidden open (T = 337 ms), 2.8–24.2 s for the visible open (T = 26.8 s), 0.5–3.0 s for the rebuild (T = 3.1 s). Even binding the Running Object Table moniker waits for it (the probe's `attach.monikerBound` came 24.1 s after the 10% kill of the visible open). |
| Whether the document ends open, visible or hidden; `DocumentVisible` | **Open, in the state the call leaves.** Hidden open killed: the document stays loaded **invisible**, and `DocumentVisible` stays **false for all three types** (the killed client had turned it off). Visible open killed: open and visible. Rebuild killed: open, rebuilt and dirty. |
| Can a new client close a document the dead client still referenced, and how soon | **Yes, at once.** `QuitDoc` on the assembly closed it and its three components on the **first attempt, 0.20–0.21 s after the kill**, both when the client was killed holding its `ModelDoc2` and five `Feature` pointers and when it released them first. It also closed them while the holder was **still alive** (control, 0.027 s): a client's references do not keep a document open in 2026. The 15-minute retry loop was never needed. |
| Does a message posted every second make `MessagePending` fire while a call is blocked behind a dialog | **Yes, reliably:** 60 calls in 60 s (0.999/s) behind a `SendMsgToUser2` box, with the message posted to a window **or** to the thread alike; **0** with nothing posted; `RetryRejectedCall` 0 in every run. Posts made while no outgoing call is in progress are consumed by the pump and never reach `MessagePending` (idle control: 3 posts, 0 calls), so it marks "inside a COM call" and nothing else. |
| Step 5: kill behind a dialog | **The dialog stays** (up 1 s, 5 s after the kill and until the harness dismissed it, 15.3 s after it was raised). **SolidWorks still answers a new client while it is up** (attach 18 ms, `RevisionNumber` 2.3 ms) and after it is dismissed (0.4 ms). |

The same numbers came out of two full runs (140115, 150151), steps 1–3 of run 130147 (its step 4
was cancelled) and the step 4–5 run 135640;
see Evidence.

## Decision

**Outcome 1 of SPEC/00: §7.4's order stands; replay retries for about a minute.** Replay's own
60 s deadline (§7.4 step 4) is that minute: a close that fails is retried within it, and only if it
still fails does the outcome become `left_open`. Nothing found here needs the "N minutes" or the
"never closes" branch.

**§7.3's refinement is allowed and becomes the rule:** a deadline is suspended only while the worker
has been in the same outgoing COM call for at least 2 s (as `inComCallSince` reports it); a looping
job is killed even while a dialog is up. "Suspend every deadline while a dialog is up" is no longer
the rule.

`DESIGN.md` edits made with this finding:
- **§4.1** (`heartbeat` row): the signal is proven, with the numbers; posted to a message-only
  window (P1-1).
- **§7.3:** the refinement is the rule; the old rule is removed; what a worker that dies behind a
  dialog leaves.
- **§7.4** step 3 (the call runs to completion; busy calls block other clients, a dialog does not;
  `waiting` sent before the bind; replay holds while a dialog is up),
  step 4 (closes retried within replay's 60 s). Step 2 is unchanged (P1-2).
- **§7.5:** the `hiddenOpen` and `DocumentVisible` entries are confirmed as exactly what a kill
  inside a hidden open leaves.
- **§19** Phase 0 (status of each finding), Phase A (spike 1's outcome; acceptance), Phase B
  (acceptance: the signal is proven).
- **§20** question 3.
- `SPEC/01`: the gate paragraph (spike 1 is finished, outcome stated) and §6's replay retry window.

`KillGate.Spike1Settled` stays `false` in code; with `DESIGN.md` now stating the outcome, the
gate's condition is met, and enabling it is a separate change the coordinator schedules.

**Decided by the coordinator (2026-11-18):**
- **P1-1. Heartbeat target: adopted.** The heartbeat is posted to a message-only window owned by
  the STA thread, not with `PostThreadMessage` (§4.1); Phase B implements it. Reason: both reached
  `MessagePending` here (60/60 each), but only a window message survives the STA thread entering a
  modal loop.
- **P1-2. Kill behind a dialog: adopted, §7.4 step 2 unchanged** (wait for the dialog to close,
  then kill). Reason: killing first would work for SolidWorks (it keeps answering, the box stays),
  but the box would then answer nobody while the user's answer still takes effect (GOTCHAS §22).
- **Replay holds while a dialog is up: decided** (D§7.4 step 3, Phase A). Replay waits while any
  dialog owned by the target SolidWorks' frame is up (a cheap Win32 check). Reason: step 5 shows
  SolidWorks blocks other clients only during busy calls (open, rebuild), not while a dialog holds
  the dead call, so an answered probe does not mean replay is safe.
- **`recovery {stage: waiting}` before the ROT bind: decided** (SPEC/01 §5.4), sent only by a worker
  whose predecessor was killed (a deadline kill, **Stop now**) or crashed while running a job or a
  replay, or that finds journal entries matching a ROT entry's PID and process start time (read
  without binding); a kill for a failed start does not count. Any other start that finds SolidWorks
  not answering uses the normal start timeout and says "SolidWorks is not answering". Reason: the
  bind itself waited 24.1 s for the dead call, and that wait must count as recovery waiting, not
  against the start timeout.
- Both are part of the gate-enabling change listed in SPEC/01's gate paragraph, with the WSL
  refusal (spike 8), before `KillGate` is switched on. (Landed 2026-11-18: `KillGate.Spike1Settled`
  is `true`; see SPEC/01's gate paragraph.)

**Limits of the evidence:**
- The held `Feature` pointers were the first five tree nodes (Comments, Favorites, History,
  Selection Sets, Sensors folders), not geometric features. The `ModelDoc2` was held too, and the
  close succeeded even with the holder alive, so this does not change the outcome.
- Whether replay's heavier calls (`QuitDoc`, setting `DocumentVisible`) run while a dead
  client's box is still up was not measured; only `RevisionNumber` was. Replay therefore holds
  while any dialog owned by SolidWorks' frame is up (decided above), so it never needs them to.
- One heavy part (6,241 pattern instances), one assembly; SolidWorks 2026 only.

## Evidence

- SolidWorks **2026 SP0, revision 34.0.0** ("SOLIDWORKS Design Premium for Students 2026 SP0.0 -
  Academic Use Only"), `C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (3)\`.
- **2026-11-18**, automatic run by the coordinator with the user's consent, no manual steps. Each
  run started its own SolidWorks (no other was running: `"preflight","running":[]`) and closed it
  at the end (`"run.solidWorksLeftRunning","pids":[]`).
- Run used: `C:\SwAgentSpikes\runs\20261118-150151-spike01\` (`spike01.jsonl`,
  `spike01-summary.json`), steps 1–5, outcome `completed`. Corroborating:
  `20261118-140115-spike01` (full, same results), `20261118-135640-spike01` (steps 4–5, same),
  `20261118-130147-spike01` (steps 1–3 the same; step 4 cancelled), `20261118-134419-spike01`
  (cancelled before any result).
- Spike code: `spikes/Spike01.KillMidCall`, `spikes/Spike01.Worker`, `spikes/Common`.

Excerpts (from `spike01-summary.json` and `spike01.jsonl`; fields trimmed, values unchanged):

Step 1, calibration (medians of 10; heavy part `heavy-79x79.SLDPRT`):

```json
{"ev":"summary.step1","tMs":{"open-hidden":337.4,"open-visible":26755.1,"rebuild":3110.4},"heavyInstances":6241,"revision":"34.0.0"}
```

Step 2, the nine counted kills:

```json
{"t":"2026-11-18T20:10:00.9942644Z","ev":"step2.trial","call":"open-hidden","fraction":0.1,"killAfterEnteredMs":34,"counted":true,"returnedBeforeKill":null,"probe":{"answered":true,"solidWorksExited":false,"firstRevisionAnswerMsAfterKill":321.6},"documentAfter":{"open":true,"visible":false,"documentVisible":{"part":false,"assembly":false,"drawing":false}}}
{"t":"2026-11-18T20:10:01.6067430Z","ev":"step2.trial","call":"open-hidden","fraction":0.5,"killAfterEnteredMs":168.7,"counted":true,"returnedBeforeKill":null,"probe":{"answered":true,"solidWorksExited":false,"firstRevisionAnswerMsAfterKill":199.4},"documentAfter":{"open":true,"visible":false,"documentVisible":{"part":false,"assembly":false,"drawing":false}}}
{"t":"2026-11-18T20:10:02.3395963Z","ev":"step2.trial","call":"open-hidden","fraction":0.9,"killAfterEnteredMs":303.6,"counted":true,"returnedBeforeKill":null,"probe":{"answered":true,"solidWorksExited":false,"firstRevisionAnswerMsAfterKill":176.7},"documentAfter":{"open":true,"visible":false,"documentVisible":{"part":false,"assembly":false,"drawing":false}}}
{"t":"2026-11-18T20:10:30.1163669Z","ev":"step2.trial","call":"open-visible","fraction":0.1,"killAfterEnteredMs":2675.5,"counted":true,"returnedBeforeKill":null,"probe":{"answered":true,"solidWorksExited":false,"firstRevisionAnswerMsAfterKill":24195.5},"documentAfter":{"open":true,"visible":true,"documentVisible":{"part":true,"assembly":true,"drawing":true}}}
{"t":"2026-11-18T20:10:57.8175522Z","ev":"step2.trial","call":"open-visible","fraction":0.5,"killAfterEnteredMs":13377.6,"counted":true,"returnedBeforeKill":null,"probe":{"answered":true,"solidWorksExited":false,"firstRevisionAnswerMsAfterKill":13483.3},"documentAfter":{"open":true,"visible":true,"documentVisible":{"part":true,"assembly":true,"drawing":true}}}
{"t":"2026-11-18T20:11:25.5944612Z","ev":"step2.trial","call":"open-visible","fraction":0.9,"killAfterEnteredMs":24079.6,"counted":true,"returnedBeforeKill":null,"probe":{"answered":true,"solidWorksExited":false,"firstRevisionAnswerMsAfterKill":2844.7},"documentAfter":{"open":true,"visible":true,"documentVisible":{"part":true,"assembly":true,"drawing":true}}}
{"t":"2026-11-18T20:11:56.7635625Z","ev":"step2.trial","call":"rebuild","fraction":0.1,"killAfterEnteredMs":311,"counted":true,"returnedBeforeKill":null,"probe":{"answered":true,"solidWorksExited":false,"firstRevisionAnswerMsAfterKill":2977.9},"documentAfter":{"open":true,"visible":true,"documentVisible":{"part":true,"assembly":true,"drawing":true}}}
{"t":"2026-11-18T20:12:27.9885940Z","ev":"step2.trial","call":"rebuild","fraction":0.5,"killAfterEnteredMs":1555.2,"counted":true,"returnedBeforeKill":null,"probe":{"answered":true,"solidWorksExited":false,"firstRevisionAnswerMsAfterKill":1726.6},"documentAfter":{"open":true,"visible":true,"documentVisible":{"part":true,"assembly":true,"drawing":true}}}
{"t":"2026-11-18T20:12:59.2295760Z","ev":"step2.trial","call":"rebuild","fraction":0.9,"killAfterEnteredMs":2799.3,"counted":true,"returnedBeforeKill":null,"probe":{"answered":true,"solidWorksExited":false,"firstRevisionAnswerMsAfterKill":495},"documentAfter":{"open":true,"visible":true,"documentVisible":{"part":true,"assembly":true,"drawing":true}}}
```

| Call (T) | Killed after | SolidWorks answered after the kill | Kill + answer |
|---|---|---|---|
| open hidden (337 ms) | 34 / 169 / 304 ms | 322 / 199 / 177 ms | 356 / 368 / 481 ms |
| open visible (26.8 s) | 2.7 / 13.4 / 24.1 s | 24.2 / 13.5 / 2.8 s | 26.9 / 26.9 / 26.9 s |
| rebuild (3.1 s) | 0.31 / 1.56 / 2.80 s | 2.98 / 1.73 / 0.50 s | 3.29 / 3.28 / 3.29 s |

Run 140115 (full) answered 176–249 ms / 3.7–25.5 s / 0.5–3.2 s; run 130147 (steps 1–3 only)
171–322 ms / 2.7–23.3 s / 0.5–2.9 s, every kill counted, every document left as above.

Step 3, held reference (fixture assembly opened hidden by the child, with its three components):

```json
{"ev":"step3.trial","variant":"control-live-holder","close":{"stillOpen":[],"refused":[],"seconds":0.027}}
{"ev":"step3.trial","variant":"killed-holding","killedAt":"2026-11-18T20:13:00.1530113Z","close":{"stillOpen":[],"refused":[],"seconds":0.026},"closedSecondsAfterKill":{"assembly.SLDASM":0.206,"part.SLDPRT":0.207,"part-b.SLDPRT":0.207,"in-context.SLDPRT":0.207}}
{"ev":"step3.trial","variant":"killed-after-release","killedAt":"2026-11-18T20:13:00.7415401Z","released":{"pointers":6},"close":{"stillOpen":[],"refused":[],"seconds":0.024},"closedSecondsAfterKill":{"assembly.SLDASM":0.197,"part.SLDPRT":0.199,"part-b.SLDPRT":0.199,"in-context.SLDPRT":0.199}}
{"t":"2026-11-18T20:13:00.3611142Z","src":"worker:closer#92344","ev":"close.round","round":1,"results":[{"title":"assembly.SLDASM","wasOpen":true,"closedNow":true,"error":null},{"title":"part.SLDPRT","wasOpen":false,"closedNow":false,"error":null},{"title":"part-b.SLDPRT","wasOpen":false,"closedNow":false,"error":null},{"title":"in-context.SLDPRT","wasOpen":false,"closedNow":false,"error":null}]}
```

(`QuitDoc` on the assembly took its components with it: they were already gone when their turn
came. Run 140115: 0.187–0.193 s after the kill; run 130147: 0.203–0.206 s.)

Step 4, 60 s behind a `SendMsgToUser2` box:

```json
{"heartbeat":"Window","seconds":60.08,"heartbeatsPosted":61,"messagePending":60,"retryRejectedCall":0,"messagePendingPerSecond":0.999,"idleControl":{"posted":3,"messagePending":0},"dialog":{"taskDialog":true,"ownedByFrame":true,"markerIn":"ui-automation"}}
{"heartbeat":"Thread","seconds":60.08,"heartbeatsPosted":61,"messagePending":60,"retryRejectedCall":0,"messagePendingPerSecond":0.999,"idleControl":{"posted":3,"messagePending":0},"dialog":{"taskDialog":true,"ownedByFrame":true,"markerIn":"ui-automation"}}
{"heartbeat":"None","seconds":60.06,"heartbeatsPosted":0,"messagePending":0,"retryRejectedCall":0,"messagePendingPerSecond":0,"idleControl":null,"dialog":{"taskDialog":true,"ownedByFrame":true,"markerIn":"ui-automation"}}
{"t":"2026-11-18T20:13:05.1359728Z","src":"worker:dialog#90144","ev":"filter.messagePending","tickCount":1000,"pendingType":"PENDINGTYPE_TOPLEVEL","heartbeat":"seq 5 via messagePending-window-message in call","rx":"2026-11-18T20:13:05.1368974Z"}
{"t":"2026-11-18T20:13:06.1463369Z","src":"worker:dialog#90144","ev":"filter.messagePending","tickCount":2016,"pendingType":"PENDINGTYPE_TOPLEVEL","heartbeat":"seq 6 via messagePending-window-message in call","rx":"2026-11-18T20:13:06.1464021Z"}
```

(Runs 140115 and 135640: Window 60, Thread 60, None 0, `RetryRejectedCall` 0 in all.)

Step 5, child killed 10 s after raising the box:

```json
{"killedAt":"2026-11-18T20:16:17.8712804Z","dialogUp1sAfterKill":true,"dialogUp5sAfterKill":true,"dialogUpBeforeDismiss":true,"newClientAttach":{"t":"2026-11-18T20:16:23.0806900Z","ms":18},"attachedBeforeDismiss":true,"probeSentBeforeDismiss":{"firstAnswer":"2026-11-18T20:16:23.0936527Z","attempts":1,"answered":1,"seconds":0.0022692},"dismissedAt":"2026-11-18T20:16:23.2068606Z","probeAfterDismiss":{"firstAnswer":"2026-11-18T20:16:23.2078554Z","attempts":1,"answered":1,"seconds":0.0004058},"solidWorksExited":false}
```

## Surprises (for SW-Macro-Database gotchas)

1. **Killing an out-of-process client does not cancel its call.** SolidWorks finishes it; a hidden
   open killed half-way leaves the document loaded invisible and `DocumentVisible` off for every
   type, with no client left to restore either.
2. **A long call blocks even the Running Object Table bind.** A new client's `GetObject`/moniker
   bind waited 24.1 s for the dead client's open to finish; attach code needs no short timeout of
   its own, or it reports "not running" for a busy SolidWorks.
3. **Held COM pointers do not stop `QuitDoc`** (2026). A document closed at once although another
   live client still held its `ModelDoc2` and `Feature` objects, contrary to the note in SW File
   Manager's `HiddenDoc.cs`. `QuitDoc` on an assembly opened hidden also closes the components
   the open dragged in.
4. **2026's `SendMsgToUser2` box is a task dialog:** `#32770` titled "SOLIDWORKS Design" whose
   text is drawn by a `DirectUIHWND`; no control carries the text (UI Automation reads it), and
   OK is pressed with `TDM_CLICK_BUTTON(IDOK)`, not `WM_COMMAND`.
5. **A box raised for a client that has died stays up**, and SolidWorks keeps serving other
   clients meanwhile; answering it later returns to nobody.
6. **`MessagePending` is called once per posted message while an outgoing call waits**
   (`PENDINGTYPE_TOPLEVEL`, `tickCount` = time in the call), and never outside a call: a cheap,
   reliable "am I inside a COM call" signal.
7. **Start-up:** `SW_SHOWMINNOACTIVE` leaves the frame iconic but SolidWorks still takes the
   foreground with an untitled window during start-up (`"tookForeground":true` in every start),
   and `StartupProcessCompleted` answers false for a while after the moniker appears
   (`"startupPendingSeen":true`): wait for it before using the instance.
8. Opening the fixture assembly hidden marks it and its in-context part dirty at once; `QuitDoc`
   closed them without a prompt.
