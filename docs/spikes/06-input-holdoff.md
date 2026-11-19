# Spike 6 — Input hold-off

**Status: answered 2026-11-19, except the release key. The coordinator decided P6-1 to P6-6 the same day; the way out
(P6-2) is untested, and the re-run P6-7 is still to do.** Both mechanisms work on SolidWorks 2026. The worker's
invisible window over the frame and the worker's low-level hook each kept the user's mouse out of
the spike's SolidWorks for 30 s. Each left the user's other app alone, let SolidWorks' own message
box be answered, and vanished the moment the worker was killed, with input back at once. They
differ in two ways that matter. The window does not see keys at all, while the hook blocked keys
while SolidWorks had the focus. The window shows a "not allowed" cursor, while under the hook the
cursor stays normal and SolidWorks just looks frozen. The release key was never tried: the user's
keyboard has no Pause/Break key, and the user did not know what "Break" meant. A release key that
many keyboards cannot type is no way out, so Ctrl+Alt+Break is dropped. `CommandInProgress = true`
blocked nothing the user did.

## Answers

| Question | Answer |
|---|---|
| Does a worker-owned input-blocking window keep the user out of SolidWorks during act? | **Yes for the mouse, no for keys.** The window was layered at alpha 1, owned by the frame, never activated, and laid over the frame's visible bounds. It swallowed **34 clicks** in 30 s and was never activated (`activated: 0`, `foregroundWasThisWindow: 0`). The user: "during the hold off i cannot do anything on sw". The cursor over SolidWorks showed **"not allowed"** (the user, in part B: "the red bar as my cursor (red circlr or whatever)"; in part A's hook step: "Cursor did not change to the like no bar from the previous test"). **The window does not see keys, by design.** Keys reach SolidWorks whenever it has the focus. The hook step shows SolidWorks can get the focus during a hold-off: keys were aimed at the frame 2–3 s after its message box was answered (below; most likely the box handed activation back to the frame as it closed). Whether keys reached SolidWorks in the window step was not recorded. No wheel event reached the window (`wheelSwallowed: 0`); whether the user scrolled is not known. |
| ... or a low-level hook filtered to SolidWorks windows on its own message-loop thread? | **Yes, mouse and keys.** Mouse and keyboard hooks ran on the worker's hold-off thread, scope "frame". They blocked **73 mouse events** over the frame (presses and releases are counted separately), including middle-button orbit (`WM_MBUTTONDOWN/UP`, 519/520). They also blocked **2 keys** typed while the frame was foreground (`A`, `S`, at 20.6 s and 21.1 s, after the box had been answered). They passed 5 modifier or system key presses to it. The user: "i tried to click things in solidworks and i tried to orbit and pan nothing worked". **The cursor stayed normal.** Windows' `LowLevelHooksTimeout` on this machine is **200 ms**. The hooks stayed in for the whole 30 s: blocking went on until the end (`mouseBlocked` rose in the last second). |
| Does it leave other apps untouched? | **Yes for typing in both. For clicks: by construction for the window; on the user's word for the hook.** The user's other app was the **Claude Code terminal window** (not Notepad), placed **side by side** with SolidWorks on one monitor, as the instructions asked. Window step: "clicking and typing work seems fine … i dont think sw ever got hrought in front". The window covers only the frame's bounds, so clicks elsewhere never reach it. Hook step: "clicking and typing work as usual, focus.window infront never changed by itself". The hook passed **92** key events elsewhere (or key releases), which shows the typing. But a low-level mouse hook sees every click on the desktop, and in 30 s it passed **one click outside the frame** (`mousePassed: 2`, a press and its release): the box's OK. So the log shows no click in another app during the hook step, and clicking there under the mouse hook rests on the user's word (P6-7 h). The foreground window was the spike's terminal before and after every start. **Caveat (the user):** with the windows side by side, "i couldn't tell perfectly" whether anything changed in the z-order. |
| Does it let SolidWorks' own dialogs be answered? | **Yes, both; the box did not come to the front.** The spike raised a `SendMsgToUser2` box at 10.2 s. The user clicked OK on it during the hold-off both times (`answeredDuringHoldOff: true`, result 4, its OK button). Window: the box landed between the frame and the window, so it sat **under** the shield until the window's next 100 ms tick re-placed the window directly above the frame, below the box. This was its one z-order fix after its first placement (`zOrderFixes` 1 → 2 between 10 s and 11 s; no `SetWindowPos` failure). Hook: the click on OK passed (`mousePassed: 2`, between 17 s and 18 s), since the box is not the frame. **Seen from the user's foreground app**, the box did not come in front in the hook step ("it did not show in front of my other window"). In the window step they "couldnt tell exactly because i had the two side by side". |
| Does it vanish when the worker is killed? | **Yes, both, at once.** In each case the worker was killed **5.0 s** into a 60 s hold-off. Its exit was logged 54 ms (window) and 35 ms (hook) after the kill. The window no longer existed (`windowStillThere: false`), and the frame was enabled throughout. Window: "the moment the crash happened (i see the line appear here) my cursor came back and i can click things again". Hook: "mouse was normal but i could not put in any inputs, after the "crash" i could use solidowrks fully normal again" (the full answer, from the log). The part read dirty (`[part.SLDPRT *]`) at the hook kill, 52 s after the window kill, and had not at the window kill. That fits the user editing in between. |
| Hard-coded release key (Ctrl+Alt+Break) | **Not answered: never pressed, in either mechanism.** Windows registered both hot keys for the window (`hotKeysRefused: []`), and the hook counted `releaseKey: 0`. The user's keyboard is laptop-style with **no Pause/Break key**: "i dont know what the break button is referring to so i didnt rpess it". Both hold-offs ended on their own at 30 s: the window by the spike's `release` command at 30.04 s, the hook by its own timer (`maxDuration`) at 30.09 s. **That is itself the finding:** a release key that many keyboards lack is no way out. It is replaced (P6-2). |
| With `CommandInProgress = true` and nothing else, what does it block (§20 Q5)? | **Nothing.** The spike set it (read back true) and the user renamed a feature, sketched a line, rebuilt (Ctrl+B) and saved (Ctrl+S): "i notice nothing different everything seems to have been working". The save took: the part went from dirty to clean, with stamp 138 → 140 and features 35 → 36 (the sketch). **The user's edits left the flag true while its setter (the spike) lived:** it still read true after the user's steps, until the spike cleared it. **Set by a worker that was then killed:** it read true 2 s after the kill and the user noticed nothing ("i ran the previous steps, nothing feels different on solidworks"; the code asked no separate question here, so that step report is the answer). **It read false 33 s after the kill**, before the spike cleared it. It is not known when it went back, or why. |

