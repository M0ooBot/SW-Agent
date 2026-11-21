# Spike 6 — Input hold-off

The opt-in Host trials on SOLIDWORKS 2026 SP0 verified a floating PropertyManager edit,
both tray actions, the five-second input-thread stall, and keyboard focus after a taskbar click
or modal dismissal. A maximized-window trial also measured the SOLIDWORKS dialog's position
while the operator typed in another app. Registered-client trials covered release, Stop,
and a write deadline. A visible idle floating PropertyManager still needs measurement.
[Host trials](#2026-11-20-host-owned-hold-off) · [Modal focus trial](#maximized-frame-and-overlapping-foreground-witness)

**Original findings from 2026-11-19. The coordinator decided P6-1 to P6-6 the same day. The re-run
P6-7 (the same night: part D twice, then part E) tested the way out (P6-2). A click on SolidWorks brought it to the
front, and Esc Esc then ended the hold-off. A single, a held, a slow (2 s) and a 0.72 s pair of Esc did not. Esc on
SolidWorks' own box closed the box and left the hold-off on. The wheel is swallowed. A floating CommandManager stayed
live under the hold-off. Still open: Stop, z-order, a stalled hold-off thread, the `CommandInProgress` clearing and a
floating PropertyManager (below).** Both mechanisms work on SolidWorks 2026. The worker's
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
| Does it leave other apps untouched? | **Yes for typing in both. For clicks: by construction for the window; on the user's word for the hook here, and in the log in part D.** The user's other app was the **Claude Code terminal window** (not Notepad), placed **side by side** with SolidWorks on one monitor, as the instructions asked. Window step: "clicking and typing work seems fine … i dont think sw ever got hrought in front". The window covers only the frame's bounds, so clicks elsewhere never reach it. Hook step: "clicking and typing work as usual, focus.window infront never changed by itself". The hook passed **92** key events elsewhere (or key releases), which shows the typing. But a low-level mouse hook sees every click on the desktop, and in 30 s it passed **one click outside the frame** (`mousePassed: 2`, a press and its release): the box's OK. So the log shows no click in another app during the hook step, and clicking there under the mouse hook rested on the user's word (P6-7 h). Part D's hook step logged it: **67** mouse events other than moves (button presses and releases, and any wheel) passed outside the frame (P6-7 h, answered below). The foreground window was the spike's terminal before and after every start. **Caveat (the user):** with the windows side by side, "i couldn't tell perfectly" whether anything changed in the z-order. |
| Does it let SolidWorks' own dialogs be answered? | **Yes, both; the box did not come to the front.** The spike raised a `SendMsgToUser2` box at 10.2 s. The user clicked OK on it during the hold-off both times (`answeredDuringHoldOff: true`, result 4, its OK button). Window: the box landed between the frame and the window, so it sat **under** the shield until the window's next 100 ms tick re-placed the window directly above the frame, below the box. This was its one z-order fix after its first placement (`zOrderFixes` 1 → 2 between 10 s and 11 s; no `SetWindowPos` failure). Hook: the click on OK passed (`mousePassed: 2`, between 17 s and 18 s), since the box is not the frame. **Seen from the user's foreground app**, the box did not come in front in the hook step ("it did not show in front of my other window"). In the window step they "couldnt tell exactly because i had the two side by side". |
| Does it vanish when the worker is killed? | **Yes, both, at once.** In each case the worker was killed **5.0 s** into a 60 s hold-off. Its exit was logged 54 ms (window) and 35 ms (hook) after the kill. The window no longer existed (`windowStillThere: false`), and the frame was enabled throughout. Window: "the moment the crash happened (i see the line appear here) my cursor came back and i can click things again". Hook: "mouse was normal but i could not put in any inputs, after the "crash" i could use solidowrks fully normal again" (the full answer, from the log). The part read dirty (`[part.SLDPRT *]`) at the hook kill, 52 s after the window kill, and had not at the window kill. That fits the user editing in between. |
| Hard-coded release key (Ctrl+Alt+Break) | **Not answered: never pressed, in either mechanism.** Windows registered both hot keys for the window (`hotKeysRefused: []`), and the hook counted `releaseKey: 0`. The user's keyboard is laptop-style with **no Pause/Break key**: "i dont know what the break button is referring to so i didnt rpess it". Both hold-offs ended on their own at 30 s: the window by the spike's `release` command at 30.04 s, the hook by its own timer (`maxDuration`) at 30.09 s. **That is itself the finding:** a release key that many keyboards lack is no way out. It is replaced (P6-2). |
| With `CommandInProgress = true` and nothing else, what does it block (§20 Q5)? | **Nothing.** The spike set it (read back true) and the user renamed a feature, sketched a line, rebuilt (Ctrl+B) and saved (Ctrl+S): "i notice nothing different everything seems to have been working". The save took: the part went from dirty to clean, with stamp 138 → 140 and features 35 → 36 (the sketch). **The user's edits left the flag true while its setter (the spike) lived:** it still read true after the user's steps, until the spike cleared it. **Set by a worker that was then killed:** it read true 2 s after the kill and the user noticed nothing ("i ran the previous steps, nothing feels different on solidworks"; the code asked no separate question here, so that step report is the answer). **It read false 33 s after the kill**, before the spike cleared it. It is not known when it went back, or why. |

## Part D: the way out (re-run P6-7)

Run `20261119-013937-spike06`, the same night (Evidence, below; part D was run a second time later, in the next
section). Part D ran the product's mechanism as P6-1 and P6-2
decided it (`ProductHoldOff`: the window owned by the frame, a keyboard-only hook, no hot key, and two Esc presses
within 500 ms, press to press, with a release between them), 60 s at most. Then it ran the hook alone, for P6-7 (h).
SolidWorks was not maximised (the window's bounds over the frame: x 92, y 99, 2034 × 1145).

| Question | Answer |
|---|---|
| From another app's focus, does a click on SolidWorks bring the frame to the foreground? (P6-7 a) | **Yes, both times.** The hold-off went on with the spike's terminal in front, where the user had just pressed Enter (the step named that terminal as the other app). Putting it on took no focus (`foregroundBefore` and `foregroundAfter` were both the terminal). The window ate the user's one click on the model, at 2.53 s. 50 ms later the hold-off thread's `SetForegroundWindow(frame)` returned true, and the frame was the foreground window (`foregroundTries: 1`, `foregroundOk: 1`). The window itself was never activated (`activated: 0`, `foregroundWasThisWindow: 0`). The user: "yes solidworks came to the front". The D2 hold-off (below) did the same: the click at 1.55 s, and the frame in front 37 ms later. The taskbar fallback in the instructions was not needed. |
| Does a key then reach SolidWorks? (P6-7 b, the window and the hook together) | **No.** The letter a (vk 65), at 8.82 s, was blocked at the frame (`keysBlocked: 1`, `keysPassedToTarget: 0`). The user: "no nothing". With the click above, this shows the two together: the window keeps the mouse out under its "not allowed" cursor, and the hook keeps keys out. After the end, the user: "my mouse no longer showed the like red circle". |
| A single Esc, a held Esc, two slow Esc: does each leave the hold-off on? (P6-7 a) | **Yes, all three,** by the log and the user ("yes stayed on", "yes", "yes"). Each Esc was swallowed and logged with its gap to the Esc press before it. **Step 3**, at 12.56 s: `single`, no Esc before it. **Step 4**, at 14.83 s: `single`, 2,266 ms after it. The key was held about 1.5 s. Windows' auto-repeat began 0.51 s after the press, then came about every 30 ms, and every repeat was taken as `held-repeat`. **Step 5**: Esc at 20.27 s (`single`, 5,453 ms; this press too was held, about 1.3 s) and at 22.25 s (`single`, **1,969 ms**). In all, 59 repeats were swallowed and none counted. P6-7 asked for two Esc 1 s apart, but the step said "count one, two slowly", which gave 2 s. **No gap between 0.5 s and 2 s was tried.** |
| Do two quick Esc end it? (P6-7 a) | **Yes.** **Step 6**: Esc at 25.09 s (`single`, 2,844 ms) and at 25.25 s (`double`, logged as **156 ms**, so about 150–165 ms: the hook's key times step by about 15.6 ms). A press counts as the second only after a release, so the first one's release came between them. The hold-off ended at 25.26 s with `reason: "esc-esc"`, and the window and hook were removed (`removed: true`). The user: "i heard a beep and then my mouse no longer showed the like red circle in solidworks, and i can now orbit in the part properly". The D2 hold-off ended the same way: 156 ms logged again (about 150–165 ms), at 12.73 s. |
| Esc on a SolidWorks dialog; the tray Stop (P6-7 a) | **Not tried.** Part D raised no dialog, and the spike has no tray notification. |
| An undocked FeatureManager during a hold-off (P6-7 g) | **Not run.** The user could not undock the tree: "i dont know how to unbdock the tree so did not run this test". The step's instruction (drag the tree's tab out over the model) was a guess. The coordinator believes SolidWorks' FeatureManager cannot float as its own window, which is **not verified**. SolidWorks' visible top-level windows at the start were the frame and a zero-size `Internet Explorer_Hidden` only. The hold-off still ran. It swallowed 20 clicks in 13 s (left, right (`WM_RBUTTONDOWN`, 516) and middle), so the docked tree is under the window like the rest of the frame. The part did not change (stamp 138, 35 features, the same tree before and after). A floating PropertyManager was not tried. |
| Clicks in another app under the mouse hook (P6-7 h) | **They work, and now the log shows it too.** The hook alone ran for 20 s, on the mouse and keys. It passed **67** mouse events outside SolidWorks' frame: every mouse event but moves, so button presses and releases and any wheel. It also passed 94 key events elsewhere (or key releases). It blocked 22 over the frame: 20 between 4.4 s and 7.2 s (left and middle presses and releases, all sampled), and 2 more between 11 s and 12 s (not sampled: the samples stop at 20). The user's other app was the Claude Code window: "yes the other app works perfectly well". The hold-off ended at its own timer (`maxDuration`, 20.01 s, `removed: true`). |
| **New:** can the user bring SolidWorks forward under the hook alone? | **No.** The user: "i cannot even bring sw to the front when it was on hold". The hook blocks a click on the frame before SolidWorks sees it, and a click SolidWorks never sees cannot activate it. No key was aimed at the frame (`keysBlocked: 0`, `keysPassedToTarget: 0`), so SolidWorks was never in front when a key was pressed. How the user tried is not recorded. The log shows clicks over the frame only. A taskbar click is not SolidWorks', so the hook would have passed it. **This supports P6-1:** under the window, the eaten click is what brings SolidWorks to the front for the double Esc. The hook alone would need its own way to do that. |

### Part D again (run `20261119-025016-spike06`)

The coordinator had the user run part D a second time, about an hour later, mainly for D2.

| Step | Answer |
|---|---|
| D1, the original six steps again | **The same result.** The click at 10.45 s brought the frame to the front 48 ms later. 13 clicks were swallowed, the middle button (orbit) included, and the letter a (14.48 s) was blocked. A single Esc (16.49 s) left the hold-off on. So did an Esc held about 1.2 s (18.86 s), and so did a slow pair 2,157 ms apart (22.13 s and 24.29 s; the first of these was also held). In all, 41 repeats were swallowed. Esc at 26.69 s and 26.85 s (`double`, logged as 156 ms) ended it at 26.85 s with `esc-esc`. The user: "yes came to front click did not do anything during hold in solidworks the moment the hold ended it unlocked and i could orbit and stuff"; "a did not"; "yes stayed on" three times; "yes works normally, nothing odd appeared". `wheelSwallowed: 0`: the wheel was not tried. |
| D2: a floating SolidWorks panel during the hold-off (P6-7 g) | **The panel stayed live, as P6-1 expected.** The user again could not float the FeatureManager: "command manager is floating now". They floated the **CommandManager** instead. At the hold-off's start, SolidWorks' visible top-level windows were the frame and a window of class `swDockingPaneMiniWnd`, titled **"Enable CommandManager"**, **owned by the frame**, at x 484, y 228, 175 × 936. That is inside the shield's bounds, so it sits above the shield. During the hold-off the user clicked **Sketch** in it. As the coordinator relayed, SolidWorks went into Edit Sketch, while the model still took no click. The user: "The floating box let Sketch click through, but the model stayed locked during that time." The shield never saw that click; it swallowed nothing until 41.2 s. Then the user clicked the model, which brought the frame to the front, and 13 more clicks were swallowed up to 44.4 s. Esc Esc (logged as 156 ms) ended the hold-off at 45.24 s. Afterwards, as relayed, the user pressed Esc to leave the sketch and docked the CommandManager back by double-clicking its title bar ("put it back"). **The read right after the hold-off saw no change** (stamp 138, 35 features, not dirty, the same tree), because a sketch opened with nothing drawn changes none of these. The read does not include the active sketch, so the log does not show the sketch itself. So a command can be **started** through a SolidWorks tool window during act, and the diff sees only what that command commits. What an open user command does to act's code was not tested. |
| D3 again | **Adds nothing.** The user did not use another app (`mousePassed: 0`). Eight clicks on the model were blocked (16 events, 14.0–18.5 s), and the hold-off ended at its own timer (20.02 s). |

## Part E: the wheel, the gaps between 0.5 s and 2 s, Esc on a dialog (re-run P6-7)

Run `20261119-032307-spike06`, `--parts E`, the same night. It had two hold-offs, both the product mechanism, 60 s at
most. `Runner.cs` (`WheelAndGaps`, `EscOnDialog`) and the worker's new `esc: "elsewhere"` sample: an Esc pressed
while another window is in front is passed on, never counted, and sampled with the foreground window and whether it is
SolidWorks'.

| Question | Answer |
|---|---|
| The wheel over SolidWorks (P6-7 d) | **Swallowed.** E1: the click at 1.85 s brought the frame to the front 48 ms later. Then the window swallowed **35** wheel messages over the model, from 2.60 s to about 8 s (`wheelSwallowed: 35`). The user: "so mouse wheel doesnt do anything its locked". The hook alone was not tried with the wheel; P6-1 does not use it. |
| Two Esc between 0.5 s and 2 s apart (P6-7 a) | **About 0.72 s apart: it stayed on. About 0.36 s apart: it ended.** E1, step 3: Esc at 8.85 s and 9.58 s (`single`, **718 ms**). The user: "stay on". Step 4: Esc at 16.57 s and 16.93 s (`double`, **360 ms**), which ended it at 16.94 s (`esc-esc`). The user: "end", "step 4 (half a second) nothing odd", "Roughly half a second canceled the hold". So the user's "half a second" was about 0.36 s. One more Esc, at 13.03 s, stood alone (3,454 ms after the one before, 3,546 ms before the next), and the log does not say which step it was. Key times step by about 15.6 ms, so each gap is good to about ±16 ms. No pair between 0.36 s and 0.72 s was tried, so the 500 ms line itself was not probed. |
| Esc on a SolidWorks dialog during the hold-off (P6-7 a) | **It answers the dialog and does not count toward Esc Esc.** E2: the click at 1.59 s brought the frame to the front 63 ms later. At 5.21 s the spike raised its box, a task dialog (`#32770`, "SOLIDWORKS Design") owned by the frame, at x 1529, y 587, inside the shield's bounds. The user clicked its title bar: "it definite was brought to the front", and they could drag it. Their one Esc, at 19.71 s, was seen with **the box in front** (`esc: "elsewhere"`, `foregroundIsSolidWorks: true`, `counted: false`). It was passed on, and the box closed by 19.76 s with `result: 7` (SolidWorks' Cancel; part A's OK gave 4). **The hold-off stayed on** (`boxClosedDuringHoldOffAtSeconds: 19.76`). The user: "yes it did esc closed it", "yes it was still on". The next click (23.24 s) was swallowed with no foreground try: the frame was already in front after the box closed (surprise 5). Esc at 24.17 s (`single`, no gap: the box's Esc is not remembered) and 24.31 s (`double`, logged as 141 ms, about 140 ms) ended it at 24.32 s. The user: "yets double clicking esc cancelled the hold". |

## 2026-11-20 Host-owned hold-off

The user floated the **Extrude PropertyManager** over the graphics area on a disposable copy of
the spike 02 part. An isolated Debug bridge and shim sent test jobs to `SwAgent.Host`. The worker
attached only to SolidWorks 2026 revision 34.0.0, PID 14944, process start
`2026-11-20T04:35:27.1954633Z`. Its initial inventory was empty. The fixture came from
`20261119-031926-spike02`, in scratch directory
`C:\SwAgentSpikes\fixtures\phaseD-undo-e48a23b2fe5f45dba1db7e19c01ee0d5`.

The user reported blocked model input and a successful edit through the floating pane before
release. The worker detected **Esc Esc** at 24.47 s and confirmed hook and overlay removal. The
overlay swallowed one click and brought the frame to the foreground. The run recorded zero wheel
messages. The 2026-11-19 Part E run remains the wheel evidence.

| Point | D1, mm | Volume, m³ | Stamp | Save flag |
|---|---:|---:|---:|---|
| Opened baseline | 20 | 0.00011483517687777564 | 138 | Clear |
| Start of hold, with the PropertyManager open | 20 | — | 139 | Clear |
| Released after the floating-panel edit | 25 | 0.00013989579662823852 | 149 | Set |
| Saved, then hand Undo, sampled before any explicit rebuild or copy | 20 | 0.00011483517687777563 | 159 | Set |
| Reopened original from disk read-only | 25 | 0.00013989579662823852 | 149 | Clear |

The edit during hold left file size and last-write time unchanged. The user saw the model shorten
immediately on Undo. Independent mass properties agreed with the original 20 mm geometry before
any explicit rebuild or copy. The saved original still held the 25 mm geometry. The silent
capture probe refused the dirty Undo state before writing a copy. After the disk control the
worker verified zero open documents.

A second disposable copy, in
`C:\SwAgentSpikes\fixtures\phaseD-undo-f9eaec1901fe44be8a16873808aa643d`, tested a hand edit
using the **Modify** dimension dialog. The user reported no visible extension at 25 mm and no
visible shortening on Undo. A worker sample immediately after Save and Undo read 20 mm, stamp
148 and a clear save flag. The subsequent mass properties read returned
`0.00011483517687777564` m³, matching the 20 mm baseline. The capture then refused because its
fresh precheck found the fixture dirty. A later sample read stamp 158 and a set save flag,
with D1 still 20 mm and unchanged disk metadata. The state changed during this sequence.
The run did not isolate the operation that caused the change. Reopening the original read-only
gave 25 mm, stamp 148 and a clear save flag. The independent closed-file volume was
`0.00013989579662823846` m³, and the final inventory was empty.

A third disposable copy ran the silent API capture as the first Host action after the user's
Modify, Save and Undo sequence. The copy's measured geometry matched the live 20 mm state,
and the saved original still measured 25 mm. The source's stamp advanced from 148 to 158
and its save flag changed from clear to set during the capture. See the
[silent capture measurements](phaseE-live-part-capture.md#silent-worker-capture).

### Reproduce the probe

Build from a Windows-local checkout or mirror with the standard SolidWorks interop installed.
The ordinary Debug and Release builds exclude the probe.

```powershell
dotnet build src/SwAgent.Smoke/SwAgent.Smoke.csproj -c Debug -p:EnableHoldOffProbe=true
```

Start a **separate disposable SolidWorks 2026 process** with no documents and use its actual PID
and UTC start ticks. PowerShell can read the ticks using `(Get-Process -Id $swPid).StartTime.ToUniversalTime().Ticks`.
Run from WSL with the matching Smoke output directory, which contains the bridge, shim and
`worker/SwAgent.Host.exe`. The example uses the spike 02 fixture from this run.

```bash
python3 -i tools/e2-holdoff-probe.py /mnt/c/path/to/SwAgent.Smoke/bin/Debug/net10.0-windows/win-x64 PID UTC_START_TICKS 20261119-031926-spike02
```

For the tray release trial, add `--tray` and use a new fixture for each run.
Prepare and open the dimension fixture, then run
`fixture("holdOff", fixture="dimension")` from the Python prompt. Check that
the notification appears without bringing itself to the foreground and that
the graphics area resists input. The countdown shows the probe's remaining
input hold. Click the notification's **Release input** button, or close its
window to ask for the same release. Verify the notification disappears when
the worker confirms removal and the original worker's job
continues for eight seconds. During that window try an immediate graphics
click or orbit. For a measurable edit, drag a fixture dimension or commit a
Modify change. The job should finish successfully with `release-input`,
`removed: true`, and before/after samples. Reopen the saved fixture read-only
with `fixture("reopen", fixture="dimension")` to verify it still holds 20 mm.

On a fresh fixture, repeat but choose **Stop now** from the SW-Agent tray
icon menu while the notification is visible. Check that it dismisses, input
returns and the job is interrupted. The worker's generation changes on
restart, which invalidates the previous worker's fixture authority. Close
only the disposable SolidWorks document without saving if it is still open.
Exiting the Python prompt signals the isolated bridge's quit event.

1. Call `fixture("prepare")` and then `baseline = fixture("open", fixture="dimension")`. Save
   `path = baseline["value"]["path"]` and run `measure(path)` for the 20 mm volume.
2. In the disposable part, use **Edit Feature** on **Boss-Extrude1** and drag the PropertyManager
   title bar over the graphics area, leaving exposed graphics beside it. Leave Depth at 20 mm.
3. Call `hold = fixture("holdOff", fixture="dimension")`. Try a click on exposed graphics, change
   Depth to 25 mm from the floating panel, then commit with the green check. Click exposed graphics
   and press Esc twice within 500 ms. The probe is capped at 45 s and its RPC deadline is 75 s.
   Record the user's observations, the result's before and after samples, and `measure(path)`.
4. For the geometry control, save 25 mm once and press Ctrl+Z once without an explicit rebuild.
   Call `fixture("sample", fixture="dimension")` and `measure(path)` before any copy or rebuild.
   For the separate clean live-copy trial, use the Modify dimension dialog to set 25 mm, save,
   and press Ctrl+Z. Call `fixture("captureLive", fixture="dimension")` immediately after Undo
   and before measuring, because the clean state can change during subsequent calls. The action
   samples the source itself and reports whether both samples match. Measure the returned copy
   path separately if the action succeeds. A dirty source is refused.
5. Call `fixture("reopen", fixture="dimension")` for a guarded read-only disk check, which closes
   the fixture without saving the live Undo state. Measure the closed path and check
   `tool("sw_query", code="OpenDocuments().Count")` returns zero. Exiting the Python client
   disconnects the bridge but does not close a fixture left open.

On November 20, Windows UI Automation activated the actual **Release input** button in the
isolated Debug tray connected to a disposable SolidWorks 2026 SP0 process. The worker confirmed
overlay and hook removal at 3.28 s and successfully returned its final sample at 11.40 s from
the tool call. On a fresh fixture, closing the notification also released input (1.29 s, with
the result at 9.41 s). Both runs retained the 20 mm depth, stamp 138 and clear save flag.
Each run closed its fixture and verified an empty inventory. Neither involved a person typing
or orbiting after release.

Later that evening, the user tried rotating a fresh 20 mm part in the same
opt-in tray trial on SolidWorks 2026 SP0. Rotation was blocked while the hold
was active and worked immediately after the user clicked **Release input**.
The worker confirmed removal at 6.35 s, counted 17 swallowed click messages
and one swallowed wheel message, and completed the job successfully. Both
samples retained stamp 138, a clear save flag and the 20 mm dimension. The
original reopened at 20 mm and the final inventory was empty.

On a fresh fixture the user chose **Stop now** from the isolated tray menu
9.1 s into the hold. The notification disappeared and the user could rotate
the part immediately afterward. The bridge recorded `StoppedFromTray` for
`j_01M7XZPH8NWDWRMPGW08PB82BR` and returned `cancelled`. Worker PID 101168
exited and worker PID 79904 reattached to the same SolidWorks PID 56632. A
subsequent document query found the original fixture active, visible and
clean in Default. This exercises interruption of the hold-off probe. A
production change interrupted mid-edit has separate recovery requirements.

#### Bounded stall and expiry trials

Use the same isolated opt-in build and `--tray`. Before each trial, call
`fixture("prepare")` and `fixture("open", fixture="dimension")` in the Python prompt.
This gives each run its own clean 20 mm fixture. Keep a second app open for comparison.

- Run `fixture("holdOffStall", fixture="dimension")`. The overlay and keyboard hook start
  together. At about 8 seconds the hold-off thread pauses message processing for 5 seconds
  and then resumes on its own. The IPC reader can still receive release and cancel requests
  while the worker STA waits for teardown. Try a key with the SolidWorks frame in front before,
  during and after the pause. Also try the model and the other app during the pause. Use a
  letter and leave Esc and the tray actions alone until after the pause. Record whether either
  app stopped responding, any input delivered later, and whether SolidWorks frame keys were
  still blocked afterward.
- On success, `holdOff.stats.stall` gives the actual start and end times, the count of keyboard
  callbacks after the pause, and how many ordinary frame key presses the hook blocked after
  resuming. Compare those counts with `holdOff.stats.keysBlocked` for the full run. Zero
  post-pause callbacks are inconclusive unless the tester tried keys in that interval. If
  teardown cannot confirm removal, the failure includes the same statistics and `removeError`.
  Check whether input returned before attempting the disk control.
- Run `fixture("holdOffExpiry", fixture="dimension")` and let the 8-second hold finish without
  either tray action or Esc. Check the countdown, then verify immediate access to the frame.
  The result should report `reason: "maxDuration"`, `removed: true` and before/after samples.
  This tests the input thread's own timer. A fake-worker test invokes the Bridge supervisor's
  deadline handler and verifies replacement and notification state. Scheduler timing and
  physical input release at a job deadline still need their own evidence.
- For both trials, reopen the original read-only with `fixture("reopen", fixture="dimension")`
  and verify its depth and the final empty inventory. The stall trial has a 25-second nominal
  hold and leaves enough time after the pause to check the hook before teardown.

The probe waits for the hold-off owner thread to exit before it samples SolidWorks again.
Windows frees a terminated thread's windows and hooks. A failed unhook call stays a probe
failure because Windows can remove a timed-out low-level hook silently. If the thread cannot
exit after the bounded wait, the disposable worker terminates. [Thread termination](https://learn.microsoft.com/en-us/windows/win32/procthread/terminating-a-thread) · [Unhook result](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-unhookwindowshookex) · [Low-level keyboard hook timeout](https://learn.microsoft.com/en-us/windows/win32/winmsg/lowlevelkeyboardproc)

On SOLIDWORKS 2026 SP0, unattended runs against disposable PID 69444 released the overlay
and hook after 8.09 seconds and 8.11 seconds with `reason: "maxDuration"` and `removed: true`.
The second run used the reviewed worker and waited for the input thread to exit. The fixture
stayed at 20 mm with update stamp 138 and a clear save flag. Reopening confirmed 20 mm on disk
and cleanup left zero open documents.

In an attended run on the same revision (disposable PID 89940), the user saw the countdown
and confirmed that rotation was blocked while it was visible. Rotation and F (Zoom to Fit)
worked immediately when it disappeared. The worker reported `maxDuration` at 8.10 seconds,
`removed: true` and 21 swallowed mouse clicks. Reopening confirmed 20 mm on disk and the final
inventory was empty.

During the attended 25-second trial, the input thread paused from 8.10 to 13.11 seconds.
The user saw no movement from Left Arrow or mouse rotation throughout the hold. The `x`
typed in Codex appeared after a delay the user estimated at about half a second. After the
pause the worker counted 34 keyboard callbacks and blocked 17 SOLIDWORKS frame key presses.
It reported `maxDuration` and `removed: true` at 25.09 seconds. Both live samples showed
20 mm, update stamp 138 and a clear save flag. The user confirmed Left Arrow and mouse
rotation both moved the part after release. A read-only reopen verified 20 mm on disk,
and the final inventory was empty.

On November 21, the user selected the disposable part from the Windows taskbar during
the hold. Left Arrow left the view unchanged. After two quick Esc presses, Left Arrow
rotated the view immediately. The worker counted one blocked key and one swallowed click,
released input at 5.89 seconds with reason `esc-esc`, and confirmed removal. The before
and after samples and a read-only reopen all measured 20 mm, stamp 138 and a clear save flag.
A separate query found zero open documents after cleanup. The run record is
`C:\SwAgentBuild\e2-open-step-proof\taskbar-focus.json`.

The opt-in probe can deliberately apply the mechanism with an active PropertyManager.
[The maximized-frame trials](#maximized-frame-and-overlapping-foreground-witness)
measured modal stacking, typing during the hold, and keyboard focus immediately after
modal closure. The idle floating PropertyManager remains unverified. The five-second stall and
normal input expiry have attended evidence above. The killed `CommandInProgress` setter has a
separate lifecycle check. [E2 acceptance](../../SPEC/05-phaseE-writes-and-clients.md#7-e2-restore-and-acceptance)

## Maximized frame and overlapping foreground witness

On November 21, 2026, the opt-in SOLIDWORKS 2026 SP0 Host probe raised its own
nonce-labelled `SendMsgToUser2` modal with the product shield and keyboard hook
active. The exact disposable frame was maximized. Its sole active fixture
was the previously verified 22 mm dirty part from the [live write round
trip](phaseE-live-part-write.md#attended-round-trip-with-separate-deadlines).

The three-second dress rehearsal used a native text witness on another
display. The witness retained foreground, the modal sat above the shield,
and the modal's full rectangle was unobscured by the witness. The worker
matched the nonce through UI Automation before posting a close and checked
that the modal handle disappeared.

The operator then focused the test-owned witness on the same display,
overlapping the modal's expected location. While the modal was open, the
desktop control tool entered `modal witness 42` into the real focused witness
text box. The expected marker arrived at **07:09:13.999 UTC**, within the sampled
modal interval of **07:08:45.932–07:09:15.980 UTC**. The witness stayed
foreground in all 276 samples and was still foreground after closure.

| Window | Measured bounds | Top-level Z index |
|---|---|---|
| Foreground witness | (1506, 552) to (1918, 764) | 148 |
| SOLIDWORKS modal | (1536, 595) to (1888, 728) | 204 |
| Product input shield | Positioned on the maximized frame | 205 |

The opaque witness rectangle contained the modal rectangle. The rectangular
occlusion estimate found no unobscured modal region during the overlap trial.
The estimate excludes layered windows such as the nearly transparent shield
and DWM-cloaked windows. The capture used foreground handles, rectangles and
focus samples. The witness saved the Boolean marker match and its timestamp.

The worker verified modal closure, removed its input hold and restored the
original frame placement. The one active part retained its identity, path,
22 mm depth, dirty flag, stamp 148 and original saved-file identity and
SHA-256. The disposable input window was then closed. Local evidence is in
`modal-dress-evidence.json`, `modal-overlap-evidence.json` and
`modal-witness-overlap.json` under `C:\SwAgentBuild\e2-live-memory-baseline`.

To reproduce, build the Debug Smoke output with both `EnableHoldOffProbe=true`
and `EnableLivePartWriteCandidate=true`. Build and run the
`spikes/Spike06.FocusWitness` GUI with a new evidence JSON path and optional
screen center coordinates as its arguments. Use a pinned disposable part
with a successful live-part restore receipt in the matching isolated profile.
Focus the witness and run `tools/e2-modal-focus-probe.py --help` for the
driver arguments. Use `--auto-close` for the short rehearsal. The longer
trial permits typing in the witness before the same scoped modal close.

### Keyboard focus after manual modal dismissal

On November 21, the user selected the disposable SOLIDWORKS window from the Windows taskbar
and clicked OK on the unique **SW-Agent keyboard test** message. The same SolidWorks frame
was foreground at modal closure and before and after hold release. The hook blocked a physical
Left Arrow while the hold continued. The view orientation matrix was identical to its reading
before the modal opened. Two physical Escape key-down callbacks about 147 ms apart released
the hold with reason `esc-esc`. The user pressed Left Arrow again and the view orientation
matrix changed after hook and shield removal. The worker restored the frame placement and
verified the sole active part retained its 22 mm depth, dirty flag, update stamp 178, and the
saved file's identity and SHA-256. The local record is
`C:\SwAgentBuild\e2-keyboard-after-modal\keyboard-20261121-080116-result.json`.

To reproduce, use the same driver and fixture prerequisites as above with
`--keyboard-after-modal`. Start with the witness focused. Select the disposable SOLIDWORKS
window from the taskbar and click OK on the **SW-Agent keyboard test** message. Wait about a
second, tap Left Arrow, wait about a second, then press Esc twice quickly. Tap Left Arrow once
more after release. Leave the graphics area alone throughout so its orientation isolates the
keyboard input.

### Floating Dimension PropertyManager and cleared selection

On the same disposable part, the user single-clicked an existing dimension without changing
its value. The worker observed a visible top-level `swDockingPaneMiniWnd` titled `PropertyManager`,
the active page `uiDVEMultiDimPropPageValue_c`, and command 1469 titled `Dimension`.
The ordinary interactive precheck reported busy. The user saw no **Keep Visible** pushpin on
this page. A click on blank graphics cleared the selection and the pane disappeared. A second
read found command -3, an empty active page, no visible owned window, and no busy verdict.
Both reads found the same active 22 mm dirty part, update stamp 178, and identical saved file
identity and SHA-256.

Canceling the earlier floating Insert Line PropertyManager also removed its pane. These
trials establish that the precheck clears once the pane closes. The case of a PropertyManager
that remains visible and floating while idle is still open. Raw snapshots are
`idle-panel-20261121-080236.json` and `idle-panel-20261121-080315.json` under
`C:\SwAgentBuild\e2-keyboard-after-modal`.

SOLIDWORKS documents **Keep Visible** as a way to pin a PropertyManager
and to keep a command page open for another selection. The installed
2026 SP0 records do not establish that a native page is still visible
and floating after the command and selection both clear. Phase E2 did
verify a committed edit through a floating command page under hold-off,
the busy verdict while Dimension was open, and the clear verdict after
the pane disappeared. Idle floating Task Pane, CommandManager and
toolbar controls are separate positive cases. [PropertyManager Overview](https://help.solidworks.com/2024/English/solidworks/sldworks/r_pm_overview.htm) · [Simulation Setup PropertyManager](https://help.solidworks.com/2024/english/SolidWorks/motionstudies/hidd_dve_sim_fe_setup.htm?id=22.13.6)

### Registered client release and interruption

On November 21, a separate Windows Codex profile used the registered SW-Agent plugin and
its installed Native AOT shim on a pinned SOLIDWORKS 2026 SP0 session. The public
`sw_run_snippet` request submitted the ordinary standalone `Kit.Docs.EditOpenPart` body.
The existing Debug `--test-delay-work` switch paused each test immediately before the
Kit edit, after the durable acting boundary. The hold, backup, act, verification, and
recovery used the normal write path.

| Control | Public outcome and worker | Independent fixture evidence |
| --- | --- | --- |
| Installed **Release input** button, `c_01M7YMA50GQDDSSHZDXKWMH890` | `ok`, worker 60968 remained attached. The exact job logged `off release-input` while acting and continued. | Dirty depth changed from 22 to 23 mm. Saved file identity and SHA-256 stayed fixed. Both private disk copies reopened at 114,835.18 mm³, the saved 20 mm baseline. |
| **Stop now** handler, `c_01M7YMG9KS9DMYP673RPDFHG3Z` | `cancelled` / `partial`, worker 43828 was replaced by 98216. The bridge retained the live and saved backups. | The replacement worker found the exact same active clean 20 mm part. Independent private disk copies reopened at 114,835.18 mm³ with the same saved identity and SHA-256. |
| One-minute act deadline, `c_01M7YMHTMKEK83XCSTXKRDTZ64` | `timeout` / `partial`, worker 37204 was replaced by 97352. The hold expired with `maxDuration` about 16.5 seconds before the separate act deadline killed the worker. | The replacement worker found the same clean active 20 mm part with its original file identity and SHA-256. Both independent disk copies reopened at 114,835.18 mm³. |

The Release trial invoked the installed notification's actual button. The Stop trial invoked
the same handler as the tray menu through the existing Debug test pipe. The earlier attended
probe covered selecting **Stop now** from the menu. Each trial's guarded cleanup returned an
empty document inventory. Local evidence is in `release-f2b7c36c81-evidence.json`,
`stop-59f39ddd10-evidence.json`, and `deadline-7b2a573151-evidence.json` under
`C:\SwAgentBuild\e2-installed-input`.

The Release result covers the in-memory `EditOpenPart` operation. Cleanup used a separately
confirmed Save and Restore while the hold remained active. Releasing the hold during the
`SaveOpenPart` operation has a separate act guard and needs its own control.

To reproduce, install a named Debug instance with the existing development installer in a
scratch Windows `CODEX_HOME`. Enable both worker probes in that installation and leave the
profile stopped. This test instance should have neither a scheduled task nor a default
SolidWorks target outside the pinned disposable generation.

```powershell
$env:EnableHoldOffProbe = 'true'
$env:EnableLivePartWriteCandidate = 'true'
./tools/dev-install.ps1 -Instance e2-installed-input -CodexHome C:\SwAgentBuild\input-test\codex-home `
    -KnowledgeZip C:\path\to\pinned-knowledge.zip -RequireAot -SkipTask -SkipWsl -SkipWindowsClaude
```

From WSL, use the matching Windows `codex.exe`, the PID and UTC start ticks of a separate
empty SOLIDWORKS 2026 process, the guarded fixture run ID, and a new evidence path on a
Windows-local filesystem. Run each case separately and check the final inventory before the
next case. The runner starts its isolated bridge and verifies the exact job before invoking
an input control. It retains evidence and leaves an unverified fixture open if an assertion
fails.

```bash
python3 tools/e2-installed-input.py release e2-installed-input PID UTC_START_TICKS \
  20261119-031926-spike02 /mnt/c/path/to/codex.exe /mnt/c/SwAgentBuild/input-test/codex-home \
  /mnt/c/SwAgentBuild/input-test/release.json
```

Use `stop` and `deadline` in place of `release` with separate evidence paths for the other
two controls.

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
  afterwards and reports it as "changed during the job" (P6-7 g checks those windows; part D's user could not undock
  the FeatureManager, which may not be able to float at all, unverified). **Confirmed with a floating CommandManager**
  (part D's second run): its Sketch button started a sketch during the hold-off, while the model stayed held. Key
  handling follows the spike: every key-down at the frame is blocked, while key releases,
  modifiers, Alt+Tab, Alt+Esc, Ctrl+Esc and the Windows key pass.

  **Alternative, not taken:** the hook alone, for mouse and keys, also proven. It has no z-order
  upkeep and shares no input state with SolidWorks' thread, but costs the system-wide mouse hook
  and a frozen-looking SolidWorks. Part D adds a third cost: under the hook alone a click on
  SolidWorks cannot even bring it to the front, because the hook eats the click first. So the way
  out's first step (P6-2) would not work without more code.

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

  **Part D tested the first (P6-7 a, above).** The click brought the frame to the front, Esc Esc
  ended the hold-off, and a single, a held and a slow Esc did not. A held Esc's auto-repeat began
  0.51 s after the press there, and Windows lets a user set that delay as short as 0.25 s. So it is
  the release between the presses, not the 0.5 s window, that keeps a held Esc from counting.
  Part D's second run and part E added: a pair 0.72 s apart leaves the hold-off on, and 0.36 s
  ends it. Esc on SolidWorks' own box answers the box and is not counted. The wheel is swallowed.
  Stop is not in the spike and is untested. For the automatic end, part A's hook ended at its
  own timer and part B's kills removed both mechanisms; ending at act's deadline is product code.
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
- **P6-7. A short re-run (needs the user), before Phase E2 is specced** (E2 needs spikes 2–6, §19).
  **Part D, run twice on 2026-11-19, and part E the same night (above), answered (a) except Stop, half of (b), (d)
  for the adopted mechanism, half of (g), and (h).**
  - (a) **The way out**, on a keyboard without Pause/Break:
    - ~~**From another app's focus: click SolidWorks, then Esc Esc.** Does the click bring the frame
      to the foreground, and does the double Esc then end the hold-off?~~ **Answered, yes**
      (parts D and E: six hold-offs, each brought to the front by one click within 29–63 ms and
      ended by Esc Esc at about 140–360 ms).
    - ~~A single Esc, a held Esc and two Esc 1 s apart do not end it.~~ **Answered, they do not**
      (part D, twice; slow pairs about 2 s apart). ~~Gaps between 0.5 s and 2 s.~~ **Answered**
      (part E): 0.72 s stays on, 0.36 s ends. Nothing between those two was tried.
    - ~~Esc on a SolidWorks dialog still answers the dialog.~~ **Answered, yes** (part E): the box
      closed (Cancel), the Esc was not counted, and the hold-off stayed on.
    - The tray Stop works. **Open:** not in the spike.
  - (b) ~~The window and the keyboard hook together.~~ **Answered** (part D: the mouse eaten, a
    key blocked). **Open:** with the window alone, keys typed into SolidWorks after its own dialog
    closes and after a taskbar click, to confirm the gap. That would only re-confirm why P6-1
    adds the hook. Part E showed the frame back in front after the box closed, which is that
    gap's cause.
  - (c) **Open.** A layout where z-order can be judged: SolidWorks maximised, the other app
    overlapping it, and the box raised while the user is in the other app (is it seen at all?).
  - (d) ~~The wheel over SolidWorks under each mechanism.~~ **Answered for the adopted mechanism**
    (part E: 35 wheel messages swallowed by the window, no zoom). Not tried under the hook alone,
    which P6-1 does not use.
  - (e) **Open.** A hold-off thread suspended for 5 s (not killed): does SolidWorks' input stall
    (owned window), or the desktop's mouse (mouse hook), and does Windows remove the hook?
  - (f) **Open.** `CommandInProgress` read every second after the setter's kill, with the user
    idle, to time the clearing and tell SolidWorks' own reset from a user action.
  - (g) **Half answered.** An undocked FeatureManager and a floating PropertyManager during a
    hold-off: confirm they stay live (the gap in P6-1's scope), and that the diff reports an edit
    made through them. The user could not undock the FeatureManager, in either run of part D.
    Part D's instruction for it was a guess, and the coordinator believes it cannot float as its
    own window. **So the undocked FeatureManager is probably not reachable; that is unverified.**
    **A floating CommandManager stayed live** (part D's second run): its Sketch button started a
    sketch during the hold-off. That sketch committed nothing, so the diff had nothing to report.
    On November 20, the operator committed a 20 → 25 mm edit through the floating Extrude
    PropertyManager during a Host test hold. The worker recorded the changed dimension, volume,
    stamp and save flag. A PropertyManager that remains visible while idle still lacks a witness.
    [Floating edit measurements](#2026-11-20-host-owned-hold-off)
  - (h) ~~Clicking in another app under the mouse hook.~~ **Answered** (part D: 67 mouse events
    other than moves (buttons, and any wheel) passed outside the frame, and the user's other app worked). New with it: under the
    hook alone, SolidWorks cannot be brought to the front by a click.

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

`DESIGN.md` edits made for part D (2026-11-19):
- **§8.4**: the way out tested (the click and Esc Esc; Stop and Esc on a dialog not yet); why a held
  Esc does not count; clicks in another app under the hook now logged; the hook alone cannot let
  a click bring SolidWorks forward; whether the FeatureManager can float at all is unverified.
- **§19**: spike 6's row, and the re-run row with part D's done items struck through.
- **§20**: question 3 (spike 6's open items).
- **SPEC/00** spike 6: the follow-up list, with part D's done items marked.

`DESIGN.md` edits made for part D's second run and part E (2026-11-19):
- **§8.4**: the way out tested in full except Stop (the gaps, Esc on a dialog); the wheel
  swallowed; a floating CommandManager live under the hold-off, where a user can start a command
  during act.
- **§19**: spike 6's row and the re-run row. **§20**: question 3.
- **SPEC/00** spike 6: the follow-up list.

## Evidence

**Parts A to C:**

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

**Part D** (the re-run P6-7 (a), (b), (g) and (h)):

- **2026-11-19**, local 01:39–02:04 (UTC 06:39:37–07:04:47); the hold-offs ran 01:59–02:04. **The user did every
  manual step**, with the coordinator relaying the instructions. The user's other app was the Claude Code window;
  the D1 hold-off started from the spike's terminal, where the user had just pressed Enter.
- Run: `C:\SwAgentSpikes\runs\20261119-013937-spike06\` (`spike06.jsonl`, with the worker's lines, and
  `spike06-summary.json`), `--parts D`, `outcome: completed`, `run.solidWorksLeftRunning: []`. SolidWorks 2026
  SP0 (34.0.0), fresh fixtures, a fresh instance for the user's steps (PID 83488). Spike code: `Runner.cs`
  (`WayOut`, `UndockedTree`, `HookOtherApp`) and `Spike06.Worker/ProductHoldOff.cs`.
- Three hold-offs: D1 the product mechanism (60 s at most), D2 the same (60 s at most; the tree step it was for was
  not run), D3 the hook alone (20 s). The live terminal showed each Esc as the worker took it, and beeped at the end.

D1 and D2 (`cmd.done`, the samples and `holdOff.ended`, condensed; `t` is seconds into the hold-off):

```json
{"src":"worker:D-product#44584","t":"06:59:15.800","mechanism":"product","seconds":60,"details":{"window":{"owner":5976298,"bounds":{"left":92,"top":99,"width":2034,"height":1145}},"doubleEscMs":500},"hotKeysRefused":[],"releaseKeys":{"ctrlAltBreak":false,"ctrlAltPause":false},"foregroundBefore":"SW-Agent spike 6 part D - type your answers here","foregroundAfter":"SW-Agent spike 6 part D - type your answers here"}
{"t":2.528,"swallowed":"click","message":513}
{"t":2.578,"foregroundTry":1,"setForegroundWindow":true,"frameIsForeground":true}
{"t":8.822,"blocked":"key","vk":65}
{"t":12.563,"esc":"single","gapMs":null}
{"t":14.829,"esc":"single","gapMs":2266}
{"t":15.342,"esc":"held-repeat"}
{"t":15.374,"esc":"held-repeat"}
{"t":15.404,"esc":"held-repeat"}
{"t":20.272,"esc":"single","gapMs":5453}
{"t":22.254,"esc":"single","gapMs":1969}
{"t":25.088,"esc":"single","gapMs":2844}
{"t":25.253,"esc":"double","gapMs":156}
{"src":"worker:D-product#44584","t":"06:59:41.041","ev":"holdOff.ended","reason":"esc-esc","seconds":25.26,"removed":true,"stats":{"window":{"clicksSwallowed":1,"wheelSwallowed":0,"activated":0,"foregroundWasThisWindow":0,"zOrderFixes":1,"setWindowPosFailures":0},"foregroundTries":1,"foregroundOk":1,"keysBlocked":1,"keysPassedToTarget":0,"keysPassedElsewhereOrUp":7,"escSingles":5,"escHeldRepeats":59,"escDouble":1}}
{"src":"worker:D-undocked-tree#45260","t":"07:03:17.187","ev":"holdOff.ended","reason":"esc-esc","seconds":12.73,"removed":true,"stats":{"window":{"clicksSwallowed":20,"wheelSwallowed":0,"activated":0,"foregroundWasThisWindow":0},"foregroundTries":1,"foregroundOk":1,"keysBlocked":0,"escSingles":1,"escHeldRepeats":0,"escDouble":1}}
```

Only the first 3 repeats are sampled; the counts cover all of them. The ticks place the repeats: 33 by 17 s (step 4's
press), 26 more between 20 s and 22 s (step 5's first press). D2: the click at 1.55 s, the frame in front at 1.59 s;
Esc at 12.57 s and 12.72 s (`double`, logged as 156 ms). D2's tree read before and after: stamp 138, 35 features, not dirty,
`treeDiff.same: true`.

D3 (`holdOff.ended`, condensed):

```json
{"src":"worker:D-hook-other-app#38612","t":"07:04:19.541","ev":"holdOff.ended","mechanism":"hook","reason":"maxDuration","seconds":20.01,"removed":true,"stats":{"mouseBlocked":22,"mousePassed":67,"keysBlocked":0,"keysPassedToTarget":0,"keysPassedElsewhereOrUp":94,"releaseKey":0}}
```

Per-second ticks, D3: `mousePassed` 0 → 21 between 1 s and 4 s, and 21 → 67 between 11 s and 20 s; `mouseBlocked`
0 → 20 between 4.4 s and 7.2 s (all 20 sampled: `WM_LBUTTONDOWN/UP` and `WM_MBUTTONDOWN/UP` at x 613–868, y 646–845,
inside the frame), and 20 → 22 between 11 s and 12 s (not sampled: the samples stop at 20). `mousePassed` counts every
mouse event but moves (button presses and releases, and any wheel). Key times (`gapMs`) come from the hook's
`KBDLLHOOKSTRUCT.time`, which steps by about 15.6 ms here, so a logged 156 ms means about 150–165 ms.

The user's answers (`user.answer`, `user.stepDone`):

```json
{"what":"D1-click","answer":"yes solidworks came to the front"}
{"what":"D1-letter","answer":"no nothing"}
{"what":"D1-single-esc","answer":"yes stayed on"}
{"what":"D1-held-esc","answer":"yes"}
{"what":"D1-slow-esc","answer":"yes"}
{"what":"D1-double-esc","answer":"i heard a beep and then my mouse no longer showed the like red circle in solidworks, and i can now orbit in the part properly"}
{"what":"D2-undock","report":"i dont know how to unbdock the tree so did not run this test"}
{"what":"D2-edit","answer":"okay i didnt run this test properly because i couildnt figure out how to make the features a floating tree"}
{"what":"D2-leave","report":"again didnt run this for the same reason as provided above"}
{"what":"D3-other-app","answer":"yes the other app works perfectly well. One thing is i cannot even bring sw to the front when it was on hold"}
```

**Part D again** (run `20261119-025016-spike06`):

- **2026-11-19**, local 02:50–03:19 (UTC 07:50:16–08:19:17). The user did the steps, with the coordinator relaying.
  `--parts D`, `outcome: completed`, `run.solidWorksLeftRunning: []`, a fresh SolidWorks for the user's steps (PID
  48068), the same window bounds as the first run.

```json
{"src":"worker:D-product#46432","t":"07:53:13.597","ev":"holdOff.ended","reason":"esc-esc","seconds":26.85,"removed":true,"stats":{"window":{"clicksSwallowed":13,"wheelSwallowed":0,"activated":0},"foregroundTries":1,"foregroundOk":1,"keysBlocked":1,"keysPassedToTarget":0,"escSingles":5,"escHeldRepeats":41,"escDouble":1}}
{"windowsAtStart":[{"className":"swDockingPaneMiniWnd","title":"Enable CommandManager","owner":85209044,"visible":true,"enabled":true,"left":484,"top":228,"width":175,"height":936},{"hwnd":85209044,"title":"SOLIDWORKS … - [part.SLDPRT]","owner":0,"left":85,"top":99,"width":2048,"height":1152},{"className":"Internet Explorer_Hidden","width":0,"height":0}]}
{"t":41.224,"swallowed":"click","message":513}
{"t":41.253,"foregroundTry":1,"setForegroundWindow":true,"frameIsForeground":true}
{"t":45.067,"esc":"single","gapMs":null}
{"t":45.223,"esc":"double","gapMs":156}
{"src":"worker:D-undocked-tree#88540","t":"08:08:03.656","ev":"holdOff.ended","reason":"esc-esc","seconds":45.24,"removed":true,"stats":{"window":{"clicksSwallowed":14,"wheelSwallowed":0},"foregroundTries":1,"foregroundOk":1,"keysBlocked":0,"keysPassedElsewhereOrUp":114,"escSingles":1,"escDouble":1}}
{"before":{"updateStamp":138,"featureCount":35,"dirty":false},"after":{"updateStamp":138,"featureCount":35,"dirty":false},"treeDiff":{"same":true}}
```

D2's `keysPassedElsewhereOrUp` rose from 1 to 113 between 1 s and 31 s: typing in another app, most likely the user
relaying through the coordinator's window.

```json
{"what":"D1-click","answer":"yes came to front click did not do anything during hold in solidworks the moment the hold ended it unlocked and i could orbit and stuff"}
{"what":"D1-letter","answer":"a did not"}
{"what":"D1-single-esc","answer":"yes stayed on"}
{"what":"D1-held-esc","answer":"yes stayed on"}
{"what":"D1-slow-esc","answer":"yes stayed on"}
{"what":"D1-double-esc","answer":"yes works normally, nothing odd appeared"}
{"what":"D2-undock","report":"command manager is floating now"}
{"what":"D2-edit","answer":"The floating box let Sketch click through, but the model stayed locked during that time."}
{"what":"D2-leave","report":"put it back"}
{"what":"D3-other-app","answer":"yeah worked as usual"}
```

**Part E** (run `20261119-032307-spike06`):

- **2026-11-19**, local 03:23–03:37 (UTC 08:23:07–08:37:03); the hold-offs ran 03:34–03:36. The user did the steps,
  with the coordinator relaying. `--parts E`, `outcome: completed`, `run.solidWorksLeftRunning: []`, a fresh
  SolidWorks (PID 84824), the same window bounds. Both hold-offs started with the spike's terminal in front
  (`foregroundBefore` = `foregroundAfter` = "SW-Agent spike 6 part E").

```json
{"t":1.851,"swallowed":"click","message":513}
{"t":1.900,"foregroundTry":1,"setForegroundWindow":true,"frameIsForeground":true}
{"t":2.599,"swallowed":"wheel"}
{"t":8.849,"esc":"single","gapMs":null}
{"t":9.578,"esc":"single","gapMs":718}
{"t":13.026,"esc":"single","gapMs":3454}
{"t":16.567,"esc":"single","gapMs":3546}
{"t":16.932,"esc":"double","gapMs":360}
{"src":"worker:E1-wheel-and-gaps#63136","t":"08:34:30.844","ev":"holdOff.ended","reason":"esc-esc","seconds":16.94,"removed":true,"stats":{"window":{"clicksSwallowed":1,"wheelSwallowed":35,"activated":0},"foregroundTries":1,"foregroundOk":1,"keysBlocked":0,"escSingles":4,"escHeldRepeats":0,"escDouble":1,"escElsewhere":0}}
{"t":1.593,"swallowed":"click","message":513}
{"t":1.655,"foregroundTry":1,"setForegroundWindow":true,"frameIsForeground":true}
{"boxRaisedAtSeconds":5.21,"boxWindow":{"className":"#32770","title":"SOLIDWORKS Design","ownedByFrame":true,"taskDialog":true,"left":1529,"top":587,"width":366,"height":155}}
{"t":19.714,"esc":"elsewhere","counted":false,"foreground":94508294,"foregroundIsSolidWorks":true}
{"boxClosedDuringHoldOffAtSeconds":19.76,"box":{"answeredDuringHoldOff":true,"result":7}}
{"t":23.238,"swallowed":"click","message":513}
{"t":24.170,"esc":"single","gapMs":null}
{"t":24.310,"esc":"double","gapMs":141}
{"src":"worker:E2-esc-on-dialog#88332","t":"08:36:03.018","ev":"holdOff.ended","reason":"esc-esc","seconds":24.32,"removed":true,"stats":{"window":{"clicksSwallowed":2,"wheelSwallowed":0},"foregroundTries":1,"foregroundOk":1,"escSingles":1,"escDouble":1,"escElsewhere":1}}
```

The box's hwnd (from `boxWindow`) is 94508294, the foreground window logged with the Esc. Wheel messages per tick: 4
by 3 s, 13 by 4 s, 21 by 5 s, 26 by 6 s, 35 by 8 s (5 sampled).

```json
{"what":"E1-wheel","answer":"so mouse wheel doesnt do anything its locked. Roughly half a second canceled the hold"}
{"what":"E1-one-second","answer":"stay on"}
{"what":"E1-half-second","answer":"end"}
{"what":"E1-end","answer":"step 4 (half a second) nothing odd"}
{"what":"E2-box-front","answer":"it appeared and my click on the title bar of the pop up box allowed me to drag it around and evberything, and it definite was brought to the front"}
{"what":"E2-esc-on-box","answer":"yes it did esc closed it"}
{"what":"E2-still-on","answer":"yes it was still on"}
{"what":"E2-esc-esc","answer":"yets double clicking esc cancelled the hold"}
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
   then on. Part E supports the box: after the user closed the box with Esc, the frame was already
   the foreground window at their next click.
6. **A low-level mouse hook that blocks clicks on a window also stops the user from bringing that
   window to the front by clicking it.** The click is eaten before the window sees it, so it never
   activates. A shield window that eats the click (`MA_NOACTIVATEANDEAT`) can instead call
   `SetForegroundWindow` on the frame itself, which Windows allows because that process received
   the input (part D: the frame was in front within 50 ms).
7. **A held key's first auto-repeat can fall inside a double-press window.** Here it came 0.51 s
   after the press, then about every 30 ms. Windows lets the delay go down to about 0.25 s. A
   double-press detector must require a key-up between the two presses, not just a short gap.
8. **SolidWorks' floating CommandManager is a top-level window of class `swDockingPaneMiniWnd`, owned
   by the frame and titled "Enable CommandManager".** It is neither `#32770` nor `Afx:`. A shield
   window kept directly above the frame lies below it, so its buttons stay live and can start a
   command (Sketch) while the model itself is held.
9. **Esc on a `SendMsgToUser2` box closes it with result 7** (Cancel), where OK gives 4.