## Decision

**Preferred outcome: input is held off during act (§8.4)**, by mechanisms owned by the worker.
Both proved the four things SPEC/00 asked, but neither is complete alone, so the product uses
parts of both (P6-1). The stamp-and-snapshot diff stays as the check behind the hold-off: for a
hold-off the user ended or that could not go on (P6-3), and for SolidWorks' own windows, which the
hold-off leaves live (P6-1, scope).

**Decided by the coordinator (2026-11-19):**
- **P6-1. The mechanism: adopted.** It is the window for the mouse plus a keyboard-only low-level
  hook for keys and the double Esc. Both run on one dedicated hold-off thread in the worker, with
  its own message loop, never the STA thread, which is busy running act. *Reason:* the window
  blocked the mouse as well as the hook did, and its "not allowed" cursor tells the user why. It
  also needs no system-wide mouse hook, and keys need a hook in any case. In more detail:
  - The window blocked the mouse as well as the hook did.
  - Its "not allowed" cursor told the user at once why SolidWorks ignored them. Under the hook,
    SolidWorks looked hung.
  - It puts no system-wide hook on the mouse. With a `WH_MOUSE_LL` hook, every mouse event in
    every app (moves included) waits on the worker's thread, for up to `LowLevelHooksTimeout`
    (200 ms here) if that thread stalls, and Windows then silently removes the hook.
  - The keyboard hook is needed anyway: for keys (the window's gap) and for the double Esc.

  **Scope.** The window covers the frame only, and the keyboard hook acts only while the frame is
  the foreground window. So SolidWorks' own top-level windows stay live: its dialogs (which must
  stay answerable, and Esc on one still closes it), and also its tool windows, such as an undocked
  FeatureManager, a floating PropertyManager and a dimension's Modify box. **That is a gap:** the
  user can edit through them during act. The stamp-and-snapshot diff catches such an edit
  afterwards and reports it as "changed during the job" (P6-7 g checks those windows). Key
  handling follows the spike: every key-down at the frame is blocked, while key releases,
  modifiers, Alt+Tab, Alt+Esc, Ctrl+Esc and the Windows key pass.

  **Alternative, not taken:** the hook alone, for mouse and keys, also proven. It has no z-order
  upkeep and shares no input state with SolidWorks' thread, but costs the system-wide mouse hook
  and a frozen-looking SolidWorks.

  **Risk to check (P6-7 e):** an owned window from another process shares input state with the
  frame's thread. A hold-off thread that stalls (rather than dies) might therefore stall
  SolidWorks' input. The kill case is proven harmless.
- **P6-2. The way out: Ctrl+Alt+Break is dropped.** It was never pressed: the user's keyboard has no
  Pause/Break key, and many laptop keyboards lack one too. The user has three ways out, all ending
  only the hold-off:
  1. **Click SolidWorks, then press Esc twice within about 0.5 s.** The first click the hold-off
     eats over SolidWorks brings the frame to the foreground. The hold-off thread calls
     `SetForegroundWindow` on the frame, which Windows allows because the worker received that
     input. From then on the keyboard hook blocks keys at the frame and sees the double Esc. Each
     Esc is swallowed, and two presses within about 0.5 s, with a release between them so a held
     key does not count, end the hold-off. The click step matters because the user usually starts
     from another app, and without it the frame might never get the focus.

     The window cannot see Esc Esc on its own: it never has the focus and does not see keys.
     `RegisterHotKey` can neither express a double press nor take a bare Esc without taking it
     from every app. A different hot key for the window was rejected: any chord is a key the user
     must know, and it would not close the window's key gap (the first answer above). So **keys
     need the hook in any case**, and the release key is part of it.
  2. **A "Stop" button on a tray notification shown while a hold-off is on.** The notification
     says: "click SolidWorks, then press Esc twice, or click Stop". Stop ends the hold-off only,
     unlike the tray's **Stop now**, which interrupts the change (§12.9, §12.10).
  3. **The automatic end** (P6-4).

  None of the three has been tried. The re-run (P6-7) checks them.
- **P6-3. Ending the hold-off ends the hold-off, not the change: adopted.** *Reason:* cancelling is
  already §12.9's `sw_cancel` and **Stop now**, and the diff reports whatever the user does
  afterwards. In detail:
  - Act carries on. Anything the user changes from then on is caught by the stamp-and-snapshot
    diff (§8.4) and reported as "changed during the job".
  - The report says how the hold-off ended: act ended, the user's Esc Esc, Stop, or the worker's
    death. It also says if the hold-off could not be put on (window or hook refused), in which case
    act runs without it in the same way.
- **P6-4. The automatic end, with no fixed cap: adopted as amended.** *Reason:* act's own deadline
  already bounds it, and a 60 s cap would leave most long acts unprotected for most of their run.
  - The hold-off lasts the whole act, and ends when act ends: success, failure or `user_busy`.
  - It is bounded by act's own deadline: a snippet's 10 min by default, a script's 30 min if
    `script.json` gives none (§10.2). Past that deadline the worker is killed, and the hold-off
    dies with it (proven for both mechanisms).
  - Esc Esc and Stop end it sooner.

  The notification shows the time left to act's deadline.
- **P6-5. The release path never goes through the STA: adopted.** *Reason:* the STA thread is
  inside act's code and cannot take a message until act returns. The path:
  - The bridge sends `holdoff.end` over the bridge ↔ worker pipe (§4.1).
  - The worker's pipe thread hands it straight to the hold-off thread, as `cancel` is handled off
    the STA thread.
  - The worker reports `holdoff.state {on | off, reason, secondsLeft}` back over the same pipe,
    which drives the tray notification.

  The hold-off thread does no I/O and no COM while hooked, as in the spike.
- **P6-6. `CommandInProgress` stays a performance hint, with its journal reset: adopted.** It is
  set by `Kit.Batch` (§11.3) and reset by the journal (§7.5). *Reason:* it blocks nothing the user
  does (§20 Q5, answered). A killed client's flag cleared itself within 33 s in this run. The reset
  costs one call, covers that gap and the "may skip rebuilds" side, and the cause of the clearing
  is not known.

**Still open:**
- **P6-7. A short re-run (needs the user), before Phase E2 is specced** (E2 needs spikes 2–6, §19):
  - (a) **The way out**, on a keyboard without Pause/Break:
    - **From another app's focus: click SolidWorks, then Esc Esc.** Does the click bring the frame
      to the foreground, and does the double Esc then end the hold-off?
    - A single Esc, a held Esc and two Esc 1 s apart do not end it.
    - Esc on a SolidWorks dialog still answers the dialog.
    - The tray Stop works.
  - (b) The window and the keyboard hook together. With the window alone, keys typed into
    SolidWorks after its own dialog closes and after a taskbar click, to confirm the gap.
  - (c) A layout where z-order can be judged: SolidWorks maximised, the other app overlapping it,
    and the box raised while the user is in the other app (is it seen at all?).
  - (d) The wheel over SolidWorks under each mechanism.
  - (e) A hold-off thread suspended for 5 s (not killed): does SolidWorks' input stall (owned
    window), or the desktop's mouse (mouse hook), and does Windows remove the hook?
  - (f) `CommandInProgress` read every second after the setter's kill, with the user idle, to time
    the clearing and tell SolidWorks' own reset from a user action.
  - (g) An undocked FeatureManager and a floating PropertyManager during a hold-off: confirm they
    stay live (the gap in P6-1's scope), and that the diff reports an edit made through them.
  - (h) Clicking in another app under the mouse hook. In this run's hook step the log shows no
    such click (below), so it rests on the user's word.

`DESIGN.md` edits made (2026-11-19):
- **§4.1** (bridge ↔ worker contract): `holdoff.end` and `holdoff.state`, served off the STA thread.
- **§8.4** (the interactive user):
  - the hold-off is chosen, with P6-1 to P6-6 as decided;
  - the click-then-Esc-Esc way out, and the notification text;
  - SolidWorks' tool windows staying live, listed under "What the precheck cannot see";
  - the stamp-and-snapshot diff as the check behind it;
  - `CommandInProgress` verified;
  - the "if spike 6 takes the fallback" branches rewritten.
- **§7.5** (journal): the hold-off entry needs no replay; both mechanisms end with the worker.
- **§12.3** (Act, document profile): the act order with the hold-off, and the no-hold-off path for a
  released or refused hold-off.
- **§19**: spike 6's row, the re-run P6-7, and the Phase E2 acceptance line. **§20**: question 3
  (spike 6 outcome) and question 5 (`CommandInProgress` answered).
- **SPEC/00** spike 6: the finding, the dropped release key, and the re-run.

## Evidence

- SolidWorks **2026 SP0, revision 34.0.0** (Design Premium for Students, Academic Use Only), 2024
  interop. The spike started its own SolidWorks minimised, built fresh fixtures, restarted it fresh
  for the user's steps, opened `part.SLDPRT` visible, and closed it at the end
  (`run.solidWorksLeftRunning: []`). The hold-offs only ever covered that instance (PID 53264). No
  user file or session was touched.
- **2026-11-19**, local 00:30–00:48 (UTC 05:30:41–05:48:56). **The user did every manual step**, at
  the spike's SolidWorks and their own other app, with the coordinator relaying the instructions.
  The user's answers are the `user.answer` `answer` and `user.stepDone` `report` fields.
- Run: `C:\SwAgentSpikes\runs\20261119-003041-spike06\` (`spike06.jsonl`, with the worker's
  lines tagged `worker:<role>#<pid>`, and `spike06-summary.json`), `outcome: completed`. Spike code:
  `spikes/Spike06.HoldOff` (the run) and `spikes/Spike06.Worker` (the hold-off: `BlockingWindow.cs`,
  `InputHook.cs`). Mechanisms `window` and `hook`, 30 s each in part A (box at 10 s), 60 s asked
  and killed at 5 s in part B. The worker was per-monitor DPI aware (`dpiAware: true`).
- **Layout.** In part A, SolidWorks' frame had visible bounds of x 1171, width 2269, height 1392. The
  Claude Code terminal was beside it on the same monitor, and the spike's terminal (the foreground
  window at every start) was also open. In part B, the frame filled the monitor (0, 0, 3440 × 1392).
- **The JSON below is condensed** from the log: fields trimmed or renamed, times shortened to UTC
  time of day, values unchanged.
- **Only the first 20 events of each kind are sampled**, so the window's 20 samples are all left
  presses (513), and the hook's samples show left, middle (orbit) and key presses. The counts cover
  everything.

Part A (`cmd.done` and `holdOff.ended`, condensed):

```json
{"src":"worker:A-window#84824","t":"05:37:19.327","mechanism":"window","seconds":30,"details":{"owner":3556592,"bounds":{"left":1171,"top":0,"width":2269,"height":1392}},"hotKeysRefused":[],"releaseKeys":{"ctrlAltBreak":true,"ctrlAltPause":true},"foregroundBefore":"SW-Agent spike 6 - type your answers here","foregroundAfter":"SW-Agent spike 6 - type your answers here"}
{"src":"worker:A-window#84824","t":"05:37:49.351","ev":"holdOff.ended","reason":"command","seconds":30.04,"removed":true,"stats":{"clicksSwallowed":34,"wheelSwallowed":0,"activated":0,"foregroundWasThisWindow":0,"zOrderFixes":2,"moves":1,"hiddenWithFrame":0,"setWindowPosFailures":0}}
{"src":"worker:A-hook#95132","t":"05:43:01.486","mechanism":"hook","seconds":30,"details":{"scope":"frame","lowLevelHooksTimeoutMs":200},"hotKeysRefused":[],"releaseKeys":{"ctrlAltBreak":true,"ctrlAltPause":true}}
{"src":"worker:A-hook#95132","t":"05:43:31.575","ev":"holdOff.ended","reason":"maxDuration","seconds":30.09,"removed":true,"stats":{"mouseBlocked":73,"mousePassed":2,"keysBlocked":2,"keysPassedToTarget":5,"keysPassedElsewhereOrUp":92,"releaseKey":0}}
```

The box: raised 05:37:29.49 (window, 10.16 s in) and 05:43:11.66 (hook, 10.17 s in), `answeredDuringHoldOff: true`,
`result: 4` both times. Per-second ticks, window: `zOrderFixes` 1 from 1 s, 2 from 11 s; clicks at 1.5–4.7 s (15),
16.3–19 s and up to 26 s (34 in all). Hook: `mousePassed` 0 → 2 between 17 s and 18 s; blocked keys:

```json
{"t":20.55,"blocked":"key","vk":65,"ctrl":false,"alt":false}
{"t":21.05,"blocked":"key","vk":83,"ctrl":false,"alt":false}
```

Part B (`B.afterKill` with `child.exited`'s time as `exitLogged` and the last tick's count, condensed):

```json
{"mechanism":"window","holdOffStarted":"05:45:06.980","holdOffActiveAtKill":true,"windowExistedAtKill":true,"killedAt":"05:45:11.991","exitLogged":"05:45:12.045","exited":true,"windowStillThere":false,"frame":{"enabled":true,"title":"… - [part.SLDPRT]"},"foreground":"SW-Agent spike 6 - type your answers here","clicksSwallowedBeforeKill":15}
{"mechanism":"hook","holdOffStarted":"05:45:59.148","holdOffActiveAtKill":true,"killedAt":"05:46:04.161","exitLogged":"05:46:04.196","exited":true,"frame":{"enabled":true,"title":"… - [part.SLDPRT *]"},"foreground":"SW-Agent spike 6 - type your answers here","mouseBlockedBeforeKill":30}
```

Part C (`C.alone`, `C.workerKilled`, condensed):

```json
{"C1":{"before":{"commandInProgress":false,"updateStamp":138,"featureCount":35,"dirty":true},"readBackAfterSet":true,"afterUser":{"commandInProgress":true,"updateStamp":140,"featureCount":36,"dirty":false},"afterClear":{"commandInProgress":false}}}
{"C2":{"setByWorker":{"before":false,"set":true,"readBack":true,"t":"05:48:11.743"},"parentReadWhileWorkerAlive":true,"killedAt":"05:48:11.747","workerExited":true,"afterKill (+2 s)":{"commandInProgress":true,"updateStamp":140,"featureCount":36},"afterUser (05:48:44.41, before the spike's clear)":{"commandInProgress":false,"updateStamp":142,"featureCount":37}}}
```

The user's answers (`user.answer`, `user.stepDone`):

```json
{"what":"A-window-solidworks","answer":"ok during the hold off i cannot do anything on sw, the pop up showed up even while i was in the other app (but i have them side by side on the monitor both are visible), i didnt press crtl alt break because i have no idea what the break button is supposed to mean"}
{"what":"A-window-other-app","answer":"yes clicking and typing work seems fine. Again i had them side by side so i couldn't tell perfectly but i dont think sw ever got hrought in front"}
{"what":"A-window-box","answer":"i clicked okay, i couldnt tell exactly because i had the two side by side"}
{"what":"A-window-release-key","answer":"i dont know what the break button is referring to so i didnt rpess it"}
{"what":"A-hook-solidworks","answer":"yeah i tried to click things in solidworks and i tried to orbit and pan nothing worked. Cursor did not change to the like no bar from the previous test it still looks like a normal cursor"}
{"what":"A-hook-other-app","answer":"yes clicking and typing work as usual, focus.window infront never changed by itself"}
{"what":"A-hook-box","answer":"yes i could click ok, but it did not show in front of my other window"}
{"what":"A-hook-release-key","answer":"i have no idea what the break button is so i didnt press it"}
{"what":"B-window-after-kill","answer":"so initially i was blocked from any inputs and it showed the red bar as my cursor (red circlr or whatever), then the moment the crash happened (i see the line appear here) my cursor came back and i can click things again"}
{"what":"B-hook-after-kill","answer":"yeah so mouse was normal but i could not put in any inputs, after the \"crash\" i could use solidowrks fully normal again"}
{"what":"C1-try","report":"nothing particular that feels different than normally using solidworks"}
{"what":"C1-what-blocked","answer":"i mean like i notice nothing different everything seems to have been working"}
{"what":"C2-try","report":"i ran the previous steps, nothing feels different on solidworks"}
```

## Surprises (for SW-Macro-Database gotchas)

1. **Ctrl+Alt+Break cannot be typed on many keyboards.** Laptop-style keyboards often have no
   Pause/Break key, and a user may not know what "Break" is. Never make a user's way out depend on
   it.
2. **`ISldWorks.CommandInProgress = true` blocks nothing the user does:** clicks, a rename, a
   sketch, Ctrl+B and Ctrl+S all worked. **Set by a client that is then killed, it went back to
   false within 33 s**, but still read true 2 s after the kill, while the user's edits had left it
   true as long as its setter lived. It is one flag for the whole
   session: the spike read the worker's `true` from another client.
3. **A `SendMsgToUser2` box raised while SolidWorks is not the foreground app does not come to the
   front.** Windows' foreground rules keep it behind the user's app, so a user working elsewhere may
   not notice it.
4. **A window owned by SolidWorks' frame from another process works as an input shield**: never
   activated (`WM_MOUSEACTIVATE` → `MA_NOACTIVATEANDEAT`), with its own cursor over SolidWorks,
   and it disappears with its process. But **a new SolidWorks dialog can open under it**: the box
   landed between the frame and the shield, and stayed covered until the shield's next 100 ms tick
   moved the shield below it. The shield does not stop keys.
5. **SolidWorks' frame can become the foreground window in the middle of a hold-off.** In the hook
   step, keys were aimed at the frame 2–3 s after the user clicked OK on the box, while every click
   on the frame had been blocked. Most likely, activation went back to the box's owner when the box
   closed. The spike did not log the foreground window at that moment, so a taskbar click or
   Alt+Tab cannot be ruled out. Either way, a shield that stops only the mouse lets keys in from
   then on.
